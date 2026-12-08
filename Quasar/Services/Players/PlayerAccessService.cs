using System.Globalization;
using System.Text.Json;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;
using Quasar.Models;
using SimpleDiscordNet.Context;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Services.Players;

public sealed record PlayerAccessTarget(string Key, string Name);
public sealed record PlayerAccessDecision(PlayerAccessGrant Grant, string Reason);

public sealed class PlayerAccessService(PlayerAccessCatalog catalog, QuasarPlayerLinks links,
    DiscordPlayerRoles discord, DedicatedServerCatalog servers, ClusterCatalog clusters)
{
    public IReadOnlyList<PlayerAccessTarget> Targets() => servers.GetServers()
        .Select(s => new PlayerAccessTarget("server:" + s.UniqueName, s.DisplayName))
        .Concat(clusters.GetClusters().Select(c => new PlayerAccessTarget("cluster:" + c.UniqueName, c.DisplayName)))
        .OrderBy(t => t.Name).ToArray();

    public async Task<PlayerAccessDecision> EvaluateAsync(PlayerAccessPolicy policy, string steamId, CancellationToken token)
    {
        bool explicitlyAllowed = policy.AllowedSteamIds.Contains(steamId, StringComparer.Ordinal);
        PlayerAccessDecision Fallback(PlayerAccessDecision denied) => !explicitlyAllowed ? denied
            : new(new() { SteamId = ulong.Parse(steamId, CultureInfo.InvariantCulture), Allowed = true,
                Confirmed = true, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2) }, "Explicit Steam allowlist");
        var link = links.FindBySteamId(steamId);
        if (link is null) return Fallback(Denied(steamId, "Link Steam and Discord to authorize access."));
        var membership = await discord.GetAsync(policy.GuildId, ulong.Parse(link.DiscordUserId, CultureInfo.InvariantCulture), token);
        var guild = DiscordContext.GetGuild(policy.GuildId);
        var decision = Resolve(policy, steamId, membership, catalog.IsAuthorized(policy.Target, link.AuthenticationId!),
            id => guild?.Roles?.FirstOrDefault(r => r.Id == id)?.Name, guild?.Name);
        return decision.Grant.Allowed ? decision : Fallback(decision);
    }

    /// <summary>Linked and admitted by Discord, but the player has not yet authorized this server.</summary>
    internal const string NotAuthorizedReason = "Review the instructions and authorize this server.";

    /// <param name="roleName">Looks up a Discord role's name, so a denied player is told which role to get.</param>
    /// <param name="guildName">The Discord server's name, when known.</param>
    internal static PlayerAccessDecision Resolve(PlayerAccessPolicy policy, string steamId, DiscordPlayerMembership membership, bool authorized,
        Func<ulong, string?>? roleName = null, string? guildName = null)
    {
        if (!membership.Known || membership.ExpiresAt <= DateTimeOffset.UtcNow)
            return Denied(steamId, "Discord membership could not be verified. Try again shortly.", false);
        if (MembershipBlocker(policy, membership, roleName, guildName) is { } blocked)
            return Denied(steamId, blocked);
        if (!authorized)
            return Denied(steamId, NotAuthorizedReason);
        return new(new()
        {
            SteamId = ulong.Parse(steamId, CultureInfo.InvariantCulture), Allowed = true, Confirmed = true,
            Priority = policy.PriorityRoles.Intersect(membership.Roles).Any(),
            Promotion = policy.Promotions.Where(p => membership.Roles.Contains(p.RoleId)).Select(p => p.Level).DefaultIfEmpty(0).Max(),
            ExpiresAt = membership.ExpiresAt,
        }, "Authorized");
    }

    /// <summary>Why Discord definitely keeps this member out of the policy: not in the guild, or without a required
    /// role. Null when the member qualifies or the membership is not known, which is never treated as a denial here.</summary>
    internal static string? MembershipBlocker(PlayerAccessPolicy policy, DiscordPlayerMembership membership,
        Func<ulong, string?>? roleName = null, string? guildName = null)
    {
        if (!membership.Known || membership.ExpiresAt <= DateTimeOffset.UtcNow) return null;
        if (!membership.Member)
            return string.IsNullOrWhiteSpace(guildName) ? "Join the server's Discord guild." : $"Join the {guildName} Discord server.";
        return HasAccessRole(policy, membership.Roles) ? null : MissingRoleReason(policy.RequiredRoles, roleName, guildName);
    }

    /// <summary>True when no role is required, or the member has a required role. Priority and promotion roles
    /// grant access too, since they rank above the roles that only admit a player.</summary>
    internal static bool HasAccessRole(PlayerAccessPolicy policy, IEnumerable<ulong> roles) =>
        policy.RequiredRoles.Count == 0
        || policy.RequiredRoles.Concat(policy.PriorityRoles).Concat(policy.Promotions.Select(p => p.RoleId)).Intersect(roles).Any();

    /// <summary><see cref="MembershipBlocker"/> for a Discord user, checked before they are sent to verify accounts.</summary>
    internal async Task<string?> DiscordBlockerAsync(PlayerAccessPolicy policy, ulong discordUser, CancellationToken token)
    {
        var membership = await discord.GetAsync(policy.GuildId, discordUser, token);
        var guild = DiscordContext.GetGuild(policy.GuildId);
        return MembershipBlocker(policy, membership, id => guild?.Roles?.FirstOrDefault(r => r.Id == id)?.Name, guild?.Name);
    }

    internal static string MissingRoleReason(IEnumerable<ulong> required, Func<ulong, string?>? roleName, string? guildName)
    {
        var names = required.Select(id => roleName?.Invoke(id)).Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal).Select(name => $"\"{name}\"").ToArray();
        var discord = string.IsNullOrWhiteSpace(guildName) ? "the server's Discord" : $"the {guildName} Discord";
        return names.Length switch
        {
            0 => "Your Discord account does not have a required access role.",
            1 => $"Your Discord account needs the {names[0]} role in {discord}.",
            _ => $"Your Discord account needs one of these roles in {discord}: {string.Join(", ", names)}.",
        };
    }

    internal async Task AuthorizeAsync(PlayerAccessPolicy policy, QuasarPlayerLink link, CancellationToken token)
    {
        var member = await discord.GetAsync(policy.GuildId, ulong.Parse(link.DiscordUserId, CultureInfo.InvariantCulture), token);
        if (!member.Known || !member.Member || !HasAccessRole(policy, member.Roles))
            throw new InvalidOperationException("Discord membership and required access roles must be verified first.");
        await catalog.AuthorizeAsync(policy, link.AuthenticationId!, token);
    }

    /// <param name="reasons">When given, receives each listed player's decision reason.</param>
    internal async Task<PlayerAccessSnapshot> BuildAsync(PlayerAccessPolicy policy, long revision, CancellationToken token,
        IDictionary<ulong, string>? reasons = null)
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new PlayerAccessSnapshot
        {
            Target = policy.Target, Revision = revision, IssuedAt = now, ExpiresAt = now.AddMinutes(2),
            Enabled = policy.Enabled, Whitelist = policy.Enabled,
            // Cluster grace belongs to the Gateway; a standalone Agent admits joining players for this long to authorize.
            KickDelaySeconds = policy.Enabled && policy.Target.StartsWith("server:", StringComparison.Ordinal)
                ? Math.Clamp(policy.KickDelaySeconds, 0, Admin.PlayerAccessPolicy.MaxKickDelaySeconds) : 0,
        };
        if (!policy.Enabled) return snapshot;
        foreach (var steamId in links.GetLinks().Where(l => l.Authenticated).Select(l => l.SteamId)
            .Concat(policy.AllowedSteamIds).Distinct(StringComparer.Ordinal))
        {
            var decision = await EvaluateAsync(policy, steamId, token);
            snapshot.Players.Add(decision.Grant);
            if (reasons is not null) reasons[decision.Grant.SteamId] = decision.Reason;
        }
        return snapshot;
    }

    internal static PlayerAccessDecision Denied(string steamId, string reason, bool confirmed = true) => new(new()
    {
        SteamId = ulong.Parse(steamId, CultureInfo.InvariantCulture), Confirmed = confirmed,
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2),
    }, reason);
}

