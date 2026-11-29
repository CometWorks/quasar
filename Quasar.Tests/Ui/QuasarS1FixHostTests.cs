using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Quasar.Client.Ui.Dialogs;
using Quasar.Client.Ui.Toasts;
using Quasar.Components.Shared;
using Quasar.Ui;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

// Fixes from the deep-review-3 pass S1-H: the dialog service with no host, the recording dialog service's host contract,
// a nameless toast action, and the shell script's drawer close.
public sealed class QuasarS1FixHostTests
{
    private sealed class ListLogger : ILogger<QuasarDialogService>
    {
        public List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add(logLevel + ": " + formatter(state, exception));
    }

    private sealed class SomeComponent : Microsoft.AspNetCore.Components.ComponentBase
    {
    }

    [Fact]
    public async Task ADialogAskedForWithNoHostCompletesAsCancelledAndLogsAWarning()
    {
        var logger = new ListLogger();
        using var service = new QuasarDialogService(null, logger);

        var reference = service.Show<SomeComponent>("Title");
        var asyncReference = await service.ShowAsync<SomeComponent>("Title");

        Assert.True((await reference.Result.WaitAsync(TimeSpan.FromSeconds(5))).Canceled);
        Assert.True((await asyncReference.Result.WaitAsync(TimeSpan.FromSeconds(5))).Canceled);
        Assert.Empty(service.Entries);
        Assert.Equal(2, logger.Entries.Count);
        Assert.All(logger.Entries, entry => Assert.StartsWith("Warning: ", entry));
    }

    [Fact]
    public void ADialogAskedForWithAHostIsOpenAndLogsNothing()
    {
        var logger = new ListLogger();
        using var service = new QuasarDialogService(null, logger);
        service.HostMounted();

        var reference = service.Show<SomeComponent>("Title");

        Assert.False(reference.Result.IsCompleted);
        Assert.Single(service.Entries);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ARecordedMessageBoxFinishesItsReferenceWithTheAnswer()
    {
        var dialogs = new QuasarRecordingDialogService { MessageBoxAnswer = false };

        Assert.False(await dialogs.ShowMessageBoxAsync("Sure?", "Delete it?", "Yes", "No", "Cancel"));

        var result = await dialogs.Shown[0].Reference.Result.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Canceled);
        Assert.Equal(false, result.Data);

        dialogs.MessageBoxAnswer = null;
        Assert.Null(await dialogs.ShowMessageBoxAsync("Sure?", "Delete it?"));
        Assert.True((await dialogs.Shown[1].Reference.Result.WaitAsync(TimeSpan.FromSeconds(5))).Canceled);
    }

    [Fact]
    public async Task ARecordedMessageBoxWithABadArgumentFaultsTheReturnedTask()
    {
        var dialogs = new QuasarRecordingDialogService();

        var task = dialogs.ShowMessageBoxAsync(" ", "Message");

        Assert.True(task.IsFaulted);
        await Assert.ThrowsAsync<ArgumentException>(() => task);
        Assert.Empty(dialogs.Shown);
    }

    [Fact]
    public void ARecordedDialogWithNoParametersOrOptionsKeepsTheHostsDefaults()
    {
        var dialogs = new QuasarRecordingDialogService();

        _ = dialogs.Show<SomeComponent>("Title");

        var recorded = Assert.Single(dialogs.Shown);
        Assert.NotNull(recorded.Parameters);
        Assert.Empty(recorded.Parameters);
        Assert.NotNull(recorded.Options);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void AToastActionWithABlankLabelDrawsNoButton(string label)
    {
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        using var context = new QuasarBunitContext();
        context.Services.AddLogging();
        service.Add("Saved", QuasarSeverity.Normal, options =>
        {
            options.ActionText = label;
            options.OnAction = () => Task.CompletedTask;
        });
        var toast = Assert.Single(service.Snapshot);
        context.Services.Replace(ServiceDescriptor.Singleton(service));
        context.Services.Replace(ServiceDescriptor.Singleton<IQuasarToastService>(service));

        var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, toast));

        Assert.DoesNotContain("quasar-toast-action", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheShellClosesOverlayDrawersOnlyWhenThePathChanges()
    {
        var script = await QuasarSourceText.ReadStrippedAsync("Quasar", "wwwroot", "quasar-sdk.js");

        Assert.Contains("location.pathname !== lastNavigatedPath", script, StringComparison.Ordinal);
    }
}
