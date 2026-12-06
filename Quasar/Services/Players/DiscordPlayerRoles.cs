using System.Collections.Concurrent;
using System.Net;
using Quasar.Services.Discord;
using SimpleDiscordNet;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Events;

namespace Quasar.Services.Players;

public sealed record DiscordPlayerMembership(bool Known, bool Member, ulong[] Roles, DateTimeOffset ExpiresAt);

/// <summary>Fresh REST membership, invalidated by gateway events. Failures never extend an old grant.</summary>
public sealed class DiscordPlayerRoles
{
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
        // Static library events; a change from any bot only drops cache entries, which is always safe.
        DiscordEvents.MemberUpdated += (_, e) => Remove(e.Guild.Id, e.User.Id);
        DiscordEvents.MemberLeft += (_, e) =>
        {
            Interlocked.Increment(ref invalidation);
            cache[(e.Guild.Id, e.User.Id)] = new(true, false, [], DateTimeOffset.UtcNow.AddMinutes(2));
        };
        DiscordEvents.RoleUpdated += (_, e) => Invalidate(e.Guild.Id);
        DiscordEvents.RoleDeleted += (_, e) => Invalidate(e.Guild.Id);
    }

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
                if (generation != Interlocked.Read(ref invalidation)) return Unknown();
                var fresh = new DiscordPlayerMembership(true, member is not null, member?.Roles.ToArray() ?? [], DateTimeOffset.UtcNow.AddMinutes(2));
                if (cache.Count >= 10000) cache.Clear();
                cache[key] = fresh;
                return fresh;
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
            {
                return cache[key] = new(true, false, [], DateTimeOffset.UtcNow.AddMinutes(2));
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

    private void Remove(ulong guild, ulong user)
    { Interlocked.Increment(ref invalidation); cache.TryRemove((guild, user), out _); }
    private void Invalidate(ulong guild)
    { Interlocked.Increment(ref invalidation); foreach (var key in cache.Keys.Where(key => key.Guild == guild)) cache.TryRemove(key, out _); }
    private static DiscordPlayerMembership Unknown() => new(false, false, [], DateTimeOffset.UtcNow);
}
