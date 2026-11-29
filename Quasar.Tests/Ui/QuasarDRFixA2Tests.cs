using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Deep review stage 2, part A2 (kit controls, feedback, icons, styles). The stylesheet and the page script are pinned by their
/// text (no browser runs here); the markup is pinned by rendering.
/// </summary>
public sealed class QuasarDRFixA2Tests
{
    private static Task<string> StylesheetAsync() => QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");

    private static Task<string> ScriptAsync() => QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

    private sealed class StyleBox(string text)
    {
        public override string ToString() => text;
    }

    // A2-F1, P17C-2, F4: the controls that took no extra attribute now draw them, and keep their own.
    [Fact]
    public void ASpinnerDrawsExtraAttributesAndKeepsItsOwnRoleAndName()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSpinner>(p => p
            .Add(x => x.Label, "Saving")
            .AddUnmatched("data-testid", "spin")
            .AddUnmatched("style", "margin:0")
            .AddUnmatched("role", "button")
            .AddUnmatched("aria-label", "Other"));

        var spinner = cut.Find(".quasar-spinner");
        Assert.Equal("spin", spinner.GetAttribute("data-testid"));
        Assert.Equal("margin:0", spinner.GetAttribute("style"));
        Assert.Equal("progressbar", spinner.GetAttribute("role"));
        Assert.Equal("Saving", spinner.GetAttribute("aria-label"));
    }

    [Fact]
    public void ASkeletonDrawsExtraAttributesJoinsTheStyleAndKeepsItHiddenFromAssistiveTechnology()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>(p => p
            .Add(x => x.Width, "12rem")
            .AddUnmatched("data-testid", "sk")
            .AddUnmatched("style", "margin:0")
            .AddUnmatched("aria-hidden", "false"));

        var skeleton = cut.Find(".quasar-skeleton");
        Assert.Equal("sk", skeleton.GetAttribute("data-testid"));
        Assert.Equal("width:12rem;margin:0", skeleton.GetAttribute("style"));
        Assert.Equal("true", skeleton.GetAttribute("aria-hidden"));
    }

    [Fact]
    public void AMultiLineSkeletonDrawsExtraAttributesToo()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>(p => p
            .Add(x => x.Lines, 3)
            .AddUnmatched("id", "lines"));

        Assert.Equal("lines", cut.Find(".quasar-skeleton-lines").GetAttribute("id"));
    }

    [Fact]
    public void AnOperationLoaderDrawsExtraAttributesAndItsOwnGroupName()
    {
        using var context = new QuasarBunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarOperationLoader>(p => p
            .Add(x => x.Title, "Preparing")
            .Add(x => x.Message, "Working")
            .AddUnmatched("data-testid", "loader")
            .AddUnmatched("role", "region")
            .AddUnmatched("aria-labelledby", "elsewhere"));

        var loader = cut.Find(".quasar-operation-loader");
        Assert.Equal("loader", loader.GetAttribute("data-testid"));
        Assert.Equal("group", loader.GetAttribute("role"));
        var title = cut.Find("strong");
        Assert.Equal(title.Id, loader.GetAttribute("aria-labelledby"));
    }

    // A2-F4, A2-F18: no busy flag that is never cleared, one name for the group, no region landmark, the message is drawn.
    [Fact]
    public void AnOperationLoaderHasNoStickyBusyFlagNoLandmarkAndNamesItselfOnce()
    {
        using var context = new QuasarBunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarOperationLoader>(p => p
            .Add(x => x.Title, "Preparing")
            .Add(x => x.Message, "Downloading"));

        Assert.Empty(cut.FindAll("[aria-busy]"));
        Assert.Empty(cut.FindAll("section"));
        Assert.Null(cut.Find(".quasar-operation-loader").GetAttribute("aria-label"));
        Assert.Equal("Downloading", cut.Find("[role=status]").TextContent);
    }

    // A2-F3: a band replaced inside the same list is noticed.
    [Fact]
    public void ABandReplacedInTheSameListChangesTheTone()
    {
        var bands = new List<QuasarProgressBand> { new(50, QuasarTone.Success), new(100, QuasarTone.Error) };
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Disk")
            .Add(x => x.Value, 40)
            .Add(x => x.Bands, bands));
        Assert.Contains("quasar-progress-tone-success", cut.Find("progress").ClassName, StringComparison.Ordinal);

        bands[0] = new QuasarProgressBand(30, QuasarTone.Warning);
        cut.Render(p => p.Add(x => x.Bands, bands));

        Assert.Contains("quasar-progress-tone-error", cut.Find("progress").ClassName, StringComparison.Ordinal);
    }

    // A2-F5: a busy button keeps the focus (it is not disabled), and still does nothing.
    [Fact]
    public async Task ABusyButtonIsAriaDisabledNotDisabledAndRaisesNothing()
    {
        var clicks = 0;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(p => p
            .Add(x => x.Loading, true)
            .Add(x => x.Type, QuasarButtonType.Submit)
            .Add(x => x.OnClick, () => clicks++)
            .AddChildContent("Save"));

        var button = cut.Find("button");
        Assert.False(button.HasAttribute("disabled"));
        Assert.Equal("true", button.GetAttribute("aria-disabled"));
        Assert.Equal("true", button.GetAttribute("aria-busy"));

        await cut.InvokeAsync(() => ((QuasarButton)cut.Instance).ClickWhenAllowedAsync());
        Assert.Equal(0, clicks);
    }

    [Fact]
    public void ADisabledButtonStaysDisabledAndAButtonThatIsNotBusyHasNoBusyFlag()
    {
        using var context = new BunitContext();
        using var disabled = context.Render<QuasarButton>(p => p.Add(x => x.Disabled, true).AddChildContent("Save"));
        Assert.True(disabled.Find("button").HasAttribute("disabled"));
        Assert.False(disabled.Find("button").HasAttribute("aria-disabled"));

        using var idle = context.Render<QuasarButton>(p => p.AddChildContent("Save"));
        Assert.False(idle.Find("button").HasAttribute("disabled"));
        Assert.False(idle.Find("button").HasAttribute("aria-busy"));
    }

    // A2-F6, P17C-7: the visible words are the name.
    [Fact]
    public void AnIconButtonWithDifferentVisibleTextIsNamedByIt()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Restart")
            .Add(x => x.Icon, QuasarIcons.Star)
            .Add(x => x.ShowLabel, true)
            .Add(x => x.Text, "Restart now"));

        var button = cut.Find("button");
        Assert.False(button.HasAttribute("aria-label"));
        Assert.Equal("Restart now", button.TextContent.Trim());
    }

    [Fact]
    public void AnIconButtonKeepsALabelThatContainsItsVisibleText()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Start cluster")
            .Add(x => x.Icon, QuasarIcons.Star)
            .Add(x => x.ShowLabel, true)
            .Add(x => x.Text, "Start"));

        var button = cut.Find("button");
        Assert.Equal("Start cluster", button.GetAttribute("aria-label"));
        Assert.Equal("Start", button.TextContent.Trim());
    }

    [Fact]
    public void AnIconButtonWithoutVisibleTextStillCarriesItsLabelAsTheName()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Restart")
            .Add(x => x.Icon, QuasarIcons.Star));

        Assert.Equal("Restart", cut.Find("button").GetAttribute("aria-label"));
    }

    // A2-F2, A2-F8: the selected chip keeps its text readable on a filled chip and is not told by colour alone.
    [Fact]
    public async Task ASelectedFilledChipDoesNotDrawPrimaryTextOnItsPrimaryFill()
    {
        var css = await StylesheetAsync();

        Assert.Contains(".quasar-chip:not(.quasar-variant-filled) > .quasar-chip-action[aria-pressed=\"true\"] { color: var(--quasar-palette-primary); }", css, StringComparison.Ordinal);
        Assert.DoesNotContain("\n.quasar-chip-action[aria-pressed=\"true\"] { color:", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APressedChipHasACueThatIsNotColour()
    {
        var css = await StylesheetAsync();

        Assert.Contains(".quasar-chip-action[aria-pressed=\"true\"] { font-weight: 700; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-chip-action[aria-pressed=\"true\"]::before { content: \"\\2713\"; content: \"\\2713\" / \"\"; }", css, StringComparison.Ordinal);
    }

    // A2-F9: the text of a click tooltip is the wrapper's description, not part of its name.
    [Fact]
    public void AClickTooltipHidesItsTextFromTheWrappersNameAndKeepsItAsTheDescription()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Explains it")
            .Add(x => x.ShowOnClick, true)
            .AddChildContent("i"));

        var text = cut.Find(".quasar-tip-text");
        Assert.Equal("true", text.GetAttribute("aria-hidden"));
        Assert.Equal(text.Id, cut.Find(".quasar-tip").GetAttribute("aria-describedby"));
    }

    [Fact]
    public void AHoverTooltipKeepsItsTextReadable()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p.Add(x => x.Text, "Explains it").AddChildContent("i"));

        Assert.False(cut.Find(".quasar-tip-text").HasAttribute("aria-hidden"));
    }

    // A2-F10, A2-F11, decision "kit-owned attributes win on every control": an extra with the name of one the control draws does
    // not replace it.
    [Fact]
    public void KitOwnedAttributesWinOnEveryControl()
    {
        using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));

        using var progress = context.Render<QuasarProgress>(p => p.Add(x => x.Label, "Disk").Add(x => x.Value, 5)
            .AddUnmatched("aria-label", "x").AddUnmatched("aria-valuetext", "x"));
        Assert.Equal("Disk", progress.Find("progress").GetAttribute("aria-label"));
        Assert.False(progress.Find("progress").HasAttribute("aria-valuetext"));

        using var group = context.Render<QuasarButtonGroup>(p => p.Add(x => x.Label, "Actions")
            .AddUnmatched("role", "toolbar").AddUnmatched("aria-label", "x"));
        Assert.Equal("group", group.Find(".quasar-button-group").GetAttribute("role"));
        Assert.Equal("Actions", group.Find(".quasar-button-group").GetAttribute("aria-label"));

        using var avatars = context.Render<QuasarAvatarGroup>(p => p.Add(x => x.Label, "Members")
            .AddUnmatched("role", "list").AddUnmatched("aria-label", "x"));
        Assert.Equal("group", avatars.Find(".quasar-avatar-group").GetAttribute("role"));
        Assert.Equal("Members", avatars.Find(".quasar-avatar-group").GetAttribute("aria-label"));

        using var avatar = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ann Lee")
            .AddUnmatched("role", "button").AddUnmatched("aria-label", "x"));
        Assert.Equal("img", avatar.Find(".quasar-avatar").GetAttribute("role"));
        Assert.Equal("Ann Lee", avatar.Find(".quasar-avatar").GetAttribute("aria-label"));

        using var skeletons = context.Render<QuasarSkeletonTable>(p => p
            .AddUnmatched("role", "grid").AddUnmatched("style", "margin:0"));
        Assert.Equal("status", skeletons.Find(".quasar-skeleton-table").GetAttribute("role"));
        Assert.Equal("--quasar-skeleton-columns:4;margin:0", skeletons.Find(".quasar-skeleton-table").GetAttribute("style"));
    }

    [Fact]
    public void AButtonsOwnTypeStateAndBusyFlagWinOverExtraAttributes()
    {
        using var context = new BunitContext();
        using var button = context.Render<QuasarButton>(p => p
            .Add(x => x.Disabled, true)
            .Add(x => x.Loading, true)
            .AddUnmatched("aria-busy", "false")
            .AddChildContent("Save"));

        var element = button.Find("button");
        Assert.True(element.HasAttribute("disabled"));
        Assert.Equal("true", element.GetAttribute("aria-busy"));

        using var idle = context.Render<QuasarButton>(p => p.AddUnmatched("aria-busy", "true").AddUnmatched("data-kept", "yes").AddChildContent("Save"));
        Assert.False(idle.Find("button").HasAttribute("aria-busy"));
        Assert.Equal("yes", idle.Find("button").GetAttribute("data-kept"));
    }

    [Fact]
    public void ALinkButtonsAddressRoleAndDisabledStateWinOverExtraAttributes()
    {
        using var context = new BunitContext();
        using var link = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/real")
            .AddUnmatched("data-kept", "yes")
            .AddChildContent("Go"));
        Assert.Equal("/real", link.Find("a").GetAttribute("href"));
        Assert.Equal("yes", link.Find("a").GetAttribute("data-kept"));

        using var disabled = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/real")
            .Add(x => x.Disabled, true)
            .AddUnmatched("role", "button")
            .AddUnmatched("aria-disabled", "false")
            .AddChildContent("Go"));
        var a = disabled.Find("a");
        Assert.False(a.HasAttribute("href"));
        Assert.Equal("link", a.GetAttribute("role"));
        Assert.Equal("true", a.GetAttribute("aria-disabled"));
    }

    // A2-F11: a name the control owns is the control's even when it leaves it out; the doc says so.
    [Fact]
    public void ATooltipsOwnNamesWinEvenWhenTheTooltipLeavesThemOut()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Explains it")
            .AddUnmatched("tabindex", "3")
            .AddUnmatched("role", "note")
            .AddUnmatched("aria-describedby", "x")
            .AddUnmatched("data-kept", "yes")
            .AddChildContent("i"));

        var tip = cut.Find(".quasar-tip");
        Assert.False(tip.HasAttribute("tabindex"));
        Assert.False(tip.HasAttribute("role"));
        Assert.Equal(cut.Find(".quasar-tip-text").Id, tip.GetAttribute("aria-describedby"));
        Assert.Equal("yes", tip.GetAttribute("data-kept"));
    }

    // A2-F12: a style that is not text is drawn as its text.
    [Fact]
    public void AStyleThatIsNotTextIsNotDropped()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Explains it")
            .AddUnmatched("style", new StyleBox("margin:0"))
            .AddChildContent("i"));

        Assert.Contains("margin:0", cut.Find(".quasar-tip").GetAttribute("style"), StringComparison.Ordinal);
    }

    // A2-F13, P17C-6: a badge count is never negative or "0+", and a visible badge without a label is reported.
    [Fact]
    public void ABadgeClampsANegativeCountAndAMaxUnderOne()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();

        using var negative = context.Render<QuasarBadge>(p => p.Add(x => x.Count, -3).Add(x => x.Label, "alerts"));
        Assert.Empty(negative.FindAll(".quasar-badge"));
        Assert.Contains(capture.Messages, line => line.Contains("Count is negative", StringComparison.Ordinal));

        using var tiny = context.Render<QuasarBadge>(p => p.Add(x => x.Count, 5).Add(x => x.Max, 0).Add(x => x.Label, "alerts"));
        Assert.Equal("1+", tiny.Find(".quasar-badge").TextContent);
        Assert.Contains(capture.Messages, line => line.Contains("Max is less than 1", StringComparison.Ordinal));
    }

    [Fact]
    public void AVisibleBadgeWithoutALabelIsReportedOnce()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();

        using var cut = context.Render<QuasarBadge>(p => p.Add(x => x.Count, 3));
        cut.Render(p => p.Add(x => x.Count, 4));

        Assert.Single(capture.Messages, line => line.Contains("QuasarBadge", StringComparison.Ordinal) && line.Contains("without a Label", StringComparison.Ordinal));
    }

    // A2-F14: initials skip punctuation, and a picture has initials to fall back on.
    [Theory]
    [InlineData("(Admin) Ann", "AA")]
    [InlineData("@bob", "B")]
    [InlineData("!!! ???", "?")]
    [InlineData("Ann Lee", "AL")]
    [InlineData("-- Zoe", "Z")]
    public void InitialsSkipPunctuation(string name, string expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, name));

        Assert.Equal(expected, cut.Find(".quasar-avatar > span").TextContent);
    }

    [Fact]
    public async Task AnAvatarWithAPictureDrawsItsInitialsToo_AndThePageScriptShowsThemWhenThePictureFails()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ann Lee").Add(x => x.ImageUrl, "/img/ann.png"));

        Assert.Equal("AL", cut.Find(".quasar-avatar.has-image > .quasar-avatar-initials").TextContent);
        Assert.NotNull(cut.Find(".quasar-avatar.has-image > img"));

        var script = await ScriptAsync();
        Assert.Contains("data-quasar-image-failed", script, StringComparison.Ordinal);
        var css = await StylesheetAsync();
        Assert.Contains(".quasar-avatar.has-image[data-quasar-image-failed] > .quasar-avatar-initials { display: inline; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-avatar[data-quasar-image-failed] > img { display: none; }", css, StringComparison.Ordinal);
    }

    // A2-F15, P17-10: an empty name is reported once and no empty aria-label is drawn.
    [Fact]
    public void AnEmptyNameIsReportedOnceAndNoEmptyAriaLabelIsDrawn()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();

        using var progress = context.Render<QuasarProgress>(p => p.Add(x => x.Value, 5));
        using var spinner = context.Render<QuasarSpinner>();
        using var group = context.Render<QuasarButtonGroup>();
        using var avatars = context.Render<QuasarAvatarGroup>();
        using var icon = context.Render<QuasarIconButton>(p => p.Add(x => x.Icon, QuasarIcons.Star));
        progress.Render(p => p.Add(x => x.Value, 6));

        Assert.False(progress.Find("progress").HasAttribute("aria-label"));
        Assert.False(spinner.Find(".quasar-spinner").HasAttribute("aria-label"));
        Assert.False(group.Find(".quasar-button-group").HasAttribute("aria-label"));
        Assert.False(avatars.Find(".quasar-avatar-group").HasAttribute("aria-label"));
        Assert.False(icon.Find("button").HasAttribute("aria-label"));
        Assert.False(icon.Find("button").HasAttribute("title"));
        foreach (var control in new[] { "QuasarProgress", "QuasarSpinner", "QuasarButtonGroup", "QuasarAvatarGroup", "QuasarIconButton" })
            Assert.Single(capture.Messages, line => line.Contains(control + ": ", StringComparison.Ordinal));
    }

    // A2-F16, P17-06: a chip group does not draw aria-invalid on its group.
    [Fact]
    public void AChipGroupWithAnErrorDoesNotDrawAriaInvalidOnItsGroup()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarChipGroup<string>>(p => p
            .Add(x => x.Label, "Tags")
            .Add(x => x.ErrorText, "Pick one")
            .Add(x => x.Items, [new QuasarOption<string>("a", "A")]));

        Assert.NotNull(cut.Find(".quasar-chip-group-items").GetAttribute("aria-describedby"));
        Assert.False(cut.Find(".quasar-chip-group-items").HasAttribute("aria-invalid"));
    }

    // A2-F17: the fallback placement follows the reading direction.
    [Fact]
    public async Task TheTooltipFallbackPlacementIsLogical()
    {
        var css = await StylesheetAsync();

        Assert.Contains(".quasar-tip-start > .quasar-tip-text { top: 50%; bottom: auto; inset-inline-start: auto; inset-inline-end: calc(100% + 6px);", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-tip-end > .quasar-tip-text { top: 50%; bottom: auto; inset-inline-start: calc(100% + 6px); inset-inline-end: auto;", css, StringComparison.Ordinal);
    }

    // A2-F19, P17-05, P17C-5: the close button's name is the close label followed by the chip's text.
    [Fact]
    public void AChipsCloseButtonIsNamedByItsLabelAndTheChipsText()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarChip>(p => p
            .Add(x => x.OnClose, () => { })
            .AddChildContent("Alpha"));

        var close = cut.Find(".quasar-chip-close");
        var text = cut.Find(".quasar-chip-text");
        Assert.Equal("Remove", close.GetAttribute("aria-label"));
        Assert.Equal(close.Id + " " + text.Id, close.GetAttribute("aria-labelledby"));
        Assert.Equal("Alpha", text.TextContent);
    }

    [Fact]
    public void AChipWithAnActionNamesItsCloseButtonByTheActionText()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarChip>(p => p
            .Add(x => x.OnClick, () => { })
            .Add(x => x.OnClose, () => { })
            .AddChildContent("Beta"));

        var close = cut.Find(".quasar-chip-close");
        Assert.EndsWith(cut.Find(".quasar-chip-action").Id, close.GetAttribute("aria-labelledby"), StringComparison.Ordinal);
    }

    // A2-F21: only status and alert are roles of a notice.
    [Theory]
    [InlineData("status", "status")]
    [InlineData("ALERT", "alert")]
    [InlineData("button", "status")]
    [InlineData("group", "status")]
    public void ANoticeAcceptsOnlyTheTwoLiveRegionRoles(string role, string expected)
    {
        using var capture = new QuasarTraceCapture();
        using var context = new QuasarBunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarInlineNotice>(p => p
            .Add(x => x.Role, role)
            .AddChildContent("Hello"));

        Assert.Equal(expected, cut.Find(".quasar-notice").GetAttribute("role"));
        if (expected != role.ToLowerInvariant())
            Assert.Contains(capture.Messages, line => line.Contains("is not status or alert", StringComparison.Ordinal));
    }

    // A2-F20: the notice keeps one extras dictionary while the attributes do not change.
    [Fact]
    public void ANoticeDrawsTheSameExtrasAcrossRendersAndLeavesOutTheOnesItOwns()
    {
        using var context = new QuasarBunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarInlineNotice>(p => p
            .AddUnmatched("data-kept", "yes")
            .AddUnmatched("aria-atomic", "false")
            .AddChildContent("Hello"));

        cut.Render();
        cut.Render();

        var notice = cut.Find(".quasar-notice");
        Assert.Equal("yes", notice.GetAttribute("data-kept"));
        Assert.Equal("true", notice.GetAttribute("aria-atomic"));
    }

    // P17-01, P17B-1, B3-F8: the text variant keeps the severity accent.
    [Fact]
    public async Task TheTextVariantOfANoticeKeepsItsSeverityAccent()
    {
        var css = await StylesheetAsync();

        Assert.Contains(".quasar-notice-text { padding: 0 0 0 10px; margin-bottom: 8px; border: 0; border-left: 3px solid var(--quasar-notice-accent, var(--quasar-notice-severity));", css, StringComparison.Ordinal);
    }

    // P17C-8: the skeleton table's status text is drawn after the live region is.
    [Fact]
    public void ASkeletonTablesStatusTextIsDrawn()
    {
        using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarSkeletonTable>(p => p.Add(x => x.Label, "Loading rows"));

        Assert.Equal("Loading rows", cut.Find(".quasar-skeleton-table > .quasar-sr-only").TextContent);
    }
}
