using Microsoft.AspNetCore.Components.Forms;

namespace Quasar.Ui.Components;

/// <summary>A field that edits a property of a form's model, so the form can tell which model messages a field shows.</summary>
internal interface IQuasarModelField
{
    /// <summary>
    /// Returns true when the field edits a property through <paramref name="context"/>, with that property and whether the
    /// field is disabled (a disabled field does not count the model's messages about its property).
    /// </summary>
    bool TryGetModelField(EditContext context, out FieldIdentifier field, out bool disabled);
}
