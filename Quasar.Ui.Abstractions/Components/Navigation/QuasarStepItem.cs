using Microsoft.AspNetCore.Components;

namespace Quasar.Ui.Components;

/// <summary>One step of a <see cref="QuasarStepper"/>.</summary>
/// <param name="Title">Short name of the step.</param>
/// <param name="Description">Optional second line.</param>
public sealed record QuasarStepItem(string Title, string? Description = null)
{
    /// <summary>Marks the step as failed.</summary>
    public bool Error { get; init; }

    /// <summary>
    /// What the step shows below the list while it is the current one. Leave it out to use the
    /// stepper only as a progress display.
    /// </summary>
    public RenderFragment? Content { get; init; }

    /// <summary>
    /// Turns the step off. A disabled step cannot be opened, and Back and Next skip it. In a stepper that lets
    /// the user pick steps, it stays focusable and announced as disabled so its reason can be read. When every
    /// step after the current one is disabled, the current step counts as the last one and Next finishes.
    /// </summary>
    public bool Disabled { get; init; }

    /// <summary>Why the step is disabled. It is read after the step's title and shown as a tooltip.</summary>
    public string? DisabledReason { get; init; }

    /// <summary>
    /// Marks the step as completed (<see langword="true"/>) or not completed (<see langword="false"/>) whatever the
    /// stepper would work out. Leave it <see langword="null"/> to let the stepper decide: a step is complete when it is
    /// before the current one, or when it passed validation on the way out (see
    /// <see cref="QuasarStepper.ValidateSteps"/>).
    /// </summary>
    public bool? Completed { get; init; }
}
