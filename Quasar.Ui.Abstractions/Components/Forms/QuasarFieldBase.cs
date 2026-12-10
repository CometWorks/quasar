using System.Linq.Expressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;

namespace Quasar.Ui.Components;

/// <summary>
/// Base class for native Quasar form controls. Owns value binding, required and
/// asynchronous validation, dirty tracking, and the label, hint and message
/// accessibility wiring.
/// </summary>
/// <typeparam name="T">The bound value type.</typeparam>
/// <remarks>
/// <para>
/// A control commits its value when the user finishes an edit, for example a
/// change event or a selection. Text-like controls with <c language="text">Immediate</c> set
/// commit after a short pause in typing instead, and on blur. Committing raises
/// <see cref="ValueChanged"/> and runs validation.
/// </para>
/// <para>
/// Validation is asynchronous by design. <see cref="Required"/> runs first and
/// short-circuits the delegate for an empty value. The delegate can return one
/// message or several; every message is rendered. A field that keeps a line free for its messages (one with
/// <see cref="Required"/>, a <see cref="Validation"/> rule, <see cref="ErrorText"/> or a model, and
/// <see cref="ShowMessages"/> on) holds them in a polite live region, so a message that appears or changes is
/// announced. A newer run
/// cancels the previous one, and a generation check drops stale completions that
/// arrive after cancellation. A field with neither <see cref="Required"/> nor
/// <see cref="Validation"/> never validates.
/// </para>
/// </remarks>
public abstract class QuasarFieldBase<T> : QuasarStyledComponent, IQuasarField, IQuasarModelField, IDisposable
{
    private const string DefaultRequiredMessage = "This field is required.";

    private readonly string _generatedId = $"quasar-input-{Guid.NewGuid():n}";

    private ValidationRun? _running;
    private int _commitGeneration;
    private QuasarValidationResult _validation;

    // True when _validation is the Required message: the value counted as empty for Required, so the rule did not run.
    private bool _requiredFailed;
    private QuasarFieldMessageSet _setAll = QuasarFieldMessageSet.Empty;
    private QuasarFieldMessageSet _setBase = QuasarFieldMessageSet.Empty;
    private string? _fieldClass;
    private QuasarFieldMessageSet? _fieldClassSet;
    private bool _fieldClassValidating;
    private string? _fieldClassFor;
    private QuasarFieldMessageSet _lastNotified = QuasarFieldMessageSet.Empty;
    private QuasarValidationMessage[] _model = [];
    private string? _lastErrorText;
    private QuasarSeverity _lastErrorSeverity = QuasarSeverity.Error;
    private bool _notifyPending;
    private string? _requiredTemplate;
    private string? _requiredLabel;
    private string? _requiredResolved;
    private EditContext? _context;
    private FieldIdentifier _fieldIdentifier;
    private bool _hasFieldIdentifier;
    private EventHandler<ValidationStateChangedEventArgs>? _contextHandler;
    private T _baseline = default!;
    private int _generation;
    private bool _baselineCaptured;
    private bool _baselineWaitsForValue;
    private bool _parametersSeen;
    private bool _lastRequired;
    private bool _lastDisabled;
    private QuasarValidator<T>? _lastValidation;
    private bool _lastReadOnly;
    private string? _refusedExpression;
    private bool _validateOnLoad;
    private bool _touched;
    private bool _pending;
    private bool _validatedCurrent;
    private bool _disposed;
    private string? _inputError;
    private TimeProvider? _clock;

    /// <summary>The form that owns this field, when the field is inside one.</summary>
    [CascadingParameter] public QuasarForm? Form { get; set; }

    /// <summary>The bound value.</summary>
    [Parameter] public T Value { get; set; } = default!;

    /// <summary>Raised when the user commits a new value.</summary>
    [Parameter] public EventCallback<T> ValueChanged { get; set; }

    /// <summary>
    /// Visible label, also used as the accessible name. A field with no label has no name for assistive technology unless the
    /// page passes <c language="html">aria-label</c> or <c language="html">aria-labelledby</c>; the log says so, once.
    /// </summary>
    [Parameter] public string? Label { get; set; }

    /// <summary>Marks the value as required and renders the required marker.</summary>
    [Parameter] public bool Required { get; set; }

    /// <summary>
    /// Asynchronous validation rule. It runs after <see cref="Required"/> and
    /// receives a token that is cancelled when the value changes or a newer
    /// validation starts. The rule must honour the token: one that never ends keeps the field validating and a form's submit
    /// waiting, and nothing times it out.
    /// </summary>
    [Parameter] public QuasarValidator<T>? Validation { get; set; }

    /// <summary>Disables the control. A disabled control is not validated.</summary>
    [Parameter] public bool Disabled { get; set; }

    /// <summary>
    /// Makes the control read-only. Native selects, checkboxes and radio buttons
    /// have no read-only state, so those controls render as disabled.
    /// </summary>
    [Parameter] public bool ReadOnly { get; set; }

    /// <summary>
    /// Called after the field's own blur handling, which commits a pending edit
    /// or validates the value and marks the field as touched. Pages written
    /// against the upstream fields pass their handler here.
    /// </summary>
    [Parameter] public EventCallback<FocusEventArgs> OnBlur { get; set; }

    /// <summary>Helper text shown below the control.</summary>
    [Parameter] public string? Hint { get; set; }

    /// <summary>Placeholder text for the native input.</summary>
    [Parameter] public string? Placeholder { get; set; }