/// <summary>Pushes expiring decisions even when no administrator has a browser open, and at once when a link, the
/// settings or a member's Discord roles change.</summary>
public sealed class PlayerAccessWorker(PlayerAccessService access, PlayerAccessCatalog catalog, AgentRegistry agents,
    ClusterCatalog clusters, ClusterGatewayClient gateway, ClusterHostClient hosts, ILogger<PlayerAccessWorker> logger,
    DiscordPlayerRoles? roles = null, QuasarPlayerLinks? links = null, IServiceProvider? services = null) : BackgroundService
{
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(5);
    private readonly Dictionary<string, string> status = new(StringComparer.Ordinal);
    private readonly object sync = new();
    private readonly Dictionary<string, Delivery> delivered = new(StringComparer.Ordinal);
    // Online players already told how to authorize, per target, until they leave or are authorized.
    private readonly Dictionary<string, HashSet<ulong>> instructed = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim wake = new(0, 1);
    public string Status(string target) { lock (sync) return status.GetValueOrDefault(target, "Waiting for the enforcement connection."); }

    /// <summary>Runs the next refresh now instead of at the next interval.</summary>
    public void Wake()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        if (roles is not null) roles.Changed += Wake;
        if (links is not null) links.Changed += Wake;
        catalog.Changed += Wake;
        try
        {
            do
            {
                foreach (var target in access.Targets())
                {
                    try
                    {
                        // Missing state is not authorization to open a previously enabled runtime whitelist.
                        var settings = catalog.GetSettings();
                        var policy = settings.Policies.SingleOrDefault(p => p.Target == target.Key);
                        if (policy is null) continue;
                        var reasons = new Dictionary<ulong, string>();
                        var snapshot = await access.BuildAsync(policy, settings.Revision, token, reasons);
                        Instruct(target, policy, snapshot, reasons, token);
                        if (snapshot.Enabled && agents.GetAgents().Any(a => a.IsConnected
                            && (a.IsCluster ? "cluster:" + a.ClusterId : "server:" + a.UniqueNameKey) == target.Key
                            && a.Snapshot?.Plugins.Any(IsLegacyAuthentication) == true))
                            throw new InvalidOperationException("Remove the separate GameServerAuth plugin before enabling built-in player access.");
                        var fingerprint = JsonSerializer.Serialize(new
                        {
                            snapshot.Revision, snapshot.Enabled, snapshot.Whitelist, snapshot.KickDelaySeconds,
                            Players = snapshot.Players.Select(p => new { p.SteamId, p.Allowed, p.Confirmed, p.Priority, p.Promotion }),
                        });
                        if (target.Key.StartsWith("cluster:", StringComparison.Ordinal))
                        {
                            if (!NeedsDelivery(snapshot, fingerprint, "gateway")) continue;
                            var cluster = clusters.GetClusters().Single(c => "cluster:" + c.UniqueName == target.Key);
                            await ApplyClusterAsync(cluster, snapshot, policy.KickDelaySeconds, token);
                            delivered[target.Key] = new(fingerprint, DateTimeOffset.UtcNow, "gateway");
                        }
                        else
                        {
                            var current = agents.GetAgents().SingleOrDefault(a => !a.IsCluster && a.IsConnected && "server:" + a.UniqueNameKey == target.Key);
                            if (current is null) { Set(target.Key, "Server is not connected."); continue; }
                            if (current.Hello?.PlayerAccessVersion != PlayerAccessSnapshot.ProtocolVersion)
                            { Set(target.Key, "Restart the server to load the Agent with player access support."); continue; }
                            if (!NeedsDelivery(snapshot, fingerprint, current.ConnectionId)) continue;
                            var result = await agents.SendCommandAndWaitAsync(new()
                            {
                                AgentId = current.AgentId, ServerId = current.ServerKey, UniqueName = current.UniqueNameKey,
                                CommandType = ServerCommandType.UpdatePlayerAccess, Payload = JsonSerializer.Serialize(snapshot),
                            }, TimeSpan.FromSeconds(5), token);
                            if (!result.Success) throw new InvalidOperationException(result.Message);
                            delivered[target.Key] = new(fingerprint, DateTimeOffset.UtcNow, current.ConnectionId);
                            Set(target.Key, AppliedStatus(snapshot, "Player access policy applied."));
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        var message = "Enforcement update failed: " + error.Message;
                        if (Status(target.Key) != message) logger.LogWarning("Player access update failed for {Target}: {Reason}", target.Key, error.Message);
                        Set(target.Key, message);
                    }
                }
                // A burst of member events or a settings save becomes one refresh.
                if (await wake.WaitAsync(Refresh, token))
                    await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            } while (!token.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (roles is not null) roles.Changed -= Wake;
            if (links is not null) links.Changed -= Wake;
            catalog.Changed -= Wake;
        }
    }

    /// <summary>Whispers how to authorize to each online player the policy does not admit, once per visit.</summary>
    private void Instruct(PlayerAccessTarget target, PlayerAccessPolicy policy, PlayerAccessSnapshot snapshot,
        IReadOnlyDictionary<ulong, string> reasons, CancellationToken token)
    {
        var chat = services?.GetService<QuasarChatCommands>();
        var cluster = target.Key.StartsWith("cluster:", StringComparison.Ordinal);
        var sources = agents.GetAgents().Where(a => a.IsConnected && a.Snapshot is not null
            && (cluster ? a.IsCluster && "cluster:" + a.ClusterId == target.Key : !a.IsCluster && "server:" + a.UniqueNameKey == target.Key)).ToArray();
        var source = cluster ? sources.FirstOrDefault(a => a.Snapshot!.ClusterChatReady) : sources.FirstOrDefault();
        lock (sync)
        {
            if (!snapshot.Enabled || chat is null || source is null) { instructed.Remove(target.Key); return; }
            var grants = snapshot.Players.ToDictionary(p => p.SteamId);
            // An unconfirmed decision (Discord unavailable) is not a reason to tell an admitted player to authorize.
            var waiting = sources.SelectMany(a => a.Snapshot!.Players).Where(p => p.SteamId > 0).Select(p => (ulong)p.SteamId)
                .Where(id => !grants.TryGetValue(id, out var grant) || !grant.Allowed && grant.Confirmed).ToHashSet();
            var told = instructed.TryGetValue(target.Key, out var previous) ? previous : [];
            told.IntersectWith(waiting);
            instructed[target.Key] = told;
            foreach (var steamId in waiting.Where(told.Add))
            {
                var reason = reasons.GetValueOrDefault(steamId);
                var text = JoinInstructions(target.Name, cluster ? 0 : snapshot.KickDelaySeconds,
                    reason == PlayerAccessService.NotAuthorizedReason ? null : reason);
                _ = Task.Run(async () =>
                {
                    try { await chat.WhisperAsync(source, (long)steamId, text, token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (Exception error)
                    {
                        // Try again on a later refresh, for example once the player has finished loading.
                        lock (sync) instructed.GetValueOrDefault(target.Key)?.Remove(steamId);
                        logger.LogDebug(error, "Could not send authorization instructions to {SteamId} on {Target}", steamId, target.Key);
                    }
                }, CancellationToken.None);
            }
        }
    }

    internal static string JoinInstructions(string server, int kickDelaySeconds, string? reason)
    {
        var text = reason is null
            ? $"{server} requires Steam and Discord authorization. Type !authorize to sign in."
            : $"{server} has not authorized you yet: {reason} Type !authorize once that is fixed.";
        return kickDelaySeconds > 0 ? $"{text} You will be disconnected in {kickDelaySeconds} seconds unless you are authorized." : text;
    }

    private async Task ApplyClusterAsync(ClusterDefinition cluster, PlayerAccessSnapshot snapshot, int kickDelaySeconds, CancellationToken token)
    {
        if (!snapshot.Enabled && !catalog.GetSettings().Policies.Any(p => p.Target == snapshot.Target)) return;
        var capabilities = (await gateway.GetCapabilitiesAsync(cluster, token)).Data;
        if (!capabilities.Operations.Contains("PUT /admin/v1/players/access", StringComparer.Ordinal))
            throw new InvalidOperationException("Update the cluster package to one supporting player access policies.");
        await clusters.WithLifecycleAsync(cluster.UniqueName, async current =>
        {
            await hosts.SyncPlayerAccessIntentAsync(current, token);
            return true;
        }, token);
        await gateway.SetPlayerAccessAsync(cluster, new Admin.PlayerAccessPolicy(
            snapshot.Version, snapshot.Target, snapshot.Revision, snapshot.IssuedAt, snapshot.ExpiresAt,
            snapshot.Enabled, snapshot.Whitelist, snapshot.Players.Select(p =>
                new Admin.PlayerAccessGrant(p.SteamId, p.Allowed, p.Confirmed, p.Priority, p.Promotion, p.ExpiresAt)).ToArray(),
            kickDelaySeconds), token);
        var status = snapshot.Whitelist && capabilities.Features?.GetValueOrDefault("playerAccessGrace") != "v1"
            ? "Cluster player access policy applied. Update the Gateway to use the lobby and access kick delay."
            : snapshot.Whitelist && capabilities.Features?.GetValueOrDefault("playerAccessLobby") != "v1"
                ? "Cluster player access policy applied. Update the Gateway and game nodes to admit lobby guests."
                : AppliedStatus(snapshot, "Cluster player access policy applied.");
        Set(snapshot.Target, status);
    }

    private void Set(string target, string value) { lock (sync) status[target] = value; }
    private bool NeedsDelivery(PlayerAccessSnapshot policy, string fingerprint, string peer) =>
        !delivered.TryGetValue(policy.Target, out var previous) || previous.Fingerprint != fingerprint || previous.Peer != peer
        || policy.Enabled && previous.At <= DateTimeOffset.UtcNow.AddSeconds(-30);
    private sealed record Delivery(string Fingerprint, DateTimeOffset At, string Peer);
    private static string AppliedStatus(PlayerAccessSnapshot snapshot, string success) =>
        snapshot.Enabled ? success : "Player access disabled.";
    internal static bool IsLegacyAuthentication(PluginRuntimeInfo plugin) => plugin.IsLoaded
        && (string.Equals(plugin.PluginId, "EC39AAEF-E46A-4291-A511-91ECE969D1D7", StringComparison.OrdinalIgnoreCase)
            || plugin.DisplayName.Contains("GameServerAuth", StringComparison.OrdinalIgnoreCase));
}
