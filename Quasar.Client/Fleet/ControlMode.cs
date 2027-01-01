namespace Quasar.Client.Fleet;

/// <summary>Which dashboard everyone sees. Simple mode is a view of one server or cluster; it converts no data.</summary>
public static class ControlModes
{
    /// <summary>A fresh installation nobody chose a mode for yet. It behaves like Advanced.</summary>
    public const string Unset = "unset";
    public const string Simple = "simple";
    public const string Advanced = "advanced";
    public const string Server = "server";
    public const string Cluster = "cluster";
}

/// <summary>A server or cluster Simple mode can manage. <paramref name="SharedWith"/> names the others that use its profile.
/// <paramref name="RestartNeeded"/>: the running server started before its settings were last saved. Always false for a
/// cluster, which takes settings through a staged update.</summary>
public sealed record ControlModeTarget(string Kind, string Id, string Name, string ProfileId, bool Running, string[] SharedWith,
    bool RestartNeeded = false)
{
    public bool IsCluster => Kind == ControlModes.Cluster;
    internal bool Is(string? kind, string? id) => Kind == kind && Id.Equals(id, StringComparison.OrdinalIgnoreCase);
}

/// <summary><paramref name="Problem"/> says why Simple mode has no <paramref name="Target"/> although servers exist.
/// <paramref name="Offer"/>: nobody chose a mode yet, and the caller may switch to Simple mode for the only server or cluster.</summary>
public sealed record ControlModeView(string Mode, ControlModeTarget? Target, string? Problem, ControlModeTarget[] Choices, bool CanSwitch,
    bool Offer = false)
{
    internal bool IsSimple => Mode == ControlModes.Simple;
    internal IEnumerable<ControlModeTarget> Others => Choices.Where(choice => Target is null || !choice.Is(Target.Kind, Target.Id));
}

public sealed record ControlModeChange(string Mode, string? Kind = null, string? Id = null);
public sealed record ControlModeSaved(bool ProfileCopied);