    /// <summary>Explicit element id. Generated when omitted.</summary>
    [Parameter] public string? Id { get; set; }

    /// <summary>
    /// The message shown when a <see cref="Required"/> field is empty. It can contain <c language="text">{0}</c>, which
    /// becomes the <see cref="Label"/>, for example <c language="text">"{0} is required."</c>. When it is not set, the
    /// form's <see cref="QuasarForm.RequiredMessage"/> is used, and then "This field is required.".
    /// </summary>
    [Parameter] public string? RequiredMessage { get; set; }

    /// <summary>
    /// The text shown when this field's <see cref="Validation"/> throws instead of answering. When it is not set the form's
    /// <see cref="QuasarForm.ValidationFailedMessage"/> is used, and then "Validation failed. Try again.".
    /// </summary>
    [Parameter] public string? ValidationFailedMessage { get; set; }

    /// <summary>
    /// A message from the page, shown first and at once, with no validation run. Use it for an error that only the page
    /// knows about, such as a name the server rejected. <see langword="null"/> or empty clears it. With the default
    /// <see cref="ErrorSeverity"/> it makes the field invalid, so it counts in the form's validity and summary.
    /// </summary>
    [Parameter] public string? ErrorText { get; set; }

    /// <summary>
    /// How serious <see cref="ErrorText"/> is. Only <see cref="QuasarSeverity.Error"/>, the default, makes the field
    /// invalid; a warning or an information message is shown and never stops a save.
    /// </summary>
    [Parameter] public QuasarSeverity ErrorSeverity { get; set; } = QuasarSeverity.Error;

    /// <summary>
    /// Whether the message line is drawn. When false the messages are hidden visually but stay in the page for screen
    /// readers, the field still turns invalid, and the form summary still lists them. Use it when the reason is shown
    /// somewhere else, for example in a summary under a group of fields.
    /// </summary>
    [Parameter] public bool ShowMessages { get; set; } = true;

    /// <summary>
    /// Raised when the field's set of messages changes, with the field's real state: valid or not, the worst severity and
    /// every message. It is raised for validation results, for <see cref="ErrorText"/> changes and for messages from a
    /// model's attribute validation, and not on every render. Use it to enable a Save button or to move focus.
    /// </summary>
    [Parameter] public EventCallback<QuasarFieldValidation> OnValidated { get; set; }

    /// <summary>
    /// Names the model property the field edits. <c language="text">@bind-Value</c> supplies it. When the field is in a form
    /// with a model or an edit context, it is how messages from the model's attribute validation, such as
    /// <c language="text">[Required]</c> or <c language="text">[Range]</c>, reach this field.
    /// </summary>
    [Parameter] public Expression<Func<T>>? ValueExpression { get; set; }

    /// <summary>
    /// The edit context of the surrounding <see cref="QuasarForm"/> (with a model) or of a native
    /// <c language="text">EditForm</c>, when there is one.
    /// </summary>
    [CascadingParameter] public EditContext? EditContext { get; set; }

    /// <summary>The current value, including an edit that is not committed yet.</summary>
    protected T CurrentValue { get; private set; } = default!;

    /// <summary>True while an edit is waiting for the debounce to commit.</summary>
    protected bool HasPendingEdit => _pending;

    /// <summary>
    /// Runs when the field becomes <see cref="Disabled"/> or <see cref="ReadOnly"/>: an edit the user had not committed yet is
    /// dropped, and the field shows its value again. A control that keeps typed text of its own (a text counter, a half-typed
    /// number) clears it here, and recreates its input when the browser would otherwise keep showing the typed text.
    /// </summary>
    protected virtual void OnPendingEditDropped()
    {
    }

    /// <summary>
    /// Drops an edit that is not committed yet, so a pause in typing does not commit it, and shows the field's value again.
    /// Used when the text being typed is not a value to commit, for example a number outside <c language="text">Min</c> and <c language="text">Max</c>.
    /// </summary>
    protected void DiscardPendingEdit()
    {
        CancelCommitTimer();
        if (!_pending)
            return;

        _pending = false;
        CurrentValue = Value;
        Form?.NotifyFieldChanged();
    }

    // The clock the commit pause (and a control's own pauses) wait on. It comes from the app's services (AddQuasarUi
    // registers TimeProvider.System, tests register a fake one); a host that registers none uses the system clock.
    internal TimeProvider Clock => _clock ??= QuasarServices?.GetService(typeof(TimeProvider)) as TimeProvider ?? TimeProvider.System;

    // A problem the control found in what the user typed, such as text that is not a colour. It is one of the field's error
    // messages: it is drawn and announced with the others, and it keeps the field and its form invalid, so a save cannot take
    // the old value while the message is on screen. The control clears it when the user enters a value it can take or the
    // page sets a new value; the field clears it when it locks.
    internal void SetInputError(string? message)
    {
        var next = string.IsNullOrWhiteSpace(message) ? null : message;
        if (string.Equals(next, _inputError, StringComparison.Ordinal))
            return;

        _inputError = next;
        RebuildSets();
        _notifyPending = true;
        Form?.NotifyFieldChanged();
    }

    // Raises OnValidated for a change of messages made outside a parameter set, such as an input error set by an event handler.
    internal async Task NotifyMessagesChangedAsync()
    {
        if (!_notifyPending)
            return;

        _notifyPending = false;
        await NotifyValidatedAsync();
    }

    // True for a control that can report an input error, so its message line is kept free for it.
    internal virtual bool ReportsInputErrors => false;

