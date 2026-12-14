using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>The shared warning budget and the text it writes.</summary>
public sealed class QuasarWarningsTests
{
    [Fact]
    public void ErrorCleansTheMessageAndKindBeforeTheSummary()
    {
        using var context = new BunitContext();
        using var capture = new QuasarLogCapture();
        context.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);
        var warnings = new QuasarWarnings(context.Services, typeof(QuasarButton));

        warnings.Error("kind\nline", "first\nsecond\u2028third", null);

        var entry = Assert.Single(capture.Entries);
        Assert.DoesNotContain('\n', entry.Message);
        Assert.DoesNotContain('\u2028', entry.Message);
        Assert.Contains("first second third", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorKeepsALongFixedMessageWhole()
    {
        using var context = new BunitContext();
        using var capture = new QuasarLogCapture();
        context.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);
        var warnings = new QuasarWarnings(context.Services, typeof(QuasarButton));
        var message = new string('x', 250);

        warnings.Error("kind", message, null);

        Assert.Equal(message, Assert.Single(capture.Entries).Message);
    }

    [Fact]
    public void ASingleRepeatSaysOneMoreTime()
    {
        using var context = QuasarFieldClock.Context(out var time);
        using var capture = new QuasarLogCapture();
        context.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);
        var warnings = new QuasarWarnings(context.Services, typeof(QuasarButton));

        warnings.Error("kind", "first", null);
        time.Advance(TimeSpan.FromSeconds(61));
        warnings.Error("kind", "second", null);

        var summary = capture.Entries.Last().Message;
        Assert.Contains("1 more time ", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("1 more times", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void RepeatSummaryCleansTheKind()
    {
        using var context = QuasarFieldClock.Context(out var time);
        using var capture = new QuasarLogCapture();
        context.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);
        var warnings = new QuasarWarnings(context.Services, typeof(QuasarButton));

        warnings.Error("kind\nline", "first", null);
        time.Advance(TimeSpan.FromSeconds(61));
        warnings.Error("kind\nline", "second", null);

        var messages = capture.Entries.Select(entry => entry.Message).ToArray();
        Assert.Contains(messages, text => text.Contains("kind line", StringComparison.Ordinal));
        Assert.All(messages, text => Assert.DoesNotContain('\n', text));
    }
}
