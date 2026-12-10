using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Client;
using Quasar.Client.Clusters;
using Quasar.Services;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests;

// SE-2198 follow-ups: the region editor's Steam port and notice fields, and what the Regions tab shows.
public sealed class ClusterRegionUiTests
{
    private static readonly KeyValuePair<string, string>[] Hosts =
    [
        KeyValuePair.Create("eu1", "eu1"),
        KeyValuePair.Create("us1", "us1"),
    ];

    private static ClusterRegionPlan Plan(int? usPort, ClusterRegionNotice? notice = null) =>
        new(
            [new("eu1", "eu"), new("us1", "us", new(usPort))],
            new() { ["eu"] = new(0), ["us"] = new(1) },
            new(50, 0, 30),
            notice
        );

    private static (
        IRenderedComponent<ClusterRegionEditor> Editor,
        List<ClusterRegionPlan?> Published
    ) Editor(QuasarBunitContext context, ClusterRegionPlan plan)
    {
        var published = new List<ClusterRegionPlan?>();
        var editor = context.Render<ClusterRegionEditor>(p =>
            p.Add(c => c.Hosts, Hosts)
                .Add(c => c.GatewayHost, "eu1")
                .Add(c => c.Value, plan)
                .Add(
                    c => c.ValueChanged,
                    EventCallback.Factory.Create<ClusterRegionPlan?>(published, published.Add)
                )
        );
        return (editor, published);
    }

    private static AngleSharp.Dom.IElement SteamPortInput(
        IRenderedComponent<ClusterRegionEditor> editor
    ) => editor.Find("input[aria-label='Steam port of the relay on us1']");

    [Fact]
    public async Task ARelayWithoutASteamPortShowsAnEmptyFieldAndStagesNoPort()
    {
        await using var context = new QuasarBunitContext();
        var (editor, published) = Editor(context, Plan(null));

        Assert.Equal("", SteamPortInput(editor).GetAttribute("value") ?? "");
        editor
            .Find("input[aria-label='Public address of the relay on us1']")
            .Change("198.51.100.7");

        var plan = Assert.Single(published)!;
        var us = plan.Hosts.Single(h => h.HostId == "us1").Relay!;
        Assert.Null(us.SteamPort);
        Assert.Equal("198.51.100.7", us.PublicAddress);
    }

    [Fact]
    public async Task ARelayWithASteamPortKeepsIt()
    {
        await using var context = new QuasarBunitContext();
        var (editor, published) = Editor(context, Plan(27020));

        Assert.Equal("27020", SteamPortInput(editor).GetAttribute("value"));
        editor
            .Find("input[aria-label='Public address of the relay on us1']")
            .Change("198.51.100.7");
        Assert.Equal(27020, published.Single()!.Hosts[1].Relay!.SteamPort);
    }

    [Fact]
    public async Task NoticeFieldsStageOnlyWhatIsSet()
    {
        await using var context = new QuasarBunitContext();
        var (editor, published) = Editor(context, Plan(null));

        await editor.InvokeAsync(() =>
            editor
                .FindComponents<QuasarTextField>()
                .Single(c => c.Instance.Label == "Paused text")
                .Instance.ValueChanged.InvokeAsync("Hold on, rig paused your area.")
        );
        await editor.InvokeAsync(() =>
            editor
                .FindComponents<QuasarNumberField<int?>>()
                .Single(c => c.Instance.Label == "Notice delay (s)")
                .Instance.ValueChanged.InvokeAsync(5)
        );
        Assert.Equal(
            new ClusterRegionNotice(DelaySeconds: 5, PausedText: "Hold on, rig paused your area."),
            published[^1]!.Notice
        );

        await editor.InvokeAsync(() =>
            editor
                .FindComponents<QuasarCheckbox>()
                .Single(c => c.Instance.Label == "Send region notices to players")
                .Instance.ValueChanged.InvokeAsync(false)
        );
        Assert.False(published[^1]!.Notice!.Enabled);

        // Clearing every field again leaves the notice out of the plan, so the cluster's defaults apply.
        await editor.InvokeAsync(() =>
            editor
                .FindComponents<QuasarCheckbox>()
                .Single(c => c.Instance.Label == "Send region notices to players")
                .Instance.ValueChanged.InvokeAsync(true)
        );
        await editor.InvokeAsync(() =>
            editor
                .FindComponents<QuasarTextField>()
                .Single(c => c.Instance.Label == "Paused text")
                .Instance.ValueChanged.InvokeAsync("  ")
        );
        await editor.InvokeAsync(() =>
            editor
                .FindComponents<QuasarNumberField<int?>>()
                .Single(c => c.Instance.Label == "Notice delay (s)")
                .Instance.ValueChanged.InvokeAsync(null)
        );
        Assert.Null(published[^1]!.Notice);
    }