    /// <summary>
    /// The texts of the error messages to show. A value that fails validation shows its
    /// messages from the first render, including one loaded from a stored
    /// configuration. A field that has no value (nothing, empty text or an empty list) and has not been touched shows
    /// none, and neither does an untouched field whose only message is the <see cref="Required"/> one, so a new form does
    /// not open full of errors, although it is not valid. A value such as a switch that is off or a rating of 0 is a value:
    /// what <see cref="Validation"/> says about it is shown from the first render. A warning or an
    /// information message is not in this list; see <see cref="Messages"/>.
    /// </summary>
    public IReadOnlyList<string> Errors => (ShowsValidation ? _setAll : _setBase).ErrorList;

    /// <summary>
    /// Every message to show, whatever its severity: the page's <see cref="ErrorText"/>, messages from a model's
    /// attribute validation, then the messages of the validation rule.
    /// </summary>
    public IReadOnlyList<QuasarValidationMessage> Messages => (ShowsValidation ? _setAll : _setBase).MessageList;

    /// <summary>The first error to show, if any.</summary>
    public string? Error => Errors.Count == 0 ? null : Errors[0];

    /// <inheritdoc />
    /// <remarks>
    /// Reflects the validation result from the first render, whether or not its
    /// messages are shown yet. Only an error makes a field invalid. The page's error text and a model's messages
    /// do not count while the field is disabled, as a validation rule does not run for it.
    /// </remarks>
    public bool IsValid => !IsValidating && !_setAll.HasError;

    // An empty field the user has not touched is not shown as an error yet. A value
    // the field holds, such as one loaded from a stored configuration, is. The Required message waits for the user while the
    // value counts as empty for Required (a switch that is off, a rating of 0, a code half typed); what the rule says about
    // such a value is shown at once, as it is for any other value the field holds.
    private bool ShowsValidation => _validation.HasMessages
        && (_touched || (_requiredFailed ? !IsEmpty(CurrentValue) : !HasNoValue(CurrentValue)));

    /// <inheritdoc />
    public bool IsValidating { get; private set; }

    /// <inheritdoc />
    public bool IsDirty =>
        _baselineCaptured && !ValuesEqual(CurrentValue, _baseline);

    /// <summary>Element id used by the label and the native input.</summary>
    string? IQuasarField.ElementId => FieldId;

    /// <summary>
    /// True for a field that can show an error, so its message line is kept free and an error
    /// appearing does not push the content below it down.
    /// </summary>
    protected bool ReserveMessages =>
        ShowMessages && (Required || Validation is not null || !string.IsNullOrWhiteSpace(ErrorText) || _hasFieldIdentifier
            || ReportsInputErrors);

    /// <summary>The id used for the input element.</summary>
    protected string FieldId => string.IsNullOrWhiteSpace(Id) ? _generatedId : Id;

    // The ids and the description are made when the field id, the hint or the messages change, not on every render.
    private string? _hintId;
    private string? _messagesId;
    private string? _idsFor;

    /// <summary>Element id of the hint.</summary>
    protected string HintId
    {
        get
        {
            EnsureIds();
            return _hintId!;
        }
    }

    /// <summary>Element id of the message container.</summary>
    protected string MessagesId
    {
        get
        {
            EnsureIds();
            return _messagesId!;
        }
    }

    private void EnsureIds()
    {
        var id = FieldId;
        if (string.Equals(id, _idsFor, StringComparison.Ordinal))
            return;

        _idsFor = id;
        _hintId = id + "-hint";
        _messagesId = id + "-messages";
    }

    /// <summary>
    /// <c language="text">"true"</c> when the field is <see cref="Required"/>, otherwise <see langword="null"/>. A control puts it
    /// as <c language="html">aria-required</c> on the element that carries a role that supports it (a text box, a select, a radio
    /// group), because the asterisk beside the label is hidden from assistive technology. The native
    /// <c language="html">required</c> attribute is not used: it would turn on the browser's own validation.
    /// </summary>
    protected string? AriaRequired => Required ? "true" : null;

    /// <summary>Space-separated ids referenced by <c language="html">aria-describedby</c>.</summary>
    protected string? DescribedBy
    {
        get
        {
            var hint = string.IsNullOrWhiteSpace(Hint) ? null : HintId;
            var hasMessages = Messages.Count != 0;

            // Worked out again only when its parts change, not on every render.
            if (_describedBuilt && string.Equals(hint, _describedHint, StringComparison.Ordinal) && hasMessages == _describedMessages)
                return _described;

            _describedBuilt = true;
            _describedHint = hint;
            _describedMessages = hasMessages;
            return _described = (hint, hasMessages) switch
            {
                (null, false) => null,
                (not null, false) => hint,
                (null, true) => MessagesId,
                _ => hint + " " + MessagesId,
            };
        }
    }

    private string? _described;
    private string? _describedHint;
    private bool _describedMessages;
    private bool _describedBuilt;

