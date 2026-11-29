using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Tests added by the round C3 test fixes (agent HXF): the limits of a restored saved view, the stepper announcement template,
/// and a locked checkbox's forged change. Each refusal sits next to a case that is accepted in the same setup, so a missing
/// feature or a step not yet processed cannot pass as "refused".
/// </summary>
public sealed class QuasarC3FixHXFTests
{
    private sealed record Server(string Name, int Load, decimal Price);

    private static readonly Server[] Servers = [new("S0", 0, 0), new("S1", 1, 1), new("S2", 2, 2)];

    private static RenderFragment Columns() => builder =>
    {
        AddColumn(builder, s => s.Name, hideable: true);
        AddColumn(builder, s => s.Load, hideable: true);

        // A column the user cannot hide.
        AddColumn(builder, s => s.Price, hideable: false);
    };

    private static void AddColumn(RenderTreeBuilder builder, Expression<Func<Server, object?>> property, bool hideable)
    {
        builder.OpenComponent<QuasarTableColumn<Server>>(0);
        builder.AddAttribute(1, "Property", property);
        builder.AddAttribute(2, "Hideable", hideable);
        builder.CloseComponent();
    }

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    // Renders a grid whose saved view is the given text, waits until the view was asked for, and drains the dispatcher the same
    // way for every grid, so two grids in one test have had the same chance to apply their view.
    private static async Task<IRenderedComponent<QuasarDataGrid<Server>>> RenderWithViewAsync(BunitContext context, string key, string json)
    {
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:" + key);
        read.SetResult(json);
        var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.StateKey, key)
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.HeaderContent, Columns()));
        await cut.WaitForAssertionAsync(() => Assert.Contains(
            context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.readLocal" && Equals(call.Arguments[0], "quasar-table:" + key)));
        await QuasarFieldClock.DrainAsync(cut);

        return cut;
    }

    // What the grid writes back after the user sorts: only what it took from the saved view.
    private static async Task<JsonElement> NextSaveAsync(BunitContext context, IRenderedComponent<QuasarDataGrid<Server>> cut, string key)
    {
        static bool IsSave(JSRuntimeInvocation call, string key) => call.Identifier == "quasarUi.writeLocal" && Equals(call.Arguments[0], "quasar-table:" + key);

        var before = context.JSInterop.Invocations.Count(call => IsSave(call, key));
        await cut.Find("th button.quasar-table-sort").ClickAsync();

        // The save the click caused: wait until a write after the click exists, then take the last one.
        await cut.WaitForAssertionAsync(() => Assert.True(context.JSInterop.Invocations.Count(call => IsSave(call, key)) > before));
        var write = context.JSInterop.Invocations.Last(call => IsSave(call, key));
        using var document = JsonDocument.Parse((string)write.Arguments[1]!);
        return document.RootElement.Clone();
    }

    private static string[] Strings(JsonElement array) => [.. Enumerable.Range(0, array.GetArrayLength()).Select(index => array[index].GetString()!)];

    // A saved list of 100 unknown names with one name put at the given position.
    private static string ListWith(string property, string name, int position)
    {
        var items = Enumerable.Range(0, 100).Select(index => "\"x" + index.ToString(CultureInfo.InvariantCulture) + "\"").ToList();
        items.Insert(position, "\"" + name + "\"");
        return "{\"" + property + "\":[" + string.Join(',', items) + "]}";
    }

    [Fact]
    public async Task OnlyTheFirstHundredSavedHiddenNamesAreTaken()
    {
        await using var context = Context();
        using var inside = await RenderWithViewAsync(context, "in", ListWith("hidden", "Load", 99));
        using var beyond = await RenderWithViewAsync(context, "beyond", ListWith("hidden", "Load", 100));

        // The 100th entry is taken (the control: the same drain applied the view), the 101st is not.
        Assert.True(inside.Instance.IsHidden("Load"));
        Assert.False(beyond.Instance.IsHidden("Load"));
    }

    [Fact]
    public async Task OnlyTheFirstHundredSavedColumnOrderNamesAreTaken()
    {
        await using var context = Context();
        using var inside = await RenderWithViewAsync(context, "in", ListWith("order", "Load", 99));
        using var beyond = await RenderWithViewAsync(context, "beyond", ListWith("order", "Load", 100));

        Assert.Equal(["Load"], Strings((await NextSaveAsync(context, inside, "in")).GetProperty("order")), StringComparer.Ordinal);
        Assert.Empty(Strings((await NextSaveAsync(context, beyond, "beyond")).GetProperty("order")));
    }

    [Fact]
    public async Task ASavedViewWithDuplicateAndNonStringHiddenNamesTakesEachKnownNameOnce()
    {
        await using var context = Context();

        // "Price" cannot be hidden, "Nope" is no column, and the rest are not strings.
        using var cut = await RenderWithViewAsync(
            context,
            "junk",
            "{\"hidden\":[\"Price\",\"Load\",\"Load\",5,null,{\"a\":1},[\"Name\"],true,\"Nope\"]}");

        // The valid name in the same list was taken, so the view was applied.
        Assert.True(cut.Instance.IsHidden("Load"));
        Assert.False(cut.Instance.IsHidden("Price"));
        Assert.False(cut.Instance.IsHidden("Name"));
        Assert.Equal(["Load"], Strings((await NextSaveAsync(context, cut, "junk")).GetProperty("hidden")), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ASavedViewWithDuplicateAndNonStringColumnOrderNamesTakesEachKnownNameOnce()
    {
        await using var context = Context();
        using var cut = await RenderWithViewAsync(
            context,
            "junk",
            "{\"order\":[\"Load\",\"Load\",5,null,{\"a\":1},[\"Price\"],\"Nope\",\"Name\",true,\"Load\"]}");

        Assert.Equal(["Load", "Name"], Strings((await NextSaveAsync(context, cut, "junk")).GetProperty("order")), StringComparer.Ordinal);
    }

    // ---- The stepper's announcement template ----

    private static readonly QuasarStepItem[] TwoSteps = [new("One"), new("Two")];

    [Theory]
    [InlineData("Step {0", "Step {0")]
    [InlineData("Step {0 of {1}", "Step {0 of {1}")]
    [InlineData("{", "{")]
    [InlineData("}", "}")]
    [InlineData("{0,2147483647}", "{0,2147483647}")]
    [InlineData("{0,-2147483648}", "{0,-2147483648}")]
    [InlineData("{0} {1} {2} {3}", "{0} {1} {2} {3}")]
    [InlineData("{9}", "{9}")]
    [InlineData("{-1}", "{-1}")]
    [InlineData("Step {0}/{1}: {2}", "Step 2/2: Two")]
    [InlineData("Only {0}", "Only 2")]
    [InlineData("{{0}} is {0}", "{0} is 2")]
    public async Task AnAnnouncementTemplateThatCannotBeFormattedIsAnnouncedAsItIsAndAValidOneIsFilledIn(string template, string expected)
    {
        await using var context = new Quasar.Ui.Testing.QuasarUiTestContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, TwoSteps)
            .Add(x => x.NonLinear, true)
            .Add(x => x.StepAnnouncement, template)
            .Add(x => x.ActiveIndex, 0));

        await cut.InvokeAsync(() => { });
        cut.Render(p => p.Add(x => x.ActiveIndex, 1));

        Assert.Equal(expected, cut.Find("[role=status]").TextContent.Trim());
    }

    // ---- A locked checkbox ----

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task AForgedChangeChecksAnEnabledCheckboxAndNeverALockedOne(bool disabled, bool readOnly, bool expectedChecked)
    {
        var reported = new List<bool>();
        await using var context = Context();
        using var cut = context.Render<QuasarCheckbox>(parameters => parameters
            .Add(p => p.Value, false)
            .Add(p => p.Disabled, disabled)
            .Add(p => p.ReadOnly, readOnly)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<bool>(this, reported.Add)));

        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find("input"), "onchange", new ChangeEventArgs { Value = true });

        // The value the box shows and the value it reported both stay unchecked when it is locked; the enabled box takes it.
        Assert.Equal(expectedChecked, cut.Find("input").HasAttribute("checked"));
        Assert.Equal(expectedChecked ? 1 : 0, reported.Count);
        Assert.All(reported, value => Assert.True(value));
    }
}
