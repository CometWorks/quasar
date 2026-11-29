using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Quasar.Client.Ui.Dialogs;
using Quasar.Client.Ui.Toasts;
using Quasar.Components.Shared;
using Quasar.Ui;
using Quasar.Ui.Components;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>The user's decisions of 2026-11-29 for the controls, the host and the testing package (decisions 1, 3, 5, 7, 10, 11, 12).</summary>
public sealed class QuasarDecisionControlsTests
{
    private sealed class ListLogger : ILogger<QuasarDialogService>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class Body : ComponentBase;

    private static QuasarTabItem Tab() => new("a", "General", builder => { });

    // ---- Decision 3: the value types live in Quasar.Ui ----

    [Fact]
    public void TheValueTypesAreInTheQuasarUiNamespace()
    {
        Assert.Equal("Quasar.Ui", typeof(QuasarPlacement).Namespace);
        Assert.Equal("Quasar.Ui", typeof(QuasarProgressBand).Namespace);
        Assert.Equal("Quasar.Ui", typeof(QuasarRange).Namespace);
        Assert.Equal("Quasar.Ui", typeof(QuasarDateRange).Namespace);
        Assert.Equal("Quasar.Ui.Components", typeof(QuasarProgress).Namespace);
    }

    // ---- Decision 1: Label on QuasarTabs and QuasarSkeleton ----

