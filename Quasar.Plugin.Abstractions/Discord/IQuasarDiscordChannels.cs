using SimpleDiscordNet;

namespace Quasar.Plugin.Abstractions.Discord;

/// <summary>
/// Posts to a channel of the Discord server Quasar's bot is set up for, and changes those posts. Implemented by core; resolve it from DI.
/// </summary>
public interface IQuasarDiscordChannels
{
    /// <summary>
    /// Posts <paramref name="text"/> to the channel, split into messages of at most 2000 characters (5 messages at
    /// most, the last one then says the rest was cut). Mentions are never resolved, so a written <c>@everyone</c>,
    /// role or user mention pings nobody. False when the bot isn't connected, the text is empty, or the channel
    /// isn't a text channel of the configured guild.
    /// </summary>
    Task<bool> PostAsync(string channelId, string text, CancellationToken token);

    /// <summary>
    /// Posts one message, such as an embed or a layout with buttons, and returns its ID. Save the ID to edit or delete
    /// the message later, also after a Quasar restart. Mentions are never resolved: this turns them off on
    /// <paramref name="message"/>. Null when the bot isn't connected, the channel isn't a text channel of the
    /// configured guild, or Discord refused the message or didn't answer; Quasar logs the reason of the last two.
    /// Without an answer the message may have been posted all the same. Don't use <c>WithForumPost</c>: it isn't
    /// supported, and Quasar can't check for it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The builder's parts can't go in one message, such as an embed with a
    /// layout.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled. The message may have been
    /// posted all the same.</exception>
    Task<string?> PostMessageAsync(string channelId, MessageBuilder message, CancellationToken token) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// Changes a message the bot posted. Text, embeds and components in <paramref name="message"/> replace the old
    /// ones. A part the builder doesn't have stays as it was, so give every edit the same parts, or delete the message
    /// and post a new one. Empty text removes the text. Added files replace the old files. Polls and replies can't
    /// be changed. Mentions are never resolved: this turns them off on <paramref name="message"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The builder's parts can't go in one message, such as an embed with a
    /// layout.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled.</exception>
    Task<QuasarDiscordMessageResult> EditMessageAsync(string channelId, string messageId, MessageBuilder message,
        CancellationToken token) => Task.FromResult(QuasarDiscordMessageResult.Unavailable);

    /// <summary>
    /// Deletes a message. Pass only IDs that <see cref="PostMessageAsync"/> returned: where the bot may manage
    /// messages, this deletes other people's too.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled.</exception>
    Task<QuasarDiscordMessageResult> DeleteMessageAsync(string channelId, string messageId, CancellationToken token) =>
        Task.FromResult(QuasarDiscordMessageResult.Unavailable);
}

/// <summary>What became of an edit or a deletion.</summary>
public enum QuasarDiscordMessageResult
{
    /// <summary>
    /// Nothing is known to have changed: the bot isn't connected, the channel isn't a text channel of the configured
    /// guild, an ID isn't valid, Discord refused the request for a reason other than those of <see cref="Gone"/>, or it
    /// didn't answer. Keep the message ID and try again later. A message Discord finds invalid, such as one that is too
    /// long, is refused every time; Quasar logs why.
    /// </summary>
    Unavailable,

    /// <summary>Discord made the change.</summary>
    Done,

    /// <summary>
    /// The bot can't change that message: someone deleted it, another bot posted it, or the bot lost its access to the
    /// channel. The CometWorks bot can also answer this for a message of its own. The message may still be there, so
    /// delete the old one first, then post a new one and save its ID. Keep the old ID when the deletion returns
    /// <see cref="Unavailable"/> or posting returns null.
    /// </summary>
    Gone,
}
