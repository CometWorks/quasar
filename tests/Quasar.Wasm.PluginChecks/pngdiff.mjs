// Compares two folders of PNG screenshots and fails when a picture changed more than a small share of
// its pixels. No dependencies: it reads the 8-bit, non-interlaced PNGs that Playwright writes.
//
//   node pngdiff.mjs <current folder> <baseline folder> [--update] [--tolerance 0.005] [--since <ms>] [--engines chromium,firefox]
//
// --update copies the current pictures over the baseline, which is how a change is accepted and how a first baseline is
// recorded. Without it a picture that has no baseline fails ("no baseline: <name>; record it with --update").
// --since takes the time a run started, in milliseconds since 1970 (Date.now()). A picture in the current folder
// written before then is left from an earlier run that used the same folder: it is named and ignored, so it neither
// stands in for a picture this run did not take nor goes into the baseline. Without --since every picture in the
// folder counts as taken in this run.
// --engines lists the browsers this run used. A baseline picture whose name carries another browser's name
// (`extras-firefox-...`) is then not expected from this run, so a chromium-only run does not fail on the firefox pictures.
import { copyFile, mkdir, readdir, readFile, stat } from "node:fs/promises";
import path from "node:path";
import { inflateSync } from "node:zlib";
import { fileURLToPath } from "node:url";

const signature = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);

export function decodePng(buffer) {
    if (!buffer.subarray(0, 8).equals(signature))
        throw new Error("Not a PNG file");

    let width = 0;
    let height = 0;
    let channels = 0;
    const data = [];
    for (let offset = 8; offset < buffer.length;) {
        const length = buffer.readUInt32BE(offset);
        const type = buffer.toString("ascii", offset + 4, offset + 8);
        const body = buffer.subarray(offset + 8, offset + 8 + length);
        if (type === "IHDR") {
            width = body.readUInt32BE(0);
            height = body.readUInt32BE(4);
            const depth = body[8];
            const colour = body[9];
            if (depth !== 8 || body[12] !== 0 || (colour !== 2 && colour !== 6))
                throw new Error("Only 8-bit, non-interlaced RGB or RGBA PNGs are supported");
            channels = colour === 6 ? 4 : 3;
        } else if (type === "IDAT") {
            data.push(body);
        }
        offset += 12 + length;
    }

    const raw = inflateSync(Buffer.concat(data));
    const stride = width * channels;
    const pixels = Buffer.alloc(stride * height);
    for (let row = 0; row < height; row++) {
        const filter = raw[row * (stride + 1)];
        const source = row * (stride + 1) + 1;
        for (let column = 0; column < stride; column++) {
            const left = column >= channels ? pixels[row * stride + column - channels] : 0;
            const up = row > 0 ? pixels[(row - 1) * stride + column] : 0;
            const upLeft = row > 0 && column >= channels ? pixels[(row - 1) * stride + column - channels] : 0;
            let value = raw[source + column];
            if (filter === 1)
                value += left;
            else if (filter === 2)
                value += up;
            else if (filter === 3)
                value += (left + up) >> 1;
            else if (filter === 4) {
                const estimate = left + up - upLeft;
                const distances = [Math.abs(estimate - left), Math.abs(estimate - up), Math.abs(estimate - upLeft)];
                value += [left, up, upLeft][distances.indexOf(Math.min(...distances))];
            }
            pixels[row * stride + column] = value & 255;
        }
    }

    return { width, height, channels, pixels };
}

// The share of pixels that differ by more than a small amount in any channel.
export function differenceShare(first, second) {
    if (first.width !== second.width || first.height !== second.height || first.channels !== second.channels)
        return 1;

    let different = 0;
    for (let index = 0; index < first.pixels.length; index += first.channels) {
        for (let channel = 0; channel < first.channels; channel++) {
            if (Math.abs(first.pixels[index + channel] - second.pixels[index + channel]) > 8) {
                different++;
                break;
            }
        }
    }

    return different / (first.width * first.height);
}

