using System.Globalization;
using Quasar.Models;
using SimpleDiscordNet;
using SimpleDiscordNet.Primitives;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Services.Discord;

/// <summary>What Quasar knows about one server or cluster when its status embed is written. Null means unknown.</summary>
internal sealed record DiscordStatusReading(string Name, DiscordStatusState State)
{
    public string? Address { get; init; }
    public int? Players { get; init; }
    public int? MaxPlayers { get; init; }
    public IReadOnlyList<string> PlayerNames { get; init; } = [];
    public double? SimSpeed { get; init; }
    public string? Health { get; init; }
    public double? CpuPercent { get; init; }
    public long? MemoryMb { get; init; }
    /// <summary>Uptime, PCU, grids and entities are known for a standalone server only.</summary>
    public bool IsCluster { get; init; }
    public TimeSpan? Uptime { get; init; }
    /// <summary>When it stopped, while it is not running.</summary>
    public DateTimeOffset? StoppedAt { get; init; }
    public int? UsedPcu { get; init; }
    public int? TotalPcu { get; init; }
    public int? Grids { get; init; }
    public int? Entities { get; init; }
}

/// <param name="Text">The state in one or two words, so the card never relies on its color.</param>
/// <param name="Note">What the state means for a player. Empty while the server is online.</param>
/// <param name="Online">Players can be on it, so live readings are shown.</param>
internal readonly record struct DiscordStatusState(string Text, string Note, DiscordColor Color, bool Online)
{
    internal static readonly DiscordColor Green = new(0x23A55A);
    internal static readonly DiscordColor Orange = new(0xF0903C);
    internal static readonly DiscordColor Yellow = new(0xF0C43C);
    internal static readonly DiscordColor Blue = new(0x3C8CF0);
    internal static readonly DiscordColor Red = new(0xE0383E);
    internal static readonly DiscordColor Grey = new(0x80848E);

    private static readonly DiscordStatusState Starting =
        new("Starting", "The server is starting. You can join once it shows **Online**.", Yellow, false);
    private static readonly DiscordStatusState Stopping = new("Stopping", "The server is shutting down.", Yellow, false);
    private static readonly DiscordStatusState Restarting =
        new("Restarting", "The server is restarting. You can join once it shows **Online**.", Blue, false);
    private static readonly DiscordStatusState Offline = new("Offline", "The server is not running.", Grey, false);
    internal static readonly DiscordStatusState Unknown =
        new("Unknown", "Quasar has no current status for this server.", Grey, false);

    // The supervisor keeps a restart pending when the server is stopped during it, and calls the next start that restart.
    // The card follows it for a while, but an old one says nothing about a later start.
    private static readonly TimeSpan LongestRestart = TimeSpan.FromHours(1);

    internal static DiscordStatusState Of(DedicatedServerRuntimeSnapshot? server, DateTimeOffset now) => server switch
    {
        null => Unknown,
        { State: DedicatedServerProcessState.Running } => new("Online", "", Green, true),
        { State: DedicatedServerProcessState.Restarting } => Restarting,
        // A restart passes through these too, the last one while the world loads. Stopping the server turns the goal off.
        { State: DedicatedServerProcessState.Stopping or DedicatedServerProcessState.Stopped or DedicatedServerProcessState.Starting,
            GoalState: DedicatedServerGoalState.On, LastRestart: { Outcome: DedicatedServerRestartOutcome.Pending } restart }
            when now - restart.RequestedAtUtc < LongestRestart => Restarting,
        { State: DedicatedServerProcessState.Starting } => Starting,
        { State: DedicatedServerProcessState.Stopping } => Stopping,
        { State: DedicatedServerProcessState.Crashed } => new("Crashed", "The server stopped unexpectedly.", Red, false),
        // Quasar gave up: the server could not be started, or crashed more often than its restart limit allows.
        { State: DedicatedServerProcessState.Faulted } =>
            new("Down", "Quasar could not keep the server running. An admin has to look at it.", Red, false),
        _ => Offline,
    };

    internal static DiscordStatusState Of(ClusterDefinition cluster, Admin.ClusterStatus? status, DiscordClusterTransition transition) => status?.Phase switch
    {
        not (Admin.ClusterPhase.Serving or Admin.ClusterPhase.Degraded) when transition == DiscordClusterTransition.Restarting => Restarting,
        // A new Gateway says nothing at first, and may then report the cluster as down.
        null or Admin.ClusterPhase.Down when transition == DiscordClusterTransition.Starting => Starting,
        null when cluster.GoalState == DedicatedServerGoalState.Off && cluster.IsProvenStopped() => Offline,
        null => Unknown,
        Admin.ClusterPhase.Serving => new("Online", "", Green, true),
        Admin.ClusterPhase.Degraded => new("Online, degraded", "", Orange, true),
        Admin.ClusterPhase.Bootstrapping => Starting,
        Admin.ClusterPhase.Draining => Stopping,
        _ => Offline,
    };
}

