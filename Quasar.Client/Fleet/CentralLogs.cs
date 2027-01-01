namespace Quasar.Client.Fleet;

/// <summary>What a log source holds. File kinds keep their history on disk; the others live in memory or in the Registry.</summary>
public static class LogKinds
{
    public const string Server = "server", Magnetar = "magnetar", Gateway = "gateway", Relay = "relay", Plugins = "plugins", Events = "events";

    public static string Name(string kind) => kind switch
    {
        Server => "Server log",
        Magnetar => "Magnetar info log",
        Gateway => "Cluster Gateway log",
        Relay => "Region relay log",
        Plugins => "Plugin logs",
        Events => "Cluster Registry events",
        _ => kind,
    };
}

public sealed record LogFileOption(string Name, long Bytes, DateTimeOffset LastWrite);

/// <summary>One log of a server or cluster node. <c>Owner</c> is the server or cluster it belongs to.</summary>
public sealed record LogSource(string Id, string Owner, string OwnerName, bool Cluster, string? Node, string Kind, LogFileOption[] Files);

/// <summary><c>RemoteNodes</c>: cluster nodes whose process logs are on another machine, so only their plugin logs are here.</summary>
public sealed record LogSources(LogSource[] Sources, string[] RemoteNodes);

/// <summary>Where reading a source stopped: a byte offset in a file, or the sequence number of an entry.</summary>
public sealed record LogPosition(string Source, string? File, long Offset, DateTimeOffset? Time = null, bool Ended = false);
public sealed record LogCursor(string Epoch, LogPosition[] Positions);

/// <summary>Empty filters match everything. <c>After</c> asks for what was logged since a page, <c>Before</c> for the entries older than it.</summary>
public sealed record LogQuery(string Owner = "", string Node = "", string Kind = "", string File = "", string Level = "", string Text = "",
    DateTimeOffset? Until = null, LogCursor? After = null, LogCursor? Before = null);

public sealed record LogEntry(DateTimeOffset Time, string Level, string Source, string Kind, string Text);

/// <summary><c>Reset</c>: the entries replace what the viewer shows, because the logs changed too much to follow.</summary>
public sealed record LogPage(LogEntry[] Entries, LogCursor? Newer, LogCursor Older, bool More, bool Reset, string[] Notices);
