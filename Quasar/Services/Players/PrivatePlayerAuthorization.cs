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

    /// <summary>Discord's /authorize: the Discord account is known, Steam is proved in the browser.</summary>
    internal async Task<string> AuthorizeAsync(ulong guild, string guildName, ulong player, string server,
        Func<Uri, Task> sendLink, CancellationToken token)
    {
        if (!IsConfiguredGuild(guild)) return "The Quasar bot is not configured for this Discord server.";
        var policies = catalog.GetSettings().Policies.Where(p => p.Enabled && p.GuildId == guild)
            .ToDictionary(p => p.Target, StringComparer.OrdinalIgnoreCase);
        var targets = access.Targets().Where(t => policies.ContainsKey(t.Key)).ToArray();
        var target = targets.FirstOrDefault(t => string.Equals(t.Key, server, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            var matches = targets.Where(t => string.Equals(t.Name, server, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1) return "More than one enabled server has that name. Enter its server: or cluster: identifier.";
            target = matches.FirstOrDefault();
        }
        if (target is null) return "Player authorization is not enabled for that server or cluster.";
        var discordId = player.ToString(CultureInfo.InvariantCulture);
        return await VerifyAsync(policies[target.Key], target, guildName, steamId: null, discordId, "/authorize", sendLink, token)
            ?? "Server access authorized. Allow a moment for the policy to apply before joining.";
    }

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
        if ((await access.EvaluateAsync(policy, steamId, token)).Grant.Allowed)
            return "You are already authorized for this server.";
        var guildName = DiscordContext.GetGuild(policy.GuildId)?.Name ?? "Discord";
        try
        {
            return await VerifyAsync(policy, target, guildName, steamId, discordId: null, "!authorize", sendLink, token)
                ?? "Authorized. Your access applies within a few seconds.";
        }
        catch (InvalidOperationException error)
        {
            // An existing link to other accounts, or Discord membership/roles the server requires.
            if (links.FindBySteamId(steamId) is null) return error.Message;
            var reason = (await access.EvaluateAsync(policy, steamId, CancellationToken.None)).Reason;
            return $"Your accounts are linked, but access was not granted: {reason} Then type !authorize again.";
        }
    }

    /// <summary>Null when the accounts were linked and the server authorized; otherwise the reason it stopped.</summary>
    private async Task<string?> VerifyAsync(PlayerAccessPolicy started, PlayerAccessTarget target, string guildName,
        string? steamId, string? discordId, string retry, Func<Uri, Task> sendLink, CancellationToken token)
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
            var destination = new string((guildName + " · " + target.Name).Where(c => !char.IsControl(c)).Take(200).ToArray());
            var request = await verification.StartAsync(steamId, discordId, destination, started.Instructions, token);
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
            var policy = catalog.GetSettings().Policies.FirstOrDefault(p => p.Enabled && p.Target == target.Key && p.GuildId == started.GuildId);
            if (policy is null || policy.Instructions != started.Instructions || !IsConfiguredGuild(started.GuildId))
                return $"Player authorization settings changed. Run {retry} again.";
            var link = await links.AuthenticateAsync(proof.SteamId!, proof.DiscordId, token);
            await access.AuthorizeAsync(policy, link, token);
            return null;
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