/// <summary>
/// Draws the status as one card: the state first, then players, sim speed and the address, and the load figures in small
/// text last. The color on the card's edge follows the state. Everything is a single column, so it reads the same on a phone.
/// </summary>
internal static class DiscordStatusEmbed
{
    // Discord allows 4000 characters of text in one card. The name and the player list are the only parts of any length.
    private const int MaxTitle = 100;
    private const int MaxPlayerList = 1024;
    private const int MaxPlayerName = 64;
    private const string Unknown = "not reported";
    private const string Dot = "  ·  ";

    internal static Container Build(DiscordStatusEmbedOptions options, DiscordStatusReading reading, DateTimeOffset now)
    {
        var state = reading.State;
        var unwell = state.Online && options.ShowHealth && reading.Health is "Warning" or "Unhealthy";
        var parts = new List<IComponent> { new TextDisplay(Header(options, reading)), new Separator() };
        string[] body = state.Online ? [Players(options, reading), Connection(options, reading)] : [Address(reading)];
        foreach (var text in body)
            if (text.Length != 0) parts.Add(new TextDisplay(text));
        if (parts[^1] is not Separator) parts.Add(new Separator());
        // Discord counts the time up itself, so an embed Quasar no longer updates shows its age.
        parts.Add(new TextDisplay((state.Online ? Load(options, reading) : "")
            + $"-# Updated {Ago(now)}, refreshes every {Interval(options.RefreshSeconds)}"));
        return new Container([.. parts]).WithColor(unwell ? DiscordStatusState.Orange : state.Color);
    }

    private static string Header(DiscordStatusEmbedOptions options, DiscordStatusReading reading)
    {
        var state = reading.State;
        var name = Clean(reading.Name);
        var line = $"**{state.Text}**";
        if (state.Online && options.ShowUptime && !reading.IsCluster)
            line += Dot + (reading.Uptime is { } uptime ? "up " + DiscordCommandDispatcher.FormatDuration(uptime) : "uptime " + Unknown);
        else if (!state.Online && reading.StoppedAt is { } stopped)
            line += $"{Dot}stopped {Ago(stopped)}";
        // Unknown while health monitoring is off, which is no news to players.
        if (state.Online && options.ShowHealth && reading.Health is { } health)
            line += Dot + (health == "Warning" ? "health warning" : health.ToLowerInvariant());
        return $"## {DiscordMessenger.Escape(Shorten(name.Length == 0 ? "Server" : name, MaxTitle))}\n{line}"
            + (state.Note.Length == 0 ? "" : "\n" + state.Note);
    }

    private static string Players(DiscordStatusEmbedOptions options, DiscordStatusReading reading)
    {
        var names = options.ShowPlayerNames ? PlayerList(reading.PlayerNames) : "";
        if (!options.ShowPlayerCount) return names.Length == 0 ? "" : "**Online now**\n" + names;
        var count = "**Players**  " + reading switch
        {
            { Players: null } => Unknown,
            { Players: { } players, MaxPlayers: > 0 and var max } => $"{Number(players)} / {Number(max)}{(players >= max ? Dot + "full" : "")}",
            { Players: { } players } => Number(players),
        };
        return names.Length == 0 ? count : count + "\n" + names;
    }

