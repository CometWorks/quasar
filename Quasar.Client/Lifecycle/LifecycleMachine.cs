using Quasar.Ui;

namespace Quasar.Client.Lifecycle;

/// <summary>A state machine as the admin sees it: states laid out on a grid and the transitions between them.</summary>
public sealed record LifecycleMachine(string Name, LifecycleState[] States, LifecycleTransition[] Transitions)
{
    public LifecycleState? State(string? id) => States.FirstOrDefault(state => state.Id == id);
    public IEnumerable<LifecycleTransition> From(string? id) => Transitions.Where(transition => transition.From == id);
}

/// <summary>One state. Column and Row place it in the diagram; halves fit a state between two others.</summary>
public sealed record LifecycleState(string Id, string Label, string Description, QuasarTone Tone, double Column, double Row);

/// <summary>
/// An arrow between two states. Event says what moves the state; ExpectedDuration is how long the admin should expect
/// to wait for it, null when it happens at no predictable time (a crash). Action is set when the admin can trigger it.
/// </summary>
public sealed record LifecycleTransition(string From, string To, string Event, TimeSpan? ExpectedDuration, LifecycleAction? Action = null);

/// <summary>
/// An admin control on a transition. Operation names the dashboard operation the page runs; Href instead opens the page
/// where the admin does it. Confirm is the question asked before an Operation runs, if any.
/// </summary>
public sealed record LifecycleAction(string Label, string? Operation = null, string? Href = null, string? Confirm = null);

/// <summary>Where a machine is now: the current state, or null with a reason when it cannot be told.</summary>
public sealed record LifecycleSnapshot(LifecycleMachine Machine, string? Current, string? Note = null);

public static class LifecycleDuration
{
    /// <summary>Short text for an expected duration, such as "about 3 min"; null when there is none.</summary>
    public static string? Text(TimeSpan? duration) => duration switch
    {
        null => null,
        { TotalSeconds: < 10 } => "a few seconds",
        { TotalSeconds: < 90 } value => $"about {Math.Round(value.TotalSeconds / 5) * 5:0} s",
        { TotalMinutes: < 90 } value => $"about {Math.Round(value.TotalMinutes):0} min",
        { } value => $"about {value.TotalHours:0.#} h",
    };
}
