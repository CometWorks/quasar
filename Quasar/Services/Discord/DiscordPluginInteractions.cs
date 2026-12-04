using Quasar.Plugin.Abstractions.Commands;
using Quasar.Plugin.Abstractions.Discord;
using Quasar.Services.Players;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Models;

namespace Quasar.Services.Discord;

/// <summary>Plugin commands and component handlers, checked once and added to the bot's command manifest.</summary>
internal sealed class DiscordPluginInteractions
{
    // SimpleDiscordNet routes application commands by name, so names are unique across command types.
    private readonly Dictionary<string, (IQuasarDiscordCommand Command, ApplicationCommandDefinition Definition)> _commands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IQuasarDiscordInteractionHandler> _handlers = new(StringComparer.Ordinal);
    private readonly ILogger _logger;

    public DiscordPluginInteractions(
        IEnumerable<QuasarChatCommandInfo> chatCommands,
        IEnumerable<IQuasarDiscordCommand> commands,
        IEnumerable<IQuasarDiscordInteractionHandler> handlers,
        ILogger logger)
    {
        _logger = logger;
        var reserved = new HashSet<string>(QuasarChatCommands.Reserved, StringComparer.OrdinalIgnoreCase);
        reserved.UnionWith(chatCommands.Select(command => command.Name));

        foreach (var command in commands)
        {
            try
            {
                var definition = command.BuildCommand();
                var name = definition.name;
                if (definition.type is not (1 or 2 or 3))
                    throw new InvalidOperationException("Discord command type must be 1 (slash), 2 (user menu) or 3 (message menu).");
                if (string.IsNullOrWhiteSpace(name) || name.Length > 32)
                    throw new InvalidOperationException("Discord command names must have 1 to 32 characters.");
                if (definition.type == 1 && (string.IsNullOrWhiteSpace(definition.description) || definition.description.Length > 100))
                    throw new InvalidOperationException("Discord slash command descriptions must have 1 to 100 characters.");

                if (reserved.Contains(name) || !_commands.TryAdd(name, (command, definition)))
                {
                    logger.LogWarning("Skipped Discord command {Name} from {Plugin}: the name is already in use.",
                        name, command.GetType().FullName);
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Failed building a Discord command from {Plugin}.", command.GetType().FullName);
            }
        }

        foreach (var handler in handlers)
        {
            try
            {
                var prefix = handler.CustomIdPrefix;
                if (string.IsNullOrEmpty(prefix) || prefix.Length > 98 || prefix.Contains(':') || prefix.Any(char.IsWhiteSpace))
                    throw new InvalidOperationException("A Discord custom ID prefix must have 1 to 98 characters without colons or whitespace.");

                if (!_handlers.TryAdd(prefix, handler))
                    logger.LogWarning("Skipped Discord interaction handler from {Plugin}: prefix {Prefix} is already in use.",
                        handler.GetType().FullName, prefix);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Failed registering a Discord interaction handler from {Plugin}.", handler.GetType().FullName);
            }
        }
    }

    public IEnumerable<ApplicationCommandDefinition> Definitions => _commands.Values.Select(entry => entry.Definition);

    /// <summary>Adds every plugin command, its subcommands, autocomplete options and component prefixes to a manifest.
    /// <paramref name="guard"/> runs each handler and returns false for interactions Quasar doesn't serve.</summary>
    public void AddTo(DiscordManifestBuilder manifest, Func<InteractionContext, bool> guard, CancellationToken stopping)
    {
        foreach (var (name, (command, definition)) in _commands)
        {
            var handler = new CommandHandler(true, false, false, (context, _) =>
                guard(context) ? new ValueTask(RunAsync(context, token => command.HandleAsync(context, token), stopping)) : ValueTask.CompletedTask);
            manifest.AddCommand(definition, handler);
            foreach (var key in DiscordManifestBuilder.AutocompleteKeys(definition))
                manifest.Autocomplete[key] = new AutocompleteHandler(async (context, _) =>
                {
                    if (!guard(context)) return [];
                    try { return await command.AutocompleteAsync(context, stopping); }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(exception, "Plugin autocomplete for Discord command {Name} failed.", name);
                        return [];
                    }
                });
        }

        foreach (var (prefix, handler) in _handlers)
            manifest.Components.Add(new ComponentHandler(prefix + ":", Prefix: true, HasContext: true, AutoDefer: false, DeferEphemeral: false,
                (context, _) => guard(context) ? new ValueTask(RunAsync(context, token => handler.HandleAsync(context, token), stopping)) : ValueTask.CompletedTask));
    }

    private async Task RunAsync(InteractionContext context, Func<CancellationToken, Task> invoke, CancellationToken stopping)
    {
        try
        {
            stopping.ThrowIfCancellationRequested();
            await invoke(stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Plugin handling Discord interaction {InteractionId} failed.", context.InteractionId);
            try
            {
                // After a deferral this becomes a follow-up; after a reply Discord already has an answer.
                await context.RespondAsync(DiscordMessenger.Text("The interaction failed."), ephemeral: true, CancellationToken.None);
            }
            catch (Exception responseError)
            {
                _logger.LogDebug(responseError, "Could not respond to Discord interaction {InteractionId}.", context.InteractionId);
            }
        }
    }
}
