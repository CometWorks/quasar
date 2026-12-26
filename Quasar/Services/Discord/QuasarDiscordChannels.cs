using System.Globalization;
using System.Net;
using System.Text.Json;
using Quasar.Plugin.Abstractions.Discord;
using SimpleDiscordNet;

namespace Quasar.Services.Discord;

/// <summary>Lets plugins post to the configured guild's channels through the bot, and change those posts.</summary>
public sealed class QuasarDiscordChannels : IQuasarDiscordChannels
{
    private readonly Func<DiscordMessenger?> _messenger;
    private readonly Func<ulong> _guildId;
    private readonly ILogger<QuasarDiscordChannels> _logger;

    // Resolved per call: the bot depends on the command router, which depends on the plugins using this.
    public QuasarDiscordChannels(IServiceProvider services, DiscordOptionsCatalog options, ILogger<QuasarDiscordChannels> logger)
        : this(() => services.GetService<DiscordBotService>()?.ConnectedMessenger, () => options.GetOptions().GuildId, logger)
    {
    }

    internal QuasarDiscordChannels(Func<DiscordMessenger?> messenger, Func<ulong> guildId, ILogger<QuasarDiscordChannels> logger)
    {
        _messenger = messenger;
        _guildId = guildId;
        _logger = logger;
    }

    public async Task<bool> PostAsync(string channelId, string text, CancellationToken token)
    {
        var discord = _messenger();
        if (discord is null || !ulong.TryParse(channelId, out var id))
            return false;
        try
        {
            return await PostAsync(discord, _guildId(), id, text, token);
        }
        catch (HttpRequestException error)
        {
            _logger.LogWarning("Posting to Discord channel {ChannelId} failed: {Reason}", id,
                error.StatusCode?.ToString() ?? error.Message);
            return false;
        }
    }

    public async Task<string?> PostMessageAsync(string channelId, MessageBuilder message, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(message);
        string? messageId = null;
        await RunAsync("Posting to", channelId, async (discord, id) =>
            messageId = (await discord.CreateAsync(id, message, token)).ToString(CultureInfo.InvariantCulture), token);
        return messageId;
    }

    public Task<QuasarDiscordMessageResult> EditMessageAsync(string channelId, string messageId, MessageBuilder message,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(message);
        return TryParseId(messageId, out var target)
            ? RunAsync("Editing a message in", channelId, (discord, id) => discord.EditAsync(id, target, message, token), token)
            : Task.FromResult(QuasarDiscordMessageResult.Unavailable);
    }

    public Task<QuasarDiscordMessageResult> DeleteMessageAsync(string channelId, string messageId, CancellationToken token) =>
        TryParseId(messageId, out var target)
            ? RunAsync("Deleting a message in", channelId, (discord, id) => discord.DeleteAsync(id, target, token), token)
            : Task.FromResult(QuasarDiscordMessageResult.Unavailable);

    // Discord's library throws on a zero ID.
    private static bool TryParseId(string text, out ulong id) => ulong.TryParse(text, out id) && id != 0;

    /// <summary>Runs a request only in a message channel of the configured guild, and says what became of it.</summary>
    private async Task<QuasarDiscordMessageResult> RunAsync(string action, string channelId,
        Func<DiscordMessenger, ulong, Task> request, CancellationToken token)
    {
        var guildId = _guildId();
        if (_messenger() is not { } discord || guildId == 0 || !TryParseId(channelId, out var id)
            || discord.Channel(id)?.Guild_Id != guildId)
            return QuasarDiscordMessageResult.Unavailable;
        try
        {
            await request(discord, id);
            return QuasarDiscordMessageResult.Done;
        }
        catch (HttpRequestException error)
        {
            _logger.LogWarning("{Action} Discord channel {ChannelId} failed: {Reason}", action, id, error.Message);
            // Not found: someone deleted it. Forbidden: another bot wrote it, or the bot lost its access.
            return error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden
                ? QuasarDiscordMessageResult.Gone : QuasarDiscordMessageResult.Unavailable;
        }
        // The request timed out, the reply was cut off or unreadable, or a settings save stopped the bot under it.
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or IOException or JsonException)
        {
            token.ThrowIfCancellationRequested();
            _logger.LogWarning("{Action} Discord channel {ChannelId} failed: {Reason}", action, id, error.Message);
            return QuasarDiscordMessageResult.Unavailable;
        }
    }

    /// <summary>Posts only to a message channel of the configured guild.</summary>
    internal static Task<bool> PostAsync(DiscordMessenger discord, ulong guildId, ulong channelId, string text, CancellationToken token) =>
        guildId != 0 && discord.Channel(channelId)?.Guild_Id == guildId
            ? discord.SendSplitAsync(channelId, text, token)
            : Task.FromResult(false);
}
