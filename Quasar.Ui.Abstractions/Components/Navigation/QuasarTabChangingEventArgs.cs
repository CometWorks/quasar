namespace Quasar.Ui.Components;

/// <summary>
/// Describes a tab change that is about to happen. Passed to <see cref="QuasarTabs.OnTabChanging"/>,
/// where setting <see cref="Cancel"/> keeps the user on the current tab.
/// </summary>
/// <param name="fromId">The id of the tab being left, or <see langword="null"/> when no tab was active.</param>
/// <param name="toId">The id of the tab being opened.</param>
/// <param name="isDirty">Whether a <see cref="QuasarForm"/> in the tab being left has unsaved changes.</param>
public sealed class QuasarTabChangingEventArgs(string? fromId, string toId, bool isDirty)
{
    /// <summary>The id of the tab being left, or <see langword="null"/> when no tab was active.</summary>
    public string? From { get; } = fromId;

    /// <summary>The id of the tab being opened.</summary>
    public string To { get; } = toId;

    /// <summary>Whether a <see cref="QuasarForm"/> in the tab being left has unsaved changes.</summary>
    public bool IsDirty { get; } = isDirty;

    /// <summary>Set to <see langword="true"/> to stay on the current tab.</summary>
    public bool Cancel { get; set; }
}