    /// <summary>Class list applied to the field wrapper.</summary>
    protected string FieldClass
    {
        get
        {
            var shown = ShowsValidation ? _setAll : _setBase;

            // Worked out again only when what it is made of changes, not on every render.
            if (_fieldClass is not null && ReferenceEquals(shown, _fieldClassSet) && IsValidating == _fieldClassValidating
                && string.Equals(Class, _fieldClassFor, StringComparison.Ordinal))
            {
                return _fieldClass;
            }

            var classes = "quasar-input";
            if (shown.Errors.Length > 0)
                classes += " is-invalid";
            else if (shown.Worst is { } worst)
            {
                classes += worst switch
                {
                    QuasarSeverity.Warning => " has-warning",
                    QuasarSeverity.Info => " has-info",
                    QuasarSeverity.Success => " has-success",
                    _ => string.Empty,
                };
            }

            if (IsValidating)
                classes += " is-validating";
            if (!string.IsNullOrWhiteSpace(Class))
                classes += " " + Class;

            _fieldClassSet = shown;
            _fieldClassValidating = IsValidating;
            _fieldClassFor = Class;
            return _fieldClass = classes;
        }
    }

    // True once the field has joined its form.
    private bool _registered;

    // A field joins its form on the first parameter set as well as in OnInitialized, so a derived field that overrides
    // OnInitialized without calling base still counts in the form's validity, dirty tracking and summary. The second call
    // does nothing.
    private void RegisterField()
    {
        if (_registered)
            return;

        _registered = true;
        Form?.RegisterField(this);
    }

    /// <inheritdoc />
    protected override void OnInitialized() => RegisterField();

    // True for a control whose element has no name of its own when Label is empty. A control that supplies a fallback name
    // (a radio group's "Options", a rating's "Rating") or names its inner elements itself returns false.
    internal virtual bool NeedsAccessibleName => true;

    private bool _nameChecked;

