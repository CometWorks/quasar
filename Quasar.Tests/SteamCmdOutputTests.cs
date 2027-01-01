using Microsoft.Extensions.Logging;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

// DIS-0262: the log of a failed SteamCMD run must show why it failed.
public sealed class SteamCmdOutputTests
{
    [Fact]
    public void CollapsesEachRunOfProgressLinesAndKeepsEverythingElse()
    {
        var lines = new List<string> { "Redirecting stderr to '/quasar/SteamCmdHome/logs/stderr.txt'" };
        lines.AddRange(Enumerable.Range(1, 50).Select(i => $"[ {i}%] Downloading update ({i} of 50 KB)..."));
        lines.Add("[----] Verifying installation...");
        lines.Add(" Update state (0x3) reconfiguring, progress: 0.00 (0 / 0)");
        lines.AddRange(Enumerable.Range(1, 5000).Select(i => $" Update state (0x61) downloading, progress: 18.39 ({i} / 8722022773)"));
        lines.Add(" Update state (0x401) stopping, progress: 18.39 (5000 / 8722022773)");
        lines.Add("Error! App '298740' state is 0x202 after update job.");

        Assert.Equal(
            [
                "Redirecting stderr to '/quasar/SteamCmdHome/logs/stderr.txt'",
                "[ 1%] Downloading update (1 of 50 KB)...",
                "[... 48 progress lines omitted ...]",
                "[ 50%] Downloading update (50 of 50 KB)...",
                "[----] Verifying installation...",
                " Update state (0x3) reconfiguring, progress: 0.00 (0 / 0)",
                " Update state (0x61) downloading, progress: 18.39 (1 / 8722022773)",
                "[... 4998 progress lines omitted ...]",
                " Update state (0x61) downloading, progress: 18.39 (5000 / 8722022773)",
                " Update state (0x401) stopping, progress: 18.39 (5000 / 8722022773)",
                "Error! App '298740' state is 0x202 after update job.",
            ],
            Condense(lines));
    }

    [Fact]
    public void LongOutputLosesItsMiddleAndMarksTheCut()
    {
        var output = Condense(Enumerable.Range(1, 5000).Select(i => $"message {i}"));

        Assert.True(output.Sum(line => line.Length + Environment.NewLine.Length) < SteamCmdOutput.LogLength + 200);
        Assert.Equal("message 1", output[0]);
        Assert.Equal("message 5000", output[^1]);
        var cut = Assert.Single(output, line => line.StartsWith("[..."));
        Assert.Equal($"[... {5000 - (output.Length - 1)} lines omitted ...]", cut);
    }

    [Fact]
    public void LongLineKeepsItsEnd()
    {
        var output = SteamCmdOutput.Condense("start" + new string('x', 100_000) + "the error");

        Assert.True(output.Length < SteamCmdOutput.LogLength);
        Assert.StartsWith("start", output);
        Assert.Contains("characters omitted ...]", output);
        Assert.EndsWith("the error", output);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n\n")]
    public void EmptyOutputStaysEmpty(string? text) => Assert.Empty(SteamCmdOutput.Condense(text));

    private static readonly SteamWorkshopCredentials Account = new() { SteamUsername = "GridAdmin", SteamPassword = "GridAdmin$ecret 1" };

    // The fake SteamCMD prints its login script, so the credentials are in the output.
    [Fact]
    public async Task FailedWorkshopDownloadIsLoggedWithoutTheCredentials()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var entries = await DownloadAsync(Account, canRetry: false,
            "cat \"$4\"\necho \"Logging in user 'gridadmin' to Steam Public...\" | tee /dev/stderr\necho 'ERROR! Download item 42 failed (Access Denied).'\n");

        var (level, message) = Assert.Single(entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("Workshop item 42 (configured account). ExitCode=0.", message);
        Assert.Contains("ERROR! Download item 42 failed (Access Denied).", message);
        Assert.Contains("login \"***\" \"***\"", message);
        Assert.Contains("Stderr=Logging in user '***' to Steam Public...", message);
        Assert.DoesNotContain("gridadmin", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("$ecret", message);
    }

    // A private item fails anonymously on every staging before Quasar uses the account.
    [Theory]
    [InlineData(true, LogLevel.Information)]
    [InlineData(false, LogLevel.Warning)]
    public async Task AnonymousWorkshopFailureIsAWarningOnlyWithoutAnAccount(bool canRetry, LogLevel expected)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var (level, message) = Assert.Single(await DownloadAsync(null, canRetry, "echo 'No subscription'\nexit 5\n"));

        Assert.Equal(expected, level);
        Assert.Contains("(anonymous). ExitCode=5. Stdout=No subscription.", message);
    }

    [Fact]
    public async Task TimedOutWorkshopDownloadLogsTheSteamGuardPrompt()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var (level, message) = Assert.Single(await DownloadAsync(Account, canRetry: false,
            "echo 'GridAdmin'\nprintf 'Steam Guard code:'\nsleep 60\n", TimeSpan.FromSeconds(2)));

        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("timed out downloading Workshop item 42 (configured account)", message);
        Assert.Contains("Steam Guard code:", message);
        Assert.DoesNotContain("GridAdmin", message);
    }

    private static string[] Condense(IEnumerable<string> lines) =>
        SteamCmdOutput.Condense(string.Join('\n', lines)).Split(Environment.NewLine);

    private static async Task<List<(LogLevel Level, string Message)>> DownloadAsync(
        SteamWorkshopCredentials? account, bool canRetry, string script, TimeSpan? timeout = null)
    {
        var root = Directory.CreateTempSubdirectory("quasar-steamcmd-output-").FullName;
        try
        {
            var steamCmd = Path.Combine(root, "steamcmd.sh");
            await File.WriteAllTextAsync(steamCmd, "#!/bin/sh\n" + script);
            var install = Directory.CreateDirectory(Path.Combine(root, "install")).FullName;
            var logger = new ListLogger();
            var stager = new ClusterWorkshopModStager(null!, null!,
                new() { SteamCmdHomeDirectory = Path.Combine(root, "home") }, null!, logger)
            {
                DownloadTimeout = timeout ?? TimeSpan.FromMinutes(1),
            };

            var download = stager.DownloadAsync(steamCmd, install, "42", account, canRetry, default);
            if (timeout is null)
                Assert.False(await download);
            else
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            Assert.Empty(Directory.GetFiles(install)); // The login script is gone.
            return logger.Entries;
        }
        finally
        {
            TestDirectory.Delete(root);
        }
    }

    private sealed class ListLogger : ILogger<ClusterWorkshopModStager>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
