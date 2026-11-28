using System.Collections.Concurrent;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Where the kit's "catch and log" lines go, and that each mistake is written once and on one line.</summary>
public sealed class QuasarWarningsRouteTests
{
    private sealed record Row(string Name, int Port);

    private static readonly Row[] Rows = [new("Alpha", 1), new("Beta", 2), new("Gamma", 3)];

    [Fact]
    public void TwoDifferentRefusedRowAttributesAreEachLoggedOnceNotOnEveryRowOrRender()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.HeaderContent, Header())
            .Add(p => p.RowTemplate, RowTemplate())
            .Add(p => p.RowAttributes, _ => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["fx3 one"] = "x",
                ["fx3>two"] = "y",
                ["data-kept"] = "yes",
            }));

        cut.Render();
        cut.Render();

        Assert.Equal(3, cut.FindAll("tbody tr[data-kept='yes']").Count);
        Assert.Single(capture.Messages, message => message.Contains("'fx3 one'", StringComparison.Ordinal));
        Assert.Single(capture.Messages, message => message.Contains("'fx3>two'", StringComparison.Ordinal));
    }

    [Fact]
    public void AValueWithLineBreaksIsWrittenOnOneLine()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();

        using var cut = context.Render<QuasarSkeleton>(parameters => parameters.Add(p => p.Width, "fx3crlf\r\nFORGED fx3crlf-line"));

        var message = Assert.Single(capture.Messages, line => line.Contains("fx3crlf", StringComparison.Ordinal));
        Assert.DoesNotContain('\r', message);
        Assert.DoesNotContain('\n', message);
        Assert.Contains("fx3crlf  FORGED fx3crlf-line", message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheHostsLoggerGetsTheWarningWithTheControlAsItsCategory()
    {
        using var provider = new CaptureProvider();
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.Services.GetRequiredService<ILoggerFactory>().AddProvider(provider);

        using var cut = context.Render<QuasarSkeleton>(parameters => parameters.Add(p => p.Width, "fx3-logger-wide"));

        var entry = Assert.Single(provider.Entries, line => line.Message.Contains("fx3-logger-wide", StringComparison.Ordinal));
        Assert.Equal("QuasarSkeleton", entry.Category);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.DoesNotContain(capture.Messages, line => line.Contains("fx3-logger-wide", StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutALoggerTheTraceGetsTheWarning()
    {
        using var capture = new QuasarTraceCapture();
        var warnings = new QuasarWarnings(services: null, typeof(QuasarSkeleton));

        warnings.Warning("fx3 trace-only warning");

        Assert.Contains(capture.Messages, line => line.Contains("fx3 trace-only warning", StringComparison.Ordinal));
        Assert.Equal("QuasarSkeleton", warnings.Category);
    }

    [Fact]
    public void AnErrorGoesToTheHostsLoggerWithItsTypeOnlyAndTheMessageAndStackOnlyAtDebug()
    {
        using var provider = new CaptureProvider();
        using var services = new ServiceCollection().AddSingleton<ILoggerFactory>(_ => new LoggerFactory([provider])).BuildServiceProvider();
        var warnings = new QuasarWarnings(services, typeof(QuasarTable<Row>));
        var failure = new InvalidOperationException("fx3 load failure\r\nFORGED typed-secret");

        warnings.Error("fx3 the rows could not load", failure);

        var error = Assert.Single(provider.Entries, line => line.Level == LogLevel.Error);
        Assert.Equal("QuasarTable", error.Category);
        Assert.Null(error.Exception);
        Assert.Equal("fx3 the rows could not load (InvalidOperationException)", error.Message);
        Assert.DoesNotContain("typed-secret", error.Message, StringComparison.Ordinal);
        var debug = Assert.Single(provider.Entries, line => line.Level == LogLevel.Debug);
        Assert.Same(failure, debug.Exception);
        Assert.Contains("fx3 load failure  FORGED typed-secret", debug.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', debug.Message);
    }

    [Fact]
    public void AComponentReportsEachMistakeOnceAndAtMostTheLimit()
    {
        var warnings = new QuasarWarnings(services: null, typeof(QuasarSkeleton));

        Assert.True(warnings.Claim("first"));
        Assert.False(warnings.Claim("first"));

        var granted = 1;
        for (var index = 0; index < QuasarWarnings.MaxKeys + 10; index++)
        {
            if (warnings.Claim("key" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                granted++;
        }

        Assert.Equal(QuasarWarnings.MaxKeys, granted);
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("tab\there", "tab here")]
    [InlineData("a\r\nb", "a  b")]
    [InlineData(null, "null")]
    public void CleanTurnsControlCharactersIntoSpaces(string? value, string expected)
    {
        Assert.Equal(expected, QuasarWarnings.Clean(value));
    }

    [Fact]
    public void CleanCutsALongValue()
    {
        var clean = QuasarWarnings.Clean(new string('x', 500));

        Assert.Equal(QuasarWarnings.MaxValueLength + 1, clean.Length);
        Assert.EndsWith("…", clean, StringComparison.Ordinal);
    }

    private static RenderFragment Header() => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.CloseComponent();
    };

    private static RenderFragment<Row> RowTemplate() => row => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
    };

    private sealed record Entry(string Category, LogLevel Level, string Message, Exception? Exception);

    private sealed class CaptureProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<Entry> _entries = new();

        public IReadOnlyCollection<Entry> Entries => _entries.ToArray();

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(string category, ConcurrentQueue<Entry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new Entry(category, logLevel, formatter(state, exception), exception));
        }
    }
}
