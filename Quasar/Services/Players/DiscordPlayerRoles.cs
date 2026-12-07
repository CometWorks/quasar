using System.Collections.Concurrent;
using System.Net;
using Quasar.Services.Discord;
using SimpleDiscordNet;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Events;

namespace Quasar.Services.Players;

public sealed record DiscordPlayerMembership(bool Known, bool Member, ulong[] Roles, DateTimeOffset ExpiresAt);

/// <summary>Fresh REST membership, replaced by gateway member events. Failures never extend an old grant.</summary>
public sealed class DiscordPlayerRoles
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<(ulong Guild, ulong User), DiscordPlayerMembership> cache = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly DiscordBotService bot;
    private readonly DiscordOptionsCatalog options;
    private DiscordBot? cachedFor;
    private long invalidation;
    private DateTimeOffset retryAfter;

    public DiscordPlayerRoles(DiscordBotService bot, DiscordOptionsCatalog options)
    {
        this.bot = bot;
        this.options = options;
        // Static library events. Only the current bot's member events are trusted as membership; any bot's
        // role changes only drop cache entries, which is always safe.
        DiscordEvents.MemberJoined += (sender, e) => Store(sender, e.Guild.Id, e.User.Id, e.Member.Roles);
        DiscordEvents.MemberUpdated += (sender, e) => Store(sender, e.Guild.Id, e.User.Id, e.Member.Roles);
        DiscordEvents.MemberLeft += (sender, e) => Store(sender, e.Guild.Id, e.User.Id, null);
        DiscordEvents.RoleUpdated += (_, e) => Invalidate(e.Guild.Id);
        DiscordEvents.RoleDeleted += (_, e) => Invalidate(e.Guild.Id);
    }

    /// <summary>A member's roles or the guild's roles changed. Raised on the Discord event thread.</summary>
    public event Action? Changed;

    public async Task<DiscordPlayerMembership> GetAsync(ulong guild, ulong user, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var client = bot.ConnectedMessenger?.Bot;
            if (client is not null && !ReferenceEquals(client, cachedFor))
            {
                cachedFor = client;
                cache.Clear();
            }
            var config = options.GetOptions();
            var key = (guild, user);
            cache.TryGetValue(key, out var previous);
            DiscordPlayerMembership LastKnown() => previous is not null && previous.ExpiresAt > DateTimeOffset.UtcNow ? previous : Unknown();
            if (!config.Enabled || config.GuildId != guild) return Unknown();
            if (client is null || DiscordContext.GetGuild(guild) is null) return LastKnown();
            if (cache.TryGetValue(key, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(90)) return cached;
            if (retryAfter > DateTimeOffset.UtcNow) return LastKnown();
            var generation = Interlocked.Read(ref invalidation);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var member = await client.GetGuildMemberAsync(guild, user, timeout.Token, useCache: false);
                // A gateway event during the request is newer than the response: use what it stored.
                if (generation != Interlocked.Read(ref invalidation)) return Current(key);
                var fresh = new DiscordPlayerMembership(true, member is not null, member?.Roles.ToArray() ?? [], DateTimeOffset.UtcNow.Add(Lifetime));
                if (cache.Count >= 10000) cache.Clear();
                cache[key] = fresh;
                return fresh;
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
            {
                if (generation != Interlocked.Read(ref invalidation)) return Current(key);
                return cache[key] = new(true, false, [], DateTimeOffset.UtcNow.Add(Lifetime));
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                token.ThrowIfCancellationRequested();
                retryAfter = DateTimeOffset.UtcNow.AddSeconds(5);
                return cached is not null && cached.ExpiresAt > DateTimeOffset.UtcNow ? cached : Unknown();
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>Takes a gateway member event as the member's current state; null roles means they left.</summary>
    private void Store(object? sender, ulong guild, ulong user, ulong[]? roles)
    {
        Interlocked.Increment(ref invalidation);
        var current = bot.ConnectedMessenger?.Bot;
        if (current is not null && ReferenceEquals(sender, current) && options.GetOptions() is { Enabled: true } config && config.GuildId == guild)
        {
            if (cache.Count >= 10000) cache.Clear();
            cache[(guild, user)] = new(true, roles is not null, roles?.ToArray() ?? [], DateTimeOffset.UtcNow.Add(Lifetime));
        }
        else cache.TryRemove((guild, user), out _);
        Changed?.Invoke();
    }

    private void Invalidate(ulong guild)
    {
        Interlocked.Increment(ref invalidation);
        foreach (var key in cache.Keys.Where(key => key.Guild == guild)) cache.TryRemove(key, out _);
        Changed?.Invoke();
    }

    private DiscordPlayerMembership Current((ulong, ulong) key) =>
        cache.TryGetValue(key, out var stored) && stored.ExpiresAt > DateTimeOffset.UtcNow ? stored : Unknown();
    private static DiscordPlayerMembership Unknown() => new(false, false, [], DateTimeOffset.UtcNow);
}
