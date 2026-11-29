using System.Collections.Concurrent;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using Quasar.Client.Ui;
using Quasar.Client.Ui.Toasts;
using Quasar.Components.Shared;
using Quasar.Ui;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Fixes of the deep review (second pass), part D: the native host code, the test package and the browser scripts.</summary>
public sealed class QuasarDRFixDTests
{
    private static (QuasarBunitContext Context, QuasarToastService Service, FakeTimeProvider Time) ToastContext()
    {
        var context = new QuasarBunitContext();
        context.Services.AddLogging();
        var time = new FakeTimeProvider();
        var service = new QuasarToastService(time, new QuasarToastHostOptions());
        context.Services.Replace(ServiceDescriptor.Singleton(service));
        context.Services.Replace(ServiceDescriptor.Singleton<IQuasarToastService>(service));
        return (context, service, time);
    }

    [Fact]
    public async Task ATouchPointerDoesNotPauseAToastBecauseItsLeaveEventNeverComes()
    {
        var (context, service, time) = ToastContext();
        using var toasts = service;
        await using var _ = context;
        service.Add("Touched", QuasarSeverity.Normal, options => options.Duration = TimeSpan.FromSeconds(10));
        var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, Assert.Single(service.Snapshot)));

        await cut.InvokeAsync(() => cut.Find(".quasar-toast").PointerEnterAsync(new PointerEventArgs { PointerType = "touch" }));
        time.Advance(TimeSpan.FromSeconds(10));

        await cut.WaitForAssertionAsync(() => Assert.Empty(service.Snapshot));
    }

    [Fact]
    public async Task AMousePointerStillPausesAToastUntilItLeaves()
    {
        var (context, service, time) = ToastContext();
        using var toasts = service;
        await using var _ = context;
        service.Add("Hovered", QuasarSeverity.Normal, options => options.Duration = TimeSpan.FromSeconds(10));
        var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, Assert.Single(service.Snapshot)));
        var element = cut.Find(".quasar-toast");

        await cut.InvokeAsync(() => element.PointerEnterAsync(new PointerEventArgs { PointerType = "mouse" }));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Single(service.Snapshot);

        await cut.InvokeAsync(() => element.PointerLeaveAsync(new PointerEventArgs { PointerType = "mouse" }));
        time.Advance(TimeSpan.FromSeconds(10));
        await cut.WaitForAssertionAsync(() => Assert.Empty(service.Snapshot));
    }

    [Theory]
    [InlineData(QuasarSeverity.Info, "Information: ")]
    [InlineData(QuasarSeverity.Success, "Success: ")]
    [InlineData(QuasarSeverity.Warning, "Warning: ")]
    [InlineData(QuasarSeverity.Error, "Error: ")]
    public async Task AToastStartsWithAHiddenSeverityWord(QuasarSeverity severity, string word)
    {
        var (context, service, _) = ToastContext();
        using var toasts = service;
        await using var _ = context;
        service.Add("Message text", severity);
        var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, Assert.Single(service.Snapshot)));

        Assert.Equal(word, cut.Find(".quasar-toast-content > .quasar-sr-only").TextContent);
        Assert.Equal("Message text", cut.Find(".quasar-toast-message").TextContent);
    }

    [Fact]
    public async Task ANormalToastHasNoSeverityWord()
    {
        var (context, service, _) = ToastContext();
        using var toasts = service;
        await using var _ = context;
        service.Add("Message text");
        var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, Assert.Single(service.Snapshot)));

        Assert.Empty(cut.FindAll(".quasar-toast-content > .quasar-sr-only"));
    }

    [Fact]
    public async Task AToastMessageKeepsItsLineBreaks()
    {
        var css = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");
        var start = css.IndexOf(".quasar-toast-message {", StringComparison.Ordinal);
        Assert.True(start >= 0, "The toast message rule must exist.");
        var rule = css[start..css.IndexOf('}', start)];

        Assert.Contains("white-space: pre-line", rule, StringComparison.Ordinal);
    }

    [Fact]
    public void AToastPositionThatIsNotAMemberIsRefusedAndNothingIsRegistered()
    {
        var services = new ServiceCollection();

        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddQuasarUi(options => options.Position = (QuasarToastPosition)9));

        Assert.Contains("Position", error.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Fact]
    public void AToastLimitBelowOneIsRefusedAndNothingIsRegistered()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddQuasarUi(options => options.MaxVisibleToasts = 0));

        Assert.Empty(services);
    }

    [Fact]
    public async Task ADisconnectedPageWhileADialogIsReleasedIsSilentAndTheDialogStillFinishes()
    {
        await using var context = DialogContext(out var logs);
        context.JSInterop.SetupVoid("quasarUi.dialogs.dispose", _ => true).SetException(new JSDisconnectedException("gone"));
        var cut = context.Render<HostWrapper>();
        var reference = await ShowDialogAsync(context, cut);

        cut.Render(parameters => parameters.Add(p => p.ShowHost, false));

        Assert.True((await reference.Result.WaitAsync(QuasarUiTestDefaults.WaitTimeout, CancellationToken.None)).Canceled);
        Assert.DoesNotContain(logs, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task AFailedReleaseInThePageIsLoggedAtWarningWithTheTypeNameOnly()
    {
        await using var context = DialogContext(out var logs);
        context.JSInterop.SetupVoid("quasarUi.dialogs.dispose", _ => true).SetException(new JSException("secret page text"));
        var cut = context.Render<HostWrapper>();
        var reference = await ShowDialogAsync(context, cut);

        cut.Render(parameters => parameters.Add(p => p.ShowHost, false));

        Assert.True((await reference.Result.WaitAsync(QuasarUiTestDefaults.WaitTimeout, CancellationToken.None)).Canceled);
        var warning = Assert.Single(logs, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("JSException", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret page text", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARecordedDialogTitleIsTrimmedAndABlankOneIsNoTitle()
    {
        await using var context = new QuasarUiTestContext();

        _ = context.Dialogs.Show<DialogBody>("  Delete?  ");
        _ = context.Dialogs.Show<DialogBody>("   ");
        _ = await context.Dialogs.ShowMessageBoxAsync("  Sure?  ", "Message");

        Assert.Equal(new string?[] { "Delete?", null, "Sure?" }, context.Dialogs.Shown.Select(dialog => dialog.Title));
    }

    [Fact]
    public async Task TheRecordedResultIsTheSameTaskOnEveryRead()
    {
        await using var context = new QuasarUiTestContext();
        var reference = context.Dialogs.Show<DialogBody>("Title");

        Assert.Same(reference.Result, reference.Result);
    }

    [Fact]
    public void TheTestPackagePublicSurfaceMatchesTheApprovedSnapshot()
    {
        var actual = QuasarPublicApiTests.Describe(typeof(QuasarUiTestContext).Assembly).ReplaceLineEndings("\n");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Quasar.sln")))
            root = root.Parent;
        var path = Path.Combine(root!.FullName, "Quasar.Tests", "Ui", "PublicApi.Testing.approved.txt");

        if (Environment.GetEnvironmentVariable("QUASAR_UPDATE_API") == "1")
        {
            File.WriteAllText(path, actual);
            Assert.Fail("PublicApi.Testing.approved.txt was rewritten. Review the change, then run the test again without QUASAR_UPDATE_API.");
        }

        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual);
    }

    private static QuasarBunitContext DialogContext(out ConcurrentQueue<LogEntry> logs)
    {
        var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var captured = new ConcurrentQueue<LogEntry>();
        context.Services.AddLogging();
        context.Services.AddSingleton<ILoggerProvider>(new CaptureProvider(captured));
        logs = captured;
        return context;
    }

    private static async Task<IQuasarDialogReference> ShowDialogAsync(QuasarBunitContext context, IRenderedComponent<HostWrapper> cut)
    {
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();
        var reference = await dialogs.ShowAsync<DialogBody>("Title");
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("dialog")), QuasarUiTestDefaults.WaitTimeout);
        return reference;
    }

    public sealed class HostWrapper : ComponentBase
    {
        [Parameter] public bool ShowHost { get; set; } = true;

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            if (!ShowHost)
                return;

            builder.OpenComponent<QuasarDialogHost>(0);
            builder.CloseComponent();
        }
    }

    public sealed class DialogBody : ComponentBase
    {
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class CaptureProvider(ConcurrentQueue<LogEntry> entries) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(entries);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new LogEntry(logLevel, formatter(state, exception)));
        }
    }
}
