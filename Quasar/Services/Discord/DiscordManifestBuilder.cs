using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Models;

namespace Quasar.Services.Discord;

/// <summary>Builds the command manifest SimpleDiscordNet routes interactions with, from definitions chosen at run time
/// instead of generated from attributes.</summary>
internal sealed class DiscordManifestBuilder
{
    private const int SubCommand = 1;
    private const int SubCommandGroup = 2;
    private readonly Dictionary<string, CommandHandler> _ungrouped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, CommandHandler>> _grouped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, CommandHandler>>> _subGrouped = new(StringComparer.Ordinal);
    private readonly List<ApplicationCommandDefinition> _definitions = [];

    public List<ComponentHandler> Components { get; } = [];
    public Dictionary<string, AutocompleteHandler> Autocomplete { get; } = new(StringComparer.Ordinal);

    /// <summary>Routes the command, and each of its subcommands, to <paramref name="handler"/>.</summary>
    public void AddCommand(ApplicationCommandDefinition definition, CommandHandler handler)
    {
        _definitions.Add(definition);
        var nested = definition.options?.Where(option => option.type is SubCommand or SubCommandGroup).ToArray() ?? [];
        if (nested.Length == 0)
        {
            _ungrouped[definition.name] = handler;
            return;
        }

        foreach (var option in nested)
        {
            if (option.type == SubCommand)
            {
                Group(_grouped, definition.name)[option.name] = handler;
                continue;
            }
            var group = Group(_subGrouped, definition.name);
            foreach (var sub in option.options?.Where(o => o.type == SubCommand) ?? [])
                Group(group, option.name)[sub.name] = handler;
        }
    }

    /// <summary>SimpleDiscordNet's autocomplete keys for every option with autocomplete turned on:
    /// command[:group][:subcommand]:option.</summary>
    public static IEnumerable<string> AutocompleteKeys(ApplicationCommandDefinition definition)
    {
        IEnumerable<string> Walk(string path, ApplicationCommandDefinition[]? options)
        {
            foreach (var option in options ?? [])
            {
                if (option.type is SubCommand or SubCommandGroup)
                    foreach (var key in Walk(path + ":" + option.name, option.options))
                        yield return key;
                else if (option.autocomplete == true)
                    yield return path + ":" + option.name;
            }
        }
        return Walk(definition.name, definition.options);
    }

    public RuntimeManifest Build() => new()
    {
        Ungrouped = _ungrouped,
        Grouped = _grouped.ToDictionary(entry => entry.Key, entry => (IReadOnlyDictionary<string, CommandHandler>)entry.Value, StringComparer.Ordinal),
        SubGrouped = _subGrouped.ToDictionary(entry => entry.Key,
            entry => (IReadOnlyDictionary<string, IReadOnlyDictionary<string, CommandHandler>>)entry.Value.ToDictionary(
                group => group.Key, group => (IReadOnlyDictionary<string, CommandHandler>)group.Value, StringComparer.Ordinal),
            StringComparer.Ordinal),
        Components = Components,
        AutocompleteHandlers = Autocomplete,
        Definitions = _definitions.ToArray(),
        HelpIndex = new Dictionary<string, string>(),
    };

    private static Dictionary<string, T> Group<T>(Dictionary<string, Dictionary<string, T>> groups, string name)
    {
        if (!groups.TryGetValue(name, out var group))
            groups[name] = group = new Dictionary<string, T>(StringComparer.Ordinal);
        return group;
    }
}