    // A field with no Label draws no label element, and nothing else names it: a screen reader reads only its type. One
    // line in the log, once per kind of control, says so, unless the page names it with aria-label or aria-labelledby.
    // A placeholder is not a name.
    private void CheckAccessibleName()
    {
        if (_nameChecked)
            return;

        _nameChecked = true;
        if (!NeedsAccessibleName || !string.IsNullOrWhiteSpace(Label))
            return;

        if (AdditionalAttributes is { } extra)
        {
            foreach (var key in extra.Keys)
            {
                if (string.Equals(key, "aria-label", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, "aria-labelledby", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        Warnings.Once("no-name",
            $"Quasar {Warnings.Category}: a field has no Label and no aria-label or aria-labelledby, so assistive technology has no name "
            + "for it. Set Label (it is also drawn), or pass aria-label.");
    }

    /// <inheritdoc />
    protected override void OnParametersSet()
    {
        RegisterField();
        CheckAccessibleName();

        // The page's error text, the disabled state and the edit context all feed the messages the field shows.
        var disabledChanged = _parametersSeen && Disabled != _lastDisabled;
        var errorTextChanged = !string.Equals(ErrorText, _lastErrorText, StringComparison.Ordinal)
            || ErrorSeverity != _lastErrorSeverity;
        var connectionChanged = ConnectContext();
        if (errorTextChanged || disabledChanged || connectionChanged)
        {
            _lastErrorText = ErrorText;
            _lastErrorSeverity = ErrorSeverity;
            RebuildSets();
            _notifyPending = true;

            // The page changed what makes the field invalid without any validation run, so the form's validity may have changed too.
            if (_parametersSeen)
                Form?.NotifyFieldChanged();
        }

        // Required and Disabled decide what the current value is checked against, so a
        // change to either checks it again, for example when a page switches a field off
        // together with the feature it belongs to.
        if (_parametersSeen && (Required != _lastRequired || Disabled != _lastDisabled))
            _validateOnLoad = true;

        // A rule the page removed must not leave its messages behind: the field re-runs once without it.
        if (_parametersSeen && Validation is null && _lastValidation is not null && _validation.HasMessages)
            _validateOnLoad = true;
        _lastValidation = Validation;

        // A field that becomes disabled or read-only drops an edit the user had not committed yet, so a change typed just
        // before the page locked the field can never reach the model afterwards.
        var locked = _parametersSeen && (Disabled || ReadOnly) && !(_lastDisabled || _lastReadOnly);
        var dropped = false;
        if (_pending && locked)
        {
            CancelCommitTimer();
            _pending = false;
            dropped = true;
        }

        _lastRequired = Required;
        _lastDisabled = Disabled;
        _lastReadOnly = ReadOnly;

        // An uncommitted edit is the newer truth; a parent re-render must not
        // overwrite what the user is still typing.
        if (_pending)
            return;

        // The first value, and any value the parent changes afterwards, such as data
        // loaded into the form later, is validated without waiting for the user.
        var arrived = !_parametersSeen || !ValuesEqual(CurrentValue, Value);
        _parametersSeen = true;
        CurrentValue = Value;

        if (locked)
        {
            // Text the user typed and did not commit is gone now: the control shows the model's value again, and a problem the
            // control found in that text goes with it.
            SetInputError(null);
            OnPendingEditDropped();

            // The edit that was dropped had told the form the field was edited; the field is back at its value now.
            if (dropped)
                Form?.NotifyFieldChanged();
        }

        // A form that asked for the baseline before the first value arrived (a field that joins a drawn form) gets the value
        // the field starts with, so it does not count as edited from the first moment.
        if (_baselineWaitsForValue)
        {
            _baselineWaitsForValue = false;
            CaptureBaseline();
        }

        if (arrived)
        {
            _validatedCurrent = false;
            _validateOnLoad = true;
        }
    }

    /// <inheritdoc />
    protected override async Task OnParametersSetAsync()
    {
        if (_notifyPending)
        {
            _notifyPending = false;
            await NotifyValidatedAsync();
        }

        if (!_validateOnLoad)
            return;

        _validateOnLoad = false;
        await RunValidationAsync();
    }

    /// <summary>
    /// Commits a value now: raises <see cref="ValueChanged"/> and validates.
    /// </summary>
    /// <remarks>Does nothing while the field is <see cref="Disabled"/> or <see cref="ReadOnly"/>: a locked field takes no value from the browser.</remarks>
    protected Task SetValueAsync(T value)
    {
        // A disabled or read-only field takes no value from the browser. The markup already disables the control, but
        // on Blazor Server a forged event can still arrive, so the rule is enforced here for every field.
        if (Disabled || ReadOnly)
            return Task.CompletedTask;

        // The value is already committed and validated, for example when the browser's change event at the end of an edit
        // repeats what a pause in typing committed: nothing is raised or validated a second time.
        if (!_pending && _validatedCurrent && _parametersSeen && ValuesEqual(CurrentValue, value))
        {
            CancelCommitTimer();
            _touched = true;
            return Task.CompletedTask;
        }

        CancelCommitTimer();
        CurrentValue = value;
        _touched = true;
        _validatedCurrent = false;

        // A validation still running belongs to the value this one replaces: its result must not be applied to this value
        // while ValueChanged runs.
        DropRunningValidation();
        Form?.NotifyFieldEdited();
        return CommitAsync();
    }

    /// <summary>
    /// Records an edit without committing it. The value is committed after a
    /// pause in typing, or when the control loses focus.
    /// </summary>
    /// <remarks>Does nothing while the field is <see cref="Disabled"/> or <see cref="ReadOnly"/>, and an edit not yet committed is
    /// dropped when the field becomes locked.</remarks>
    protected void EditValue(T value) => RecordEdit(value, commitAfterPause: true);

    // Records an edit that only the end of the edit commits: leaving the field, or a validation such as the form's submit.
    // No pause in typing commits it. Used for a value the user may still be in the middle of, such as a date field that
    // reads as empty while a part of the date is typed again.
    internal void HoldEdit(T value) => RecordEdit(value, commitAfterPause: false);

    private void RecordEdit(T value, bool commitAfterPause)
    {
        if (Disabled || ReadOnly)
            return;

        CurrentValue = value;
        _pending = true;
        _touched = true;
        _validatedCurrent = false;
        DropRunningValidation();
        Form?.NotifyFieldEdited();
        Form?.NotifyFieldChanged();
        if (commitAfterPause)
            StartCommitTimer();
        else
            CancelCommitTimer();
    }

    // A validation that is still running belongs to the value the user just replaced.
    // Cancel it and make its result stale, so a slow check of the old value cannot show
    // its message while the user types. The commit validates the new value.
    private void DropRunningValidation()
    {
        var running = _running;
        if (running is null)
            return;

        _generation++;
        _running = null;
        _ = CancelRunAsync(running);
        IsValidating = false;
    }

    /// <summary>
    /// Commits a pending edit without marking the field as blurred or validated,
    /// for a key that commits in place, such as Enter in a text field.
    /// </summary>
    protected Task CommitPendingEditAsync()
    {
        if (!_pending)
            return Task.CompletedTask;

        CancelCommitTimer();
        return CommitAsync();
    }

    /// <summary>
    /// Commits any pending edit, or validates once when the value was never
    /// validated, when the native input loses focus. Leaving the field also marks
    /// it as touched, so an empty required field shows its message.
    /// </summary>
    protected async Task OnBlurAsync(FocusEventArgs? args = null)
    {
        _touched = true;

        if (_pending)
        {
            CancelCommitTimer();
            await CommitAsync();
        }
        else if (!_validatedCurrent)
        {
            await RunValidationAsync();
        }
        else
        {
            StateHasChanged();
        }

        if (OnBlur.HasDelegate)
            await OnBlur.InvokeAsync(args ?? new FocusEventArgs { Type = "blur" });
    }

    /// <inheritdoc />
    public async Task ValidateAsync()
    {
        _touched = true;

        // A field made of inner fields first commits what the user left in them, such as a date cleared in a date range.
        await CommitInnerEditsAsync();

        if (_pending)
        {
            CancelCommitTimer();
            await CommitAsync();
            return;
        }

        await RunValidationAsync();
    }

    bool IQuasarModelField.TryGetModelField(EditContext context, out FieldIdentifier field, out bool disabled)
    {
        field = _fieldIdentifier;
        disabled = Disabled;
        return _hasFieldIdentifier && ReferenceEquals(_context, context);
    }

    // Overridden by a field built from inner fields that do not report to the form themselves.
    internal virtual Task CommitInnerEditsAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public void CaptureBaseline()
    {
        // Before the first parameters are applied the value is still the type's default, which is not what the field starts with.
        if (!_parametersSeen)
        {
            _baselineWaitsForValue = true;
            return;
        }

        _baseline = CurrentValue;
        _baselineCaptured = true;
    }

    /// <summary>
    /// Returns true when two values count as the same value. The default is the
    /// type's own equality, which is by reference for a collection. A control whose
    /// value is a collection overrides this to compare the content, so a parent that
    /// passes a new collection with the same items on every render does not make the
    /// field validate again or look edited.
    /// </summary>
    protected virtual bool ValuesEqual(T left, T right) =>
        EqualityComparer<T>.Default.Equals(left, right);

    /// <summary>
    /// Returns true when <paramref name="value"/> counts as empty for
    /// <see cref="Required"/>. Controls override this for their own value type.
    /// </summary>
    protected virtual bool IsEmpty(T value) => HasNoValue(value);

    // No value at all: nothing, empty text or an empty list. A control's own IsEmpty can count more as empty for Required,
    // such as a switch that is off, but such a value is still one the field holds.
    private static bool HasNoValue(T value) => value switch
    {
        null => true,
        string text => string.IsNullOrWhiteSpace(text),
        System.Collections.ICollection collection => collection.Count == 0,
        _ => false,
    };

    private async Task CommitAsync()
    {
        _pending = false;

        // The timer, a blur or a validation can reach here after the page locked the field: the edit is not committed then.
        if (Disabled || ReadOnly)
            return;

        await ValueChanged.InvokeAsync(CurrentValue);

        // The page has stored the value in its model by now, so the model's attribute validation sees the new value.
        if (_context is not null && _hasFieldIdentifier)
            _context.NotifyFieldChanged(_fieldIdentifier);

        Form?.NotifyFieldChanged();
        await RunValidationAsync();
    }

    /// <summary>How long typing must pause before an edit is committed, in milliseconds.</summary>
    protected virtual int DebounceDelay => 300;

    private void StartCommitTimer() => _ = CommitAfterPauseAsync(++_commitGeneration);

    private async Task CommitAfterPauseAsync(int generation)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(DebounceDelay), Clock, CancellationToken.None);

        // A newer edit, a commit made some other way, or disposal bumps the generation, so this
        // timer is stale and does nothing.
        if (_disposed || generation != _commitGeneration)
            return;

        try
        {
            await CommitAsync();
        }
        catch (Exception ex)
        {
            await DispatchExceptionAsync(ex);
        }
    }

    private void CancelCommitTimer() => _commitGeneration++;

    private async Task RunValidationAsync()
    {
        if (_disposed)
            return;

        _validatedCurrent = true;
        var generation = ++_generation;

        // Each run owns its cancellation source and disposes it when it ends. The field only holds a way to cancel the
        // run in flight. The run before this one is cancelled before this one calls the validator.
        var previous = _running;
        _running = null;
        if (previous is not null)
            _ = CancelRunAsync(previous);

        await ValidateRunAsync(generation);
    }

    // Cancels a run that has been taken out of _running, without waiting for it: CancelAsync marks the token cancelled
    // before it returns, so the old run is cancelled before the caller goes on, and the token's callbacks then run on
    // their own. A callback that throws reaches the renderer like a handler's. Dispose cannot use this (it would leave
    // work behind a disposed component), so it uses the synchronous Cancel.
    private async Task CancelRunAsync(ValidationRun run)
    {
        try
        {
            await run.Source.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The run has already finished and released its source.
        }
        catch (AggregateException ex)
        {
            await DispatchExceptionAsync(ex);
        }
    }

    private async Task ValidateRunAsync(int generation)
    {
        // A disabled field is not validated: the user cannot change its value, so it
        // cannot be fixed, and it must not keep the form from being valid.
        if (Disabled || (!Required && Validation is null))
        {
            if (_validation.HasMessages || IsValidating)
            {
                _validation = default;
                _requiredFailed = false;
                IsValidating = false;
                RebuildSets();
                Form?.NotifyFieldChanged();
                StateHasChanged();
                await NotifyValidatedAsync();
            }

            return;
        }

        using var cts = new CancellationTokenSource();
        _running = new ValidationRun(cts);

        IsValidating = true;
        Form?.NotifyFieldChanged();
        StateHasChanged();

        // Required runs first and short-circuits the rule for an empty value.
        var requiredFailed = Required && IsEmpty(CurrentValue);
        QuasarValidationResult result;
        try
        {
            if (requiredFailed)
                result = ResolveRequiredMessage();
            else if (Validation is null)
                result = QuasarValidationResult.Valid;
            else
                result = await Validation(CurrentValue, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (generation == _generation)
            {
                IsValidating = false;
                Form?.NotifyFieldChanged();
                StateHasChanged();
            }

            return;
        }
        catch (Exception ex)
        {
            // A run that was cancelled (the user typed again) is dropped below whatever it threw: an exception its abort caused,
            // such as a disposed object or an aborted request, is not a failing rule and is not written to the log.
            if (!cts.IsCancellationRequested)
                Warnings.Error("validation", $"Quasar {Warnings.Category} '{QuasarWarnings.Clean(FieldId)}': its validation rule threw.", ex);

            result = ResolveValidationFailedMessage();
        }

        if (generation != _generation || cts.IsCancellationRequested)
            return;

        _running = null;

        _validation = result;
        _requiredFailed = requiredFailed;
        IsValidating = false;
        RebuildSets();

        Form?.NotifyFieldChanged();
        StateHasChanged();
        await NotifyValidatedAsync();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Cancels the validation in flight and releases the field.</summary>
    /// <param name="disposing">True when called from <see cref="Dispose()"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        _disposed = true;
        if (!disposing)
            return;

        DisconnectContext();
        CancelCommitTimer();
        var running = _running;
        _running = null;
        if (running is not null)
        {
            try
            {
                running.Source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run has already finished and released its source.
            }
            catch (AggregateException failure)
            {
                // A rule's cancellation callback threw; disposal must still finish.
                Warnings.Error("dispose", $"Quasar {Warnings.Category} '{QuasarWarnings.Clean(FieldId)}': a validation cancellation callback threw while the field was removed.", failure);
            }
        }

        Form?.UnregisterField(this);
    }

    // What a field shows when its own rule throws: its own text, the form's, or the default.
    private string ResolveValidationFailedMessage()
    {
        if (!string.IsNullOrWhiteSpace(ValidationFailedMessage))
            return ValidationFailedMessage;

        var formText = Form?.ValidationFailedMessage;
        return !string.IsNullOrWhiteSpace(formText) ? formText : QuasarRequiredText.ValidationFailed;
    }

    // The text a required field shows. Built when the template or the label changes, not on every failure.
    private string ResolveRequiredMessage()
    {
        var template = DefaultRequiredMessage;
        if (!string.IsNullOrWhiteSpace(RequiredMessage))
            template = RequiredMessage;
        else if (!string.IsNullOrWhiteSpace(Form?.RequiredMessage))
            template = Form.RequiredMessage;

        if (_requiredResolved is not null
            && string.Equals(_requiredTemplate, template, StringComparison.Ordinal)
            && string.Equals(_requiredLabel, Label, StringComparison.Ordinal))
        {
            return _requiredResolved;
        }

        var resolved = string.IsNullOrWhiteSpace(Label) && QuasarRequiredText.NeedsLabel(template)
            ? DefaultRequiredMessage
            : QuasarRequiredText.ApplyLabel(template, Label);

        // A template that is only "{0}" on a field with no label would give an empty text, and an empty text counts as valid.
        if (string.IsNullOrWhiteSpace(resolved))
            resolved = DefaultRequiredMessage;

        _requiredTemplate = template;
        _requiredLabel = Label;
        _requiredResolved = resolved;
        return resolved;
    }

    // The messages the field can show, built once per change and never per render.
    private void RebuildSets()
    {
        _setBase = Compose(includeValidation: false);
        _setAll = Compose(includeValidation: true);
    }

    private QuasarFieldMessageSet Compose(bool includeValidation)
    {
        var text = ErrorText;
        var hasText = !string.IsNullOrWhiteSpace(text);
        var validation = includeValidation ? _validation.Messages : Array.Empty<QuasarValidationMessage>();
        var inputError = _inputError;
        var count = (hasText ? 1 : 0) + (inputError is null ? 0 : 1) + _model.Length + validation.Count;
        if (count == 0)
            return QuasarFieldMessageSet.Empty;

        var messages = new QuasarValidationMessage[count];
        var index = 0;
        var externalError = false;
        var validationError = false;
        var errorCount = 0;
        var worst = QuasarSeverity.Normal;

        if (hasText && text is not null)
        {
            messages[index++] = new QuasarValidationMessage(text, ErrorSeverity);
            externalError |= ErrorSeverity == QuasarSeverity.Error;
        }

        // The control's own finding about typed text is shown whether or not the field was validated yet, and it always
        // holds the field invalid: the field clears it when it locks, so it never sits on a disabled field.
        var ownError = inputError is not null;
        if (inputError is not null)
            messages[index++] = new QuasarValidationMessage(inputError);

        foreach (var message in _model)
            messages[index++] = message;

        for (var position = 0; position < validation.Count; position++)
            messages[index++] = validation[position];

        var firstValidation = count - validation.Count;
        for (var position = 0; position < messages.Length; position++)
        {
            var message = messages[position];
            if (message.Severity > worst)
                worst = message.Severity;

            if (!message.IsBlocking)
                continue;

            errorCount++;
            if (position >= firstValidation)
                validationError = true;
            else
                externalError = true;
        }

        // The page's error text and a model's messages do not hold a disabled field invalid, as a rule does not run for it.
        // So that the field, the form and the summary agree, such a field also lists no errors: its messages are still
        // drawn, but it is not marked invalid and the summary does not name it.
        var hasError = validationError || ownError || (externalError && !Disabled);
        var errors = errorCount == 0 || !hasError ? Array.Empty<string>() : new string[errorCount];
        var errorIndex = 0;
        if (errors.Length > 0)
        {
            foreach (var message in messages)
            {
                if (message.IsBlocking)
                    errors[errorIndex++] = message.Text;
            }
        }

        return new QuasarFieldMessageSet(messages, errors, worst, hasError);
    }

    // Raises OnValidated when the field's real set of messages differs from the last one it reported.
    private async Task NotifyValidatedAsync()
    {
        var set = _setAll;
        if (IsValidating || ReferenceEquals(set, _lastNotified))
            return;

        var unchanged = set.HasError == _lastNotified.HasError
            && set.Messages.AsSpan().SequenceEqual(_lastNotified.Messages);
        _lastNotified = set;
        if (unchanged || !OnValidated.HasDelegate)
            return;

        try
        {
            await OnValidated.InvokeAsync(new QuasarFieldValidation(!set.HasError, set.Worst, set.MessageList));
        }
        catch (Exception ex)
        {
            await DispatchExceptionAsync(ex);
        }
    }

    // Subscribes once to the edit context for the property this field edits. Returns true when the messages it holds changed.
    // The same component can be handed a different property later (an unkeyed list of rows that lost a row in the middle),
    // so while connected the bound expression is checked again on each parameter set and the field reconnects to the new one.
    private bool ConnectContext()
    {
        var context = EditContext;
        if (_boundField is { } bound)
            return ConnectBoundField(context, bound);

        var expression = ValueExpression;
        if (ReferenceEquals(context, _context) && (expression is null || (_hasFieldIdentifier && EditsSameField(expression))))
            return false;

        // The same refused expression is not tried, and not logged, again on every parameter set. Razor builds a new expression
        // object each render, so it is compared by its text, which is only built while one is refused.
        if (_refusedExpression is not null && ReferenceEquals(context, _context) && expression is not null
            && string.Equals(expression.ToString(), _refusedExpression, StringComparison.Ordinal))
        {
            return false;
        }

        var cleared = DisconnectContext();
        _context = context;
        if (context is null || expression is null)
            return cleared;

        try
        {
            _fieldIdentifier = FieldIdentifier.Create(expression);
            _refusedExpression = null;
        }
        catch (ArgumentException)
        {
            _refusedExpression = expression.ToString();
            // Native inputs refuse such an expression too. The field keeps working without the model's messages, and the log
            // says which field it is and what to bind instead: a throw while drawing would end a Blazor Server user's connection.
            if (Warnings.Claim("expression", _refusedExpression))
            {
                Warnings.Warning(
                    $"Quasar {Warnings.Category} '{QuasarWarnings.Clean(FieldId)}': it is inside an edit context and its bound expression is not a property "
                    + "or field of a model (for example a dictionary or array element), so model validation messages do not reach it. "
                    + "Bind it to a property of the model.");
            }
            return cleared;
        }

        _hasFieldIdentifier = true;
        _contextHandler ??= OnModelValidationStateChanged;
        context.OnValidationStateChanged += _contextHandler;
        return RefreshModelMessages() || cleared;
    }

    // The model property a wrapping control (the combobox, whose own value is text) says this field stands for. It replaces
    // ValueExpression, which names a property of another type.
    private FieldIdentifier? _boundField;

    /// <summary>
    /// Tells the field which model property it stands for, or <see langword="null"/> for none (then <see cref="ValueExpression"/>
    /// decides again). Used by a control that wraps this one and edits a value of another type than this field's text.
    /// </summary>
    internal void BindModelField(FieldIdentifier? field)
    {
        if (_boundField.Equals(field))
            return;

        _boundField = field;
        var cleared = false;
        if (field is null)
            cleared = DisconnectContext();

        if (!ConnectContext() && !cleared)
            return;

        RebuildSets();
        Form?.NotifyFieldChanged();
        StateHasChanged();
        _ = NotifyBoundChangeAsync();
    }

    private async Task NotifyBoundChangeAsync()
    {
        try
        {
            await NotifyValidatedAsync();
        }
        catch (Exception ex)
        {
            await DispatchExceptionAsync(ex);
        }
    }

    private bool ConnectBoundField(EditContext? context, FieldIdentifier bound)
    {
        if (ReferenceEquals(context, _context) && _hasFieldIdentifier && bound.Equals(_fieldIdentifier))
            return false;

        var cleared = DisconnectContext();
        _context = context;
        if (context is null)
            return cleared;

        _fieldIdentifier = bound;
        _refusedExpression = null;
        _hasFieldIdentifier = true;
        _contextHandler ??= OnModelValidationStateChanged;
        context.OnValidationStateChanged += _contextHandler;
        return RefreshModelMessages() || cleared;
    }

    // True when the expression still names the property the field is connected to: the same model object and member name.
    // Razor builds a new expression object on each render, so the reference cannot be compared.
    private bool EditsSameField(Expression<Func<T>> expression)
    {
        // The usual shapes are read from the tree: building the identifier compiles a lambda for most of them, and this runs
        // on every parameter set of every field.
        if (QuasarFieldExpression.TryRead(expression, out var model, out var name))
        {
            return ReferenceEquals(model, _fieldIdentifier.Model)
                && string.Equals(name, _fieldIdentifier.FieldName, StringComparison.Ordinal);
        }

        try
        {
            return FieldIdentifier.Create(expression).Equals(_fieldIdentifier);
        }
        catch (ArgumentException)
        {
            // Refused now: ConnectContext disconnects and logs it once.
            return false;
        }
    }

    private bool DisconnectContext()
    {
        if (_context is not null && _contextHandler is not null && _hasFieldIdentifier)
            _context.OnValidationStateChanged -= _contextHandler;

        _context = null;
        _hasFieldIdentifier = false;
        _fieldIdentifier = default;
        if (_model.Length == 0)
            return false;

        _model = [];
        return true;
    }

    private bool RefreshModelMessages()
    {
        if (_context is null || !_hasFieldIdentifier)
            return false;

        List<QuasarValidationMessage>? next = null;
        foreach (var text in _context.GetValidationMessages(_fieldIdentifier))
        {
            if (!string.IsNullOrWhiteSpace(text))
                (next ??= []).Add(new QuasarValidationMessage(text));
        }

        var messages = next is null ? Array.Empty<QuasarValidationMessage>() : next.ToArray();
        if (_model.AsSpan().SequenceEqual(messages))
            return false;

        _model = messages;
        return true;
    }

    private void OnModelValidationStateChanged(object? sender, ValidationStateChangedEventArgs e)
    {
        if (_disposed)
            return;

        _ = InvokeAsync(async () =>
        {
            try
            {
                if (_disposed || !RefreshModelMessages())
                    return;

                RebuildSets();
                Form?.NotifyFieldChanged();
                StateHasChanged();
                await NotifyValidatedAsync();
            }
            catch (Exception ex)
            {
                // Nobody awaits this task, so a failure is handed to the renderer instead of being lost.
                await DispatchExceptionAsync(ex);
            }
        });
    }

    /// <summary>
    /// The validation run in flight. The run owns its source and disposes it when it ends; the
    /// field only lets the next run, or disposal, cancel it.
    /// </summary>
    private sealed record ValidationRun(CancellationTokenSource Source);
}
