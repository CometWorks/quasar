using System.Globalization;
using Quasar.Agent;
using Xunit;

namespace Quasar.Tests;

public sealed class PluginLogOutboxTests
{
    [Theory]
    [InlineData("2026-12-31T11:00:46.123456Z")]
    [InlineData("2026-07-01T23:30:00.000001Z")]
    [InlineData("2026-12-31T11:00:46.123456+05:00")]
    public void InfoLogLinesStartWithTheLocalTime(string timestamp)
    {
        var local = DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture)
            .ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
        var line = $$"""{"timestamp":"{{timestamp}}","level":"INFO","plugin":"Demo","thread":"1","message":"hello"}""";

        Assert.Equal($"{local} INFO: [Demo] [thread 1] hello", PluginLogOutbox.FormatForMagnetarInfoLog(line));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"not a date\"")]
    public void InfoLogLinesWithoutAValidTimeKeepTheirText(string timestamp)
    {
        var line = $$"""{"timestamp":{{timestamp}},"level":"INFO","plugin":"Demo","message":"hello"}""";

        Assert.Equal("INFO: [Demo] hello", PluginLogOutbox.FormatForMagnetarInfoLog(line));
    }
}
