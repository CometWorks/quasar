using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.CompilerServices;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Regression tests for the kit forms, controls, feedback, navigation, layout and dialog findings of review round C2
/// (part-R1-code.md, part-R3-code.md, part-SX-security.md, part-SX1-security.md, part-SX3-security.md, part-SY-security.md F1)
/// and the two public API decisions of FIX-BRIEF-C2.md, fixed by agent GXP.
/// </summary>
public sealed class QuasarC2FixGXPTests
{
    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static Dictionary<string, object> Attributes(params (string Name, object Value)[] items) =>
        items.ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal);

    // ---- R1 F1: the calendar writes its title and day names with a Gregorian calendar ----

    private static void UnderCulture(string name, Action action)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
            action();
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("th-TH", "2569")]
    [InlineData("ar-SA", "1448")]
    [InlineData("fa-IR", "1405")]
    public async Task TheCalendarShowsTheGregorianMonthAndYearOverItsGregorianGrid(string culture, string otherCalendarYear)
    {
        await using var context = Loose();
        UnderCulture(culture, () =>
        {
            using var cut = context.Render<QuasarCalendar>(p => p.Add(x => x.Value, new DateOnly(2026, 12, 15)));

            var title = cut.Find(".quasar-calendar-title").TextContent;
            Assert.Contains("2026", title, StringComparison.Ordinal);
            Assert.DoesNotContain(otherCalendarYear, title, StringComparison.Ordinal);
            Assert.DoesNotContain(otherCalendarYear, cut.Find(".quasar-calendar-grid").GetAttribute("aria-label"), StringComparison.Ordinal);
            foreach (var day in cut.FindAll(".quasar-calendar-day"))
                Assert.DoesNotContain(otherCalendarYear, day.GetAttribute("aria-label"), StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task TheCalendarKeepsACultureThatIsAlreadyGregorian()
    {
        await using var context = Loose();
        UnderCulture("de-DE", () =>
        {
            using var cut = context.Render<QuasarCalendar>(p => p.Add(x => x.Value, new DateOnly(2026, 12, 15)));

            Assert.Equal("Dezember 2026", cut.Find(".quasar-calendar-title").TextContent);
        });
    }

    // ---- R1 F2: a combobox of a non-nullable value type cannot be emptied ----

    private static async Task ClearThroughThePauseAsync<T>(IRenderedComponent<T> cut, FakeTimeProvider time)
        where T : IComponent
    {
        var typing = cut.Find("input").InputAsync("");
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await cut.Find("input").TriggerEventAsync("onblur", new FocusEventArgs());
    }

    private enum Pick
    {
        First,
        Second,
    }

    [Fact]
    public async Task AComboboxOfANonNullableValueTypeDoesNotHandTheDefaultBackWhenEmptied()
    {
        var raised = new List<Pick>();
        QuasarOption<Pick>[] items = [new(Pick.First, "First"), new(Pick.Second, "Second")];

        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarCombobox<Pick>>(p => p
            .Add(x => x.Items, items)
            .Add(x => x.Value, Pick.Second)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<Pick>(this, raised.Add)));

        await ClearThroughThePauseAsync(cut, time);

        Assert.Empty(raised);
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll(".is-invalid")));
    }

    [Fact]
    public async Task AComboboxOfANullableTypeStillGivesNullWhenEmptied()
    {
        var raised = new List<int?>();
        QuasarOption<int?>[] items = [new(1, "Alpha"), new(2, "Beta")];

        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarCombobox<int?>>(p => p
            .Add(x => x.Items, items)
            .Add(x => x.Value, 2)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, raised.Add)));

        await ClearThroughThePauseAsync(cut, time);

        await cut.WaitForAssertionAsync(() => Assert.Equal([(int?)null], raised));
    }

    // ---- R1 F3: the colour picker shows the real colour, with its opacity, when alpha is off ----

    [Fact]
    public void ThePickerShowsAColourWithOpacityAsItIsWhenAlphaIsOff()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarColorPicker>(p => p.Add(x => x.Value, QuasarColor.Parse("#ff000080")));

        Assert.Equal("#ff000080", cut.Find("input.quasar-colorpick-text").GetAttribute("value"));
        Assert.Contains("#ff000080", cut.Find(".quasar-colorpick-preview").GetAttribute("style"), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnsetColourIsShownAsTransparentNotAsOpaqueBlack()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarColorPicker>(p => p.Add(x => x.Value, default(QuasarColor)));

        Assert.Equal("#00000000", cut.Find("input.quasar-colorpick-text").GetAttribute("value"));
    }

    [Fact]
    public async Task AColourTheUserTypesWithoutAlphaIsOpaque()
    {
        QuasarColor? raised = null;
        await using var context = Loose();
        using var cut = context.Render<QuasarColorPicker>(p => p
            .Add(x => x.Value, QuasarColor.Parse("#ff000080"))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<QuasarColor>(this, next => raised = next)));

        await cut.Find("input.quasar-colorpick-text").ChangeAsync(new ChangeEventArgs { Value = "#00ff0080" });

        Assert.Equal(QuasarColor.Parse("#00ff00"), raised);
    }

    // ---- Decision 1 / R3-1: the tree's CheckedKeys binds ----

    private static readonly string[] ExpandedA = ["a"];

    private static readonly string[] AlphaAndBeta = ["Alpha", "Beta"];

    private sealed class Node(string id)
    {
        public string Id { get; } = id;

        public List<Node> Kids { get; } = [];
    }

    [Fact]
    public void CheckedKeysAndCheckedKeysChangedHaveTheSameType()
    {
        var parameter = typeof(QuasarTreeView<Node>).GetProperty(nameof(QuasarTreeView<Node>.CheckedKeys))!.PropertyType;
        var changed = typeof(QuasarTreeView<Node>).GetProperty(nameof(QuasarTreeView<Node>.CheckedKeysChanged))!.PropertyType;

        Assert.Equal(typeof(IReadOnlyCollection<string>), parameter);
        Assert.Equal(typeof(EventCallback<>).MakeGenericType(parameter), changed);
    }

    [Fact]
    public async Task BindCheckedKeysCompilesAndRoundTrips()
    {
        IReadOnlyCollection<string> keys = ["two"];
        Node[] items = [new("one"), new("two")];
        await using var context = Loose();

        // What @bind-CheckedKeys="keys" generates: the value, and a callback whose type is inferred from the variable.
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Hosts")
            .Add(x => x.Items, items)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Text, node => node.Id)
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.ShowCheckboxes, true)
            .Add(x => x.CheckedKeys, keys)
            .Add(x => x.CheckedKeysChanged, RuntimeHelpers.CreateInferredEventCallback(this, value => keys = value, keys)));

        var boxes = cut.FindAll(".quasar-tree-check");
        Assert.False(boxes[0].HasAttribute("checked"));
        Assert.True(boxes[1].HasAttribute("checked"));

        await boxes[0].ChangeAsync(true);

        Assert.Equal(["one", "two"], keys.Order(StringComparer.Ordinal).ToArray());

        cut.Render(p => p.Add(x => x.CheckedKeys, keys));
        Assert.True(cut.FindAll(".quasar-tree-check")[0].HasAttribute("checked"));
        Assert.True(cut.FindAll(".quasar-tree-check")[1].HasAttribute("checked"));
    }

    // ---- R3-2: a child the tree does not draw does not count for the keys ----

    [Fact]
    public async Task ARightArrowOnAnItemWhoseOnlyChildIsItsParentDoesNotRaiseOnExpand()
    {
        var a = new Node("a");
        var b = new Node("b");
        a.Kids.Add(b);
        b.Kids.Add(a);
        var expanded = new List<string>();

        await using var context = Loose();
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Loop")
            .Add(x => x.Items, new[] { a })
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Text, node => node.Id)
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.InitiallyExpanded, ExpandedA)
            .Add(x => x.OnExpand, EventCallback.Factory.Create<Node>(this, node => expanded.Add(node.Id))));

        // b is drawn as a leaf: it shows no expanded state.
        Assert.Equal(2, cut.FindAll("[role=treeitem]").Count);
        Assert.Single(cut.FindAll("[aria-expanded]"));

        var tree = cut.Find("ul.quasar-tree");
        await tree.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        await tree.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Empty(expanded);
    }

    // ---- Decision 2 / R1 F4: extra attributes everywhere ----

    [Fact]
    public void AChipDrawsExtraAttributesOnItsRootAndKeepsItsClass()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarChip>(p => p
            .AddUnmatched("data-testid", "chip-1")
            .AddUnmatched("aria-describedby", "note")
            .Add(x => x.Class, "mine")
            .AddChildContent("Tag"));

        var root = cut.Find("span.quasar-chip");
        Assert.Equal("chip-1", root.GetAttribute("data-testid"));
        Assert.Equal("note", root.GetAttribute("aria-describedby"));
        Assert.Contains("mine", root.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void AnIconButtonDrawsExtraAttributesOnItsButtonAndOnItsLink()
    {
        using var context = Loose();
        using var button = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Edit")
            .Add(x => x.Icon, QuasarIcons.Close)
            .Add(x => x.Class, "mine")
            .AddUnmatched("data-testid", "edit"));
        Assert.Equal("edit", button.Find("button.quasar-icon-button").GetAttribute("data-testid"));
        Assert.Contains("mine", button.Find("button").ClassList, StringComparer.Ordinal);

        using var link = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Docs")
            .Add(x => x.Icon, QuasarIcons.Close)
            .Add(x => x.Href, "/docs")
            .AddUnmatched("data-testid", "docs"));
        Assert.Equal("docs", link.Find("a.quasar-icon-button").GetAttribute("data-testid"));
    }

    [Fact]
    public void AnExtraAttributeCannotEnableADisabledIconButtonOrGiveItAnAddress()
    {
        using var context = Loose();
        using var button = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Edit")
            .Add(x => x.Icon, QuasarIcons.Close)
            .Add(x => x.Disabled, true)
            .Add(x => x.AdditionalAttributes, Attributes(("disabled", false))));
        Assert.True(button.Find("button").HasAttribute("disabled"));

        using var inert = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Docs")
            .Add(x => x.Icon, QuasarIcons.Close)
            .Add(x => x.Href, "/docs")
            .Add(x => x.Disabled, true)
            .Add(x => x.AdditionalAttributes, Attributes(("href", "javascript:alert(1)"), ("data-x", "1"))));
        var link = inert.Find("a.quasar-icon-button");
        Assert.False(link.HasAttribute("href"));
        Assert.Equal("1", link.GetAttribute("data-x"));

        using var safe = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Docs")
            .Add(x => x.Icon, QuasarIcons.Close)
            .Add(x => x.Href, "/docs")
            .Add(x => x.AdditionalAttributes, Attributes(("href", "javascript:alert(1)"))));
        Assert.Equal("/docs", safe.Find("a.quasar-icon-button").GetAttribute("href"));
    }

    [Fact]
    public void AFileUploadDrawsExtraAttributesOnItsWrapperAndKeepsItsClass()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarFileUpload>(p => p
            .Add(x => x.Class, "mine")
            .AddUnmatched("data-testid", "upload"));

        var root = cut.Find("div.quasar-file-upload");
        Assert.Equal("upload", root.GetAttribute("data-testid"));
        Assert.Contains("mine", root.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void ATooltipDrawsExtraAttributesAndJoinsACallerStyleToItsAnchor()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Help")
            .Add(x => x.Class, "mine")
            .AddUnmatched("data-testid", "tip")
            .AddUnmatched("style", "color:red")
            .AddChildContent("<b>x</b>"));

        var root = cut.Find("span.quasar-tip");
        Assert.Equal("tip", root.GetAttribute("data-testid"));
        Assert.Contains("mine", root.ClassList, StringComparer.Ordinal);
        var style = root.GetAttribute("style");
        Assert.Contains("anchor-name:", style, StringComparison.Ordinal);
        Assert.Contains("color:red", style, StringComparison.Ordinal);
        Assert.Equal(root.GetAttribute("aria-describedby"), cut.Find("[role=tooltip]").Id);
    }

    [Fact]
    public void ATooltipWithoutTextStillDrawsTheCallersAttributes()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "")
            .AddUnmatched("data-testid", "tip")
            .AddUnmatched("style", "color:red"));

        var root = cut.Find("span.quasar-tip");
        Assert.Equal("tip", root.GetAttribute("data-testid"));
        Assert.Equal("color:red", root.GetAttribute("style"));
    }

    [Fact]
    public void AChipGroupDrawsExtraAttributesOnItsGroup()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarChipGroup<int>>(p => p
            .Add(x => x.Items, new QuasarOption<int>[] { new(1, "One") })
            .AddUnmatched("data-testid", "chips"));

        var group = cut.Find("[role=group]");
        Assert.Equal("chips", group.GetAttribute("data-testid"));
        Assert.Contains("quasar-chip-group-items", group.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void AToggleGroupDrawsExtraAttributesOnItsGroup()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarToggleGroup<int>>(p => p
            .Add(x => x.Items, new QuasarOption<int>[] { new(1, "One") })
            .AddUnmatched("data-testid", "toggles"));

        var group = cut.Find("[role=radiogroup]");
        Assert.Equal("toggles", group.GetAttribute("data-testid"));
        Assert.Contains("quasar-toggle-group", group.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void ARatingDrawsExtraAttributesWhenEditableAndWhenReadOnly()
    {
        using var context = Loose();
        using var editable = context.Render<QuasarRating>(p => p.AddUnmatched("data-testid", "stars"));
        Assert.Equal("stars", editable.Find("[role=radiogroup]").GetAttribute("data-testid"));

        using var locked = context.Render<QuasarRating>(p => p
            .Add(x => x.ReadOnly, true)
            .AddUnmatched("data-testid", "stars"));
        Assert.Equal("stars", locked.Find("[role=img]").GetAttribute("data-testid"));
    }

    [Fact]
    public void ADateRangeFieldDrawsExtraAttributesOnItsFieldset()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarDateRangeField>(p => p.AddUnmatched("data-testid", "range"));

        var set = cut.Find("fieldset");
        Assert.Equal("range", set.GetAttribute("data-testid"));
        Assert.Contains("quasar-date-range", set.ClassList, StringComparer.Ordinal);
    }

    // ---- SX-1, SX3-1, SY F1: a link's address, target and rel ----

    [Fact]
    public void AnAddressPassedAsAnExtraAttributeNeverReplacesTheCheckedHrefOfAButtonOrAListItem()
    {
        var bad = Attributes(("href", "javascript:alert(1)"));
        using var context = Loose();

        using var button = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.AdditionalAttributes, bad));
        Assert.Equal("/safe", button.Find("a").GetAttribute("href"));

        using var disabledButton = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.Disabled, true)
            .Add(x => x.AdditionalAttributes, bad));
        Assert.False(disabledButton.Find("a").HasAttribute("href"));

        using var unsafeButton = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "javascript:alert(1)")
            .Add(x => x.AdditionalAttributes, bad));
        Assert.False(unsafeButton.Find("a").HasAttribute("href"));

        using var item = context.Render<QuasarListItem>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.AdditionalAttributes, bad));
        Assert.Equal("/safe", item.Find("a").GetAttribute("href"));

        using var disabledItem = context.Render<QuasarListItem>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.Disabled, true)
            .Add(x => x.AdditionalAttributes, bad));
        Assert.False(disabledItem.Find("a").HasAttribute("href"));
    }

    [Fact]
    public void AButtonLinkGivesATargetOrRelPassedAsAnExtraAttributeTheSameProtectionAsAListItem()
    {
        using var context = Loose();

        using var named = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.AdditionalAttributes, Attributes(("target", "panel-window"))));
        var link = named.Find("a");
        Assert.Equal("panel-window", link.GetAttribute("target"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));

        using var opener = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.AdditionalAttributes, Attributes(("target", "_blank"), ("rel", "opener"))));
        var rel = opener.Find("a").GetAttribute("rel")!.Split(' ');
        Assert.Contains("noopener", rel, StringComparer.Ordinal);
        Assert.Contains("noreferrer", rel, StringComparer.Ordinal);

        using var self = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.AdditionalAttributes, Attributes(("target", "_self"))));
        Assert.False(self.Find("a").HasAttribute("rel"));

        using var parameter = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.Target, "_blank"));
        Assert.Equal("noopener noreferrer", parameter.Find("a").GetAttribute("rel"));
    }

    // ---- R3-3: attributes are compared by content ----

    [Fact]
    public void AttributesAreSameWhenTheirContentIsSame()
    {
        Assert.True(QuasarAttributes.Same(null, null));
        Assert.True(QuasarAttributes.Same(Attributes(("a", "1")), Attributes(("a", "1"))));
        Assert.False(QuasarAttributes.Same(Attributes(("a", "1")), Attributes(("a", "2"))));
        Assert.False(QuasarAttributes.Same(Attributes(("a", "1")), Attributes(("b", "1"))));
        Assert.False(QuasarAttributes.Same(Attributes(("a", "1")), null));
        Assert.False(QuasarAttributes.Same(Attributes(("a", "1")), Attributes(("a", "1"), ("b", "2"))));
    }

    [Fact]
    public void AGridStillDrawsTheCallersStyleWhenTheParentPassesAnEqualDictionaryAndFollowsAChangedOne()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.AdditionalAttributes, Attributes(("style", "color:red"), ("data-x", "1"))));
        Assert.Contains("color:red", cut.Find(".quasar-grid").GetAttribute("style"), StringComparison.Ordinal);

        cut.Render(p => p.Add(x => x.AdditionalAttributes, Attributes(("style", "color:red"), ("data-x", "1"))));
        Assert.Contains("color:red", cut.Find(".quasar-grid").GetAttribute("style"), StringComparison.Ordinal);

        cut.Render(p => p.Add(x => x.AdditionalAttributes, Attributes(("style", "color:blue"), ("data-x", "1"))));
        Assert.Contains("color:blue", cut.Find(".quasar-grid").GetAttribute("style"), StringComparison.Ordinal);
    }

    // ---- SX3-2: the listbox filter is limited like the tables' ----

    [Fact]
    public async Task TheListboxFilterIsLimitedToTwoHundredCharacters()
    {
        var time = new FakeTimeProvider();
        await using var context = Loose();
        context.Services.AddSingleton<TimeProvider>(time);
        using var cut = context.Render<QuasarListbox<string>>(p => p
            .Add(x => x.Items, AlphaAndBeta)
            .Add(x => x.Label, "List")
            .Add(x => x.Filterable, true));

        var box = cut.Find("input[type=search]");
        Assert.Equal("200", box.GetAttribute("maxlength"));

        var typing = box.InputAsync(new ChangeEventArgs { Value = new string('a', 300) });
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        await cut.WaitForAssertionAsync(() => Assert.Equal(200, cut.Find("input[type=search]").GetAttribute("value")!.Length));
    }

    // ---- R3-4: the dialog docs no longer tell migration history ----

    [Fact]
    public void TheDialogSourceDocsDoNotMentionTheOldLibrary()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var folder = Path.Combine(dir.FullName, "Quasar.Ui.Abstractions", "Dialogs");
            if (!Directory.Exists(folder))
                continue;

            foreach (var name in new[] { "QuasarDialogOptions.cs", "QuasarDialogWidth.cs" })
                Assert.DoesNotContain("MudBlazor", File.ReadAllText(Path.Combine(folder, name)), StringComparison.Ordinal);
            return;
        }

        Assert.Fail("The Quasar.Ui.Abstractions folder was not found above the test output.");
    }
}
