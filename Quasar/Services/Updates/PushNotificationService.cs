using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Magnetar.Protocol.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Quasar.Models;
using Quasar.Plugin.Abstractions.Notifications;
using Quasar.Services.Auth;
using Quasar.Services.Plugins;
using WebPush;

namespace Quasar.Services.Updates;


/// <summary>Stores browser subscriptions and delivers outstanding notices to each authorized viewer.</summary>
public sealed class PushNotificationService(
    IDataProtectionProvider protection, QuasarUpdateService updates, ClusterReleaseMonitor releases,
    ClusterCatalog clusters, QuasarRoleMapper roles, ILogger<PushNotificationService> logger,
    ClusterContentMonitor content, AgentRegistry agents, DedicatedServerSupervisor supervisor, QuasarUiPluginHubCatalogService uiPlugins, AnnouncementService announcements, HostedPanelService? hosted = null,
    IEnumerable<IQuasarNoticeSource>? noticeSources = null, WorkshopDependencyMonitor? workshop = null, ClusterRegionService? regions = null) : BackgroundService
{
    internal const int MaxAnnouncementReceiptsPerBrowser = 4096;
    internal const int MaxReceiptKeysPerBrowser = 8192;
    internal const int MaxReceiptKeys = 65536;
    internal const int MaxStateBytes = 8 * 1024 * 1024;
    private const string VapidSubject = "https://github.com/CometWorks/quasar";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IDataProtector _protector = protection.CreateProtector("Quasar.PushNotifications.v1");
    private readonly string _path = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "PushNotifications.json");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly WebPushClient _client = new();
    private PushState? _state;
    private readonly Func<UpdateNotice, CancellationToken, Task>? _sendOverride;
    private readonly Func<UpdateNotice[]>? _otherNoticesOverride;
    private bool _receiptStateReadOnly;
    private int _receiptWarningReported;

    internal PushNotificationService(IDataProtectionProvider protection, QuasarRoleMapper roles,
        AnnouncementService announcements, string path, Func<UpdateNotice, CancellationToken, Task> send,
        ILogger<PushNotificationService>? testLogger = null, Func<UpdateNotice[]>? otherNotices = null, HostedPanelService? hosted = null,
        IEnumerable<IQuasarNoticeSource>? noticeSources = null, WorkshopDependencyMonitor? workshop = null)
        : this(protection, null!, null!, null!, roles, testLogger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PushNotificationService>.Instance,
            null!, null!, null!, null!, announcements, hosted, noticeSources, workshop)
    {
        _path = path;
        _sendOverride = send;
        _otherNoticesOverride = otherNotices;
    }

    private readonly InstanceNotificationMonitor _instances = new();
    private readonly object _observationSync = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    public event Action? Changed;

    public async Task<NotificationPreferences> GetPreferencesAsync(ClaimsPrincipal user, CancellationToken token = default)
    {
        var identity = BrowserIdentity(user);
        await _gate.WaitAsync(token);
        try
        {
            var options = Preferences(await LoadAsync(token), identity.Provider, identity.Subject);
            return options with { WorkshopDependencies = options.WorkshopDependencies?.ToArray() };
        }
        finally { _gate.Release(); }
    }

    public async Task SavePreferencesAsync(ClaimsPrincipal user, NotificationPreferences preferences, CancellationToken token = default)
    {
        var identity = BrowserIdentity(user);
        var copy = preferences with { WorkshopDependencies = preferences.WorkshopDependencies?.ToArray() };
        copy.Validate();
        await _gate.WaitAsync(token);
        try
        {
            var state = await LoadAsync(token);
            var account = Account(state, identity.Provider, identity.Subject)
                ?? new AccountPreferences(identity.Provider, identity.Subject, new());
            var previous = account.Options.WorkshopDependencies;
            var versions = account.WorkshopVersions;
            if (copy.WorkshopDependencies is null || copy.WorkshopDependencies.SequenceEqual(previous ?? []))
                copy.WorkshopDependencies = previous;
            else
            {
                // Preserve timers for unchanged rows. Own each new watch so accounts never
                // share a timer, even if the caller reuses a preference object.
                var existing = (previous ?? []).ToHashSet();
                copy.WorkshopDependencies = copy.WorkshopDependencies.Select(watch =>
                    existing.TryGetValue(watch, out var unchanged) ? unchanged : watch with { }).ToArray();
                if (workshop is not null) versions = workshop.Prune(versions, copy);
            }
            var settings = (state.Preferences ?? []).Where(p => p.Provider != identity.Provider || p.Subject != identity.Subject)
                .Append(account with { Options = copy, WorkshopVersions = versions }).ToArray();
            await SaveAsync(state with { Preferences = settings }, token);
            lock (_observationSync)
            {
                _instances.Reset(identity.Provider, identity.Subject);
                if (supervisor is not null) ObserveInstances();
            }
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    internal async Task<bool> ReviewCompanionUpdatesAsync(ClaimsPrincipal user, string[] keys, CancellationToken token)
    {
        if (!user.IsInRole(QuasarRoles.Admin) || keys.Length == 0) return false;
        var identity = BrowserIdentity(user);
        await _gate.WaitAsync(token);
        try
        {
            var state = await LoadAsync(token);
            var account = Account(state, identity.Provider, identity.Subject)
                ?? new AccountPreferences(identity.Provider, identity.Subject, new());
            var current = InstalledCompanionNoticeKeys();
            var reviewed = (account.ReviewedCompanionUpdates ?? []).ToHashSet(StringComparer.Ordinal);
            if (!keys.Any(key => current.Contains(key) && !reviewed.Contains(key))) return false;

            reviewed.UnionWith(keys);
            reviewed.IntersectWith(current);
            var settings = (state.Preferences ?? []).Where(p => p.Provider != identity.Provider || p.Subject != identity.Subject)
                .Append(account with { ReviewedCompanionUpdates = reviewed.Order(StringComparer.Ordinal).ToArray() }).ToArray();
            await SaveAsync(state with { Preferences = settings }, token);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return true;
    }

    internal async Task<UpdateNotice[]> GetNoticesAsync(ClaimsPrincipal user, CancellationToken token = default)
    {
        if (!CanView(user)) return [];
        var identity = BrowserIdentity(user);
        PushState state;
        await _gate.WaitAsync(token);
        try { state = await LoadAsync(token); }
        catch (InvalidDataException) { return MergeAnnouncements([], announcements); }
        finally { _gate.Release(); }
        return await NoticesAsync(state, identity.Provider, identity.Subject, user, token);
    }

    internal bool IsCurrent(UpdateNotice notice) => announcements.IsCurrent(notice);

    internal static UpdateNotice[] MergeAnnouncements(IEnumerable<UpdateNotice> existing, AnnouncementService announcements) =>
        BySeverity(existing.Concat(announcements.GetNotices()));

    internal static UpdateNotice[] BySeverity(IEnumerable<UpdateNotice> notices) =>
        notices.OrderByDescending(n => n.Severity switch { "critical" => 2, "warning" => 1, _ => 0 }).ToArray();

    private async Task<UpdateNotice[]> NoticesAsync(PushState state, string provider, string subject, ClaimsPrincipal user,
        CancellationToken token)
    {
        var plugin = await PluginNoticesAsync(user, token);
        return Notices(state, provider, subject, user, plugin);
    }

    private UpdateNotice[] Notices(PushState state, string provider, string subject, ClaimsPrincipal user,
        IEnumerable<UpdateNotice> plugin)
    {
        var account = Account(state, provider, subject);
        var preferences = account?.Options ?? new();
        return MergeAnnouncements((_otherNoticesOverride?.Invoke() ?? _instances.GetNotices(provider, subject, user, DateTimeOffset.UtcNow)
            .Concat(preferences.Updates
                ? UpdateNotices.All(updates.GetSnapshot(), releases.GetSnapshot(), clusters.GetClusters(), user, content.GetSnapshot)
                : [])
            .Concat(preferences.UiPluginUpdates && user.IsInRole(QuasarRoles.Admin)
                ? UiPluginNotices(uiPlugins.GetEntries(), uiPlugins.GetInstallState, user, account?.ReviewedCompanionUpdates) : []))
            .Concat(workshop?.GetNotices(account, DateTimeOffset.UtcNow) ?? [])
            .Concat(hosted?.BillingNotices(provider, subject) ?? [])
            .Concat(plugin), announcements);
    }

    internal IEnumerable<UpdateNotice> UiPluginNotices(IEnumerable<QuasarUiPluginHubEntry> entries,
        Func<QuasarUiPluginHubEntry, QuasarUiPluginInstallState> installState, ClaimsPrincipal user,
        string[]? reviewed = null)
    {
        var runtime = new Lazy<(IReadOnlyList<DedicatedServerRuntimeSnapshot> Servers, IReadOnlyList<AgentRuntimeState> Agents)>(
            () => (supervisor.GetSnapshots(), agents.GetAgents()));
        return UpdateNotices.UiPlugins(entries, installState, user, (installed, notice) =>
            reviewed?.Contains(notice.Key, StringComparer.Ordinal) != true
            && UpdateNotices.HasPendingCompanionRestart(installed, runtime.Value.Servers, runtime.Value.Agents));
    }

    private HashSet<string> InstalledCompanionNoticeKeys() => uiPlugins.GetEntries()
        .Select(entry => UpdateNotices.CompanionRestart(entry, uiPlugins.GetInstallState(entry))?.Key)
        .OfType<string>().ToHashSet(StringComparer.Ordinal);

    private readonly IQuasarNoticeSource[] _noticeSources = noticeSources?.ToArray() ?? [];

    // UI plugin notices, such as an assistant proposal waiting for this admin. A failing source is skipped.
    internal async Task<IEnumerable<UpdateNotice>> PluginNoticesAsync(ClaimsPrincipal subscriber, CancellationToken token)
    {
        var notices = new List<UpdateNotice>();
        foreach (var source in _noticeSources)
        {
            try
            {
                notices.AddRange((await source.GetNoticesAsync(subscriber, token) ?? [])
                    .Where(n => n is { Key.Length: > 0 and <= 256, Title.Length: > 0 }
                        && !n.Key.StartsWith(AnnouncementService.KeyPrefix, StringComparison.Ordinal))
                    .Select(n => new UpdateNotice(n.Key, n.Title, n.Body ?? string.Empty,
                        n.Url is ['/', not '/', ..] or "/" ? n.Url : "/", n.Time,
                        n.Severity is "warning" or "critical" ? n.Severity : "info")));
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("A plugin notice source failed ({FailureType}).", error.GetType().Name);
            }
        }

        return notices.DistinctBy(n => n.Key, StringComparer.Ordinal);
    }

    internal static NotificationPreferences Preferences(PushState state, string provider, string subject) =>
        Account(state, provider, subject)?.Options ?? new();

    private static AccountPreferences? Account(PushState state, string provider, string subject) =>
        state.Preferences?.FirstOrDefault(p => p.Provider == provider && p.Subject == subject);

    private void ObserveInstances()
    {
        bool changed = false;
        lock (_observationSync)
        {
            var settings = Volatile.Read(ref _state)?.Preferences;
            if (settings is null || settings.Length == 0) return;
            var runtime = supervisor.GetSnapshots();
            var observations = agents.GetAgents();
            var definitions = clusters.GetClusters();
            var incidents = regions?.Incidents() ?? [];
            var now = DateTimeOffset.UtcNow;
            foreach (var account in settings)
                changed |= _instances.Observe(account.Provider, account.Subject, account.Options, runtime, observations, definitions, now, incidents);
        }
        if (changed) Changed?.Invoke();
    }

    public async Task<string> GetPublicKeyAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try { return (await LoadAsync(token)).PublicKey; }
        finally { _gate.Release(); }
    }

    public async Task<bool> IsRegisteredAsync(ClaimsPrincipal user, string endpoint, CancellationToken token = default)
    {
        var identity = BrowserIdentity(user);
        await _gate.WaitAsync(token);
        try { return (await LoadAsync(token)).Subscriptions.Any(item => item.Provider == identity.Provider
            && item.Subject == identity.Subject && item.Endpoint == endpoint); }
        finally { _gate.Release(); }
    }

    public async Task SubscribeAsync(ClaimsPrincipal user, BrowserPushSubscription subscription, CancellationToken token = default)
    {
        var identity = BrowserIdentity(user);
        Validate(subscription);
        await _gate.WaitAsync(token);
        try
        {
            var state = await LoadAsync(token);
            var next = state with { Subscriptions = RegisterSubscription(state.Subscriptions,
                identity.Provider, identity.Subject, subscription, null) };
            await SaveAsync(next, token);
        }
        finally { _gate.Release(); }
    }

    public async Task UnsubscribeAsync(ClaimsPrincipal user, string endpoint, CancellationToken token = default)
    {
        var identity = BrowserIdentity(user);
        await _gate.WaitAsync(token);
        try
        {
            var state = await LoadAsync(token);
            var remaining = RemoveSubscription(state.Subscriptions, identity.Provider, identity.Subject, endpoint);
            if (remaining.Count == state.Subscriptions.Count) return;
            await SaveAsync(state with { Subscriptions = remaining }, token);
        }
        finally { _gate.Release(); }
    }

    private void OnUiPluginsChanged() => Changed?.Invoke();

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RunPushAsync(stoppingToken), RunWorkshopAsync(stoppingToken));

    private async Task RunPushAsync(CancellationToken stoppingToken)
    {
        uiPlugins.Changed += OnUiPluginsChanged;
        if (hosted is not null) hosted.Changed += OnUiPluginsChanged;
        announcements.Changed += OnUiPluginsChanged;
        agents.Changed += ObserveInstances;
        supervisor.Changed += ObserveInstances;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // Load persisted preferences even when no browser currently has push enabled.
                    await _gate.WaitAsync(stoppingToken);
                    try { await LoadAsync(stoppingToken); }
                    finally { _gate.Release(); }
                    ObserveInstances();
                    await SendPendingAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (InvalidDataException) { } // Load/admission reports a bounded warning without exposing state.
                catch (Exception error) { logger.LogError("Browser push notification sweep failed ({FailureType}).", error.GetType().Name); }
                try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        finally
        {
            uiPlugins.Changed -= OnUiPluginsChanged;
            if (hosted is not null) hosted.Changed -= OnUiPluginsChanged;
            announcements.Changed -= OnUiPluginsChanged;
            agents.Changed -= ObserveInstances;
            supervisor.Changed -= ObserveInstances;
        }
    }

    private async Task RunWorkshopAsync(CancellationToken token)
    {
        if (workshop is null) return;
        using var timer = new PeriodicTimer(WorkshopDependencyMonitor.PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                try { await CheckWorkshopAsync(DateTimeOffset.UtcNow, token); }
                catch (InvalidDataException) { } // Push state already reports its own load or storage error.
                catch (Exception error) when (!token.IsCancellationRequested)
                { logger.LogWarning("Workshop dependency notification check failed ({FailureType}).", error.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task CheckWorkshopAsync(DateTimeOffset now, CancellationToken token)
    {
        if (workshop is null) return;
        PushState snapshot;
        await _gate.WaitAsync(token);
        try { snapshot = await LoadAsync(token); }
        finally { _gate.Release(); }

        var polls = await workshop.PollAsync((snapshot.Preferences ?? []).Where(account =>
            account.Options.WorkshopDependencies?.Any(watch => watch.Enabled) == true
            && SubscriberPrincipal(account.Provider, account.Subject) is { } user && CanView(user)), now, token);
        if (polls.Length == 0) return;

        bool changed = false;
        await _gate.WaitAsync(token);
        try
        {
            var current = await LoadAsync(token);
            var byAccount = polls.ToDictionary(poll => (poll.Account.Provider, poll.Account.Subject));
            var preferences = (current.Preferences ?? []).Select(account =>
            {
                if (!byAccount.TryGetValue((account.Provider, account.Subject), out var poll)
                    || !ReferenceEquals(account.Options.WorkshopDependencies, poll.Account.Options.WorkshopDependencies))
                    return account;

                var versions = WorkshopDependencyMonitor.Apply(account.WorkshopVersions, poll, now);
                if (ReferenceEquals(versions, account.WorkshopVersions)) return account;
                changed = true;
                return account with { WorkshopVersions = versions };
            }).ToArray();
            if (changed) await SaveAsync(current with { Preferences = preferences }, token);
        }
        finally { _gate.Release(); }
        if (changed) Changed?.Invoke();
    }

    internal async Task SendPendingAsync(CancellationToken token)
    {
        await _sendGate.WaitAsync(token);
        try { await SendPendingCoreAsync(token); }
        finally { _sendGate.Release(); }
    }

    private async Task SendPendingCoreAsync(CancellationToken token)
    {
        PushState state;
        await _gate.WaitAsync(token);
        try { state = await LoadAsync(token); }
        catch (InvalidDataException) { return; }
        finally { _gate.Release(); }
        var companionKeys = new Lazy<HashSet<string>>(() => uiPlugins is null ? [] : InstalledCompanionNoticeKeys());
        foreach (var item in state.Subscriptions)
        {
            token.ThrowIfCancellationRequested();
            var principal = SubscriberPrincipal(item.Provider, item.Subject);
            if (principal is null) continue;
            // Billing notices remain targeted to the payer even if their panel role was removed.
            // They reveal no card/invoice data and lead to Nebula's separately authenticated account page.
            var notices = CanView(principal) ? await NoticesAsync(state, item.Provider, item.Subject, principal, token)
                : hosted?.BillingNotices(item.Provider, item.Subject) ?? [];
            var current = item;
            // Announcement IDs stay deduplicated across withdrawal, consent changes and restarts.
            var workshopKeys = WorkshopDependencyMonitor.RecentNoticeKeys(Account(state, item.Provider, item.Subject), DateTimeOffset.UtcNow)
                .ToHashSet(StringComparer.Ordinal);
            string[] retained = RetainedKeys(current, notices, companionKeys, workshopKeys);
            if (!DeliveredKeys(current).SequenceEqual(retained))
                current = await UpdateSubscriptionAsync(current, null, false, token, retained);
            if (current is null) continue;
            int attempts = 0;
            foreach (var notice in PendingNotices(notices, current))
            {
                if (current is null || attempts >= 10) break;
                var expected = current;
                try
                {
                    Task Send(CancellationToken cancellation) => _sendOverride?.Invoke(notice, cancellation) ?? _client.SendNotificationAsync(
                        new PushSubscription(item.Endpoint, item.P256dh, item.Auth),
                        CreatePayload(notice),
                        new VapidDetails(VapidSubject, state.PublicKey, state.PrivateKey), cancellation);
                    if (notice.IsAnnouncement)
                    {
                        // At most one attempt per browser/ID. A crash after the durable reservation
                        // can miss a push; active feed state is independent and remains visible.
                        if (!announcements.IsCurrent(notice)) continue;
                        var reserved = await UpdateSubscriptionAsync(expected, notice.Key, remove: false, token);
                        if (reserved is null) continue; // Full announcement receipts must not starve ordinary notices.
                        current = reserved;
                        expected = current;
                        attempts++;
                        var sending = announcements.StartDelivery(notice, Send, token);
                        if (sending is not null) await sending;
                    }
                    else
                    {
                        attempts++;
                        await Send(token);
                        current = await UpdateSubscriptionAsync(expected, notice.Key, remove: false, token);
                    }
                    if (current is null) break;
                }
                catch (WebPushException error) when (error.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
                {
                    await UpdateSubscriptionAsync(expected, null, remove: true, token);
                    break;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) when (notice.IsAnnouncement) { }
                catch (Exception error) { logger.LogWarning("Could not send browser push notification ({FailureType}).", error.GetType().Name); }
            }
        }
    }

    private ClaimsPrincipal? SubscriberPrincipal(string provider, string subject) => provider switch
    {
        QuasarAuthSchemes.Steam => roles.CreateSteamPrincipal(subject),
        QuasarAuthSchemes.TrustedNetwork => roles.CreateTrustedNetworkPrincipal(),
        _ => null,
    };

    internal static string CreatePayload(UpdateNotice notice)
    {
        var body = notice.Body;
        // Keep worst-case JSON escaping below the browser push payload bound. Full text stays in the page.
        if (notice.IsAnnouncement && body.Length > 400)
        {
            int length = char.IsHighSurrogate(body[399]) ? 399 : 400;
            body = body[..length] + "…";
        }
        return JsonSerializer.Serialize(new
        {
            title = notice.IsAnnouncement ? $"{notice.Severity.ToUpperInvariant()}: {notice.Title}" : notice.Title,
            body,
            // External details require a human click in the central feed.
            url = notice.IsAnnouncement ? "/notifications" : notice.Url,
            tag = notice.Key,
        }, Json);
    }

    internal static string[] RetainedKeys(StoredSubscription item, IEnumerable<UpdateNotice> notices,
        Lazy<HashSet<string>>? companionKeys = null, HashSet<string>? workshopKeys = null) =>
        DeliveredKeys(item).Where(key => key.StartsWith(AnnouncementService.KeyPrefix, StringComparison.Ordinal)
            || key.StartsWith(UpdateNotices.CompanionRestartKeyPrefix, StringComparison.Ordinal)
                && companionKeys?.Value.Contains(key) == true
            || workshopKeys?.Contains(key) == true
            || notices.Any(notice => notice.Key == key)).ToArray();

    internal static string[] DeliveredKeys(StoredSubscription item) => (item.DeliveredNoticeKeys ?? [])
        .Concat(item.LastNoticeKey is null ? [] : [item.LastNoticeKey]).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    internal static UpdateNotice[] PendingNotices(IEnumerable<UpdateNotice> notices, StoredSubscription item)
    {
        var delivered = DeliveredKeys(item).ToHashSet(StringComparer.Ordinal);
        return notices.Where(n => !delivered.Contains(n.Key)).ToArray();
    }

    private static bool IsAnnouncementKey(string key) => key.StartsWith(AnnouncementService.KeyPrefix, StringComparison.Ordinal);

    internal static bool ReceiptStateWithinBounds(PushState state)
    {
        int total = 0;
        foreach (var item in state.Subscriptions)
        {
            if (item.LastNoticeKey is { Length: 0 } || item.DeliveredNoticeKeys?.Any(string.IsNullOrEmpty) == true) return false;
            var keys = DeliveredKeys(item);
            if (StoredReceiptCount(item) > MaxReceiptKeysPerBrowser || (total += StoredReceiptCount(item)) > MaxReceiptKeys
                || keys.Count(IsAnnouncementKey) > MaxAnnouncementReceiptsPerBrowser) return false;
            foreach (var key in keys)
                if (key.Length > 2048 || IsAnnouncementKey(key) && (key.Length != AnnouncementService.KeyPrefix.Length + 32
                    || !Guid.TryParseExact(key[AnnouncementService.KeyPrefix.Length..], "N", out _)
                    || key != key.ToLowerInvariant())) return false;
        }
        return true;
    }

    private static int StoredReceiptCount(StoredSubscription item) => (item.DeliveredNoticeKeys?.Length ?? 0)
        + (item.LastNoticeKey is not null && item.DeliveredNoticeKeys?.Contains(item.LastNoticeKey, StringComparer.Ordinal) != true ? 1 : 0);

    private void WarnReceiptPause()
    {
        if (Interlocked.Exchange(ref _receiptWarningReported, 1) == 0)
            logger.LogWarning("Browser announcement push paused: receipt state is full, invalid or unavailable. Existing IDs are retained; check push state storage or remove the affected subscription.");
    }

    internal static List<StoredSubscription> RegisterSubscription(List<StoredSubscription> existing,
        string provider, string subject, BrowserPushSubscription subscription, string? noticeKey)
    {
        var previous = existing.FirstOrDefault(item => item.Endpoint == subscription.Endpoint);
        if (existing.Count(item => item.Provider == provider && item.Subject == subject) >= 16
            && (previous is null || previous.Provider != provider || previous.Subject != subject))
            throw new InvalidOperationException("This account already has 16 push subscriptions. Disable one from its browser first.");

        var stored = new StoredSubscription(provider, subject, subscription.Endpoint, subscription.P256dh,
            subscription.Auth, previous?.Provider == provider && previous.Subject == subject
                ? previous.LastNoticeKey : noticeKey,
            previous?.Provider == provider && previous.Subject == subject ? previous.DeliveredNoticeKeys : null);
        return existing.Where(item => item.Endpoint != subscription.Endpoint).Append(stored).ToList();
    }

    internal static List<StoredSubscription> RemoveSubscription(List<StoredSubscription> existing,
        string provider, string subject, string endpoint) =>
        existing.Where(item => item.Endpoint != endpoint || item.Provider != provider || item.Subject != subject).ToList();

    private async Task<StoredSubscription?> UpdateSubscriptionAsync(StoredSubscription expected, string? key,
        bool remove, CancellationToken token, string[]? retained = null)
    {
        await _gate.WaitAsync(token);
        try
        {
            var state = await LoadAsync(token);
            var current = state.Subscriptions.FirstOrDefault(item => item.Endpoint == expected.Endpoint);
            if (current != expected) return null;
            bool announcement = key is not null && IsAnnouncementKey(key);
            if (announcement && (_receiptStateReadOnly
                || DeliveredKeys(expected).Count(IsAnnouncementKey) >= MaxAnnouncementReceiptsPerBrowser
                || StoredReceiptCount(expected) >= MaxReceiptKeysPerBrowser
                || state.Subscriptions.Sum(StoredReceiptCount) >= MaxReceiptKeys))
            {
                WarnReceiptPause(); return null;
            }
            var updated = remove ? null : expected with { LastNoticeKey = key,
                DeliveredNoticeKeys = retained ?? DeliveredKeys(expected).Concat(key is null ? [] : new[] { key }).Distinct().ToArray() };
            var next = state with { Subscriptions = state.Subscriptions.Select(item => item == expected
                ? updated : item).OfType<StoredSubscription>().ToList() };
            if (_receiptStateReadOnly && !announcement && !remove)
            {
                // Readable legacy receipt damage must not disable ordinary pushes. Keep their
                // session receipts in memory; never rewrite the invalid durable history.
                if (!RememberSessionReceipts(next)) return null;
            }
            else if (announcement)
            {
                try
                {
                    if (!await TrySaveAsync(next, token))
                    { _receiptStateReadOnly = true; WarnReceiptPause(); return null; }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { WarnReceiptPause(); return null; }
            }
            else if (!await TrySaveAsync(next, token))
            {
                WarnReceiptPause();
                if (!RememberSessionReceipts(next)) return null;
            }
            return updated;
        }
        finally { _gate.Release(); }
    }

    private bool RememberSessionReceipts(PushState state)
    {
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(state, Json)) > MaxStateBytes) return false;
        _state = state;
        _receiptStateReadOnly = true;
        return true;
    }

    private async Task<PushState> LoadAsync(CancellationToken token)
    {
        if (_state is not null) return _state;
        try
        {
            if (File.Exists(_path))
            {
                await using var file = File.OpenRead(_path);
                if (file.Length > MaxStateBytes) throw new InvalidDataException("Push state exceeds limit.");
                using var bytes = new MemoryStream();
                byte[] buffer = new byte[8192]; int read;
                while ((read = await file.ReadAsync(buffer, token)) > 0)
                {
                    if (bytes.Length + read > MaxStateBytes) throw new InvalidDataException("Push state exceeds limit.");
                    bytes.Write(buffer, 0, read);
                }
                var json = _protector.Unprotect(Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length));
                if (Encoding.UTF8.GetByteCount(json) > MaxStateBytes) throw new InvalidDataException("Push JSON exceeds limit.");
                var loaded = JsonSerializer.Deserialize<PushState>(json, Json)
                    ?? throw new InvalidDataException("Push notification state is empty.");
                if (string.IsNullOrWhiteSpace(loaded.PublicKey) || string.IsNullOrWhiteSpace(loaded.PrivateKey)
                    || loaded.Subscriptions is null || loaded.Subscriptions.Any(item => item is null
                        || string.IsNullOrWhiteSpace(item.Provider) || string.IsNullOrWhiteSpace(item.Subject)
                        || string.IsNullOrWhiteSpace(item.Endpoint) || item.P256dh is null || item.Auth is null))
                    throw new InvalidDataException("Push notification state is incomplete.");
                foreach (var account in loaded.Preferences ?? [])
                {
                    if (account?.Options is null) throw new InvalidDataException("Push preferences are incomplete.");
                    account.Options.Validate();
                }
                _receiptStateReadOnly = !ReceiptStateWithinBounds(loaded);
                if (_receiptStateReadOnly) WarnReceiptPause();
                _state = loaded;
                return loaded;
            }
            var keys = VapidHelper.GenerateVapidKeys();
            var state = new PushState(keys.PublicKey, keys.PrivateKey, []);
            await SaveAsync(state, token);
            return state;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or CryptographicException or InvalidDataException)
        {
            // Never replace unreadable state with fresh subscriptions or lost delivery history.
            WarnReceiptPause();
            throw new InvalidDataException("Browser push state is unavailable; existing state was preserved.");
        }
    }

    private async Task SaveAsync(PushState state, CancellationToken token)
    {
        if (!await TrySaveAsync(state, token))
        {
            WarnReceiptPause();
            throw new InvalidDataException("Browser push state exceeds its receipt or byte limits; existing state was preserved.");
        }
    }

    private async Task<bool> TrySaveAsync(PushState state, CancellationToken token)
    {
        if (!ReceiptStateWithinBounds(state)) return false;
        var json = JsonSerializer.Serialize(state, Json);
        if (Encoding.UTF8.GetByteCount(json) > MaxStateBytes) return false;
        var encrypted = _protector.Protect(json);
        if (Encoding.UTF8.GetByteCount(encrypted) > MaxStateBytes) return false;
        await AtomicFileWriter.WritePrivateTextAsync(_path, encrypted, token);
        _state = state;
        _receiptStateReadOnly = false;
        return true;
    }

    private static (string Provider, string Subject) BrowserIdentity(ClaimsPrincipal user)
    {
        if (!CanView(user)) throw new UnauthorizedAccessException("Sign in with a viewer account to enable push notifications.");
        string? provider = user.FindFirst(QuasarClaimTypes.Provider)?.Value;
        string? subject = provider switch
        {
            QuasarAuthSchemes.Steam => user.FindFirst(QuasarClaimTypes.SteamId)?.Value,
            QuasarAuthSchemes.TrustedNetwork => QuasarAuthSchemes.TrustedNetwork,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(subject) ? throw new UnauthorizedAccessException("Browser push requires a user session.")
            : (provider!, subject);
    }

    private static bool CanView(ClaimsPrincipal user) => user.Identity?.IsAuthenticated == true
        && (user.IsInRole(QuasarRoles.Viewer) || user.IsInRole(QuasarRoles.Editor) || user.IsInRole(QuasarRoles.Admin));

    internal static void Validate(BrowserPushSubscription subscription)
    {
        if (subscription is null || subscription.Endpoint?.Length is < 1 or > 2048
            || !Uri.TryCreate(subscription.Endpoint, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.Port != 443 || !string.IsNullOrEmpty(endpoint.UserInfo)
            || !AllowedPushHost(endpoint.Host) || DecodeKey(subscription.P256dh) is not { Length: 65 } publicKey
            || publicKey[0] != 4
            || DecodeKey(subscription.Auth)?.Length != 16)
            throw new InvalidDataException("Browser returned an invalid push subscription.");
    }

    private static bool AllowedPushHost(string host) => host is "fcm.googleapis.com" or "updates.push.services.mozilla.com"
        or "push.services.mozilla.com" or "web.push.apple.com"
        || host.EndsWith(".notify.windows.com", StringComparison.OrdinalIgnoreCase);

    private static byte[]? DecodeKey(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return null;
        try { return Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/')
            + new string('=', (4 - value.Length % 4) % 4)); }
        catch (FormatException) { return null; }
    }

    internal sealed record PushState(string PublicKey, string PrivateKey, List<StoredSubscription> Subscriptions,
        AccountPreferences[]? Preferences = null);
    internal sealed record AccountPreferences(string Provider, string Subject, NotificationPreferences Options,
        string[]? ReviewedCompanionUpdates = null, Dictionary<long, WorkshopDependencyMonitor.Version>? WorkshopVersions = null);
    internal sealed record StoredSubscription(string Provider, string Subject, string Endpoint, string P256dh, string Auth,
        string? LastNoticeKey, string[]? DeliveredNoticeKeys = null);
}
