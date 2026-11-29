using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// The code that analyser suppressions used to cover, now written so the analysers have nothing to report.
public sealed class QuasarSuppressionFixTests
{
    private sealed record Server(string Name, int Load);

    private static readonly Server[] Servers = [new("Alpha", 1), new("Bravo", 2), new("Charlie", 3)];

    private static RenderFragment NameColumn => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Server>>(0);
        builder.AddAttribute(1, "Property", (System.Linq.Expressions.Expression<Func<Server, object?>>)(s => s.Name));
        builder.CloseComponent();
    };

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    [Fact]
    public void EveryBunitTestOfTheAssemblyWaitsTenSeconds()
    {
        // Set by the assembly's xunit test framework before any test runs, not by this test.
        Assert.Equal(TimeSpan.FromSeconds(10), BunitContext.DefaultWaitTimeout);
        Assert.Equal(QuasarUiTestDefaults.WaitTimeout, BunitContext.DefaultWaitTimeout);
    }

    [Fact]
    public async Task ACompareTableWithAServerLoaderKeepsThePagesVirtualizeValueAndIsDrawnWithoutWindowing()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)((_, _) => Task.FromResult(new QuasarTableData<Server>(Servers, Servers.Length))))
            .Add(x => x.Virtualize, true)
            .Add(x => x.HeaderContent, NameColumn));

        await cut.WaitForAssertionAsync(() => Assert.Contains("Charlie", cut.Markup, StringComparison.Ordinal));

        // The component never writes its own parameter; it follows Windowed, which is off for this combination.
        Assert.True(cut.Instance.Virtualize);
        Assert.False(cut.Instance.Windowed);
        Assert.Empty(cut.FindAll("[data-quasar-win-index]"));
    }

    [Fact]
    public void AGridWithItemsIsWindowedWhenVirtualizeIsOn()
    {
        using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "300px")
            .Add(x => x.HeaderContent, NameColumn));

        Assert.True(cut.Instance.Windowed);
        Assert.True(cut.Instance.Virtualized);
    }

    [Fact]
    public async Task CopyingRowsCallsTheBrowserWithoutALoadToken()
    {
        await using var context = Context();
        using var clipboard = context.JSInterop.Setup<bool>("quasarUi.copyText", _ => true);
        clipboard.SetResult(true);
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.CopyRows, true)
            .Add(x => x.HeaderContent, NameColumn));

        await cut.InvokeAsync(() => cut.Instance.CopyAsync());

        var invocation = Assert.Single(context.JSInterop.Invocations["quasarUi.copyText"]);
        // The overload with a token was used, and the token is CancellationToken.None, not a load's.
        Assert.NotNull(invocation.CancellationToken);
        Assert.False(invocation.CancellationToken.Value.CanBeCanceled);
        var text = Assert.IsType<string>(Assert.Single(invocation.Arguments));
        Assert.Contains("Charlie", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, new string[0])]
    [InlineData(2, new[] { "a", "b" })]
    [InlineData(10, new[] { "a", "b", "c" })]
    public void FirstPropertiesReadsAtMostTheLimitInOrder(int limit, string[] expected)
    {
        using var document = JsonDocument.Parse("""{"a":1,"b":2,"c":3}""");

        var names = QuasarTableParts.FirstProperties(document.RootElement, limit).Select(property => property.Name).ToArray();

        Assert.Equal(expected, names);
    }
}