    private static string Connection(DiscordStatusEmbedOptions options, DiscordStatusReading reading)
    {
        var speed = options.ShowSimSpeed
            ? "**Sim speed**  " + (reading.SimSpeed?.ToString("0.00", CultureInfo.InvariantCulture) ?? Unknown) : "";
        var address = Address(reading);
        return speed.Length == 0 || address.Length == 0 ? speed + address : speed + "\n" + address;
    }

    // A backtick would end the code text early.
    private static string Address(DiscordStatusReading reading) =>
        string.IsNullOrEmpty(reading.Address) ? "" : $"**Address**  `{reading.Address.Replace('`', '\'')}`";

    /// <summary>The process figures on one small line and the world's on another, each ending in a line break.</summary>
    private static string Load(DiscordStatusEmbedOptions options, DiscordStatusReading reading)
    {
        var usage = new List<string>();
        if (options.ShowCpu)
            usage.Add("CPU " + (reading.CpuPercent is { } cpu
                ? (cpu / 100).ToString("0.0", CultureInfo.InvariantCulture) + " cores" : Unknown));
        if (options.ShowMemory)
            usage.Add("Memory " + (reading.MemoryMb is { } memory
                ? (memory / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " GB" : Unknown));

        var world = new List<string>();
        if (!reading.IsCluster)
        {
            if (options.ShowPcu)
                world.Add("PCU " + (reading.UsedPcu is { } used
                    ? Number(used) + (reading.TotalPcu is > 0 and var total ? " / " + Number(total) : "") : Unknown));
            if (options.ShowGrids)
                world.Add("Grids " + (reading.Grids is { } grids ? Number(grids) : Unknown));
            if (options.ShowEntities)
                world.Add("Entities " + (reading.Entities is { } entities ? Number(entities) : Unknown));
        }
        return Line(usage) + Line(world);

        static string Line(List<string> figures) => figures.Count == 0 ? "" : $"-# {string.Join(Dot, figures)}\n";
    }

    /// <summary>The names in alphabetical order, with the ones that don't fit counted.</summary>
    internal static string PlayerList(IReadOnlyList<string> names)
    {
        var shown = names.Select(Clean).Where(name => name.Length > 0)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(name => DiscordMessenger.Escape(Shorten(name, MaxPlayerName))).ToArray();
        var list = string.Join(", ", shown);
        var count = shown.Length;
        while (list.Length > MaxPlayerList)
        {
            count--;
            list = string.Join(", ", shown.Take(count)) + " and " + Number(shown.Length - count) + " more";
        }
        return list;
    }

    // Also drops the characters that turn the text direction or break the line: one name could garble all that follow it.
    private static string Clean(string? name) =>
        string.Concat(TextSanitizer.CleanGameText(name).Where(character =>
            character is not ('\u2028' or '\u2029' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')))).Trim();

    // Each reader's Discord shows this in their own language and keeps it current.
    private static string Ago(DateTimeOffset time) =>
        string.Create(CultureInfo.InvariantCulture, $"<t:{time.ToUnixTimeSeconds()}:R>");

    private static string Interval(int seconds)
    {
        if (seconds == 60) return "minute";
        return seconds % 60 != 0 ? string.Create(CultureInfo.InvariantCulture, $"{seconds} seconds")
            : string.Create(CultureInfo.InvariantCulture, $"{seconds / 60} minutes");
    }

    private static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

    // Does not split a surrogate pair.
    private static string Shorten(string text, int limit) => text.Length <= limit ? text
        : text[..(char.IsHighSurrogate(text[limit - 2]) ? limit - 2 : limit - 1)] + "…";
}
