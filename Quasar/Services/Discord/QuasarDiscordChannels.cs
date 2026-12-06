using Quasar.Plugin.Abstractions.Discord;

namespace Quasar.Services.Discord;

/// <summary>Lets plugins post to the configured guild's channels through the bot.</summary>
public sealed class QuasarDiscordChannels(
    IServiceProvider services,
    DiscordOptionsCatalog options,
    ILogger<QuasarDiscordChannels> logger
) : IQuasarDiscordChannels
{
    public async Task<bool> PostAsync(string channelId, string text, CancellationToken token)
    {
        // Resolved per call: the bot depends on the command router, which depends on the plugins using this.
        var discord = services.GetService<DiscordBotService>()?.ConnectedMessenger;
        if (discord is null || !ulong.TryParse(channelId, out var id))
            return false;
        try
        {
            return await PostAsync(discord, options.GetOptions().GuildId, id, text, token);
        }
        catch (HttpRequestException error)
        {
            logger.LogWarning("Posting to Discord channel {ChannelId} failed: {Reason}", id,
                error.StatusCode?.ToString() ?? error.Message);
            return false;
        }
    }

    /// <summary>Posts only to a message channel of the configured guild.</summary>
    internal static Task<bool> PostAsync(DiscordMessenger discord, ulong guildId, ulong channelId, string text, CancellationToken token) =>
        guildId != 0 && discord.Channel(channelId)?.Guild_Id == guildId
            ? discord.SendSplitAsync(channelId, text, token)
            : Task.FromResult(false);
}
