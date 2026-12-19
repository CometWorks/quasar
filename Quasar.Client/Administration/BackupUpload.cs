using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Backup;

namespace Quasar.Client.Administration;

internal static class BackupUpload
{
    // Read the directory and manifest locally before asking for confirmation, even for multi-GiB uploads.
    internal static async Task<QuasarBackupFileInfo> InspectAsync(IJSRuntime js, ElementReference input,
        string name, long size, DateTimeOffset modified, CancellationToken token)
    {
        await using var module = await js.InvokeAsync<IJSObjectReference>("import", token, "./server-import-file.js");
        await using var file = await module.InvokeAsync<IJSObjectReference>("openFile", token, input);
        var directory = await file.InvokeAsync<long>("directoryOffset", token);
        using var stream = new BrowserZipFileStream(size, directory, async (offset, length, ct) =>
        {
            var bytes = await file.InvokeAsync<byte[]>("readBytes", ct, offset, length);
            return new MemoryStream(bytes, writable: false);
        }, token);
        return await InspectArchiveAsync(stream, name, modified, token);
    }

    internal static async Task<QuasarBackupFileInfo> InspectArchiveAsync(BrowserZipFileStream stream, string name,
        DateTimeOffset modified, CancellationToken token)
    {
        using var archive = await ZipArchive.CreateAsync(stream, ZipArchiveMode.Read, true, null, token);
        await stream.BufferDirectoryAsync(token);
        if (archive.GetEntry("quasar-backup.json") is not { Length: > 0 and <= 65536 } entry)
            throw new InvalidDataException("This ZIP has no valid Quasar backup manifest.");
        await using var data = await entry.OpenAsync(token);
        var manifest = await JsonSerializer.DeserializeAsync<QuasarBackupManifest>(data, JsonSerializerOptions.Web, token)
            ?? throw new InvalidDataException("The backup manifest could not be read.");
        return QuasarBackupFileInfo.FromArchive(name, stream.Length, modified, manifest,
            archive.GetEntry("world/Sandbox.sbc") is { Length: > 0 });
    }
}
