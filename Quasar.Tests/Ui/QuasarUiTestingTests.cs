using Bunit;
using Quasar.Ui;
using Quasar.Ui.Components;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarUiTestingTests
{
    [Fact]
    public async Task AComponentThatRaisesAToastRendersWithNoSetup()
    {
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarCopyablePath>(p => p.Add(x => x.Value, "/srv/one"));

        await cut.Find("button").ClickAsync();

        // The script is not there, so the copy reports failure; the point is that the toast was recorded.
        var toast = Assert.Single(context.Toasts.Snapshot);
        Assert.Equal(QuasarSeverity.Warning, toast.Severity);
    }

    [Fact]
    public async Task ControlsThatAnnounceChangesRenderInTheContext()
    {
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarInlineNotice>(p => p.AddChildContent("Saved"));

        Assert.Equal("Saved", cut.Find(".quasar-notice").TextContent.Trim());
    }

    [Fact]
    public async Task ADialogThatWasAskedForIsRecordedAndCanBeFinished()
    {
        await using var context = new QuasarUiTestContext();

        var reference = await context.Dialogs.ShowAsync<QuasarInlineNotice>("Title", options: new QuasarDialogOptions { CloseButton = true });
        var shown = Assert.Single(context.Dialogs.Shown);
        Assert.Equal(typeof(QuasarInlineNotice), shown.ComponentType);
        Assert.Equal("Title", shown.Title);
        Assert.True(shown.Options!.CloseButton);

        reference.Close(QuasarDialogResult.Ok("done"));

        var result = await reference.Result.WaitAsync(QuasarUiTestDefaults.WaitTimeout);
        Assert.False(result.Canceled);
        Assert.True(result.TryGetData<string>(out var data));
        Assert.Equal("done", data);
    }

    [Fact]
    public async Task ACancelledDialogReportsItsResult()
    {
        await using var context = new QuasarUiTestContext();
        var reference = await context.Dialogs.ShowAsync<QuasarInlineNotice>();

        reference.Cancel();

        Assert.True((await reference.Result.WaitAsync(QuasarUiTestDefaults.WaitTimeout)).Canceled);
    }

    [Fact]
    public async Task AMessageBoxAnswersWithTheChosenAnswerAndIsRecorded()
    {
        await using var context = new QuasarUiTestContext();
        context.Dialogs.MessageBoxAnswer = false;

        var answer = await context.Dialogs.ShowMessageBoxAsync("Delete?", "This cannot be undone.", "Delete", "Keep");

        Assert.False(answer);
        var shown = Assert.Single(context.Dialogs.Shown);
        Assert.Null(shown.ComponentType);
        Assert.Equal("This cannot be undone.", shown.Message);

        context.Dialogs.Clear();
        Assert.Empty(context.Dialogs.Shown);
    }

    [Fact]
    public async Task ToastsCanBeRemovedAndClearedAndRaiseChanged()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<string>();
        void Count() => changes.Add("changed");
        context.Toasts.Changed += Count;

        var first = context.Toasts.Add("One");
        context.Toasts.Add("Two", QuasarSeverity.Error);

        Assert.True(context.Toasts.Remove(first));
        Assert.False(context.Toasts.Remove(first));
        context.Toasts.Clear();
        context.Toasts.Changed -= Count;

        Assert.Empty(context.Toasts.Snapshot);
        Assert.Equal(4, changes.Count);
    }
}
