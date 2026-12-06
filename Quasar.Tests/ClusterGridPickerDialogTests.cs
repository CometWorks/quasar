using Quasar.Ui;
using Quasar.Client.Ui;
using Quasar.Components.Shared;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Client.Clusters;
using Quasar.Client.Operations;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterGridPickerDialogTests
{
    [Fact]
    public async Task PickerListsClusterGridsByNameAndReturnsTheChosenShip()
    {
        await using var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        object? query = null;
        context.JSInterop.Setup<EntityQueryResult>("quasarSdk.readJson", call => { query = call.Arguments[2]; return true; })
            .SetResult(new([Row(9007199254740993, "Lobby Hall", "LargeStatic", "Large-grid station"), Row(42, "Courier", "SmallShip", "Small-grid ship")],
                2, null, DateTimeOffset.UtcNow, [], 1, 2));
        var provider = context.Render<QuasarDialogHost>();
        IQuasarDialogReference dialog = null!;
        await provider.InvokeAsync(async () => dialog = await context.Services.GetRequiredService<IQuasarDialogService>()
            .ShowAsync<ClusterGridPickerDialog>("Choose lobby grid", new QuasarDialogParameters
            {
                [nameof(ClusterGridPickerDialog.UniqueName)] = "demo",
                [nameof(ClusterGridPickerDialog.CurrentGridId)] = 9007199254740993L,
            }));

        Assert.Equal("cluster:demo", query!.GetType().GetProperty("Key")!.GetValue(query));
        Assert.Equal("Grid", query.GetType().GetProperty("Type")!.GetValue(query));
        Assert.Contains("1 of 2 nodes responded", provider.Markup);
        Assert.Contains("Current lobby", provider.Markup);
        Assert.True(provider.FindAll("button").Single(b => b.TextContent.Contains("Use this grid")).HasAttribute("disabled"));

        provider.Find("input").Input("cour");
        provider.WaitForAssertion(() => Assert.Single(provider.FindAll("tbody tr")), TimeSpan.FromSeconds(2));
        var row = provider.Find("tbody tr");
        Assert.Contains("Courier", row.TextContent);
        await provider.InvokeAsync(() => row.Click());
        Assert.Contains("converted to a station", provider.Markup);
        await provider.InvokeAsync(() => provider.FindAll("button").Single(b => b.TextContent.Contains("Use this grid")).Click());

        var result = await dialog.Result.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(result!.Canceled);
        Assert.Equal(42, Assert.IsType<EntitySummary>(result.Data).EntityId);
    }

    private static EntityQueryRow Row(long id, string name, string subType, string details) =>
        new(new(id, name, "Grid", subType, name, details, "Grid", null, 10, 100, 25, "Owner", null, "0, 0, 0"), "node-a", "a", "t", null, []);
}
