using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.JSInterop;

namespace Quasar.Ui.Components;

/// <summary>
/// Base class for single-line text-like controls that can show an icon or action
/// before or after the input and a clear button.
/// </summary>
/// <typeparam name="T">The bound value type.</typeparam>
/// <remarks>
/// The adornments surround one native input. They are not supported by a
/// multi-line control. A control that uses neither an adornment nor
/// <see cref="Clearable"/> renders the bare input, so its markup is unchanged.
/// </remarks>
public abstract class QuasarInputFieldBase<T> : QuasarFieldBase<T>
{
    /// <summary>The JavaScript runtime used to return focus after a clear.</summary>
    [Inject] private IJSRuntime Js { get; set; } = default!;

    /// <summary>Icon path shown inside the field before the input, for example <see cref="QuasarIcons.Search"/>.</summary>
    [Parameter] public string? StartIcon { get; set; }

    /// <summary>
    /// Icon path shown inside the field after the input. It is decorative unless
    /// <see cref="OnEndIconClick"/> is set, which turns it into a button.
    /// </summary>
    [Parameter] public string? EndIcon { get; set; }

    /// <summary>
    /// Accessible name of the end icon button. Set it whenever
    /// <see cref="OnEndIconClick"/> is used: the button is named "Action" otherwise.
    /// </summary>
    [Parameter] public string? EndIconLabel { get; set; }

    /// <summary>
    /// Raised when the end icon button is pressed. Makes the end icon a button. The button has no handler while the field is
    /// <c language="text">Disabled</c>; it stays usable on a <c language="text">ReadOnly</c> field (for example a copy action).
    /// </summary>
    [Parameter] public EventCallback OnEndIconClick { get; set; }

    /// <summary>
    /// Shows a button that empties the field while it has a value. Clearing
    /// commits the empty value and returns focus to the input.
    /// </summary>
    [Parameter] public bool Clearable { get; set; }

    /// <summary>
    /// How long typing must pause before an immediate field commits, in milliseconds (0 to 10,000).
    /// It has an effect on fields that commit while typing, such as a text field with
    /// <c language="text">Immediate</c>.
    /// </summary>
    [Parameter] public int DebounceMilliseconds { get; set; } = 300;

    /// <inheritdoc />
    protected override int DebounceDelay => Math.Clamp(DebounceMilliseconds, 0, 10_000);

    /// <summary>Accessible name of the clear button.</summary>
    [Parameter] public string ClearLabel { get; set; } = "Clear";

    /// <summary>True when the field has a value that the clear button can remove.</summary>
    protected virtual bool HasClearableValue => !IsEmpty(CurrentValue);

    /// <summary>Commits the empty value. Controls with their own display state override this.</summary>
    protected virtual Task ClearAsync() => SetValueAsync(default!);

    private bool UsesControl =>
        !string.IsNullOrEmpty(StartIcon) || !string.IsNullOrEmpty(EndIcon) || Clearable;

    private bool ShowClear => Clearable && !Disabled && !ReadOnly && HasClearableValue;

    private bool EndIconIsButton => OnEndIconClick.HasDelegate;

    private EventCallback? _endIconClick;

    internal Task EndIconClickWhenAllowedAsync() => Disabled ? Task.CompletedTask : OnEndIconClick.InvokeAsync();

