namespace Quasar.Ui.Components;

/// <summary>A field registered with a <see cref="QuasarForm"/>.</summary>
/// <remarks>
/// Implemented by <see cref="QuasarFieldBase{T}"/>. Implement it directly only
/// when a custom control needs to participate in form validation and dirty
/// tracking. A custom implementation must supply <see cref="Errors"/>, <see cref="Label"/> and
/// <see cref="ElementId"/> as well: the form's summary lists a failing field from <see cref="Errors"/> and
/// <see cref="Label"/>, and moves focus to it through <see cref="ElementId"/>. The other members of the interface
/// default to empty, so a field that implements only them is counted as invalid but is missing from the summary.
/// </remarks>
public interface IQuasarField
{
    /// <summary>True when the field has no error messages and is not validating. Warnings, information and success messages do not count.</summary>
    bool IsValid { get; }

    /// <summary>True while an asynchronous validation run is pending.</summary>
    bool IsValidating { get; }

    /// <summary>True when the current value differs from the baseline value.</summary>
    bool IsDirty { get; }

    /// <summary>The error messages of the last validation. Used by <see cref="QuasarForm.ShowSummary"/>.</summary>
    IReadOnlyList<string> Errors => [];

    /// <summary>
    /// Every message the field shows, whatever its severity. <see cref="Errors"/> holds only the error messages.
    /// </summary>
    IReadOnlyList<QuasarValidationMessage> Messages => [];

    /// <summary>The visible name of the field, used to say which field a message belongs to.</summary>
    string? Label => null;

    /// <summary>The id of the field's input, so the summary can move focus to it.</summary>
    string? ElementId => null;

    /// <summary>Runs validation immediately and cancels any pending debounce.</summary>
    Task ValidateAsync();

    /// <summary>Records the current value as the clean baseline.</summary>
    void CaptureBaseline();
}