    [Fact]
    public void ATabsLabelNamesTheTabList()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Label, "Server settings")
            .Add(x => x.Tabs, [Tab()]));

        Assert.Equal("Server settings", cut.Find("[role=tablist]").GetAttribute("aria-label"));
    }

    [Fact]
    public void ATabsWithoutALabelDrawsNoName()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, [Tab()]));

        Assert.Null(cut.Find("[role=tablist]").GetAttribute("aria-label"));
    }

    [Fact]
    public void ASkeletonLabelIsAHiddenLoadingStatusAndThePlaceholderStaysHidden()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>(p => p.Add(x => x.Label, "Loading players"));

        var status = cut.Find("[role=status]");
        Assert.Equal("Loading players", status.TextContent);
        Assert.Contains("quasar-sr-only", status.ClassList);
        Assert.Equal("true", cut.Find(".quasar-skeleton").GetAttribute("aria-hidden"));
    }

    [Fact]
    public void ASkeletonWithoutALabelDrawsNoStatus()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>();

        Assert.Empty(cut.FindAll("[role=status]"));
    }

    [Fact]
    public void ABlankSkeletonLabelDrawsNoStatus()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>(p => p.Add(x => x.Label, "   "));

        Assert.Empty(cut.FindAll("[role=status]"));
    }

    [Fact]
    public void AMultiLineSkeletonKeepsItsLabel()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>(p => p
            .Add(x => x.Shape, QuasarSkeletonShape.Text)
            .Add(x => x.Lines, 3)
            .Add(x => x.Label, "Loading"));

        Assert.Equal("Loading", cut.Find("[role=status]").TextContent);
    }

    // ---- Decision 5: QuasarChip.ReadOnly ----

    [Fact]
    public async Task AReadOnlyChipIsFocusableShowsItsStateAndDoesNothing()
    {
        using var context = new BunitContext();
        var clicks = 0;
        var closes = 0;
        using var cut = context.Render<QuasarChip>(p => p
            .Add(x => x.ReadOnly, true)
            .Add(x => x.Selected, true)
            .Add(x => x.OnClick, EventCallback.Factory.Create(this, () => clicks++))
            .Add(x => x.OnClose, EventCallback.Factory.Create(this, () => closes++))
            .AddChildContent("Alpha"));

        var action = cut.Find(".quasar-chip-action");
        var close = cut.Find(".quasar-chip-close");
        Assert.Equal("true", action.GetAttribute("aria-pressed"));
        Assert.Equal("true", action.GetAttribute("aria-disabled"));
        Assert.False(action.HasAttribute("disabled"));
        Assert.False(close.HasAttribute("disabled"));

        // No handler is drawn at all, so a click has nothing to reach.
        await Assert.ThrowsAsync<MissingEventHandlerException>(() => action.ClickAsync());
        await Assert.ThrowsAsync<MissingEventHandlerException>(() => close.ClickAsync());

        Assert.Equal(0, clicks);
        Assert.Equal(0, closes);
    }

    [Fact]
    public async Task AChipThatIsNotReadOnlyStillActs()
    {
        using var context = new BunitContext();
        var clicks = 0;
        using var cut = context.Render<QuasarChip>(p => p
            .Add(x => x.OnClick, EventCallback.Factory.Create(this, () => clicks++))
            .AddChildContent("Alpha"));

        Assert.False(cut.Find(".quasar-chip-action").HasAttribute("aria-disabled"));
        await cut.Find(".quasar-chip-action").ClickAsync();

        Assert.Equal(1, clicks);
    }

    [Fact]
    public async Task AReadOnlyChipGroupDrawsFocusableChipsAndKeepsTheValue()
    {
        using var context = new BunitContext();
        var items = new[] { new QuasarOption<string>("a", "Alpha"), new QuasarOption<string>("b", "Beta") };
        IReadOnlyList<string> value = ["a"];
        using var cut = context.Render<QuasarChipGroup<string>>(p => p
            .Add(x => x.Items, items)
            .Add(x => x.ReadOnly, true)
            .Add(x => x.Value, value));

        var buttons = cut.FindAll(".quasar-chip-action");
        Assert.Equal(2, buttons.Count);
        Assert.All(buttons, button =>
        {
            Assert.False(button.HasAttribute("disabled"));
            Assert.Equal("true", button.GetAttribute("aria-disabled"));
        });
        Assert.Equal("true", buttons[0].GetAttribute("aria-pressed"));
        Assert.Equal("false", buttons[1].GetAttribute("aria-pressed"));

        await Assert.ThrowsAsync<MissingEventHandlerException>(() => buttons[1].ClickAsync());

        Assert.Equal("false", cut.FindAll(".quasar-chip-action")[1].GetAttribute("aria-pressed"));
    }

    [Fact]
    public void ADisabledChipGroupStillDrawsDisabledChips()
    {
        using var context = new BunitContext();
        var items = new[] { new QuasarOption<string>("a", "Alpha") };
        using var cut = context.Render<QuasarChipGroup<string>>(p => p
            .Add(x => x.Items, items)
            .Add(x => x.Disabled, true));

        Assert.True(cut.Find(".quasar-chip-action").HasAttribute("disabled"));
    }

    // ---- Decision 10: inline notice icon and severity word ----

    [Theory]
    [InlineData(QuasarSeverity.Info, "Information: ")]
    [InlineData(QuasarSeverity.Success, "Success: ")]
    [InlineData(QuasarSeverity.Warning, "Warning: ")]
    [InlineData(QuasarSeverity.Error, "Error: ")]
    public void ANoticeAlwaysStartsWithAHiddenSeverityWord(QuasarSeverity severity, string word)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarInlineNotice>(p => p
            .Add(x => x.Severity, severity)
            .AddChildContent("Backups are paused."));

        Assert.Equal(word, cut.Find(".quasar-sr-only").TextContent);
        Assert.Empty(cut.FindAll(".quasar-notice-icon"));
    }

    [Fact]
    public void ANormalNoticeHasNoSeverityWord()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarInlineNotice>(p => p.AddChildContent("Plain"));

        Assert.Empty(cut.FindAll(".quasar-sr-only"));
    }

    [Theory]
    [InlineData(QuasarSeverity.Info)]
    [InlineData(QuasarSeverity.Success)]
    [InlineData(QuasarSeverity.Warning)]
    [InlineData(QuasarSeverity.Error)]
    public void ShowSeverityIconDrawsTheSeverityIconAndKeepsTheWord(QuasarSeverity severity)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarInlineNotice>(p => p
            .Add(x => x.Severity, severity)
            .Add(x => x.ShowSeverityIcon, true)
            .AddChildContent("Text"));

        Assert.Single(cut.FindAll(".quasar-notice-icon"));
        Assert.Single(cut.FindAll(".quasar-sr-only"));
        Assert.Equal("group", cut.Find(".quasar-notice").GetAttribute("role"));
    }

    [Fact]
    public void ANormalNoticeHasNoSeverityIconEvenWhenAsked()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarInlineNotice>(p => p
            .Add(x => x.ShowSeverityIcon, true)
            .AddChildContent("Text"));

        Assert.Empty(cut.FindAll(".quasar-notice-icon"));
        Assert.NotEqual("group", cut.Find(".quasar-notice").GetAttribute("role"));
    }

    [Fact]
    public void APagesOwnIconAlwaysShowsAndReplacesTheSeverityIcon()
    {
        using var context = new BunitContext();
        using var own = context.Render<QuasarInlineNotice>(p => p
            .Add(x => x.Severity, QuasarSeverity.Error)
            .Add(x => x.Icon, QuasarIcons.Close)
            .AddChildContent("Text"));
        using var both = context.Render<QuasarInlineNotice>(p => p
            .Add(x => x.Severity, QuasarSeverity.Error)
            .Add(x => x.ShowSeverityIcon, true)
            .Add(x => x.Icon, QuasarIcons.Close)
            .AddChildContent("Text"));

        Assert.Single(own.FindAll(".quasar-notice-icon"));
        Assert.Single(both.FindAll(".quasar-notice-icon"));
        Assert.Equal(own.Find(".quasar-notice-icon").InnerHtml, both.Find(".quasar-notice-icon").InnerHtml);
    }

    // ---- Decision 11: no tooltip that repeats the value text ----

    [Fact]
    public void AProgressValueTextIsNeverAlsoATitle()
    {
        using var context = new BunitContext();
        using var plain = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Threads")
            .Add(x => x.ValueText, "12 of 16"));
        using var shown = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Threads")
            .Add(x => x.ValueText, "12 of 16")
            .Add(x => x.ShowValueText, true));

        Assert.Null(plain.Find("progress").GetAttribute("title"));
        Assert.Equal("12 of 16", plain.Find("progress").GetAttribute("aria-valuetext"));
        Assert.Null(shown.Find("progress").GetAttribute("title"));
    }

    [Fact]
    public void AnExtraTitleOnAProgressStillGoesToTheBar()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Threads")
            .Add(x => x.ValueText, "12 of 16")
            .AddUnmatched("title", "Page tip"));

        Assert.Equal("Page tip", cut.Find("progress").GetAttribute("title"));
    }

    // ---- Decision 12: a message box with no dialog host ----

    [Fact]
    public async Task AMessageBoxWithNoHostCompletesAsCancelledAndLogsAWarning()
    {
        var logger = new ListLogger();
        using var service = new QuasarDialogService(null, logger);

        var answer = await service.ShowMessageBoxAsync("Sure?", "Delete it?").WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(answer);
        Assert.Empty(service.Entries);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("dialog host", entry.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMessageBoxWithNoHostAndNoLoggerStillCompletes()
    {
        using var service = new QuasarDialogService();

        Assert.Null(await service.ShowMessageBoxAsync("Sure?", "Delete it?").WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task AMessageBoxWithAHostIsShownAndLogsNothing()
    {
        var logger = new ListLogger();
        using var service = new QuasarDialogService(null, logger);
        service.HostMounted();

        var task = service.ShowMessageBoxAsync("Sure?", "Delete it?");

        var entry = Assert.Single(service.Entries);
        service.RequestClose(entry, QuasarDialogResult.Ok(true));
        service.FinishClose(entry.Id);
        Assert.True(await task);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task AMessageBoxAfterTheLastHostLeftCompletesAsCancelled()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        service.HostUnmounted();

        Assert.Null(await service.ShowMessageBoxAsync("Sure?", "Delete it?").WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task AMessageBoxWithABlankTitleStillThrowsWithNoHost()
    {
        using var service = new QuasarDialogService();

        await Assert.ThrowsAsync<ArgumentException>(() => service.ShowMessageBoxAsync(" ", "x"));
    }

    // ---- Decision 7: QuasarRecordedDialog records the button texts ----

    [Fact]
    public async Task ARecordedMessageBoxHasItsButtonTexts()
    {
        var dialogs = new QuasarRecordingDialogService();

        await dialogs.ShowMessageBoxAsync("Delete?", "Sure?", "  Delete ", " Keep ", "Cancel");

        var shown = Assert.Single(dialogs.Shown);
        Assert.Equal("Delete", shown.YesText);
        Assert.Equal("Keep", shown.NoText);
        Assert.Equal("Cancel", shown.CancelText);
    }

    [Fact]
    public async Task ARecordedMessageBoxNormalisesBlankTextsAsTheHostDoes()
    {
        var dialogs = new QuasarRecordingDialogService();

        await dialogs.ShowMessageBoxAsync("Delete?", "Sure?", "  ", " ", "");
        await dialogs.ShowMessageBoxAsync("Delete?", "Sure?");

        Assert.All(dialogs.Shown, shown =>
        {
            Assert.Equal("OK", shown.YesText);
            Assert.Null(shown.NoText);
            Assert.Null(shown.CancelText);
        });
    }

    [Fact]
    public void ARecordedComponentDialogHasNoButtonTexts()
    {
        var dialogs = new QuasarRecordingDialogService();

        dialogs.Show<Body>("Title");

        var shown = Assert.Single(dialogs.Shown);
        Assert.Null(shown.YesText);
        Assert.Null(shown.NoText);
        Assert.Null(shown.CancelText);
    }

    // ---- Technical decisions ----

    [Fact]
    public void AToastShowsItsSeverityWordAndMessageAfterTheFirstRender()
    {
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        using var context = new QuasarBunitContext();
        context.Services.AddLogging();
        service.Add("Disk is full", QuasarSeverity.Error, options => options.Duration = TimeSpan.FromMinutes(5));
        var toast = Assert.Single(service.Snapshot);
        context.Services.Replace(ServiceDescriptor.Singleton(service));
        context.Services.Replace(ServiceDescriptor.Singleton<IQuasarToastService>(service));

        var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, toast));

        Assert.Equal("Disk is full", cut.Find(".quasar-toast-message").TextContent);
        Assert.Equal("Error: ", cut.Find(".quasar-sr-only").TextContent);
        Assert.Equal("alert", cut.Find(".quasar-toast").GetAttribute("role"));
    }

    [Fact]
    public async Task TheToastItemAddsItsTextAfterTheLiveElementIsInserted()
    {
        var source = await QuasarSourceText.ReadStrippedAsync("Quasar.Client", "Components", "Shared", "QuasarToastItem.razor");

        Assert.Contains("_textReady ? Toast.Message : null", source, StringComparison.Ordinal);
        Assert.Contains("OnAfterRender(bool firstRender)", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePageScriptSetsARowSizedDragImageForTheReorderList()
    {
        var script = await QuasarSourceText.ReadStrippedAsync("Quasar", "wwwroot", "quasar-ui.js");

        Assert.Contains("setDragImage(item,", script, StringComparison.Ordinal);
        Assert.Contains("item.getBoundingClientRect()", script, StringComparison.Ordinal);
    }
}