    /// <summary>
    /// Wraps <paramref name="input"/> with the start icon, clear button and end
    /// icon when any of them is configured; otherwise returns it unchanged.
    /// </summary>
    protected RenderFragment Adorned(RenderFragment input)
    {
        if (!UsesControl)
            return input;

        // Built once for each input fragment: the delegate reads the field's current state when it is drawn, so the same one serves
        // every render while the field keeps passing the same input.
        if (_adorned is not null && ReferenceEquals(_adornedInput, input))
            return _adorned;

        _adornedInput = input;
        return _adorned = builder =>
        {
            var hasStart = !string.IsNullOrEmpty(StartIcon);
            var hasEnd = !string.IsNullOrEmpty(EndIcon) || Clearable;

            builder.OpenElement(0, "div");
            var showClear = ShowClear;
            builder.AddAttribute(1, "class", ControlClasses[(hasStart ? 1 : 0) | (hasEnd ? 2 : 0) | (showClear && !string.IsNullOrEmpty(EndIcon) ? 4 : 0)]);

            if (hasStart)
            {
                builder.OpenElement(2, "span");
                builder.AddAttribute(3, "class", "quasar-input-adornment is-start");
                builder.AddAttribute(4, "aria-hidden", "true");
                AddIcon(builder, 30, StartIcon!);
                builder.CloseElement();
            }

            builder.AddContent(6, input);

            if (showClear)
            {
                builder.OpenElement(7, "button");
                builder.AddAttribute(8, "type", "button");
                builder.AddAttribute(9, "class", "quasar-input-action is-clear");
                builder.AddAttribute(10, "aria-label", ClearLabel);
                builder.AddAttribute(11, "title", ClearLabel);
                _clearClick ??= EventCallback.Factory.Create(this, OnClearClickedAsync);
                builder.AddAttribute(12, "onclick", _clearClick.Value);
                AddIcon(builder, 32, QuasarIcons.Close);
                builder.CloseElement();
            }

            if (!string.IsNullOrEmpty(EndIcon))
            {
                if (EndIconIsButton)
                {
                    builder.OpenElement(14, "button");
                    builder.AddAttribute(15, "type", "button");
                    builder.AddAttribute(16, "class", "quasar-input-action is-end");
                    var endLabel = string.IsNullOrWhiteSpace(EndIconLabel) ? "Action" : EndIconLabel;
                    builder.AddAttribute(17, "aria-label", endLabel);
                    builder.AddAttribute(18, "title", endLabel);
                    builder.AddAttribute(19, "disabled", Disabled);
                    // A disabled field's action has no handler at all, so a forged click does nothing. A read-only field keeps
                    // its action (for example a copy button), as documented on OnEndIconClick.
                    // The handler is the field's own and checks Disabled when it runs: Blazor keeps an earlier handler id working
                    // until the browser confirms the new render, so leaving it out of the markup alone does not stop a click.
                    _endIconClick ??= EventCallback.Factory.Create(this, EndIconClickWhenAllowedAsync);
                    builder.AddAttribute(20, "onclick", Disabled ? default : _endIconClick.Value);
                    AddIcon(builder, 34, EndIcon);
                    builder.CloseElement();
                }
                else
                {
                    builder.OpenElement(22, "span");
                    builder.AddAttribute(23, "class", "quasar-input-adornment is-end");
                    builder.AddAttribute(24, "aria-hidden", "true");
                    AddIcon(builder, 36, EndIcon);
                    builder.CloseElement();
                }
            }

            builder.CloseElement();
        };
    }

    private RenderFragment? _adorned;
    private RenderFragment? _adornedInput;
    private EventCallback? _clearClick;

    // The class of the wrapper for each mix of start icon (1), end part (2) and end pair (4), written out once.
    private static readonly string[] ControlClasses = Enumerable.Range(0, 8).Select(static bits =>
        "quasar-input-control"
        + ((bits & 1) != 0 ? " has-start" : string.Empty)
        + ((bits & 2) != 0 ? " has-end" : string.Empty)
        + ((bits & 4) != 0 ? " has-end-pair" : string.Empty)).ToArray();

    private static void AddIcon(RenderTreeBuilder builder, int sequence, string icon)
    {
        builder.OpenComponent<QuasarIcon>(sequence);
        builder.AddComponentParameter(sequence + 1, nameof(QuasarIcon.Icon), icon);
        builder.CloseComponent();
    }

    private bool _refocus;

    // Marked before the clear runs: the render that removes the clear button can happen while the page's ValueChanged handler
    // or a validator still awaits, and focus goes back to the input after that render, not only once they finish.
    private Task OnClearClickedAsync()
    {
        _refocus = true;
        return ClearAsync();
    }

    // Set when the field becomes locked. After that render the script puts the drawn text back into the input when the
    // browser still holds text the user typed and did not commit. The element stays, so a focused field keeps its focus,
    // and nothing is drawn twice: a field that holds nothing typed is left alone by the script.
    private bool _resetInBrowser;

    internal void ResetInputInBrowser() => _resetInBrowser = true;

    /// <inheritdoc />
    /// <remarks>Every input field puts its drawn text back into the browser's input when it locks, so typed text that will
    /// never be committed is not left on screen. Overrides call the base.</remarks>
    protected override void OnPendingEditDropped() => ResetInputInBrowser();

    // The text the input draws now; the script compares the browser's value with it.
    internal virtual string? DrawnInputText => null;

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_resetInBrowser)
        {
            _resetInBrowser = false;
            try
            {
                await Js.InvokeVoidAsync("quasarUi.resetInputValue", CancellationToken.None, FieldId, DrawnInputText ?? string.Empty);
            }
            catch (JSException)
            {
                // The page's script has no reset helper (an older quasar-ui.js): the typed text stays until the next edit.
                Warnings.Once("reset-script", $"Quasar {Warnings.Category}: the page script could not reset a locked field's text; quasar-ui.js may be older than the kit.");
            }
            catch (Exception ex) when (ex is JSDisconnectedException or InvalidOperationException or OperationCanceledException)
            {
                // Prerendering and a lost connection have no input to reset, so there is nothing to put back.
                Warnings.Debug($"Quasar {Warnings.Category}: the locked field's text was not reset ({ex.GetType().Name}).");
            }
        }

        // Focus is moved after the render that removes the clear button, because a
        // control may have replaced its input element in that render.
        if (!_refocus)
            return;

        _refocus = false;
        try
        {
            await Js.InvokeVoidAsync("quasarUi.focus", CancellationToken.None, FieldId);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
        {
            // Focus is a courtesy. Prerendering and a lost circuit have no DOM to focus.
        }
    }
}