    [Fact]
    public async Task AStagedNoticeShowsInTheFields()
    {
        await using var context = new QuasarBunitContext();
        var (editor, _) = Editor(
            context,
            Plan(null, new(false, RepeatSeconds: 900, AwayText: "Away in {region}."))
        );

        Assert.False(
            editor
                .FindComponents<QuasarCheckbox>()
                .Single(c => c.Instance.Label == "Send region notices to players")
                .Instance.Value
        );
        Assert.Equal(
            900,
            editor
                .FindComponents<QuasarNumberField<int?>>()
                .Single(c => c.Instance.Label == "Notice repeat (s)")
                .Instance.Value
        );
        var away = editor
            .FindComponents<QuasarTextField>()
            .Single(c => c.Instance.Label == "Away text")
            .Instance;
        Assert.Equal("Away in {region}.", away.Value);
        Assert.Null(
            editor
                .FindComponents<QuasarNumberField<int?>>()
                .Single(c => c.Instance.Label == "Notice delay (s)")
                .Instance.Value
        );
    }

    [Fact]
    public async Task TheRegionsTabShowsSteamEntriesAndTheLinkLossWindow()
    {
        await using var context = new QuasarBunitContext();
        context.Services.AddScoped<DashboardSdk>();
        var view = new ClusterRegionsView(
            "demo",
            Plan(null),
            [
                new("eu1", "eu", true, "On", "Running", 10, null, null, SteamEntry: true),
                new(
                    "us1",
                    "us",
                    false,
                    "Unknown",
                    "Unknown",
                    null,
                    null,
                    "The Host did not answer within 5 s.",
                    SteamEntry: false
                ),
            ],
            new(
                "eu",
                [
                    new("eu", 1, 0, 0, 0, new("eu1", true, "up", null, false, null, 1)),
                    new("us", 1, 0, 0, 1, new("us1", false, "held", 17, false, null, 1)),
                ],
                [new("eu1", "us1", null, null, "hold", 17)],
                "link-loss us1",
                [
                    new(
                        "us1",
                        "held",
                        30,
                        17,
                        new DateTimeOffset(2026, 12, 4, 6, 0, 13, TimeSpan.Zero),
                        null
                    ),
                ]
            ),
            null,
            [],
            DateTimeOffset.UtcNow,
            ["eu1", "us1"],
            "eu1"
        );
        context
            .JSInterop.Setup<string>("quasarSdk.readText", _ => true)
            .SetResult(JsonSerializer.Serialize(view));

        var panel = context.Render<ClusterRegionsPanel>(p =>
            p.Add(c => c.UniqueName, "demo").Add(c => c.CanManage, true)
        );
        panel.WaitForAssertion(() => Assert.Contains("Link-loss windows", panel.Markup));

        var rows = panel.FindAll("table")[0].QuerySelectorAll("tbody tr");
        Assert.Contains("Not logged on", rows[0].TextContent);
        Assert.Contains("No Steam entry", rows[1].TextContent);
        Assert.DoesNotContain("Not logged on", rows[1].TextContent);
        // A relay behind a cut link may still run: offer Stop, not Start.
        Assert.Contains("Stop", rows[1].TextContent);
        Assert.DoesNotContain("Start", rows[1].TextContent);

        var window = panel.FindAll("table")[2];
        var cells = window.QuerySelectorAll("tbody tr")[0].TextContent;
        Assert.Contains("us1", cells);
        Assert.Contains("Held, partitions kept", cells);
        Assert.Contains("17 s of 30 s", cells);
        Assert.Contains("Balancing is paused: link-loss us1", panel.Markup);
    }

    // SE-2631: the main host always stays; a region host can be dropped, an enrolled host added, and the staged
    // selection is the whole new inventory with its region layout.
    [Fact]
    public async Task HostEditorKeepsTheMainHostAndStagesTheNewInventory()
    {
        await using var context = new QuasarBunitContext();
        context.Services.AddScoped<DashboardSdk>();
        var view = new ClusterHostsView(
            [new("eu1", "eu1", 2, true), new("us1", "us1", 1, false)],
            [new("ap1", "ap1", true)],
            Plan(27016));
        context.JSInterop.Setup<string>("quasarSdk.readText", _ => true).SetResult(JsonSerializer.Serialize(view));
        context.JSInterop.Setup<PanelOperation>("quasarSdk.request", _ => true).SetResult(new("op", "stage", "Succeeded", null));

        var editor = context.Render<ClusterHostsEditor>(p => p.Add(c => c.UniqueName, "demo"));
        editor.WaitForAssertion(() => Assert.Contains("Main host", editor.Markup));
        var rows = editor.FindAll("tbody tr");
        Assert.Contains("Always", rows[0].TextContent);
        Assert.Empty(rows[0].QuerySelectorAll("input"));
        Assert.NotNull(editor.Find("input[aria-label='Keep us1']"));
        Assert.True(editor.FindAll("button").Single(b => b.TextContent == "Stage host change").HasAttribute("disabled"));

        editor.Find("select").Change("ap1");
        editor.FindAll("button").Single(b => b.TextContent == "Add host").Click();
        Assert.Contains("Region host (added)", editor.Markup);
        Assert.NotEmpty(editor.FindComponents<ClusterRegionEditor>());
        editor.FindAll("button").Single(b => b.TextContent == "Stage host change").Click();

        var call = context.JSInterop.Invocations.Last(i => i.Identifier == "quasarSdk.request");
        Assert.Equal("cluster.settings.hosts", call.Arguments[1]);
        string body = JsonSerializer.Serialize(call.Arguments[2]);
        foreach (string host in new[] { "eu1", "us1", "ap1" }) Assert.Contains($"\\u0022{host}\\u0022", body);
    }
}
