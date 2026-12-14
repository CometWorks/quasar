"""Resolve CI, preview and public package identities for the Quasar release workflow."""

import os
import re
import subprocess
import xml.etree.ElementTree as ET


def version_parts(version):
    if not re.fullmatch(r"(?:0|[1-9]\d*)(?:\.(?:0|[1-9]\d*)){2}", version):
        raise ValueError(f"Expected a three-part Version in Directory.Build.props, got {version!r}")
    return tuple(map(int, version.split(".")))


def release_plan(base, event, run, pr=None, public_tags=(), pr_base_version=None):
    current = version_parts(base)

    if event == "push":
        # Old public releases have a fourth component. Compare it numerically so
        # switching the workflow at 1.8.0 cannot replace an installed 1.8.0.x.
        versions = [tuple(map(int, tag[1:].split("."))) for tag in public_tags
                    if re.fullmatch(r"v\d+\.\d+\.\d+(?:\.\d+)?", tag)]
        publish = current > max(versions, default=())
        return base, f"v{base}" if publish else "", False
    if event == "pull_request" and pr:
        if current <= version_parts(pr_base_version or ""):
            return base, "", False
        version = f"{base}-pr.{pr}.{run}"
        return version, f"pr-{pr}/v{version}", True
    if event == "workflow_dispatch":
        version = f"{base}-manual.{run}"
        return version, f"v{version}", True
    raise ValueError(f"Unexpected release event {event!r} (PR {pr!r})")


def main():
    event = os.environ["GITHUB_EVENT_NAME"]
    base = ET.parse("Directory.Build.props").findtext("./PropertyGroup/Version", "").strip()
    tags = []
    if event == "push":
        # A failed lookup must fail the job, not turn an ordinary merge into a first release.
        tags = subprocess.check_output([
            "gh", "api", "--paginate", f"repos/{os.environ['GITHUB_REPOSITORY']}/releases?per_page=100",
            "--jq", ".[] | select(.draft == false and .prerelease == false) | .tag_name",
        ], text=True).splitlines()
    pr_base_version = None
    if event == "pull_request":
        base_sha = os.environ["PR_BASE_SHA"]
        # A stacked PR's base branch can move in the same push, leaving base.sha outside the shallow checkout.
        if subprocess.run(["git", "cat-file", "-e", base_sha + "^{commit}"], stderr=subprocess.DEVNULL).returncode:
            subprocess.check_call(["git", "fetch", "--quiet", "--depth=1", "origin", base_sha])
        props = subprocess.check_output(["git", "show", base_sha + ":Directory.Build.props"])
        pr_base_version = ET.fromstring(props).findtext("./PropertyGroup/Version", "").strip()
    version, tag, draft = release_plan(base, event, os.environ["GITHUB_RUN_NUMBER"], os.getenv("PR_NUMBER"), tags, pr_base_version)
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"version={version}", f"tag={tag}", f"draft={str(draft).lower()}", sep="\n", file=output)
    print(f"Build {version} for {tag}" if tag else f"Version {base} needs no release build.")


if __name__ == "__main__":
    main()
