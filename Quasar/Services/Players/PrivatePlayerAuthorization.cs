using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Quasar.Services.Auth;
using Quasar.Services.Discord;
using SimpleDiscordNet.Context;

namespace Quasar.Services.Players;

internal sealed class PrivatePlayerAuthorization(SharedAccountVerification verification, PlayerAccessCatalog catalog,
    PlayerAccessService access, QuasarPlayerLinks links, DiscordOptionsCatalog discord)
{
    private readonly ConcurrentDictionary<string, byte> pendingPlayers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim pendingLimit = new(32);

    /// <summary>A server or cluster that /authorize covers, with the access policy that binds it to the guild.</summary>
    internal sealed record Grant(PlayerAccessPolicy Policy, PlayerAccessTarget Target);

    /// <summary>Discord's /authorize: the Discord account is known, Steam is proved in the browser. Without
    /// <paramref name="server"/> it covers every server and cluster whose enabled policy is bound to the guild the
    /// command ran in, skipping those the player already authorized and those whose Discord roles they lack, all
    /// with one browser verification. <paramref name="server"/> narrows it to one target by identifier or name.</summary>
    /// <param name="sendLink">Receives the verification link and the names of the targets it will authorize.</param>
    internal async Task<string> AuthorizeAsync(ulong guild, string guildName, ulong player, string? server,
        Func<Uri, IReadOnlyList<string>, Task> sendLink, CancellationToken token)
    {
        if (!IsConfiguredGuild(guild)) return "The Quasar bot is not configured for this Discord server.";
        var (grants, refusal) = Select(catalog.GetSettings().Policies, access.Targets(), guild, server);
        if (refusal is not null) return refusal;

        var discordId = player.ToString(CultureInfo.InvariantCulture);
        var existing = links.FindByDiscordUser(discordId);
        var authorized = grants.Where(g => existing is not null && catalog.IsAuthorized(g.Target.Key, existing.AuthenticationId!)).ToArray();
        var already = authorized.Select(g => g.Target.Name).ToArray();
        var denied = new List<string>();
        var pending = new List<Grant>();
        foreach (var grant in grants.Except(authorized))
        {
            // Only a definite answer from Discord skips a target. An unknown membership still lets the player link.
            if (await access.DiscordBlockerAsync(grant.Policy, player, token) is { } blocked)
                denied.Add($"{grant.Target.Name}: {blocked}");
            else
                pending.Add(grant);
        }
        if (pending.Count == 0) return Summary([], already, denied);

        var names = pending.Select(g => g.Target.Name).ToArray();
        if (CombinedInstructions(pending) is not { } instructions)
            return "These servers' instructions are too long to review together. Run /authorize again and choose a server.";
        return await VerifyAsync(pending, Destination(guildName, names), instructions, steamId: null, discordId, "/authorize",
            url => sendLink(url, names), async (link, current) =>
            {
                var granted = new List<string>();
                foreach (var stale in pending.Where(g => current.All(c => c.Target.Key != g.Target.Key)))
                    denied.Add($"{stale.Target.Name}: Player authorization settings changed.");
                foreach (var grant in current)
                {
                    try
                    {
                        await access.AuthorizeAsync(grant.Policy, link, token);
                        granted.Add(grant.Target.Name);
                    }
                    catch (InvalidOperationException)
                    {
                        var reason = (await access.EvaluateAsync(grant.Policy, link.SteamId, CancellationToken.None)).Reason;
                        denied.Add($"{grant.Target.Name}: {reason}");
                    }
                }
                return Summary(granted, already, denied);
            }, token);
    }

    /// <summary>The targets /authorize covers in <paramref name="guild"/>, or why there are none. Every enabled policy
    /// bound to the guild counts, so the player needn't name one; a named target must be one of them. A name shared by
    /// several targets is ambiguous and needs the server: or cluster: identifier.</summary>
    internal static (Grant[] Grants, string? Refusal) Select(IEnumerable<PlayerAccessPolicy> policies,
        IEnumerable<PlayerAccessTarget> targets, ulong guild, string? server)
    {
        var bound = policies.Where(p => p.Enabled && p.GuildId == guild)
            .ToDictionary(p => p.Target, StringComparer.OrdinalIgnoreCase);
        var grants = targets.Where(t => bound.ContainsKey(t.Key)).Select(t => new Grant(bound[t.Key], t)).ToArray();
        if (string.IsNullOrWhiteSpace(server))
            return grants.Length != 0 ? (grants, null)
                : ([], "Player authorization is not enabled for any server or cluster in this Discord server.");

        server = server.Trim();
        var match = grants.FirstOrDefault(g => string.Equals(g.Target.Key, server, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            var named = grants.Where(g => string.Equals(g.Target.Name, server, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (named.Length > 1) return ([], "More than one enabled server has that name. Enter its server: or cluster: identifier.");
            match = named.FirstOrDefault();
        }
        return match is null ? ([], "Player authorization is not enabled for that server or cluster.") : ([match], null);
    }

    /// <summary>Autocomplete for /authorize's server option: the guild's targets whose name or identifier contains
    /// what was typed. A name shared by several targets shows its identifier.</summary>
    internal IEnumerable<(string Name, string Value)> Suggest(ulong guild, string typed) => !IsConfiguredGuild(guild) ? []
        : Suggestions(Select(catalog.GetSettings().Policies, access.Targets(), guild, null).Grants, typed);

    internal static IEnumerable<(string Name, string Value)> Suggestions(IReadOnlyList<Grant> grants, string typed)
    {
        typed = typed.Trim();
        var shared = grants.GroupBy(g => g.Target.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Discord allows 25 choices with names and values of at most 100 characters.
        return grants.Where(g => g.Target.Key.Length <= 100 && (g.Target.Name.Contains(typed, StringComparison.OrdinalIgnoreCase)
                || g.Target.Key.Contains(typed, StringComparison.OrdinalIgnoreCase)))
            .Select(g => (Truncate(shared.Contains(g.Target.Name) ? $"{g.Target.Name} ({g.Target.Key})" : g.Target.Name, 100), g.Target.Key))
            .Take(25);
    }

    /// <summary>What the player reviews in the browser. One text shared by every target is shown once; otherwise each
    /// is headed by the targets it belongs to. Null when the result exceeds what the shared service accepts.</summary>
    internal static string? CombinedInstructions(IReadOnlyList<Grant> grants)
    {
        var texts = grants.Where(g => g.Policy.Instructions.Length != 0)
            .GroupBy(g => g.Policy.Instructions, StringComparer.Ordinal).ToArray();
        var combined = texts.Length switch
        {
            0 => "",
            1 when texts[0].Count() == grants.Count => texts[0].Key,
            _ => string.Join("\n\n", texts.Select(text => Join(text.Select(g => g.Target.Name).ToArray()) + ":\n" + text.Key)),
        };
        return combined.Length <= 5000 ? combined : null;
    }

    /// <summary>Who the player shares their account IDs with, at most 200 characters without control characters.</summary>
    internal static string Destination(string guildName, IReadOnlyList<string> names)
    {
        static string Clean(string value) => new(value.Where(c => !char.IsControl(c)).ToArray());
        var listed = Clean(guildName) + " · " + Clean(Join(names));
        return Truncate(listed.Length <= 200 || names.Count == 1 ? listed : $"{Clean(guildName)} · {names.Count} servers and clusters", 200);
    }

    private static string Summary(IReadOnlyList<string> granted, IReadOnlyList<string> already, IReadOnlyList<string> denied)
    {
        var lines = new List<string>();
        if (granted.Count != 0)
            lines.Add($"Server access authorized for {Join(granted)}. Allow a moment for the policy to apply before joining.");
        if (already.Count != 0)
            lines.Add($"You are already authorized for {Join(already)}.");
        if (denied.Count != 0)
            lines.Add("Not authorized:\n" + string.Join("\n", denied.Select(reason => "- " + reason)) + "\nThen run /authorize again.");
        return string.Join("\n", lines);
    }

    private static string Join(IReadOnlyList<string> names) => names.Count <= 1 ? string.Join("", names)
        : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    /// <summary>The game's !authorize: the Steam account is the connected player, Discord is proved in the browser.
    /// Never throws for a player-facing failure; the answer is whispered back.</summary>
    internal async Task<string> AuthorizeFromGameAsync(string targetKey, string steamId, Func<Uri, Task> sendLink, CancellationToken token)
    {
        var policy = catalog.GetSettings().Policies.FirstOrDefault(p => p.Enabled && p.Target == targetKey);
        var target = access.Targets().FirstOrDefault(t => t.Key == targetKey);
        if (policy is null || target is null)
            return "Player authentication is not available for this server. Ask an administrator to configure it.";
        if (!IsConfiguredGuild(policy.GuildId))
            return "This server's Discord bot is not configured. Ask an administrator to check Quasar's Discord settings.";
        var decision = await access.EvaluateAsync(policy, steamId, token);
        if (LinkedAnswer(decision, links.FindBySteamId(steamId) is { Authenticated: true }) is { } answer)
            return answer;
        var guildName = DiscordContext.GetGuild(policy.GuildId)?.Name ?? "Discord";
        try
        {
            return await VerifyAsync([new(policy, target)], Destination(guildName, [target.Name]), policy.Instructions,
                steamId, discordId: null, "!authorize", sendLink, async (link, current) =>
                {
                    await access.AuthorizeAsync(current[0].Policy, link, token);
                    return "Authorized. Your access applies within a few seconds.";
                }, token);
        }
        catch (InvalidOperationException error)
        {
            // An existing link to other accounts, or Discord membership/roles the server requires.
            if (links.FindBySteamId(steamId) is null) return error.Message;
            var reason = (await access.EvaluateAsync(policy, steamId, CancellationToken.None)).Reason;
            return $"Your accounts are linked, but access was not granted: {reason} Then type !authorize again.";
        }
    }

    /// <summary>The answer to !authorize without a browser sign-in, or null when the player has to sign in. A player
    /// with access is told so. A linked player is told why access is refused (Discord roles, membership or a
    /// membership that could not be checked), since signing in again cannot change that; only a linked player who has
    /// yet to review this server's instructions signs in.</summary>
    internal static string? LinkedAnswer(PlayerAccessDecision decision, bool linked) =>
        decision.Grant.Allowed ? "You are already authorized for this server."
        : !linked || decision.Reason == PlayerAccessService.NotAuthorizedReason ? null
        : $"Your accounts are already linked, but access was not granted: {decision.Reason} Then type !authorize again.";

    /// <summary>Proves the accounts in the browser, links them and hands the link to <paramref name="grant"/> with the
    /// targets whose policy is unchanged since the player saw it; otherwise returns why it stopped.</summary>
    private async Task<string> VerifyAsync(IReadOnlyList<Grant> started, string destination, string instructions,
        string? steamId, string? discordId, string retry, Func<Uri, Task> sendLink,
        Func<QuasarPlayerLink, IReadOnlyList<Grant>, Task<string>> grant, CancellationToken token)
    {
        var pendingKey = steamId is not null ? "steam:" + steamId : "discord:" + discordId;
        if (!pendingLimit.Wait(0)) return "Too many players are authorizing. Try again in a few minutes.";
        if (!pendingPlayers.TryAdd(pendingKey, 0))
        {
            pendingLimit.Release();
            return "You already have an authorization request in progress.";
        }

        try
        {
            var request = await verification.StartAsync(steamId, discordId, destination, instructions, token);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            lifetime.CancelAfter(TimeSpan.FromMinutes(5));
            await sendLink(request.Link);
            SharedAccountVerification.Proof? proof = null;
            while (proof is null)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), lifetime.Token);
                proof = await verification.RedeemAsync(request, lifetime.Token);
            }
            if (!RbacConfigCatalog.IsSteamId64(proof.SteamId ?? "") || !ulong.TryParse(proof.DiscordId, out _)
                || steamId is not null && proof.SteamId != steamId || discordId is not null && proof.DiscordId != discordId)
                return $"The verified accounts did not match the request. Run {retry} again.";
            var policies = catalog.GetSettings().Policies;
            var current = started.Select(g => policies.FirstOrDefault(p => p.Enabled && p.Target == g.Target.Key
                    && p.GuildId == g.Policy.GuildId && p.Instructions == g.Policy.Instructions) is { } policy
                    && IsConfiguredGuild(policy.GuildId) ? g with { Policy = policy } : null)
                .OfType<Grant>().ToArray();
            if (current.Length == 0)
                return $"Player authorization settings changed. Run {retry} again.";
            var link = await links.AuthenticateAsync(proof.SteamId!, proof.DiscordId, token);
            return await grant(link, current);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return $"The authorization request was unavailable or expired. Run {retry} again.";
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException)
        {
            return $"The shared authentication service is unavailable. Try {retry} again shortly.";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return $"Authorization timed out. Run {retry} again.";
        }
        finally
        {
            pendingPlayers.TryRemove(pendingKey, out _);
            pendingLimit.Release();
        }
    }

    internal async Task<string> UnlinkAsync(ulong guild, ulong player, CancellationToken token)
    {
        if (!IsConfiguredGuild(guild)) return "The Quasar bot is not configured for this Discord server.";
        var pendingKey = "discord:" + player.ToString(CultureInfo.InvariantCulture);
        if (!pendingPlayers.TryAdd(pendingKey, 0))
            return "An account action is in progress. Finish it or wait for it to expire before unlinking.";
        try
        {
            return await links.RemoveByDiscordAsync(player.ToString(CultureInfo.InvariantCulture), token)
                ? "Your accounts were unlinked and their linked server access was revoked."
                : "This Discord account has no authenticated link on this Quasar installation.";
        }
        finally { pendingPlayers.TryRemove(pendingKey, out _); }
    }

    private bool IsConfiguredGuild(ulong guild) => discord.GetOptions() is { Enabled: true } options
        && options.GuildId == guild && guild != 0;
}