async function main() {
    const [current, baseline] = process.argv.slice(2);
    const update = process.argv.includes("--update");
    // A tolerance of 0 is allowed: it asks for pictures that do not change at all.
    const toleranceAt = process.argv.indexOf("--tolerance");
    const tolerance = toleranceAt > 0 ? Number(process.argv[toleranceAt + 1]) : 0.005;
    if (!Number.isFinite(tolerance) || tolerance < 0 || tolerance > 1) {
        console.error("--tolerance takes a share of pixels from 0 to 1, for example 0.005");
        process.exit(2);
    }
    const sinceAt = process.argv.indexOf("--since");
    const since = sinceAt > 0 ? Number(process.argv[sinceAt + 1]) : null;
    if (since !== null && !Number.isFinite(since)) {
        console.error("--since takes the time the run started, in milliseconds since 1970, for example 1764400000000");
        process.exit(2);
    }
    const enginesAt = process.argv.indexOf("--engines");
    const engines = enginesAt > 0 ? (process.argv[enginesAt + 1] ?? "").split(",").map(name => name.trim()).filter(Boolean) : null;
    if (engines !== null && engines.length === 0) {
        console.error("--engines takes a comma-separated list of browsers, for example chromium,firefox");
        process.exit(2);
    }
    if (!current || !baseline || current.startsWith("--") || baseline.startsWith("--")) {
        console.error("Usage: node pngdiff.mjs <current> <baseline> [--update] [--tolerance 0.005] [--since <ms>] [--engines chromium,firefox]");
        process.exit(2);
    }

    const pictures = [];
    for (const name of (await readdir(current)).filter(name => name.endsWith(".png")).sort()) {
        if (since !== null && (await stat(path.join(current, name))).mtimeMs < since) {
            console.log(`older than this run, ignored: ${name}`);
            continue;
        }
        pictures.push(name);
    }
    await mkdir(baseline, { recursive: true });
    const known = new Set(await readdir(baseline));
    let failures = 0;
    for (const name of pictures) {
        if (update) {
            await copyFile(path.join(current, name), path.join(baseline, name));
            console.log(`updated: ${name}`);
            continue;
        }

        // A picture with no baseline is never adopted silently: a wrong or empty baseline folder would otherwise pass
        // every picture without comparing anything.
        if (!known.has(name)) {
            console.log(`NO BASELINE: no baseline: ${name}; record it with --update`);
            failures++;
            continue;
        }

        const share = differenceShare(
            decodePng(await readFile(path.join(current, name))),
            decodePng(await readFile(path.join(baseline, name))));
        const verdict = share <= tolerance ? "same" : "CHANGED";
        console.log(`${verdict}: ${name} (${(share * 100).toFixed(2)}% of pixels differ)`);
        if (share > tolerance)
            failures++;
    }

    // A picture the baseline has but this run did not take is a check that no longer runs, or, when the script is
    // run by hand after a failed run, one that failed before its screenshot (browser.test.mjs stops at a failed
    // check and never calls this script); either way the run does not match the baseline. With a reused current
    // folder this needs --since, or an old picture there counts as taken. An update keeps the old baseline picture
    // (nothing is deleted) and names it, so it can be removed by hand when the check was dropped on purpose.
    const taken = new Set(pictures);
    const otherEngine = name => engines !== null
        && ["chromium", "firefox", "webkit"].some(engine => !engines.includes(engine) && name.includes(`-${engine}-`));
    for (const name of [...known].filter(name => name.endsWith(".png") && !taken.has(name) && !otherEngine(name)).sort()) {
        if (update) {
            console.log(`not in this run, kept: ${name}`);
            continue;
        }

        console.log(`MISSING: ${name} (in the baseline, not taken in this run)`);
        failures++;
    }

    process.exit(failures === 0 ? 0 : 1);
}

if (process.argv[1] === fileURLToPath(import.meta.url))
    await main();
