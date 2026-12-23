using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Client;
using Quasar.Client.Administration;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Auth;
using Quasar.Services.Updates;
using Xunit;

namespace Quasar.Tests;

public sealed class WorkshopDependencyNotificationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "quasar-workshop-notices-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SharedLookupsRespectEachAccountsScheduleAndBaselineAcrossLateTicks()
    {
        int requests = 0;
        var monitor = new WorkshopDependencyMonitor(
            id => new() { UniqueName = id, ConfigProfileId = "shared" },
            _ => new() { Mods = [Dependency(101)] },
            (ids, _) =>
            {
                Assert.Equal(101L, Assert.Single(ids));
                return Task.FromResult<IReadOnlyDictionary<long, WorkshopUpdateObservation>>(
                    new Dictionary<long, WorkshopUpdateObservation> { [101] = new(101, "Mod", ++requests, null) });
            });
        var fast = new PushNotificationService.AccountPreferences("steam", "a",
            new() { WorkshopDependencies = [new("alpha", true, 17)] });
        var slow = new PushNotificationService.AccountPreferences("steam", "b",
            new() { WorkshopDependencies = [new("alpha", true, 35)] });
        var start = DateTimeOffset.UtcNow;
        var initial = await monitor.PollAsync([fast, slow], start, default);
        Assert.Equal(1, requests);
        fast = fast with { WorkshopVersions = WorkshopDependencyMonitor.Apply(null, initial[0], start) };
        slow = slow with { WorkshopVersions = WorkshopDependencyMonitor.Apply(null, initial[1], start) };

        var tick = start.AddSeconds(20);
        var poll = Assert.Single(await monitor.PollAsync([fast, slow], tick, default));
        Assert.Same(fast, poll.Account);
        fast = fast with { WorkshopVersions = WorkshopDependencyMonitor.Apply(fast.WorkshopVersions, poll, tick) };
        Assert.Single(monitor.GetNotices(fast, tick));
        Assert.Empty(monitor.GetNotices(slow, tick));

        // The 17-second interval is due again at 34 seconds, even though its first tick was late.
        var both = await monitor.PollAsync([fast, slow], start.AddSeconds(35), default);
        Assert.Equal(2, both.Length);
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task ChecksOnIndependentIntervalsAndPushesOneNoticePerVersionAcrossServersAndRestarts()
    {
        var servers = new Dictionary<string, DedicatedServerDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["alpha"] = new() { UniqueName = "alpha", DisplayName = "Alpha", ConfigProfileId = "alpha" },
            ["beta"] = new() { UniqueName = "beta", DisplayName = "Beta", ConfigProfileId = "beta" },
            ["off"] = new() { UniqueName = "off", ConfigProfileId = "off" },
        };
        var profiles = new Dictionary<string, QuasarConfigProfile>
        {
            ["alpha"] = new() { Mods = [Dependency(101), Dependency(102), Dependency(103), new() { WorkshopId = 104 }],
                ExcludedDependencies = [Dependency(103)] },
            ["beta"] = new() { Mods = [Dependency(101), Dependency(201)] },
            ["off"] = new() { Mods = [Dependency(301)] },
        };
        var requests = new List<long[]>();
        long? published = 100;
        var sent = new List<UpdateNotice>();
        TaskCompletionSource? lookupStarted = null;
        TaskCompletionSource? finishLookup = null;
        WorkshopDependencyMonitor Monitor() => new(servers.GetValueOrDefault, profiles.GetValueOrDefault, async (ids, token) =>
        {
            var requested = ids.Order().ToArray();
            requests.Add(requested);
            lookupStarted?.TrySetResult();
            if (finishLookup is not null) await finishLookup.Task.WaitAsync(token);
            return requested.ToDictionary(id => id,
                id => new WorkshopUpdateObservation(id, $"Mod {id}", id == 101 ? published : 100, null));
        });

        var protection = new EphemeralDataProtectionProvider();
        var roles = new QuasarRoleMapper(new() { TrustedNetworkBypass = new() { Roles = [QuasarRoles.Viewer] } }, null!);
        var user = roles.CreateTrustedNetworkPrincipal();
        using var consent = new DataHandlingConsentCatalog(NullLogger<DataHandlingConsentCatalog>.Instance, Path.Combine(_root, "consent.json"));
        using var http = new HttpClient();
        using var announcements = new AnnouncementService(consent, null!, http,
            NullLogger<AnnouncementService>.Instance, Path.Combine(_root, "announcements.json"));
        PushNotificationService Push() => new(protection, roles, announcements, Path.Combine(_root, "push.json"),
            (notice, _) => { sent.Add(notice); return Task.CompletedTask; }, otherNotices: () => [], workshop: Monitor());

        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        using (var push = Push())
        {
            await push.SubscribeAsync(user, Subscription());
            await push.SavePreferencesAsync(user, new()
            {
                WorkshopDependencies = [new("alpha", true, 15), new("beta", true, 60), new("off", false, 15)]
            });
            await push.CheckWorkshopAsync(start, default);
            await push.CheckWorkshopAsync(start.AddSeconds(5), default);
            Assert.Equal([101L, 102L, 201L], Assert.Single(requests));
            await push.SendPendingAsync(default);
            Assert.Empty(sent);

            published = null;
            await push.CheckWorkshopAsync(start.AddSeconds(15), default);
            Assert.Equal([101L, 102L], requests[1]);
            Assert.Empty(await push.GetNoticesAsync(user));
            published = 110;
            await push.CheckWorkshopAsync(start.AddSeconds(30), default);
            await push.SendPendingAsync(default);
            Assert.Equal("workshop-dependency:101:110", Assert.Single(sent).Key);
            Assert.Contains("Alpha, Beta", sent[0].Body);

            published = 105;
            await push.CheckWorkshopAsync(start.AddSeconds(45), default);
            published = 110;
            await push.CheckWorkshopAsync(start.AddSeconds(60), default);
            Assert.Equal([101L, 102L, 201L], requests[4]);
            await push.SendPendingAsync(default);
            Assert.Single(sent);
        }

        using var restarted = Push();
        await restarted.CheckWorkshopAsync(start.AddSeconds(65), default);
        await restarted.SendPendingAsync(default);
        Assert.Single(sent);

        var saved = await restarted.GetPreferencesAsync(user);
        await restarted.SavePreferencesAsync(user, saved with
        {
            WorkshopDependencies = [new("alpha", false, 15), new("beta", true, 60)]
        });
        published = 120;
        await restarted.CheckWorkshopAsync(start.AddSeconds(125), default);
        Assert.Equal([101L, 201L], requests[^1]);
        await restarted.SendPendingAsync(default);
        Assert.Equal(["workshop-dependency:101:110", "workshop-dependency:101:120"], sent.Select(notice => notice.Key));
        Assert.Contains("Beta", sent[1].Body);
        Assert.DoesNotContain("Alpha", sent[1].Body);

        await restarted.SavePreferencesAsync(user, saved with { WorkshopDependencies = [] });
        await restarted.CheckWorkshopAsync(start.AddSeconds(140), default);
        Assert.Empty(await restarted.GetNoticesAsync(user));
        published = 130;
        await restarted.SavePreferencesAsync(user, saved);
        await restarted.CheckWorkshopAsync(start.AddSeconds(145), default);
        Assert.Empty(await restarted.GetNoticesAsync(user));

        published = 140;
        lookupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        finishLookup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var inFlight = restarted.CheckWorkshopAsync(start.AddSeconds(160), timeout.Token);
        await lookupStarted.Task.WaitAsync(timeout.Token);
        await restarted.SavePreferencesAsync(user, saved with { WorkshopDependencies = [] });
        await restarted.SavePreferencesAsync(user, saved);
        finishLookup.SetResult();
        await inFlight;

        published = 150;
        // A quick disable and re-enable must establish a new baseline even if the
        // previous request was still running and the old deadline is far away.
        await restarted.CheckWorkshopAsync(start.AddSeconds(165), default);
        Assert.Equal([101L, 102L, 201L], requests[^1]);
        Assert.Empty(await restarted.GetNoticesAsync(user));
        published = 160;
        await restarted.CheckWorkshopAsync(start.AddSeconds(180), default);
        Assert.Equal("workshop-dependency:101:160", Assert.Single(await restarted.GetNoticesAsync(user)).Key);
    }

    [Theory]
    [InlineData(14)]
    [InlineData(86401)]
    public void RejectsInvalidIntervalsAndDuplicateServerIds(int seconds)
    {
        var options = new NotificationPreferences { WorkshopDependencies = [new("alpha", true, seconds)] };
        Assert.Throws<InvalidDataException>(options.Validate);
        options.WorkshopDependencies = [new("alpha", true, 15), new("ALPHA", true, 30)];
        Assert.Throws<InvalidDataException>(options.Validate);
    }

    [Fact]
    public async Task NotificationPageSavesEachServersToggleAndInterval()
    {
        await using var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddScoped<DashboardSdk>();
        context.Services.AddScoped<DashboardPushState>();
        context.JSInterop.Setup<NotificationPreferences>("quasarSdk.request", call => Equals(call.Arguments[1], "notifications.preferences"))
            .SetResult(new() { WorkshopDependencies = [new("beta", true, 600)] });
        context.JSInterop.Setup<WorkshopDependencyServer[]>("quasarSdk.request", call => Equals(call.Arguments[1], "servers.list"))
            .SetResult([new("alpha", "Alpha", "standalone"), new("beta", "Beta", "standalone"), new("gamma", "Gamma", "cluster")]);
        context.JSInterop.Setup<DashboardNotices>("quasarSdk.request", call => Equals(call.Arguments[1], "notifications.current"))
            .SetResult(new([], false));
        NotificationPreferences? saved = null;
        context.JSInterop.Setup<bool>("quasarSdk.request", call =>
        {
            if (!Equals(call.Arguments[1], "notifications.preferences.save")) return false;
            saved = (NotificationPreferences)call.Arguments[2]!;
            return true;
        }).SetResult(true);

        var page = context.Render<NotificationPage>();
        Assert.DoesNotContain("Gamma", page.Markup);
        var alpha = page.Find("input[aria-label='Check interval in seconds for Alpha']");
        Assert.True(alpha.HasAttribute("disabled"));
        Assert.Equal("600", page.Find("input[aria-label='Check interval in seconds for Beta']").GetAttribute("value"));
        page.FindAll("label.quasar-check").Single(label => label.TextContent.Trim() == "Alpha").QuerySelector("input")!.Change(true);
        page.Find("input[aria-label='Check interval in seconds for Alpha']").Change("120");
        page.Find("input[aria-label='Check interval in seconds for Beta']").Change("1");
        page.FindAll("label.quasar-check").Single(label => label.TextContent.Trim() == "Beta").QuerySelector("input")!.Change(false);
        page.FindAll("button").Single(button => button.TextContent.Trim() == "Save preferences").Click();

        Assert.NotNull(saved?.WorkshopDependencies);
        Assert.Equal([new("alpha", true, 120), new("beta", false, 600)], saved.WorkshopDependencies);
    }

    private static QuasarModSelection Dependency(long id) => new() { WorkshopId = id, IsDependency = true };

    private static BrowserPushSubscription Subscription() => new("https://fcm.googleapis.com/fcm/send/workshop-test",
        Base64Url(new byte[] { 4 }.Concat(new byte[64]).ToArray()), Base64Url(new byte[16]));

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
