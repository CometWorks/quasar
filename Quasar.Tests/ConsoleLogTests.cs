using Quasar.Client.Fleet;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

public sealed class ConsoleLogTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"quasar-console-log-{Guid.NewGuid():N}.log");

    public void Dispose() => File.Delete(_path);

    private static LogMatcher Matcher(string query, bool regex = false, bool caseSensitive = false)
    {
        Assert.True(LogMatcher.TryCreate(query, regex, caseSensitive, out var matcher, out var error), error);
        return matcher;
    }

    [Theory]
    [InlineData("skylab", false, false, true)]
    [InlineData("kylab i", false, false, true)]
    [InlineData("skylab", false, true, false)]
    [InlineData("LBL.0", false, false, false)]
    [InlineData("LBL.0", true, false, true)]
    [InlineData(@"\d{5} pcu$", true, false, true)]
    [InlineData(@"\d{5} pcu$", true, true, false)]
    [InlineData("[LBL-0]", false, false, true)]
    public void MatchesPartOfALine(string query, bool regex, bool caseSensitive, bool expected) =>
        Assert.Equal(expected, Matcher(query, regex, caseSensitive).IsMatch("Initialized large grid [LBL-0] - A.S.S Skylab i2 20109 PCU"));

    [Theory]
    [InlineData("(")]
    [InlineData("(?=a)")]
    [InlineData(@"(a)\1")]
    public void ExplainsARegexItCannotUse(string query)
    {
        Assert.False(LogMatcher.TryCreate(query, true, false, out _, out var error));
        Assert.NotEmpty(error);
        Assert.DoesNotContain("MakeException", error);
        Assert.True(LogMatcher.TryCreate(query, false, false, out _, out _));
    }

    [Fact]
    public void RefusesAnOverlongQuery() =>
        Assert.False(LogMatcher.TryCreate(new string('a', LogMatcher.MaxQueryLength + 1), false, false, out _, out _));

    [Fact]
    public void SplitsALineIntoItsMatches()
    {
        Assert.Equal([("x", false), ("ab", true), ("-", false), ("AB", true), ("y", false)], Matcher("ab").Split("xab-ABy"));
        Assert.Equal([("abab", true), ("c", false)], Matcher("ab").Split("ababc"));
        Assert.Equal([("abc", false)], Matcher("x*", regex: true).Split("abc"));
        Assert.Equal([("", false)], Matcher("ab").Split(""));
    }

    [Fact]
    public async Task SearchNumbersLinesLikeTheWindowsDo()
    {
        await File.WriteAllLinesAsync(_path, Enumerable.Range(0, 2000).Select(i => $"entry {i}{(i % 700 == 0 ? " needle" : "")}"));

        var result = await ConsoleLogReader.SearchAsync(_path, Matcher("NEEDLE"), default);
        Assert.Equal([0, 700, 1400], result.Lines);
        Assert.False(result.Capped);

        var window = await ConsoleLogReader.ReadWindowAsync(_path, 600, default);
        Assert.Equal((600, 2000, 500), (window.StartLine, window.TotalLineCount, window.Lines.Count));
        Assert.Equal("entry 700 needle", window.Lines[700 - window.StartLine]);
        Assert.Equal(["entry 700 needle", "entry 1400 needle"], await ConsoleLogReader.ReadLinesAtAsync(_path, [700, 1400], default));
    }

    [Fact]
    public async Task WindowsStopAtTheEndOfTheLog()
    {
        await File.WriteAllLinesAsync(_path, Enumerable.Range(0, 700).Select(i => $"entry {i}"));
        foreach (int? start in new int?[] { null, 650, int.MaxValue })
        {
            var window = await ConsoleLogReader.ReadWindowAsync(_path, start, default);
            Assert.Equal((200, 500), (window.StartLine, window.Lines.Count));
            Assert.Equal("entry 699", window.Lines[^1]);
        }
    }

    [Fact]
    public async Task ALargeResultKeepsTheNewestMatches()
    {
        await File.WriteAllLinesAsync(_path, Enumerable.Repeat("needle", ConsoleLogReader.MaxMatches + 10));
        var result = await ConsoleLogReader.SearchAsync(_path, Matcher("needle"), default);
        Assert.True(result.Capped);
        Assert.Equal((ConsoleLogReader.MaxMatches, 10), (result.Lines.Length, result.Lines[0]));
    }

    [Fact]
    public async Task AFinishedLineReplacesItsPartialRead()
    {
        await File.WriteAllTextAsync(_path, "first\r\nsec");
        var window = await ConsoleLogReader.ReadWindowAsync(_path, null, default);
        Assert.Equal(["first", "sec"], window.Lines);
        Assert.True(window.OpenLine);

        await File.AppendAllTextAsync(_path, "ond é\r\nthird\r\n");
        var update = await ConsoleLogReader.ReadAppendedLinesAsync(_path, window.FileLength, default);
        Assert.Equal(["second é", "third"], update.Lines);
        Assert.False(update.OpenLine);
        Assert.Equal(new FileInfo(_path).Length, update.FileLength);

        Assert.Empty((await ConsoleLogReader.ReadAppendedLinesAsync(_path, update.FileLength, default)).Lines);
        await File.WriteAllTextAsync(_path, "new\n");
        Assert.True((await ConsoleLogReader.ReadAppendedLinesAsync(_path, update.FileLength, default)).Reset);
    }

    [Theory]
    [InlineData("15:33", 1)]
    [InlineData("15:33:27", 2)]
    [InlineData("15:33:27.400", 4)]
    [InlineData("15:33:27,373", 2)]
    [InlineData("00:10", 5)]
    [InlineData("10:00", 0)]
    [InlineData("2026-12-31", 0)]
    [InlineData("2027-01-01 15:33:28", 5)]
    [InlineData("2027-01-02T00:30", 5)]
    [InlineData("2027-01-02 02:00", -1)]
    [InlineData("quarter past", -1)]
    public async Task FindsTheFirstLineAtOrAfterATime(string time, int expected)
    {
        await File.WriteAllLinesAsync(_path,
        [
            "2027-01-01 15:20:00.000 - Thread:   1 ->  Log Started",
            "2027-01-01 15:33:20.462 - Thread:   1 ->  Save path rebound",
            "2027-01-01 15:33:27.373 - Thread:   1 ->  GC Memory",
            "   at Some.Stack.Frame()",
            "2027-01-01 15:33:27.405 - Thread:   1 ->  CHAT",
            "2027-01-02 01:00:00.000 - Thread:   1 ->  Game ready...",
        ]);
        var result = await ConsoleLogReader.FindTimeAsync(_path, time, default);
        Assert.Equal(expected, result.Line);
        Assert.Equal(expected < 0, result.Error is not null);
    }

    [Fact]
    public async Task ATimeWithoutADateMeansTheLastDayThatReachedIt()
    {
        await File.WriteAllLinesAsync(_path,
            ["2027-01-01 08:00:00.0000 [INFO] (1) a", "2027-01-02 08:00:00.0000 [INFO] (1) b", "2027-01-03 07:00:00.0000 [INFO] (1) c"]);
        Assert.Equal(1, (await ConsoleLogReader.FindTimeAsync(_path, "8:00", default)).Line);
        Assert.Equal(2, (await ConsoleLogReader.FindTimeAsync(_path, "07:00", default)).Line);

        await File.WriteAllTextAsync(_path, "no times here\n");
        Assert.Equal("This log has no times to go to.", (await ConsoleLogReader.FindTimeAsync(_path, "8:00", default)).Error);
    }

    [Fact]
    public async Task ErrorExcerptsKeepTheirLineNumbers()
    {
        await File.WriteAllLinesAsync(_path, Enumerable.Range(0, 1000).Select(i => i is 100 or 120 or 900 ? $"Exception {i}" : $"entry {i}"));
        var errors = await ConsoleLogReader.ReadErrorsAsync(_path, default);
        Assert.Equal([(100, 71), (900, 51)], errors.Excerpts.Select(excerpt => (excerpt.StartLine, excerpt.Lines.Length)));
        Assert.Equal("Exception 120", errors.Excerpts[0].Lines[20]);
        Assert.Equal("entry 950", errors.Excerpts[1].Lines[^1]);
        Assert.Equal(900, errors.NewestError);
    }
}
