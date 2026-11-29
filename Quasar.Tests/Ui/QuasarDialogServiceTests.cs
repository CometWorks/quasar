using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Quasar.Client.Ui.Dialogs;
using Quasar.Ui;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarDialogServiceTests
{
    [Fact]
    public async Task ShowAddsEntryAndCloseCompletesResultOnce()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var reference = await service.ShowAsync<TestDialog>("Test dialog");

        Assert.Single(service.Entries);
        Assert.Equal("Test dialog", service.Entries[0].Title);

        reference.Close(QuasarDialogResult.Ok("confirmed"));
        Assert.True(service.Entries[0].CloseRequested);
        Assert.Equal("confirmed", service.Entries[0].RequestedResult?.Data);

        service.FinishClose(reference.Id);
        var result = await reference.Result;
        Assert.False(result.Canceled);
        Assert.Equal("confirmed", result.Data);
        Assert.Empty(service.Entries);

        service.FinishClose(reference.Id);
        Assert.True((await reference.Result).Canceled == false);
    }

    [Fact]
    public async Task ShowReturnsReferenceAndEntryImmediately()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var reference = service.Show<TestDialog>("Sync dialog");

        Assert.Single(service.Entries);
        Assert.Equal("Sync dialog", service.Entries[0].Title);

        reference.Close(QuasarDialogResult.Ok("sync"));
        service.FinishClose(reference.Id);

        var result = await reference.Result;
        Assert.False(result.Canceled);
        Assert.Equal("sync", result.Data);
    }

    [Fact]
    public void ShowRejectsDisposedService()
    {
        var service = new QuasarDialogService();
        service.Dispose();

        Assert.Throws<ObjectDisposedException>(() => service.Show<TestDialog>());
    }

    [Fact]
    public async Task ShowAddsOneEntryPerDialog()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var first = await service.ShowAsync<TestDialog>("First");
        var second = await service.ShowAsync<TestDialog>("Second");

        Assert.Equal(2, service.Entries.Count);
        Assert.Contains(service.Entries, entry => entry.Id == first.Id);
        Assert.Contains(service.Entries, entry => entry.Id == second.Id);
    }

    [Fact]
    public async Task CanceledTokenReturnsCanceledReference()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var reference = await service.ShowAsync<TestDialog>(cancellationToken: cancellation.Token);

        Assert.True((await reference.Result).Canceled);
        Assert.Empty(service.Entries);
    }

    [Fact]
    public async Task ShowAsyncParityCancelsAnOpenDialog()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        using var cancellation = new CancellationTokenSource();
        var reference = await service.ShowAsync<TestDialog>(cancellationToken: cancellation.Token);
        var entry = Assert.Single(service.Entries);

        await cancellation.CancelAsync();

        Assert.True(entry.CloseRequested);
        Assert.True(entry.RequestedResult?.Canceled);

        service.FinishClose(reference.Id);
        var result = await reference.Result;
        Assert.True(result.Canceled);
        Assert.Empty(service.Entries);
    }

    [Fact]
    public async Task ShowCancelsAnOpenDialogToo()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        using var cancellation = new CancellationTokenSource();
        var reference = service.Show<TestDialog>(cancellationToken: cancellation.Token);
        var entry = Assert.Single(service.Entries);

        await cancellation.CancelAsync();

        Assert.True(entry.CloseRequested);
        service.FinishClose(reference.Id);
        Assert.True((await reference.Result).Canceled);
    }

    [Fact]
    public async Task CancelingAfterCloseIsIgnored()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        using var cancellation = new CancellationTokenSource();
        var reference = await service.ShowAsync<TestDialog>(cancellationToken: cancellation.Token);
        var entry = Assert.Single(service.Entries);

        // A choice is recorded and the dialog finishes closing; a later cancel must not turn it into a cancelled result.
        service.RequestClose(entry, QuasarDialogResult.Ok("kept"));
        service.FinishClose(reference.Id);
        await cancellation.CancelAsync();

        Assert.Empty(service.Entries);
        var result = await reference.Result;
        Assert.False(result.Canceled);
        Assert.Equal("kept", result.Data);
    }

    [Fact]
    public async Task DisposedTokenSourceStillOpensTheDialog()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        cancellation.Dispose();

        var reference = await service.ShowAsync<TestDialog>(cancellationToken: token);
        Assert.Single(service.Entries);

        service.FinishClose(reference.Id);
        Assert.True((await reference.Result).Canceled);
    }

    [Fact]
    public async Task DisposingTheTokenSourceWhileOpenStillCloses()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var cancellation = new CancellationTokenSource();
        var reference = await service.ShowAsync<TestDialog>(cancellationToken: cancellation.Token);
        Assert.Single(service.Entries);

        cancellation.Dispose();
        service.FinishClose(reference.Id);

        Assert.True((await reference.Result).Canceled);
        Assert.Empty(service.Entries);
    }

    [Fact]
    public async Task DisposeCompletesOpenDialogsAsCanceled()
    {
        var service = new QuasarDialogService();
        service.HostMounted();
        var reference = await service.ShowAsync<TestDialog>();
        Assert.Single(service.Entries);

        service.Dispose();

        Assert.True((await reference.Result).Canceled);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.ShowAsync<TestDialog>());
    }

    [Fact]
    public async Task NavigationClosesOnlyDialogsThatAllowIt()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var closable = await service.ShowAsync<TestDialog>();
        var locked = await service.ShowAsync<TestDialog>(options: new QuasarDialogOptions { CloseOnNavigation = false });

        service.RequestCloseOnNavigation();

        Assert.True(service.Entries.Single(entry => entry.Id == closable.Id).CloseRequested);
        Assert.False(service.Entries.Single(entry => entry.Id == locked.Id).CloseRequested);
    }

    [Fact]
    public async Task ModelessOptionsDefaultToMovableAndResizable()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var reference = await service.ShowAsync<TestDialog>(
            options: new QuasarDialogOptions { Modal = false });

        var entry = Assert.Single(service.Entries);
        Assert.True(entry.Options.Draggable);
        Assert.True(entry.Options.Resizable);

        service.FinishClose(reference.Id);
        Assert.True((await reference.Result).Canceled);
    }

    [Fact]
    public async Task GenericAndTypeOverloadsRenderTheRequestedComponent()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var reference = await service.ShowAsync(typeof(TestDialog));

        var entry = Assert.Single(service.Entries);
        Assert.Equal(typeof(TestDialog), entry.ComponentType);
        Assert.Same(reference, entry.Reference);

        service.FinishClose(reference.Id);
        Assert.True((await reference.Result).Canceled);
    }

    [Fact]
    public async Task MessageBoxYesReturnsTrueAndPassesParameters()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var task = service.ShowMessageBoxAsync("Delete backup", "Permanently delete it?", "Delete", "Keep", "Cancel");

        var entry = Assert.Single(service.Entries);
        Assert.Equal("Delete backup", entry.Title);
        Assert.Equal("Permanently delete it?", entry.Parameters["Message"]);
        Assert.Equal("Delete", entry.Parameters["YesText"]);
        Assert.Equal("Keep", entry.Parameters["NoText"]);
        Assert.Equal("Cancel", entry.Parameters["CancelText"]);

        service.RequestClose(entry, QuasarDialogResult.Ok(true));
        service.FinishClose(entry.Id);

        Assert.True((await task) == true);
    }

    [Fact]
    public async Task MessageBoxNoReturnsFalse()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var task = service.ShowMessageBoxAsync("Question", "Choose", "Yes", "No", "Cancel");

        var entry = Assert.Single(service.Entries);
        service.RequestClose(entry, QuasarDialogResult.Ok(false));
        service.FinishClose(entry.Id);

        Assert.Equal(false, await task);
    }

    [Fact]
    public async Task MessageBoxCancelReturnsNull()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var task = service.ShowMessageBoxAsync("Question", "Choose", "Yes", "No", "Cancel");

        var entry = Assert.Single(service.Entries);
        service.RequestClose(entry, QuasarDialogResult.Cancel());
        service.FinishClose(entry.Id);

        Assert.Null(await task);
    }

    [Fact]
    public async Task MessageBoxCanceledTokenReturnsNull()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        // A host is mounted, so the message box reaches the pre-cancelled token and not the no-host path.
        var result = await service.ShowMessageBoxAsync("Question", "Choose", cancellationToken: cancellation.Token);

        Assert.Null(result);
        Assert.Empty(service.Entries);
    }

    [Fact]
    public async Task MessageBoxCanceledTokenClosesOpenBox()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        using var cancellation = new CancellationTokenSource();
        var task = service.ShowMessageBoxAsync("Question", "Choose", cancellationToken: cancellation.Token);

        var entry = Assert.Single(service.Entries);
        await cancellation.CancelAsync();

        Assert.True(entry.CloseRequested);
        service.FinishClose(entry.Id);
        Assert.Null(await task);
        Assert.Empty(service.Entries);
    }

    [Fact]
    public async Task MessageBoxWithoutHostCompletesImmediately()
    {
        using var service = new QuasarDialogService();
        using var cancellation = new CancellationTokenSource();
        var task = service.ShowMessageBoxAsync("Question", "Choose", cancellationToken: cancellation.Token);

        Assert.Empty(service.Entries);
        Assert.Null(await task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task UnmountingTheHostCancelsOpenDialogs()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var task = service.ShowMessageBoxAsync("Question", "Choose");

        Assert.Single(service.Entries);
        service.HostUnmounted();

        Assert.Empty(service.Entries);
        Assert.Null(await task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task UnmountingTheHostPreservesARecordedChoice()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var task = service.ShowMessageBoxAsync("Question", "Choose");

        var entry = Assert.Single(service.Entries);
        service.RequestClose(entry, QuasarDialogResult.Ok(true));
        service.HostUnmounted();

        Assert.True(await task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task MessageBoxCancellationAfterConfirmationReturnsTrue()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        using var cancellation = new CancellationTokenSource();
        var task = service.ShowMessageBoxAsync("Question", "Choose", cancellationToken: cancellation.Token);

        var entry = Assert.Single(service.Entries);
        service.RequestClose(entry, QuasarDialogResult.Ok(true));
        await cancellation.CancelAsync();

        service.FinishClose(entry.Id);
        Assert.True(await task);
        Assert.Empty(service.Entries);
    }

    [Fact]
    public async Task MessageBoxRequiresNonBlankTitle()
    {
        using var service = new QuasarDialogService();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.ShowMessageBoxAsync(" ", "Choose"));
    }

    [Fact]
    public async Task MessageBoxNormalizesOptionalLabelsAndPassesOptions()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var task = service.ShowMessageBoxAsync("Question", "Choose",
            yesText: "  ", noText: " ", cancelText: "  ",
            options: new QuasarDialogOptions { MaxWidth = QuasarDialogWidth.Medium });

        var entry = Assert.Single(service.Entries);
        Assert.Equal("OK", entry.Parameters["YesText"]);
        Assert.Null(entry.Parameters["NoText"]);
        Assert.Null(entry.Parameters["CancelText"]);
        Assert.Equal(QuasarDialogWidth.Medium, entry.Options.MaxWidth);

        service.RequestClose(entry, QuasarDialogResult.Cancel());
        service.FinishClose(entry.Id);
        Assert.Null(await task);
    }

    // With a host a recorded close stays in flight when the token is cancelled afterwards: the host finishes it, and the
    // recorded choice wins over the cancellation.
    [Fact]
    public async Task ARecordedCloseStaysInFlightWhenTheTokenIsCancelledAfterwards()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        using var cancellation = new CancellationTokenSource();
        var reference = service.Show<TestDialog>(cancellationToken: cancellation.Token);
        var entry = Assert.Single(service.Entries);

        service.RequestClose(entry, QuasarDialogResult.Ok("recorded"));
        await cancellation.CancelAsync();

        Assert.Same(entry, Assert.Single(service.Entries));
        Assert.False(reference.Result.IsCompleted);
        service.FinishClose(entry.Id);
        var result = await reference.Result.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(result.Canceled);
        Assert.Equal("recorded", result.Data);
    }

    // Decision 18: a dialog asked for while no host is mounted is not shown. It completes as Cancelled at once and a warning
    // says why.
    [Fact]
    public async Task ADialogWithNoHostCompletesAsCancelledAndLogsAWarning()
    {
        var logger = new ListLogger();
        using var service = new QuasarDialogService(null, logger);

        var shown = service.Show<TestDialog>("No host");
        var shownAsync = await service.ShowAsync<TestDialog>("No host either");

        Assert.Empty(service.Entries);
        Assert.True((await shown.Result.WaitAsync(TimeSpan.FromSeconds(2))).Canceled);
        Assert.True((await shownAsync.Result.WaitAsync(TimeSpan.FromSeconds(2))).Canceled);
        Assert.Equal(2, logger.Entries.Count);
        Assert.All(logger.Entries, entry =>
        {
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.Contains("dialog host", entry.Text, StringComparison.Ordinal);
        });
    }

    // The control for the test above: with a host the same call opens the dialog and logs nothing.
    [Fact]
    public void ADialogWithAHostIsOpenedAndLogsNothing()
    {
        var logger = new ListLogger();
        using var service = new QuasarDialogService(null, logger);
        service.HostMounted();

        var reference = service.Show<TestDialog>("Hosted");

        Assert.Single(service.Entries);
        Assert.False(reference.Result.IsCompleted);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ADialogAskedForAfterTheLastHostLeftCompletesAsCancelled()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        service.HostUnmounted();

        var reference = await service.ShowAsync<TestDialog>();

        Assert.Empty(service.Entries);
        Assert.True((await reference.Result.WaitAsync(TimeSpan.FromSeconds(2))).Canceled);
    }

    [Fact]
    public async Task ClosingADialogThatNeverOpenedKeepsItsCancelledResult()
    {
        using var service = new QuasarDialogService();
        var reference = service.Show<TestDialog>();

        reference.Close(QuasarDialogResult.Ok("late"));
        reference.Cancel();

        Assert.Empty(service.Entries);
        var result = await reference.Result.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.Canceled);
        Assert.Null(result.Data);
    }

    [Fact]
    public void HostMountedAfterDisposeIsIgnored()
    {
        var service = new QuasarDialogService();
        service.Dispose();

        service.HostMounted();
    }

    [Fact]
    public async Task MessageBoxRejectsNullMessage()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            service.ShowMessageBoxAsync("Question", null!));
    }

    private sealed class ListLogger : ILogger<QuasarDialogService>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class TestDialog : IComponent
    {
        public void Attach(RenderHandle renderHandle)
        {
        }

        public Task SetParametersAsync(ParameterView parameters) => Task.CompletedTask;
    }
}
