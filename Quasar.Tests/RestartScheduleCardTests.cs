using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Quasar.Client;
using Quasar.Client.Lifecycle;
using Quasar.Models;
using Quasar.Ui;
using Xunit;

namespace Quasar.Tests;

// SE-2377: the daily restart card shows the schedule and saves what the admin typed through restart.schedule.save.
public sealed class RestartScheduleCardTests
{
    [Fact]
    public async Task TheCardShowsTheScheduleAndSavesTheEditedFields()
    {
        await using var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var js = new SdkRuntime(context.JSInterop.JSRuntime);
        context.Services.AddSingleton<IJSRuntime>(js);
        context.Services.AddScoped<DashboardSdk>();

        var card = context.Render<RestartScheduleCard>(parameters =>
            parameters
                .Add(p => p.UniqueName, "octahedron-test")
                .Add(p => p.CanManage, true)
                .Add(p => p.CanEdit, true)
        );

        Assert.Contains("assumed, nothing measured yet", card.Markup);
        Assert.DoesNotContain("Expected restart", card.Markup);
        // SE-2821: the whole restart time the messages promise until a night is measured.
        Field(card, "Assumed whole restart (seconds)").Change("1336");
        Field(card, "Reminders (minutes before)").Change("10, 5 2 1");
        Field(card, "Start no earlier than").Change("04:02");
        Field(card, "Network check before the start").Change("gateway 1.1.1.1");
        Field(card, "Time zone (IANA)").Change("Europe/Stockholm");
        var switches = card.FindAll("input[type=checkbox]");
        switches[0].Change(true);
        Assert.True(switches[1].HasAttribute("checked"));
        switches[1].Change(false);
        Assert.False(switches[2].HasAttribute("checked"));
        switches[2].Change(true);
        await card.InvokeAsync(() =>
            card.FindAll("button").Single(b => b.TextContent.Contains("Save daily restart")).Click()
        );

        var saved = Assert.Single(js.Saves);
        Assert.Equal("Cluster", saved.GetProperty("kind").GetString());
        Assert.Equal("octahedron-test", saved.GetProperty("uniqueName").GetString());
        var schedule = saved
            .GetProperty("schedule")
            .Deserialize<RestartSchedule>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(schedule.Enabled);
        Assert.False(schedule.AutoUpdate);
        Assert.True(schedule.BackupBeforeStart);
        // The stored stop time keeps its seconds, as the time field shows only minutes.
        Assert.Equal(new TimeOnly(3, 55, 30), schedule.TimeOfDay);
        Assert.Equal(new TimeOnly(4, 2), schedule.EarliestStart);
        Assert.Equal([10.0, 5, 2, 1], schedule.ReminderMinutes);
        Assert.Equal(["gateway", "1.1.1.1"], schedule.NetworkCheck);
        Assert.Equal("Europe/Stockholm", schedule.TimeZone);
        Assert.Equal(1336, schedule.ExpectedRestartSeconds);
        Assert.Contains("Expected restart", card.Markup);
    }

    private static AngleSharp.Dom.IElement Field(
        IRenderedComponent<RestartScheduleCard> card,
        string label
    )
    {
        var element = card.FindAll("label")
            .First(l => l.TextContent.Trim().StartsWith(label, StringComparison.Ordinal));
        return card.Find("#" + element.GetAttribute("for"));
    }

    // Answers restart.schedule.get with a disabled schedule and records restart.schedule.save.
    private sealed class SdkRuntime(IJSRuntime inner) : IJSRuntime
    {
        public List<JsonElement> Saves { get; } = [];
        private RestartSchedule _schedule = new()
        {
            TimeOfDay = new(3, 55, 30),
            ReminderMinutes = [],
        };

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, default, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args
        )
        {
            if (identifier == "quasarSdk.request" && args is [_, string operation, var payload, ..])
            {
                if (operation == "restart.schedule.save")
                {
                    var body = JsonSerializer.SerializeToElement(
                        payload,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    );
                    Saves.Add(body);
                    _schedule = body.GetProperty("schedule")
                        .Deserialize<RestartSchedule>(
                            new JsonSerializerOptions(JsonSerializerDefaults.Web)
                        )!;
                }
                if (operation is "restart.schedule.get" or "restart.schedule.save")
                    return ValueTask.FromResult(
                        (TValue)
                            (object)
                                new RestartScheduleView(
                                    RestartTargetKind.Cluster,
                                    "octahedron-test",
                                    _schedule,
                                    null,
                                    null,
                                    300,
                                    60,
                                    0,
                                    null,
                                    null,
                                    "Europe/Stockholm",
                                    _schedule.ExpectedRestartSeconds
                                )
                    );
            }
            return inner.InvokeAsync<TValue>(identifier, cancellationToken, args);
        }
    }
}
