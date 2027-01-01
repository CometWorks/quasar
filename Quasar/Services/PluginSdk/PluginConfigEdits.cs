using System.Text.Json;
using System.Text.Json.Nodes;

namespace Quasar.Services.PluginSdk;

/// <summary>Plugin settings saved for a stopped server and what became of them, one file per server.
/// It can hold credentials, so it is stored like the configuration snapshots.</summary>
internal sealed record ServerPluginConfigEdits(string ServerUniqueName, PendingPluginConfig[] Pending, PluginConfigEditResult[] Results);

/// <summary>The changed options of one plugin, waiting for the server's next start.</summary>
internal sealed record PendingPluginConfig(string PluginId, string DisplayName, string ConfigType, string Revision,
    DateTimeOffset SavedAtUtc, string SavedBy, Dictionary<string, PendingPluginOption> Options)
{
    /// <summary>The server run the options were sent to. Saved before sending, so a run that applied them
    /// without an answer reaching Quasar is recognized later.</summary>
    public string? SentToRun { get; init; }

    /// <summary>The values the options were sent over.</summary>
    public Dictionary<string, JsonNode?>? SentOver { get; init; }

    public string[] Kept { get; init; } = [];
    public string[] Skipped { get; init; } = [];

    /// <summary>Why the plugin refused the options.</summary>
    public string? Error { get; init; }
}

/// <param name="Shape">The option's type in the schema the edit was made with.</param>
/// <param name="Baseline">The stored value the edit started from.</param>
internal sealed record PendingPluginOption(string Shape, JsonNode? Baseline, JsonNode? Value);

/// <param name="Replaced">Values changed on the server since the last run that an edit replaced.</param>
/// <param name="Kept">Options changed on the server after an earlier run had received the edit: the server's value stays.</param>
/// <param name="Skipped">Options the loaded plugin no longer has, or has with another type.</param>
internal sealed record PluginConfigEditResult(string PluginId, string DisplayName, DateTimeOffset AtUtc, string[] Applied,
    Dictionary<string, JsonNode?> Replaced, string[] Kept, string[] Skipped);

/// <summary>The rules for editing a stored configuration and applying the edit to a live one.</summary>
internal static class PluginConfigEdits
{
    /// <summary>Options whose submitted value differs from the stored one. A list, dictionary or struct is one option.
    /// An option missing from <paramref name="submitted"/> is unchanged.</summary>
    /// <exception cref="ArgumentException">A changed option is not in the plugin's schema.</exception>
    public static Dictionary<string, PendingPluginOption> Changes(PluginConfigEnvelope stored, JsonObject submitted)
    {
        var values = stored.CloneValues();
        var changes = new Dictionary<string, PendingPluginOption>(StringComparer.Ordinal);
        var shapes = Shapes(stored);
        foreach (var (key, value) in submitted)
        {
            if (JsonNode.DeepEquals(value, values[key])) continue;
            if (!shapes.TryGetValue(key, out var shape)) throw new ArgumentException($"The plugin has no option '{key}'.");
            changes[key] = new(shape, values[key]?.DeepClone(), value?.DeepClone());
        }
        return changes;
    }

    /// <summary>The stored envelope with the pending options in its values.</summary>
    public static string Overlay(string configJson, PendingPluginConfig? pending)
    {
        if (pending is null) return configJson;
        var envelope = JsonNode.Parse(configJson)!.AsObject();
        if (envelope["values"] is not JsonObject values) envelope["values"] = values = new JsonObject();
        Set(values, pending.Options);
        return envelope.ToJsonString();
    }

    /// <summary>
    /// Decides what to do with a pending edit now that the plugin is live in <paramref name="run"/>.
    /// Returns the edit to send, with its options reduced to those that still apply, or null and the
    /// result when nothing is left to send.
    /// </summary>
    public static (PendingPluginConfig? Send, PluginConfigEditResult? Settled) Evaluate(
        PendingPluginConfig pending, PluginConfigEnvelope live, string run, DateTimeOffset now)
    {
        // Already sent to this run: the agent applies a request once, so ask again for its result. The
        // live value proves nothing here, the update may still wait for the game thread.
        if (pending.SentToRun == run) return (pending, null);

        var values = live.CloneValues();
        var shapes = Shapes(live);
        var options = new Dictionary<string, PendingPluginOption>(StringComparer.Ordinal);
        List<string> kept = [.. pending.Kept], skipped = [.. pending.Skipped];
        foreach (var (key, option) in pending.Options)
        {
            if (shapes.GetValueOrDefault(key) != option.Shape)
                skipped.Add(key);
            else if (pending.SentOver is { } over && over.TryGetValue(key, out var before)
                && !JsonNode.DeepEquals(values[key], option.Value) && !JsonNode.DeepEquals(values[key], before))
                kept.Add(key);
            else
                options[key] = option;
        }

        var next = pending with
        {
            Options = options, SentToRun = run, Error = null, Kept = [.. kept], Skipped = [.. skipped],
            SentOver = options.Keys.ToDictionary(key => key, key => values[key]?.DeepClone(), StringComparer.Ordinal),
        };
        return options.Any(option => !JsonNode.DeepEquals(values[option.Key], option.Value.Value))
            ? (next, null) : (null, Settle(next, now));
    }

    /// <summary>A complete values document: the agent resets options missing from an update to their defaults.</summary>
    public static string Merge(PendingPluginConfig pending, PluginConfigEnvelope live)
    {
        var values = live.CloneValues();
        Set(values, pending.Options);
        return values.ToJsonString();
    }

    public static PluginConfigEditResult Settle(PendingPluginConfig pending, DateTimeOffset now) => new(
        pending.PluginId, pending.DisplayName, now, [.. pending.Options.Keys],
        pending.Options.Where(option => pending.SentOver is { } over && over.TryGetValue(option.Key, out var before)
                && !JsonNode.DeepEquals(before, option.Value.Baseline) && !JsonNode.DeepEquals(before, option.Value.Value))
            .ToDictionary(option => option.Key, option => pending.SentOver![option.Key]?.DeepClone(), StringComparer.Ordinal),
        pending.Kept, pending.Skipped);

    private static void Set(JsonObject values, Dictionary<string, PendingPluginOption> options)
    {
        foreach (var (key, option) in options) values[key] = option.Value?.DeepClone();
    }

    private static Dictionary<string, string> Shapes(PluginConfigEnvelope envelope)
    {
        var shapes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in envelope.Schema?.Properties ?? [])
            if (!string.IsNullOrEmpty(p.Name))
                shapes[p.JsonKey] = string.Join('/', p.Type, p.ElementType, p.ElementStruct, p.ElementEnum, p.KeyType,
                    p.ValueType, p.ValueStruct, p.ValueEnum, p.StructName, p.EnumName);
        return shapes;
    }
}
