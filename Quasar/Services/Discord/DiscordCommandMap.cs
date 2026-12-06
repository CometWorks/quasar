using SimpleDiscordNet;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Models;

namespace Quasar.Services.Discord;

/// <summary>Commands, autocomplete and component handlers chosen at run time, registered for one guild.</summary>
internal sealed class DiscordCommandMap
{
    public delegate ValueTask Handler(InteractionContext context, CancellationToken token);
    public delegate ValueTask<IEnumerable<CommandChoice>> Suggest(InteractionContext context, CancellationToken token);

    private const int SlashCommand = 1;
    private const int SubCommand = 1;
    private const int SubCommandGroup = 2;
    private readonly List<ApplicationCommandDefinition> _definitions = [];

    /// <summary>Slash command handlers by path: "name", "name sub" or "name group sub".</summary>
    public Dictionary<string, Handler> Commands { get; } = new(StringComparer.Ordinal);
    public Dictionary<(MenuCommandType Type, string Name), Handler> Menus { get; } = [];
    public Dictionary<(string Path, string Option), Suggest> Autocomplete { get; } = [];
    /// <summary>Component and modal handlers by custom ID prefix.</summary>
    public Dictionary<string, Handler> Components { get; } = new(StringComparer.Ordinal);
    public IReadOnlyList<ApplicationCommandDefinition> Definitions => _definitions;

    /// <summary>Adds the definition and routes the command, each of its subcommands, and every option with
    /// autocomplete turned on.</summary>
    public void AddCommand(ApplicationCommandDefinition definition, Handler handler, Suggest? suggest = null)
    {
        _definitions.Add(definition);
        if (definition.type != SlashCommand)
        {
            Menus[((MenuCommandType)definition.type, definition.name)] = handler;
            return;
        }

        foreach (var (path, options) in Paths(definition.name, definition.options))
        {
            Commands[path] = handler;
            if (suggest is null) continue;
            foreach (var option in options.Where(option => option.autocomplete == true))
                Autocomplete[(path, option.name)] = suggest;
        }
    }

    /// <summary>Each path a slash command can be invoked by, with that path's own options.</summary>
    internal static IEnumerable<(string Path, ApplicationCommandDefinition[] Options)> Paths(string name, ApplicationCommandDefinition[]? options)
    {
        options ??= [];
        var nested = options.Where(option => option.type is SubCommand or SubCommandGroup).ToArray();
        if (nested.Length == 0)
        {
            yield return (name, options);
            yield break;
        }
        foreach (var option in nested)
            foreach (var path in Paths(name + " " + option.name, option.options))
                yield return path;
    }

    /// <summary>Registers every handler on <paramref name="bot"/> for <paramref name="guildId"/>. Handlers reply
    /// themselves, so none is deferred automatically.</summary>
    public void MapTo(DiscordBot bot, ulong guildId)
    {
        foreach (var (path, handler) in Commands)
            bot.MapGuildCommand(guildId, path, handler.Invoke, autoDefer: false);
        foreach (var ((type, name), handler) in Menus)
            bot.MapGuildMenuCommand(guildId, type, name, handler.Invoke, autoDefer: false);
        foreach (var ((path, option), suggest) in Autocomplete)
            bot.MapGuildAutocomplete(guildId, path, option, suggest.Invoke);
        foreach (var (prefix, handler) in Components)
            bot.MapGuildComponent(guildId, prefix, handler.Invoke, autoDefer: false);
    }
}
