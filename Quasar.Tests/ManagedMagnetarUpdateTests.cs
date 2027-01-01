using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

// DIS-0171: an update deleted the shared Magnetar install first, also under running servers. Windows
// then refused to delete the files in use, which left a partial install and a Faulted server.
public sealed class ManagedMagnetarUpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "quasar-tests", $"magnetar-update-{Guid.NewGuid():N}");
    private readonly GitHubUpdateCredentialsCatalog _credentials = new(
        NullLogger<GitHubUpdateCredentialsCatalog>.Instance,
        new EphemeralDataProtectionProvider());
    private readonly List<ManagedRuntimeInstallProgress> _reports = [];

    private string Install => Path.Combine(_root, "Magnetar");
    private string Staged => Install + ManagedDedicatedServerRuntimeResolver.StagedMagnetarSuffix;
    private string Previous => Install + ManagedDedicatedServerRuntimeResolver.PreviousMagnetarSuffix;
    private string Archive => Path.Combine(_root, "magnetar.zip");
    private static string LauncherName => OperatingSystem.IsWindows() ? "MagnetarInterim.exe" : "MagnetarInterim.bin";

    public void Dispose()
    {
        _credentials.Dispose();
        TestDirectory.Delete(_root);
    }

    [Fact]
    public async Task UpdateWaitsUntilNoServerRunsFromTheInstall()
    {
        WriteInstall(Install, "old");
        WriteArchive("new");
        var resolver = CreateResolver();
        IReadOnlyList<string> users = ["Alpha"];
        resolver.UseInstallUsers(_ => users);

        await resolver.EnsureManagedMagnetarCurrentAsync(new SyncProgress(_reports.Add));

        AssertInstalled("old");
        var report = _reports[^1];
        Assert.Equal(ManagedRuntimeInstallPhase.Ready, report.Phase);
        Assert.Contains("is downloaded, but Alpha runs from the installed", report.Message);

        // The prepared release is used as it is, not downloaded again.
        File.WriteAllText(Path.Combine(Staged, "prepared-once"), "");
        await resolver.EnsureManagedMagnetarCurrentAsync();
        AssertInstalled("old");
        users = [];
        await resolver.EnsureManagedMagnetarCurrentAsync(new SyncProgress(_reports.Add));

        AssertInstalled("new");
        Assert.True(File.Exists(Path.Combine(Install, "prepared-once")));
        Assert.False(File.Exists(Path.Combine(Install, "only-old.dll")));
        Assert.False(Directory.Exists(Staged));
        Assert.False(Directory.Exists(Previous));
        Assert.Contains("ready", _reports[^1].Message);
    }

    [Fact]
    public async Task StartInstallsTheUpdateWhenOnlyTheStartingServerCountsAsAUser()
    {
        WriteInstall(Install, "old");
        WriteArchive("new");
        var resolver = CreateResolver();
        resolver.UseInstallUsers(except => except == "beta" ? [] : ["Beta"]);

        var runtime = await resolver.ResolveAsync(new Quasar.Models.DedicatedServerDefinition { UniqueName = "beta" });

        Assert.Equal(Path.Combine(Install, LauncherName), runtime.ExecutablePath);
        AssertInstalled("new");
    }

    [Fact]
    public async Task StartUsesTheInstalledReleaseWhileAnotherServerRuns()
    {
        WriteInstall(Install, "old");
        WriteArchive("new");
        var resolver = CreateResolver();
        resolver.UseInstallUsers(_ => ["Alpha"]);

        var runtime = await resolver.ResolveAsync(new Quasar.Models.DedicatedServerDefinition { UniqueName = "beta" });

        Assert.Equal(Path.Combine(Install, LauncherName), runtime.ExecutablePath);
        AssertInstalled("old");
    }

    [Fact]
    public async Task FailedDownloadLeavesTheInstallWhole()
    {
        WriteInstall(Install, "old");
        File.WriteAllText(Archive, "not an archive");

        await CreateResolver().EnsureManagedMagnetarCurrentAsync(new SyncProgress(_reports.Add));

        AssertInstalled("old");
        Assert.Equal("Using existing Magnetar runtime after update failure.", _reports[^1].Message);
    }

    // A server Quasar doesn't know about, such as one of another Quasar on the same folder.
    [Fact]
    public async Task FileInUseOnWindowsLeavesTheInstallWhole()
    {
        if (!OperatingSystem.IsWindows())
            return;

        WriteInstall(Install, "old");
        WriteArchive("new");
        var resolver = CreateResolver();
        using (File.Open(Path.Combine(Install, "only-old.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await resolver.EnsureManagedMagnetarCurrentAsync(new SyncProgress(_reports.Add));

        AssertInstalled("old");
        Assert.True(File.Exists(Path.Combine(Install, "only-old.dll")));
        Assert.Equal("Using existing Magnetar runtime after update failure.", _reports[^1].Message);

        await resolver.EnsureManagedMagnetarCurrentAsync();
        AssertInstalled("new");
    }

    [Fact]
    public async Task UpdateWaitsForAProcessQuasarDoesNotKnow()
    {
        if (!OperatingSystem.IsLinux())
            return;

        WriteInstall(Install, "old");
        WriteArchive("new");
        var program = Path.Combine(Install, "server.bin");
        File.Copy(new FileInfo("/bin/sleep").ResolveLinkTarget(true)?.FullName ?? "/bin/sleep", program);
        // argv[0] keeps "sleep" for systems where it is one multi-call binary.
        using var process = Process.Start(new ProcessStartInfo("/bin/bash") { ArgumentList = { "-c", $"exec -a sleep '{program}' 60" } })!;
        try
        {
            for (var i = 0; i < 100 && ManagedDedicatedServerRuntimeResolver.FindProcessesRunningFrom(Install).Count == 0; i++)
                await Task.Delay(50);
            Assert.Contains($"PID {process.Id}", Assert.Single(ManagedDedicatedServerRuntimeResolver.FindProcessesRunningFrom(Install)));

            await CreateResolver().EnsureManagedMagnetarCurrentAsync();
            AssertInstalled("old");
        }
        finally
        {
            process.Kill();
            await process.WaitForExitAsync();
        }

        await CreateResolver().EnsureManagedMagnetarCurrentAsync();
        AssertInstalled("new");
    }

    [Theory]
    [InlineData(true, "new")]
    [InlineData(false, "old")]
    public async Task SwapThatQuasarDidNotFinishIsRecovered(bool stagedIsComplete, string expected)
    {
        WriteInstall(Previous, "old");
        WriteInstall(Staged, "new");
        if (stagedIsComplete)
            File.WriteAllText(Path.Combine(Staged, ".quasar-magnetar-release.json"), "{}");

        // No archive: the latest release can't be looked up.
        await CreateResolver().EnsureManagedMagnetarCurrentAsync();

        AssertInstalled(expected);
    }

    // DIS-0292: a solid 7z is read in one pass. The fixture is 7z a -t7z -ms=on of a small Magnetar tree.
    [Fact]
    public void SolidSevenZipIsExtractedCompletely()
    {
        Directory.CreateDirectory(_root);
        var archive = Path.Combine(_root, "magnetar.7z");
        File.WriteAllBytes(archive, Convert.FromBase64String(
            "N3q8ryccAASEObx45QAAAAAAAAAiAAAAAAAAADv3y/IBABNzZGtsYXVuY2hlcmV4ZWxlZ2FjeQAAAIEzB64Pz4CuDA/r6py/Nj3+cG8h8hEEra"
            + "h0pt/qDE0AFsqMpkL3iRFLGF6Vn9IjZn6AbtDR4tEt84N2yHjBAFbmydYvsokTUF9553pYGn4/RuhJfX7x87LIxasYwa0KiuIjOf4sZ8CIvxPa"
            + "MRZ1+2360eHqV6mhk2cZpirMRbXuX4qXa/UeYfgBeCAUGt2HHShLOqT4JgeX+jttm6lHvhXEg5C+VMFrvHQQyu4rHcukQmwY3IfcILPANvIaoF"
            + "NlyqRqB1tihu8nQAAAFwYYAQmAzQAHCwEAASMDAQEFXQAQAAAMgnYKAdvL0TYAAA=="));
        var target = Path.Combine(_root, "extracted");

        ManagedDedicatedServerRuntimeResolver.ExtractArchive(archive, target);

        var root = Path.Combine(target, "Magnetar");
        Assert.Equal(5, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
        Assert.Equal("launcher", File.ReadAllText(Path.Combine(root, "MagnetarInterim.bin")));
        Assert.Equal("exe", File.ReadAllText(Path.Combine(root, "MagnetarInterim.exe")));
        Assert.Equal("legacy", File.ReadAllText(Path.Combine(root, "MagnetarLegacy.exe")));
        Assert.Equal("sdk", File.ReadAllText(Path.Combine(root, "Libraries", "MagnetarInterim", "PluginSdk.dll")));
        Assert.Equal("", File.ReadAllText(Path.Combine(root, "Libraries", "empty.txt")));
    }

    // SteamCMD for Linux comes as tar.gz, which has no single-pass reader in SharpCompress.
    [Fact]
    public void TarGzIsStillExtracted()
    {
        WriteInstall(Path.Combine(_root, "source"), "tar");
        var archive = Path.Combine(_root, "archive.tar.gz");
        using (var file = File.Create(archive))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            TarFile.CreateFromDirectory(Path.Combine(_root, "source"), gzip, includeBaseDirectory: false);

        ManagedDedicatedServerRuntimeResolver.ExtractArchive(archive, Path.Combine(_root, "extracted"));

        Assert.Equal("tar", File.ReadAllText(Path.Combine(_root, "extracted", "Libraries", "MagnetarInterim", "PluginSdk.dll")));
    }

    private void AssertInstalled(string version)
    {
        Assert.Equal(version, File.ReadAllText(Path.Combine(Install, LauncherName)));
        Assert.Equal(version, File.ReadAllText(Path.Combine(Install, "Libraries", "MagnetarInterim", "PluginSdk.dll")));
    }

    private static void WriteInstall(string directory, string version)
    {
        var libraries = Path.Combine(directory, "Libraries", "MagnetarInterim");
        Directory.CreateDirectory(libraries);
        foreach (var launcher in new[] { "MagnetarInterim.bin", "MagnetarInterim.exe", "MagnetarLegacy.exe" })
            File.WriteAllText(Path.Combine(directory, launcher), version);
        File.WriteAllText(Path.Combine(directory, $"only-{version}.dll"), version);
        File.WriteAllText(Path.Combine(libraries, "PluginSdk.dll"), version);
    }

    private void WriteArchive(string version)
    {
        var source = Path.Combine(_root, "archive-source");
        WriteInstall(source, version);
        ZipFile.CreateFromDirectory(source, Archive);
    }

    private ManagedDedicatedServerRuntimeResolver CreateResolver()
    {
        var dedicatedServer64 = Path.Combine(_root, "DedicatedServer64");
        Directory.CreateDirectory(dedicatedServer64);
        foreach (var name in new[] { "SpaceEngineersDedicated.exe", "SpaceEngineers.Game.dll", "VRage.dll", "Sandbox.Game.dll" })
            File.WriteAllText(Path.Combine(dedicatedServer64, name), "");

        return new ManagedDedicatedServerRuntimeResolver(
            NullLogger<ManagedDedicatedServerRuntimeResolver>.Instance,
            new HttpClients(),
            new ManagedRuntimeOptions
            {
                MagnetarArchiveUrl = new Uri(Archive).AbsoluteUri,
                MagnetarInstallDirectory = Install,
                DedicatedServer64OverridePath = dedicatedServer64,
            },
            _credentials,
            null!);
    }

    private sealed class HttpClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class SyncProgress(Action<ManagedRuntimeInstallProgress> report) : IProgress<ManagedRuntimeInstallProgress>
    {
        public void Report(ManagedRuntimeInstallProgress value) => report(value);
    }
}
