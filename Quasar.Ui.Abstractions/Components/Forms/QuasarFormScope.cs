namespace Quasar.Ui.Components;

/// <summary>
/// Lets a container that shows one piece of content at a time, such as a stepper or a tab strip, find the
/// <see cref="QuasarForm"/> instances inside that content. A container cascades one scope around the content it shows,
/// and each form registers with the nearest scope while it is on the page.
/// </summary>
public sealed class QuasarFormScope
{
    private readonly List<QuasarForm> _forms = [];

    // The scope of the container around this one, if any: a form registered here is registered there too, so a stepper
    // inside a tab (or tabs inside a step) still sees the forms of the inner container.
    internal QuasarFormScope? Parent { get; init; }

    /// <summary>The forms registered when it is read, in the order they appeared. It is a copy, so a form that registers while a caller walks it does not disturb the walk.</summary>
    public IReadOnlyList<QuasarForm> Forms => _forms.ToArray();

    /// <summary>True when any registered form has unsaved changes.</summary>
    public bool IsDirty
    {
        get
        {
            foreach (var form in _forms)
            {
                if (form.IsDirty)
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Validates every registered form, one after the other, and returns the first form that is not valid,
    /// or <see langword="null"/> when all of them are. Every form is validated even after one fails, so each shows its
    /// errors (and its summary, when it has one) after the same press. A form inside another registered form is checked as
    /// part of that form, once, so its rule runs once; when it is not valid the form around it is the one returned.
    /// </summary>
    public async ValueTask<QuasarForm?> ValidateAsync()
    {
        QuasarForm? firstInvalid = null;
        var forms = _forms.ToArray();
        foreach (var form in forms)
        {
            // The outer form validates the forms inside it as part of its own pass: they stand in its list of fields.
            if (IsInsideOneOf(form, forms))
                continue;

            // A form whose values kept changing while it was checked is not known to be valid.
            if (await form.ValidateSettledAsync() != true)
                firstInvalid ??= form;
        }

        return firstInvalid;
    }

    private static bool IsInsideOneOf(QuasarForm form, QuasarForm[] forms)
    {
        for (var outer = form.ParentForm; outer is not null; outer = outer.ParentForm)
        {
            if (Array.IndexOf(forms, outer) >= 0)
                return true;
        }

        return false;
    }

    internal void Register(QuasarForm form)
    {
        if (!_forms.Contains(form))
            _forms.Add(form);

        Parent?.Register(form);
    }

    internal void Unregister(QuasarForm form)
    {
        _forms.Remove(form);
        Parent?.Unregister(form);
    }
}
