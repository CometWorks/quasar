# Native controls: a short guide

The native controls come with `Quasar.Ui.Abstractions`. Add these lines to a component and use them (`Quasar.Ui` holds the enums and value types such as `QuasarSeverity`, `QuasarTone`, `QuasarPlacement`, `QuasarProgressBand`, `QuasarRange` and `QuasarDateRange`; the components are in `Quasar.Ui.Components`):

```razor
@using Quasar.Ui
@using Quasar.Ui.Components
```

A plugin needs nothing else: the host already loads `quasar-ui.css` and `quasar-ui.js`.

## The rules every control follows

- **It works with one or two parameters.** Everything else has a default that is right for most pages.
- **The same word means the same thing everywhere.** `Label` names it, `Clearable` adds a clear button,
  `Immediate` commits while typing, `Placement` says where a popup opens, `OnClose` adds a close button.
- **Keyboard and screen readers work without setup.** Names, focus and arrow keys come with the control. A key pressed with Ctrl, Alt or Meta is left to the browser and the screen reader (Alt+Left is history back), so tabs, the carousel and the tree do not also act on it. A pager moves focus to the current page when the press disables the button that was used.
- **Mistakes are reported, not fatal.** A missing required parameter or a wrong generic type gives a clear build or editor message. A bad parameter value or bad data (for example an invalid length, a duplicate item key or a refused row attribute) is written to the log with the control (row data, such as a duplicated item key, is named by its position and type, never by its value), and the control carries on with a safe fallback: a bad value or bad data does not throw while a page is drawn. A value type the control cannot hold is different: `QuasarNumberField<T>` with a type that is not a built-in numeric type (`sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `float`, `double`, `decimal`, or their nullable form), and `QuasarTemporalField<T>` with a type that is not `DateOnly` or `TimeOnly`, throw an `InvalidOperationException` when the control starts, not a build message. The kit writes through the logging of the place the control runs (`ILogger`): in the Quasar host, where plugin pages run as WebAssembly in the browser, that is the browser's console; only a control rendered on a server writes to that server's logs. The category is the control's name, such as `QuasarTable` or `QuasarMenu`, the level is `Warning` for a mistake in the page. Each mistake is written once per connection (one WebAssembly app or one Blazor Server circuit), even when the control is drawn on every row, so the same mistake on a second page of the same connection is not written again until the page is reloaded. Each kind of mistake of each kind of control has its own budget of 32 different mistakes per connection, shared by every instance of that control (512 in all), so bad data in one list cannot silence that control's other kinds of warning or the other controls; past a budget, one line names the limit that was hit. A used-up budget, of one kind or of all 512, is lifted again a minute after it filled: the mistakes it remembered are forgotten, so each can be written once more, and bad data silences one kind of warning for a minute at most. An exception from the page's own handler or rule (a validator, a search, `LoadData`) is written at `Error` with the kit's fixed text and the exception's type name only (a field's text also names the field's `Id`, which the page sets, cleaned and cut to 100 characters); the exception's own message (cleaned and cut to 100 characters) and the full exception with its stack, which can hold what a user typed, go only to the `Debug` level. The same failure again, from any instance of the control (errors are grouped by the control, what failed and the exception type), is counted, and a summary line at `Warning`, built from the control, what failed and the exception type only, says how often it repeated: at most one a minute, and also when the repeats stop. A repeat's own details still go to `Debug`, at most once a minute. At most 32 different errors are written per connection within a minute (an error written a minute ago that has not repeated no longer counts); past that, one line says so, and new errors are written again after the minute, or as soon as older errors no longer count (the line is then written again the next time the limit is reached). Values from the page or its data are cut to 100 characters, with line breaks, line and paragraph separators and invisible format characters (text-direction marks, and those outside the basic plane such as tag characters) replaced by spaces. Under WebAssembly these lines stay in the user's browser. The Quasar host never renders plugin pages on the server (its interactive components use the WebAssembly mode without prerendering), so these lines do not reach the host's logs; and even a line that did would not reach Quasar's diagnostic reports, except an `Error` line, because the host's diagnostic log provider only takes `Error` and above (`Quasar/Program.cs`), so a `Warning` from a control is never in a report. Only a host that renders on a server writes the lines to that server's logs. A host without logging, or one that does not take that level, gets the lines through `System.Diagnostics.Trace` instead.
- **Every control accepts and draws extra attributes.** Attributes the control has no parameter for (`data-*`, `aria-*`, `title` and so on) are drawn on the control's main element: the chip's root, the button or link of `QuasarIconButton`, the wrapper of `QuasarFileUpload` and of `QuasarTooltip`, the group element of `QuasarChipGroup`, `QuasarToggleGroup` and `QuasarRating`, the list of `QuasarListbox`, and the fieldset of `QuasarDateRangeField`; every other control draws them on its own root element (`QuasarSpinner`, `QuasarSkeleton`, `QuasarDivider`, `QuasarOperationLoader`, `QuasarIcon`, `QuasarMenuItem`, `QuasarSubmenu` and `QuasarCopyablePath` included). The kit does not check an extra attribute, or `Class` or `Style` (only `href` on a link is checked): they are the plugin's own trusted markup and CSS, so do not pass untrusted input. The rule for a name that both the extra and the control set is the same on every control: **the control's own value always wins**, so a plugin cannot break the control by mistake. `QuasarIcon` and `QuasarIconButton` draw an `Icon` that holds SVG markup only when it is one of the `QuasarIcons` constants or the page sets `TrustedMarkup="true"`; any other string (a custom SVG, or text that came from a plugin or from data) is drawn as plain text. Set `TrustedMarkup` only for markup you wrote yourself.
  - The control keeps its own `role`, every `aria-*` attribute it sets (state, name and description, such as `aria-busy`, `aria-disabled`, `aria-invalid`, `aria-describedby` and `aria-labelledby`), its `data-quasar-*` attributes (the page script finds the control by them), its `id` and the references to ids it generates, and its disabled state (use `Disabled`). An extra with one of those names is ignored. A name the control draws only in some states is the control's in every state: a tooltip's `role`, `tabindex`, `aria-expanded` and `aria-describedby` without `ShowOnClick` or without text, an icon button's `aria-expanded` and `popovertarget` while `Expanded` and `ClosePopover` are unset, a chip group's `aria-invalid` (never drawn) and `aria-describedby`, and a button's `aria-busy` while it is not loading, so an extra with that name is ignored even when the control leaves its own out. An `aria-*` or `data-*` attribute the control does not set is drawn as written.
  - `class` and `style` are never replaced: an extra `class` is added to the control's own classes and an extra `style` is joined to the control's own style (use `Class` and `Style` where the control has them).
  - On a link (`QuasarButton`, `QuasarIconButton`, `QuasarListItem`) an extra `href` is ignored: only `Href` sets the address, and it is checked: a relative address may hold a colon after its first `/`, `?` or `#` (`servers?filter=status:running`), while a colon before that makes the text a scheme, and only `http`, `https`, `mailto` and `tel` are followed. A refused address is drawn as a link that cannot be followed and is written to the log as a warning without the address, once for each control that is given one (`QuasarBreadcrumbs` does the same for a trail with an item `Href` it refuses, and `QuasarAvatar` shows its initials for an `ImageUrl` that is not a relative, `http` or `https` address and warns the same way). An extra `target` is treated like the `Target` parameter and an extra `rel` keeps the control's own words, and a link that opens a new window or a named frame gets `rel="noopener noreferrer"` either way. On a link that cannot be followed (disabled, busy or unsafe address) `role`, `aria-disabled` and, while loading, `aria-busy` are the control's. On `QuasarButton` an extra `type`, `disabled` or `onclick` is ignored too: use `Type`, `Disabled` and `OnClick`. A busy (`Loading`) `QuasarButton` is `aria-disabled` and not `disabled`, so it keeps the keyboard focus the user pressed it with, and a click or Enter on it does nothing, not even a form submit.
- **The server enforces what the page shows.** A disabled or read-only field takes no value, a disabled option
  cannot be chosen, a disabled or busy button, icon button, chip, list item, menu item (also every item of a disabled
  submenu), end icon or pager raises nothing, with `RowKey` set a table row the table no longer shows (on its page, among
  its local rows or in its loaded blocks) cannot be selected or clicked and a row click or selection passes the row object
  the table shows now (without `RowKey` the row object of the click is passed, so a row rebuilt as a new object still works), a table sorts, filters, hides columns, copies and exports only as the page allows at that moment, and
  `MaxLength` holds, even when a forged event reaches the server.
  Each check runs when the handler is called, not only when the markup is drawn: on Blazor Server any drawn handler
  can be called directly, and an earlier handler stays reachable until the browser confirms the next render (a fast
  second click on a busy button arrives that way). A rating refuses a star above its current `Max` and a clear when
  `AllowClear` is off, a stepper re-checks the step it moves to after its validation, an inline notice runs only the
  `OnClose` it has when the click arrives, and a toast's action (`OnAction`) runs once, after the toast has been removed, and never for a toast that is already gone.
  An edit typed but not committed yet is dropped, and the typed text disappears (the input keeps its focus), when the
  field becomes disabled or read-only. A disabled submit button is not a gate: the form can still be submitted another
  way (Enter in a field, or a forged submit), so `OnSubmit` checks the page's own state when it must refuse.

## Forms

Every field binds with `@bind-Value`, shows its label, hint and errors, and takes an optional `Validation`. Two form controls are not fields in this sense: `QuasarCalendar` binds a date but has no hint, messages or `Validation`, and `QuasarFileUpload` reports picked files through `OnFilesSelected` instead of binding a value. `QuasarCombobox` takes `Required`, `Validation` and `NoMatchMessage`, but does not declare the message parameters below (`RequiredMessage`, `ErrorText`, `ErrorSeverity`, `ShowMessages`, `OnValidated`). They are not part of its contract: an attribute the combobox has no parameter for is passed on to the `QuasarAutocomplete` it draws, so these names happen to reach it, but that pass-through is not supported or tested. The same pass-through applies to every other `QuasarAutocomplete` parameter, and the combobox's own `Required`, `Validation` and `NoMatchMessage` are the ones to use. It is connected to the form's edit context like the other fields: with `@bind-Value` (which supplies its `ValueExpression`) a model attribute such as `[Required]` on the bound property shows its message in the combobox and counts in the form. Without `@bind-Value` it is not connected, and the message of a property no field shows still stops a submit.

`QuasarCombobox` of a value type that cannot be null (an `int`, an enum) treats the field as required: emptying the text is an error and `ValueChanged` is not raised with `default`. Use a nullable type (`QuasarCombobox<int?>`) to let the user clear it. `QuasarColorPicker` shows a value that is not opaque (an unset `QuasarColor` is fully transparent) as it is, with eight digits and a see-through preview, until the user picks; without `AllowAlpha` a colour the user picks or types is made opaque.

```razor
<QuasarForm ShowSummary="true">
    <QuasarTextField @bind-Value="name" Label="Name" Required="true" MaxLength="40" ShowCounter="true" />
    <QuasarNumberField T="double" @bind-Value="price" Label="Price" Culture="culture" Format="N2" />
    <QuasarSelect T="string" @bind-Value="region" Label="Region" Items="regions" Clearable="true" />
    <QuasarCombobox T="string" @bind-Value="server" Label="Server" Items="servers" />
    <QuasarDateRangeField @bind-Value="stay" Label="Stay" />
    <QuasarColorPicker @bind-Value="colour" Label="Brand colour" Swatches="swatches" />
</QuasarForm>
```

| I want | Use |
| --- | --- |
| Several choices from a list | `QuasarMultiSelect`, or `QuasarChipGroup Multiple="true"` for a few visible tags |
| One choice from a long list, typing to narrow it | `QuasarCombobox` |
| A choice that can be empty, or grouped | `QuasarSelect Clearable="true"` and `new QuasarOption<T>(v, "text") { Group = "Heading" }` |
| A range of values | `QuasarRangeSlider`, with `Ticks="10"` for tick marks; `QuasarSlider Vertical="true"` stands a single slider up |
| A masked phone number or code | `QuasarMaskedField Mask="(000) 000-0000"`, `QuasarOtpField` |
| A date nobody may pick | `QuasarCalendar DisabledDate="day => day.DayOfWeek == DayOfWeek.Sunday"` |
| A search box that waits for a pause | `QuasarTextField Immediate="true" DebounceMilliseconds="250"` |
| A tall note field that grows | `QuasarTextField Multiline="true" AutoGrow="true" MaxLines="8"` |
| A checkbox that sums up others | `QuasarCheckbox Indeterminate="someSelected"` |

`QuasarForm ShowSummary="true"` lists every field with an error under the fields, where the Save button usually is, once the form has been submitted or `ValidateAsync()` has run; each line moves focus to its field. The summary is an alert: it is read out whole when it appears, and afterwards only what is added or reworded, not the whole list again after each fixed field.

Details that are easy to miss:

- **`Required` is told to assistive technology**, not only drawn as an asterisk (which is hidden from it): the field puts `aria-required="true"` on the element that has the role, which is the input, text area, select, checkbox, switch, radio group and toggle group, rating and combobox. The native `required` attribute is not used, because it would turn on the browser's own validation. A date or time field, a date range and a multi-select have no role that takes `aria-required`, so they add the hidden word "required" to their label (fixed English text, listed with the other fixed texts in the translation paragraph further down). A slider always has a value, so `Required` does not look for a missing one: set `InvalidValue` (`QuasarRangeSlider`: a `QuasarRange`) to a value that means "not chosen yet", and a required slider is invalid only while it stands on that value, so the user has to move it (`<QuasarSlider @bind-Value="level" Required="true" InvalidValue="0" Label="Level" />`). Without `InvalidValue`, `Required` checks nothing. `aria-required` is not allowed on a slider, so with `InvalidValue` set the label adds the hidden word "required".
- **A field with no `Label` has no name** for assistive technology unless the page passes `aria-label` or `aria-labelledby`; the log says so, once for each kind of control. A radio group, toggle group, rating, multi-select and range slider have a fallback name and are not reported.
- **Options need their own value (`QuasarSelect`) or text (`QuasarCombobox`).** A value listed twice is one choice in the browser, so the second option cannot be picked; the user picks a combobox option by its text. The log says so, once.
- **`QuasarNumberField`:** a decimal type (`float`, `double`, `decimal`) has `step="any"` unless `Step` is set, so a value such as 1.5 is not snapped to a whole number by the arrow keys; a whole-number type steps by 1. `Min` and `Max` are read in the invariant culture (a comma is a thousands separator, so `1,5` is fifteen): text that is not a number sets no limit, and both that and a comma are written to the log. A `Format` that .NET does not accept is written to the log and the value is shown in the general format.
- **Counts that are limited:** `QuasarOtpField.Length` is 1 to 12 and `QuasarRating.Max` is 1 to 20; a value outside is brought into the range and written to the log.
- **A date or time the field cannot hold is an error, not dropped:** a date the browser accepts but `DateOnly` cannot hold (a year above 9999 typed into `QuasarDateField`) stays on screen with an error of the field, "Enter a date with a year from 0001 to 9999." (`QuasarTimeField`: "Enter a valid time."), and keeps the field and its form invalid; the model keeps its old value until the user types one the field can take, empties the field, or the page sets a new value. A locked field shows no such error.
- **`QuasarCalendar.DisabledDate`** is asked once for each day of the month shown, when the month is drawn and again when the page sets the calendar's parameters, not on every draw, and once more when a day is picked.
- **A slider with `Unit="%"`** says its value with the unit (`aria-valuetext`, kept in step with the thumb by the page script); without `Unit` the browser's own number is said.
- **Down Arrow** in a single-line `QuasarAutocomplete` or `QuasarCombobox` that has no suggestions yet searches for the text that is there and opens the list, as the combobox pattern says. In a `Multiline` autocomplete it keeps moving the caret, and the suggestion the arrow keys reach is said through the field's status region (a textarea has no combobox role).
- **The two date inputs of a `QuasarDateRangeField`** are marked `aria-invalid` while the range itself is invalid (the fieldset is not; the message stays linked through `aria-describedby`).
- **A form inside another form in the same `QuasarFormScope`** is checked as part of the form around it, once: the scope's `ValidateAsync()` skips it, so its `Validation` rule runs once, and the form around it is the one returned when the inner one is not valid. `Forms` still lists both.
- **A model message that no field of the form shows** (a property whose field has no `@bind-Value`, or a `QuasarCombobox` without one) stops the submit; the log names the message, once.

### Required message

A required field that is empty shows a message. Set the text once for the form, or per field. `{0}` becomes the field's label.

```razor
<QuasarForm RequiredMessage="{0} is required.">
    <QuasarTextField Label="Server name" Required="true" @bind-Value="_name" />
    <QuasarNumberField T="int" Label="Port" Required="true" RequiredMessage="Enter a port." @bind-Value="_port" />
</QuasarForm>
```

The field's own `RequiredMessage` wins, then the form's, then the English default "This field is required.". With no label, a template that starts with `{0}` (such as `"{0} is required."`) has it dropped and the text trimmed ("is required."); a template with words before `{0}` (such as `"Enter {0}."`) would be left with stray words, so the English default is shown instead; a text that is empty after that also falls back to the default. The text shown when a rule throws instead of answering is set with `ValidationFailedMessage` on the field or on the form (default "Validation failed. Try again."). The text is built once and kept until the template or the label changes; a valid field costs nothing.

Mud: `RequiredError` is one fixed string per field, and `MudForm` has no form-wide required text among its members (checked in MudBlazor 9.4.0's docs).

### Error text, severity and the callback

`ErrorText` is a message from the page, shown first and at once, with no validation run. It makes the field invalid, so it counts in the form's validity and summary. `null` or empty clears it. Line breaks in a message text are kept, so a server answer with several lines shows as several lines.

```razor
<QuasarTextField Label="Name" @bind-Value="_name" ErrorText="@_serverError" />
<QuasarTextField Label="Name" @bind-Value="_name" ErrorText="Looks unusual." ErrorSeverity="QuasarSeverity.Warning" />
```

Only `QuasarSeverity.Error` makes a field invalid. A warning, an information message or a success message is shown and styled, and never stops a save. A validator returns messages with a severity:

```csharp
QuasarValidator<string> check = (value, _) => ValueTask.FromResult(
    value.Length > 40
        ? QuasarValidationResult.Warning("That is unusually long.")
        : QuasarValidationResult.Valid);

// Several at once, each with its own severity.
QuasarValidationResult.FromMessages(
    new QuasarValidationMessage("Name is taken."),
    new QuasarValidationMessage("Names are case sensitive.", QuasarSeverity.Info));
```

A plain `string` returned from a validator still counts as an error. The return type has changed, though: `QuasarValidator<T>` now returns `ValueTask<QuasarValidationResult>`, where v1.7.1.25 and the earlier releases that had it returned `Task<QuasarValidationResult>`. A plugin compiled against v1.7.1.25 or an earlier release must be changed and recompiled. An `async` lambda needs no change; a validator that returned a task changes its return, for example `(value, _) => Task.FromResult<QuasarValidationResult>("Too short.")` becomes `(value, _) => ValueTask.FromResult<QuasarValidationResult>("Too short.")`, and a method declared `async Task<QuasarValidationResult>` becomes `async ValueTask<QuasarValidationResult>`.

Two more types a plugin built against v1.7.1.25 or an earlier release may use moved: `QuasarProgress` and `QuasarOperationLoader` moved from `Quasar.Components.Shared` to `Quasar.Ui.Components`. The old names are gone and are not forwarded. Change `@using Quasar.Components.Shared` to `@using Quasar.Ui.Components`, then recompile.

| Parameter | Default | What it does |
|---|---|---|
| `ErrorText` | none | The page's own message. |
| `ErrorSeverity` | `Error` | How serious `ErrorText` is. |
| `ShowMessages` | `true` | `false` hides the message line visually; the text stays in the page for screen readers, the field is still invalid, and the form summary still lists it. Use it when the reason is shown somewhere else. |
| `RequiredMessage` | none | See above. |
| `OnValidated` | none | Raised when the field's set of messages changes. |

`OnValidated` carries a `QuasarFieldValidation` with `IsValid`, `Worst` (the highest severity, or `null`) and every message. It is raised for validation results, for `ErrorText` changes and for model messages, and only when the set really changes, not on every render. It reports the field's real state, including a validation message the field does not show yet because it is untouched. An untouched field holds back the Required message of an empty value, and the messages of a field with no value at all (nothing, empty text, an empty list). What a rule says about a switch that is off, a rating of 0 or a half-typed code is shown from the first render. A disabled field is valid whatever `ErrorText` says: the text is still shown, but the field is not marked invalid (`aria-invalid`, `is-invalid`) and the form's summary does not list it.

How a message looks: each message has an icon and a short hidden word for screen readers ("Warning:", "Information:", "Success:"; none for an error, because `aria-invalid` already says it). Set `QuasarForm.MessageLabels` once to translate the words. Nothing relies on colour alone. A field that keeps a line free for its messages (it has `Required`, a `Validation` rule, `ErrorText` or a model, and `ShowMessages` is on) holds them in a polite live region that is in the page from the start, so a message that appears or changes is announced.

Tokens, per severity (`error`, `warning`, `info`, `success`): `--quasar-message-<severity>-color`, `-background`, `-border-color`, `-icon` (an image value); shared: `--quasar-message-gap`, `-padding`, `-border-width`, `-border-color`, `-radius`, `-background`, `-color`, `-font-size`, `-icon-size`, `-icon-offset`, `-icon-display` (set `none` to hide the icon), `-label-weight`. The hidden word is revealed by setting `--quasar-message-label-position: static; --quasar-message-label-width: auto; --quasar-message-label-height: auto; --quasar-message-label-margin: 0; --quasar-message-label-clip: none`. A field that holds only a warning, note or success message gets `has-warning`, `has-info` or `has-success` on its wrapper (`--quasar-field-warning-border-color` and the like).

Mud: `Error` is a bool and `ErrorText` its text, so a page writes the same condition twice. Mud's field members have no severity, and its events are on the form (`ErrorsChanged`, `IsValidChanged`), not on the field (checked in MudBlazor 9.4.0's member lists).

### Submit, form-level rules and models

A `QuasarForm` that has `OnSubmit` or `OnInvalidSubmit` is a real `<form>` element. Enter in a field or a submit button validates everything first, then raises one callback. Without them it stays a plain container, so it can sit inside another form, for example to give a group of fields a `Tone` or a summary of its own. A form inside another form is part of it: the outer form's submit, `ValidateAsync()`, `IsValid` and `IsDirty` include the inner form's fields and its `Validation`, and the outer summary lists the inner fields unless the inner form shows its own summary. A model message about a property whose only field is disabled does not stop a submit, as it does not make that field or the form invalid. This holds wherever the field sits: a form inside another one that shares its model leaves the model check to the outer form, which knows every field. The choice is made once: the form becomes a `<form>` the first time `OnSubmit`, `OnInvalidSubmit`, `Model` or `EditContext` is set and stays one, and that first switch builds its content again (typed but uncommitted text, touched state and results are lost once). Set these from the first render when the fields already hold user input. Replacing `Model` (or passing another `EditContext`) also builds the content again, as `EditForm` does, because `DataAnnotationsValidator` and native inputs cannot move to a new context: the fields start fresh for the new model.

```razor
<QuasarForm OnSubmit="Save" OnInvalidSubmit="ShowProblems" ShowSummary="true" Validation="CheckDates">
    <QuasarTextField Label="Name" Required="true" @bind-Value="_name" />
    <QuasarButton Type="QuasarButtonType.Submit">Save</QuasarButton>
</QuasarForm>

@code {
    private async Task Save() { /* every field and rule passed */ }
    private ValueTask<QuasarValidationResult> CheckDates(CancellationToken token) =>
        ValueTask.FromResult<QuasarValidationResult>(_end < _start ? "The end must come after the start." : null);
}
```

On submit the form validates in this order: every field's own rule (it waits for asynchronous rules), then the edit context (the model's attributes, when there is one), then the form-level `Validation`. If anything is invalid it moves focus to the first invalid field, opens the summary and raises `OnInvalidSubmit`; otherwise it raises `OnSubmit`. When the user kept changing fields during all three attempts the form is not known to be valid or invalid, and neither callback is raised: the user presses the button again. A second submit while one is running does nothing. `ValidateAsync()` runs the same three steps without submitting. It returns `bool?` when they end: `true` when the form is valid, `false` when it is not, and `null` when the user kept changing fields during all three attempts, so the form is not known to be valid or invalid and you call it again (`if (await form.ValidateAsync() == true) { ... }`). `IsValid` still gives the current state afterwards.

`Validation` is a rule across fields. It returns messages like a field rule, with a severity; only an error makes the form invalid. Its result clears when the user edits a field and is worked out again on the next submit. `Errors` lists the errors you added with `AddError` and the rule's errors. An error added with `AddError` is only shown: it does not make `IsValid` false, an edit or a new submit does not remove it, and `ClearErrors()` does; `Messages` lists every form-level message.

Models and attributes: give the form a `Model` (it builds an edit context) or an `EditContext`, and place Blazor's own `DataAnnotationsValidator` inside it.

```razor
<QuasarForm Model="_person" OnSubmit="Save">
    <DataAnnotationsValidator />
    <QuasarTextField Label="Name" @bind-Value="_person.Name" />
</QuasarForm>
```

`[Required]`, `[Range]` and the other attributes then show as error messages on the field that edits that property. A field knows its property through `ValueExpression`, which `@bind-Value` supplies. A form inside a native `EditForm` needs no `Model`: it uses that form's context, and does not add a second `<form>` unless you give it `OnSubmit`. Set `Model` or `EditContext`, not both; with both, the `EditContext` is used and a warning is written to the log. A field bound to something that is not a property of the model (a dictionary or array element) keeps working without the model's messages, and a warning names it.

How this differs from the native `EditForm`: `EditForm` is the same element and has the same callbacks, but its `OnValidSubmit` decides validity from the `EditContext` alone, and the kit's asynchronous rules are not part of it. `QuasarForm.OnSubmit` waits for them. If you put `QuasarForm` inside an `EditForm`, use `QuasarForm.OnSubmit` for the save: a submit of the inner `<form>` is stopped from reaching the outer `EditForm`'s handlers, so its `OnSubmit`, `OnValidSubmit` and `OnInvalidSubmit` do not also run.

`Tone` on a form sets a section tone (class `quasar-section-tone-<tone>`) that checkboxes, switches, radios and progress bars inside take when they have no tone of their own.

Mud: `MudForm` has `OnEnterPressed` and `SuppressImplicitSubmission` and a `Validation` member (member list checked); how it validates before a submit is not verified.

### Tone: each control owns its colour

`QuasarCheckbox`, `QuasarSwitch`, `QuasarRadioGroup<T>` and `QuasarProgress` take a `Tone`. It colours that one control from the palette and changes nothing else on the page.

```razor
<QuasarCheckbox Label="Delete the world too" Tone="QuasarTone.Error" @bind-Value="_deleteWorld" />
<QuasarSwitch Label="Maintenance mode" Tone="QuasarTone.Warning" @bind-Value="_maintenance" />
<QuasarRadioGroup T="string" Label="Risk" Tone="QuasarTone.Success" Items="_levels" @bind-Value="_level" />
<QuasarProgress Label="Upload" Value="@_percent" Tone="QuasarTone.Info" />
```

Why `Tone` is `QuasarTone?` here and `QuasarTone` on a button, chip, badge, spinner or menu: these controls take the colour of the section they sit in when they have none of their own, so "not set" has to be told apart from a chosen tone, and `null` means "follow the section". A button, chip and the others always have a colour of their own, so their `Tone` has a default value instead.

How the colour is chosen, from narrow to wide:

1. **The control's own tone or token.** `Tone` adds the control's own class, which sets only its own variable: `--quasar-checkbox-color`, `--quasar-switch-color`, `--quasar-radio-color` or `--quasar-progress-color`. You can set the variable yourself on the control's `Class`, on a container (every control of that kind inside it changes), or in a theme.
2. **The section tone.** `QuasarCard` takes a `Tone` too. It sets one variable, `--quasar-accent`, and every checkbox, switch, radio button and progress bar inside the card that has no colour of its own uses it. It never sets a text colour.
3. **The primary colour,** as today.

```razor
<QuasarCard Title="Danger zone" Tone="QuasarTone.Error">
    <QuasarCheckbox Label="Delete all backups" @bind-Value="_a" />
    <QuasarSwitch Label="Disable the server" @bind-Value="_b" />
    <QuasarCheckbox Label="Keep a copy" Tone="QuasarTone.Success" @bind-Value="_c" />   @* its own tone wins *@
</QuasarCard>
```

```css
/* One kind of control, in one area: only checkboxes inside .my-plugin change. */
.my-plugin { --quasar-checkbox-color: teal; }
```

Controls are not coupled: toning a checkbox leaves every switch, radio button and progress bar as it was, and the multi-select and the table toolbar keep the primary colour.

**How it differs from Mud.** Mud's `Color` is set on each control (`MudCheckBox`, `MudSwitch`, `MudRadio`, `MudProgressLinear`); there is no way to tone a whole section once. Here a card sets the colour for everything in it, a theme sets one kind of control in one place, and a single control can still override both.

Tokens: `--quasar-checkbox-color`, `--quasar-switch-color`, `--quasar-radio-color`, `--quasar-progress-color`, `--quasar-accent` (set by `QuasarCard.Tone`).

### Label placement and settings rows

`QuasarCheckbox`, `QuasarSwitch` and `QuasarRadioGroup<T>` take `LabelPlacement` and `FullWidth`.

```razor
<QuasarSwitch Label="Send a Discord message on restart" LabelPlacement="QuasarLabelPlacement.Start" FullWidth="true" @bind-Value="_notify" />
<QuasarCheckbox Label="Remember me" LabelPlacement="QuasarLabelPlacement.Bottom" @bind-Value="_remember" />
```

| Parameter | Default | Meaning |
|---|---|---|
| `LabelPlacement` | `End` | `End` (after the control), `Start` (before it), `Top` (above) or `Bottom` (below). Logical: `Start` is the left in a left-to-right language and the right in a right-to-left one. |
| `FullWidth` | `false` | The row fills its container. With `Start`, the label sits at the start and the control at the far end: the usual settings row. |

The markup order never changes (control first, then label); placement is a visual change only, so the reading order, the tab order and the label's link to the control stay the same.

**How it differs from Mud.** `MudCheckBox` and `MudSwitch` have a `LabelPlacement`. Here the placement follows the reading direction, and `FullWidth` gives the aligned settings row in one parameter. The placement itself is needed to match Mud; the gain is the right-to-left behaviour and the settings row.

Tokens: `--quasar-switch-track-space` (the room a switch track takes beside its label, 44px).

### Autocomplete: states, templates, debounce

`QuasarAutocomplete` now shows what is going on. A finished search that found nothing says so, a slow search says it is working, and a search that found more than `MaxItems` says there is more. A screen reader hears the same: one hidden status line announces the number of suggestions, "No results" or "Searching".

```razor
<QuasarAutocomplete Label="Command" @bind-Value="_command" SearchAsync="Find" MaxItems="8" />
```

| Parameter | Default | What it does |
|---|---|---|
| `DebounceMilliseconds` | 150 | Waits this long after the last keystroke before searching (0 to 5,000, 0 searches at every keystroke). The search already running is cancelled either way. |
| `OpenOnFocus` | off | Searches when the field gets focus, so the list opens without typing. With the default `MinCharacters` of 1 an empty field has nothing to search for; set `MinCharacters="0"` to list suggestions for an empty field. Down Arrow in a single-line field that has no suggestions yet searches too, so the list opens without `OpenOnFocus`. |
| `SearchingDelay` | 200 | How long a search runs before the "searching" row appears. A fast search never flashes it. 0 shows it at once, -1 never. |
| `EmptyText`, `SearchingText`, `MoreText`, `FailedText` | "No results", "Searching...", "More results, keep typing", "The search failed" | Texts of the status rows. An empty text hides that row. |
| `ResultsText`, `SuggestionsLabel` | "Suggestions: {0}", "Suggestions" | What a screen reader hears when suggestions arrive (`{0}` is the count; the same text with 0 is heard when an `EmptyContent` has no `EmptyText`), and the name of the list when the field has no label. |
| `EmptyContent`, `MoreContent`, `SearchingContent` | none | Your own content for a row. It replaces the text for that state. |
| `HeaderContent`, `FooterContent` | none | A row above or below the suggestions while the list is open. Not selectable. Pressing in them does not take focus from the field, so a button or link in them can be used with the pointer. The keyboard stays in the field and the arrow keys move only through the suggestions, so an action that must work from the keyboard needs a shortcut elsewhere. |

`MaxItems` (at least 1; a smaller value counts as 1) stops reading the result after one item more than it shows, so the list can say there are more without reading a long result to the end; the search itself is not asked for fewer. A search that ends with an error, or that is cancelled by something other than the field (a timeout inside it), shows the failed row. `ItemDisabled` is asked once for each suggestion when a result set arrives, not on every render, so it should depend only on the suggestion text. The status rows are not options: they have no `role="option"`, the arrow keys skip them, and the live region says the same thing to assistive technology. Escape closes the list even when it shows only a status row, and a field inside a dialog does not close the dialog with that key press.

Compared with MudBlazor 9.4.0's `MudAutocomplete`: Mud has `NoItemsTemplate`, `MoreItemsTemplate`, `ProgressIndicatorTemplate` with `ShowProgressIndicator`, `BeforeItemsTemplate`, `AfterItemsTemplate`, `OpenOnFocus` and `DebounceInterval`, and a developer writes each state. Here each state exists by default with translatable text, and the fragments above override it. `ItemSelectedTemplate` and `ItemDisabledTemplate` are not copied: `ItemTemplate` and the disabled styling cover them.

Tokens: `--quasar-autocomplete-status-padding`, `-status-font-size`, `-status-color`, `-failed-color`, `-divider-color`, `-divider-gap`.

### Multi-select: select all, filter, summary

```razor
<QuasarMultiSelect T="string" Label="Servers" Items="_servers" @bind-Value="_chosen" SelectAll="true" Filterable="true" />
```

| Parameter | Default | What it does |
|---|---|---|
| `SelectAll` | off | A first row that selects every option that is shown and can be changed, or clears them. It is checked when all of those are selected and shows the mixed state when only some are. |
| `SelectAllText`, `SelectAllCountText` | "Select all", "{0} of {1}" | The row's label and the count beside it. |
| `Filterable`, `FilterLabel`, `NoMatchesText`, `FilterCountText` | off, "Filter", "No matches", "Options shown: {0}" | A search box above the options. It is applied a moment after the last keystroke, and the shown count is announced. The typed filter is cleared when the panel closes, so the next open shows every option. |
| `ChoicesLabel` | "Choices" | The name of the list of options when the field has no label. |
| `SummaryContent` | none | Your own content for the trigger while something is selected, for example chips. It receives the selected options. It sits inside the trigger button, so it must be plain display content: a button or link in it is not valid. |
| `NoneText`, `CountText` | "None selected", "{0} selected" | The trigger's text when nothing, or more than `MaxSummaryItems`, is selected. Both were fixed English before. `Placeholder` still wins over `NoneText`. |

With a filter typed, select all acts only on the options the filter shows. A selected option that the filter hides, or that is disabled, keeps its state. The trigger's text is built when the selection, the options or a text changes, not on every render.

Compared with MudBlazor 9.4.0's `MudSelect`: Mud has `SelectAll`, `SelectAllText` and `MultiSelectionTextFunc`. Here select all respects the filter, shows the mixed state and a count, and the summary can be a fragment instead of a text only. Whether Mud's select all respects a search was not checked.

Tokens: `--quasar-multiselect-filter-min-height`, `-filter-gap`, `-filter-padding`, `-filter-border-color`, `-filter-radius`, `-filter-background`, `-filter-font-size`, `-divider-color`, `-divider-gap`, `-count-font-size`, `-count-color`, `-empty-padding`, `-empty-font-size`, `-empty-color`.

### Calendar: week numbers

```razor
<QuasarCalendar @bind-Value="_date" ShowWeekNumbers="true" />
```

`ShowWeekNumbers` adds a first column with the number of each week. The number is a row header (`<th scope="row">`) with a hidden spoken text from `WeekLabel` ("Week {0}"); the column heading is `WeekHeader` ("Wk"), and a screen reader says `WeekHeaderName` ("Week") for the column. All three texts are parameters.

The numbering follows the reader's culture. Where the culture starts the week on Monday and counts the week with the year's first Thursday as week 1 (`CalendarWeekRule.FirstFourDayWeek`), the numbers are ISO 8601 weeks, from `ISOWeek.GetWeekOfYear`. Otherwise the numbers come from `Calendar.GetWeekOfYear` with the culture's own rule and first day of the week, or `FirstDayOfWeek` when the page sets it. Each week is numbered by one day of its row, the day its rule decides by: the last day for the rule that counts the week holding January 1, the fourth day for the four-day rule, the first day for the first-full-week rule. So the row that crosses New Year gets one number, not two. The numbers are worked out on the Gregorian calendar, because the days shown are Gregorian. For the same reason the month and year in the title and the names read for each day use the Gregorian calendar, also in a culture whose own calendar is another one (for example Thai Buddhist, Hijri or Persian); the month and day names still come from the culture. The culture data that decides the rule and the first day comes from the host (the operating system or ICU, and none at all when the host runs in invariant-globalization mode), so the same culture name can number weeks differently on two hosts; set `FirstDayOfWeek` when the numbers must not depend on the host. The week grid, with its numbers, is built when the month, the first day of the week, the culture or the label changes, not on every render. The week column is not focusable, so the arrow keys still move through the days only.

Compared with MudBlazor 9.4.0's date picker: Mud has `ShowWeekNumbers`. How Mud picks its rule was not checked.

Tokens: `--quasar-calendar-week-width`, `-week-font-size`, `-week-color`.

### File upload: what the browser tells you

`QuasarFileUpload` hands `OnFilesSelected` the files that passed `MaxFiles` and `MaxFileSize`. Everything else about a file comes from the browser and can be forged by the user: the name, the size and the content type. `Accept` (for example `.zip,.xml` or `image/*`) only guides the file picker; it is not a check, and a user can pick or send another kind of file. Never use a name as a path, check the content yourself, and read it with a bounded size (`OpenReadStream` has its own default limit of 512000 bytes).

## Messages and display

```razor
<QuasarInlineNotice Severity="QuasarSeverity.Warning" Icon="@QuasarIcons.Info" OnClose="Dismiss">
    Backups are paused.
</QuasarInlineNotice>

<QuasarAvatarGroup Label="Members" Extra="3">
    <QuasarAvatar Name="Ada Lovelace" />
    <QuasarAvatar Name="Grace Hopper" />
</QuasarAvatarGroup>

<QuasarSkeletonTable Rows="5" Columns="4" />
```

`QuasarInlineNotice` always starts its message with a visually hidden severity word for screen readers ("Information: ", "Success: ", "Warning: " or "Error: "; a `Normal` notice has none), so nobody depends on the icon. The notice draws no icon of its own kind by default. Set `ShowSeverityIcon="true"` to draw the icon of the severity; an `Icon` you pass yourself is always drawn and replaces it.

```razor
<QuasarInlineNotice Severity="QuasarSeverity.Error" ShowSeverityIcon="true">The backup failed.</QuasarInlineNotice>
```

`QuasarSkeleton` is hidden from screen readers. Give one `Label` (for example `Label="Loading players"`) to draw a visually hidden loading status beside it; with no `Label` nothing is drawn. Put the label on one skeleton of a loading area, not on each.

### QuasarTimeline: events in order

```razor
<QuasarTimeline Label="Deployment history">
    <QuasarTimelineItem Title="Started" Time="09:00" Icon="@QuasarIcons.Info" />
    <QuasarTimelineItem Title="Backup taken" Time="09:05" Tone="QuasarTone.Success">The world was saved first.</QuasarTimelineItem>
    <QuasarTimelineItem Title="Restart failed" Time="09:07" Tone="QuasarTone.Error" />
</QuasarTimeline>
```

`QuasarTimeline` draws a list (`role="list"`, so VoiceOver in Safari still announces it as one) named by `Label`; the list's own `role` and, when `Label` is set, its `aria-label` win over an extra attribute of the same name. Each `QuasarTimelineItem` takes `Title`, `Time` (already formatted for the viewer), an optional `Icon`, a `Tone` and the details as its content. The marker's colour is not the only sign of a tone: for `Info`, `Success`, `Warning` and `Error` the item reads out a fixed English word (`Info: `, `Success: `, `Warning: `, `Error: `) before its title. `Primary`, `Secondary` and the default tone say nothing about a state and read out nothing. Both controls take `Class` and extra attributes.

### QuasarProgress: range, words, tone and bands

```razor
<QuasarProgress Label="Copied" Min="0" Max="@_totalBytes" Value="@_copiedBytes"
                ValueText="@($"{_copiedBytes:N0} of {_totalBytes:N0} bytes")" ShowValueText="true" />

<QuasarProgress Label="Disk" Value="@_diskPercent"
                Bands="@_diskBands" />
@code { private static readonly QuasarProgressBand[] _diskBands = [new(70, QuasarTone.Success), new(90, QuasarTone.Warning), new(100, QuasarTone.Error)]; }
```

| Parameter | Default | Meaning |
|---|---|---|
| `Label` | required | The bar's accessible name. |
| `Value`, `Min`, `Max` | 0, 0, 100 | The range. A value outside the range is pulled to the nearest end. When `Max` is not greater than `Min` (for example a total that is still 0), or a limit is not a finite number, the bar is empty and nothing throws: a page can bind `Max` to a count that is 0 until its data has loaded. |
| `Indeterminate` | `false` | A bar with no known progress. |
| `ValueText` | none | What the bar means in words. It becomes the accessible value text (`aria-valuetext`). It is not drawn as a tooltip as well (the same text would be read twice); set `ShowValueText` to show it. |
| `ShowValueText` | `false` | Draws `ValueText` beside the bar. |
| `Tone` | none | The bar's colour (see above). |
| `Bands` | none | Thresholds that choose the tone from the value: the first band whose `Limit` the value is at or under gives the tone; above the last limit the last band's tone is used. The list is sorted again whenever its items change, also an item replaced in the same list. Bands decide the tone while the bar is determinate. |
| `Class`, extra attributes | | `Class` goes on the bar (or on the wrapper when `ShowValueText` draws one); extra attributes go on the bar. |

The bar stays a native `<progress>`, so its role and value come from the browser. It does not draw a second "buffer" value, stripes or a vertical bar: a native `<progress>` cannot, and no page needs them.

**How it differs from Mud.** `MudProgressLinear` has `Color`, `Min`, `Max`, `Buffer`, `BufferValue`, `Striped`, `Vertical`, `ShowBackground` and `ChildContent`, and no thresholds or accessible value text. `Bands` makes a disk, memory or CPU bar change colour with the value without hand-written code, and `ValueText` tells a screen-reader user what the bar means.

Tokens: `--quasar-progress-color`, `--quasar-progress-width` (100%), `--quasar-progress-height` (6px), `--quasar-progress-gap` (8px), `--quasar-progress-text-size` (11px).

### QuasarTooltip: control, tap, arrow, empty text

```razor
<QuasarTooltip Text="@_help" Visible="@_showHelp" ShowOnClick="true" Arrow="true">
    <QuasarIconButton Icon="@QuasarIcons.Info" Label="Help" />
</QuasarTooltip>
```

| Parameter | Default | Meaning |
|---|---|---|
| `Text` | required | The tooltip text. The page script adds its id to the `aria-describedby` of the first wrapped control that can take focus, so a screen reader reads it on the focused control. When it is empty no tooltip is drawn at all: no tooltip element, no description link, no anchor. A page can pass a value that is sometimes missing without an `@if`. |
| `Visible` | `null` | `null` is automatic (hover, focus and touch decide). `true` keeps it open, for example to point at a field after an error. `false` keeps it closed whatever the user does. |
| `ShowOnClick` | `false` | A click or tap on the control toggles the tooltip, and Escape or a press elsewhere closes it. Hover and keyboard focus do not show it, so a click is never hidden by the pointer already resting on the control; the text stays attached to the control through `aria-describedby`, so a screen reader still reads it. This makes an info icon usable on a touch screen, where a long press is not discoverable. When the wrapped content cannot take focus itself (an icon), the tooltip's wrapper becomes a tab stop with the button role and `aria-expanded`, and Enter or Space on it toggles the tooltip like a click. When it can (a button, a link that is not disabled or hidden), the page script removes the wrapper's tab stop and role so there is one tab stop, keeps `aria-expanded` on that element and adds the tooltip text's id to its `aria-describedby`, so the control that has focus is described. Without a `Text` there is nothing to show, so the tooltip is not a click target at all. Escape closes the tooltip and does not also close a dialog around it. |
| `Arrow` | `false` | A small pointer from the tooltip to the control. The pointer follows the placement you asked for; if the browser flips the tooltip to fit the screen, the pointer does not follow. |
| `Placement`, `ShowDelay`, `Class`, extra attributes | as before | Extra attributes go on the wrapper around the control and cannot replace its `class`; a `style` is joined to the tooltip's own. |

Hover, keyboard focus, Escape to dismiss, the hover bridge (the pointer can move from the control onto the tooltip without it closing) and the touch long press work as before. The Escape that dismisses a tooltip showing from hover or focus is used up by it, as it is for a click tooltip: a dialog or navigation drawer around the tooltip stays open, and a second Escape closes it.

**How it differs from Mud.** `MudTooltip` has `Visible`, `ShowOnClick`, `ShowOnFocus`, `ShowOnHover`, `Duration`, `Arrow`, `Delay` and `Inline`. `Arrow`, `Visible` and `ShowOnClick` are needed to match it. The additions are the empty-text rule and a tooltip that stays dismissible with Escape and hoverable by default.

Tokens: `--quasar-tip-arrow-size` (8px), `--quasar-tip-arrow-color` (the surface colour).

## Popups

`Placement` (`Bottom`, `Top`, `Start`, `End`) works the same on menus, popovers and tooltips. `Align` (`Start`, `Center`, `End`) works on menus and popovers. A tooltip has no `Align` parameter: it opens on the side `Placement` names, and an `Align` written on it is taken as an extra attribute and drawn as an unknown `align` attribute on the tooltip's wrapper, which changes nothing and raises no error.

```razor
<QuasarTooltip Text="Restart the server" Placement="QuasarPlacement.Bottom" ShowDelay="400">
    <QuasarIconButton Label="Restart" Icon="@QuasarIcons.RestartAlt" />
</QuasarTooltip>

<QuasarMenu Label="Actions">
    <QuasarMenuItem OnClick="Start">Start</QuasarMenuItem>
    <QuasarSubmenu Label="More">
        <QuasarMenuItem OnClick="Delete">Delete</QuasarMenuItem>
    </QuasarSubmenu>
</QuasarMenu>

<QuasarContextMenu Label="Row actions">
    <ChildContent>Right-click anywhere in here</ChildContent>
    <MenuContent><QuasarMenuItem OnClick="Open">Open</QuasarMenuItem></MenuContent>
</QuasarContextMenu>
```

A context menu is only a shortcut: give every action another way to be reached, because touch screens have no right click.

Dialogs: `new QuasarDialogOptions { FullScreen = true }` fills the window, `Position = QuasarDialogPosition.Bottom` makes a sheet (a modeless dialog, `Modal = false`, ignores both), and `CloseButton = true` adds a close mark in the corner. A dialog can open another dialog; Escape closes the top one. `CloseLabel` renames the close button for another language.

Most fixed English texts have a parameter for translation (the exceptions are listed at the end of this paragraph): the carousel (`SlideLabel`, `GoToSlideLabel`, `PauseLabel`, `PlayLabel`), the stepper (`CompleteLabel`, `CurrentLabel`, `ErrorLabel`, `UpcomingLabel`), avatars (`ExtraLabel`) and the reorder list (`MoveUpLabel`, `MoveDownLabel`, `MovedLabel`). `{0}`, `{1}` stand for the numbers or names; these texts have no escape for a brace, so `{{0}}` shows a brace, the value and a brace. Not translatable yet: the hidden severity word of `QuasarInlineNotice` ("Information: ", "Success: ", "Warning: ", "Error: "), the table pager's button names ("First page", "Next page" and so on), the column toolbar ("Columns", "Visible columns", the move buttons), the column filter box ("Filter"), the table's "Loading" text and the file upload's "Selected files" list name, the radio group's hidden "Options" legend and the toggle group's "Options" name (used when there is no `Label`), the rating's "Rating" name (also used when there is no `Label`) and its "N of M" text, the hidden word "required" that a date or time field, a date range and a multi-select add to their label, the file upload's "Choose files" name and its error texts, the date and time fields' errors for a value they cannot hold ("Enter a date with a year from 0001 to 9999.", "Enter a valid time."), and the operation loader's "Elapsed" and "Still working. Some operations take several minutes." texts.

Option lists with more than text: `QuasarSelect` is the browser's own drop-down and cannot show templates. Use `QuasarCombobox` with `ItemTemplate` instead:

```razor
<QuasarCombobox T="Guid" Items="servers" @bind-Value="id" Label="Server">
    <ItemTemplate Context="option"><QuasarIcon Icon="@QuasarIcons.Dns" /> @option.Text</ItemTemplate>
</QuasarCombobox>
```

### Menu: a button trigger

By default a menu opens from a small icon button. Set `Text`, `StartIcon` or `EndIcon` and the trigger is drawn as a button, with the same words as `QuasarButton`:

```razor
<QuasarMenu Label="Act on selected" Text="Act on selected" StartIcon="@QuasarIcons.Menu"
            Tone="QuasarTone.Primary" Variant="QuasarVariant.Filled">
    <QuasarMenuItem OnClick="Restart">Restart</QuasarMenuItem>
    <QuasarMenuItem OnClick="Stop">Stop</QuasarMenuItem>
</QuasarMenu>
```

| Parameter | Default | Meaning |
|---|---|---|
| `Label` | required | Names the menu. Names the trigger too, unless `Text` is set. |
| `Text`, `StartIcon`, `EndIcon` | none | Any of them draws the trigger as a button. The visible text names the button. An icon-only button keeps `Label` as its name. |
| `Tone`, `Variant`, `Size` | default | As on `QuasarButton`. Only used by a button-style trigger. |
| `TriggerContent` | none | Your own trigger content. It wins over `Text` and the icons. |
| `TriggerClass`, `Class` | none | Extra class on the trigger and on the menu. |

A button-style trigger carries `quasar-button` and `quasar-menu-button`. It does not carry `quasar-menu-trigger`, the class of the bare icon trigger.

### Menu and popover: open state

`Open` and `OpenChanged` work on `QuasarMenu` and `QuasarPopover` and bind the usual way:

```razor
<QuasarMenu Label="Actions" @bind-Open="_menuOpen"> ... </QuasarMenu>
<QuasarPopover Label="Details" @bind-Open="_detailsOpen"> ... </QuasarPopover>

<QuasarButton OnClick="() => _menuOpen = true">Open the menu</QuasarButton>
```

- Setting `Open` from code opens or closes the control. The browser's own closing (Escape, a click outside, choosing a menu item, the trigger) is reported through `OpenChanged`.
- The page script tells the component about a change only when `OpenChanged` has a handler (or the menu is `Lazy`). A menu nobody observes, with `Open` left unset, makes no script call at all; setting `Open` from code makes one call to open or close it, observed or not. When the script cannot be reached, a menu or popover whose page set `OpenChanged` never raises it, and the log says so once.
- A handler of `OpenChanged` that throws is reported like any other error in the component, not lost inside the script call. A menu or popover that was opened before the script started listening is caught up with once the script answers.
- A change that the component asked for is not reported back, so there is no loop.
- If your handler does not accept a change (for example it leaves `Open` as it was), the browser's state wins; the control does not reopen by itself.

**How it differs from Mud.** `MudMenu` has `Open` and `OpenChanged` too, so for the menu this is parity. The popover gets the same words. Both use the browser's native popover, so there is no popover provider to register and no stacking order to manage, and the controls open above a native modal dialog. `Docs/Design/QuasarUiRewrite.md` records that Mud popovers render at shell level, which a native modal makes inert, so Mud selects and menus stay out of native modals.

### Menu: items that load when it opens (`Lazy`)

A menu keeps all its items in the page while it is closed. A table with a menu in every row builds every item of every row. Set `Lazy` and the items are drawn only while the menu is open:

```razor
<QuasarMenu Label="Row actions" Lazy="true" OnOpening="LoadActionsAsync">
    @foreach (var action in _actions)
    {
        <QuasarMenuItem OnClick="() => Run(action)">@action.Name</QuasarMenuItem>
    }
</QuasarMenu>

@inject HttpClient Http

@code {
    private RowAction[] _actions = [];

    // The token is cancelled when the menu closes or opens again before the load finishes.
    private async Task LoadActionsAsync(CancellationToken cancellationToken) =>
        _actions = await Http.GetFromJsonAsync<RowAction[]>("api/row-actions", cancellationToken) ?? [];

    private void Run(RowAction action) { /* ... */ }

    private sealed record RowAction(string Name);
}
```

| Parameter | Default | Meaning |
|---|---|---|
| `Lazy` | `false` | Draw the items only while the menu is open. Without it a menu renders exactly as before. |
| `OnOpening` | none | `Func<CancellationToken, Task>`: runs only with `Lazy` (a menu that is not lazy never calls it), every time the menu opens, before the items are drawn, for example to load them. A loading row shows in the menu and the trigger is marked busy until it completes. The token is cancelled when the menu closes, opens again or is removed, so a slow load can stop early; callbacks registered on the token run at once on the page's renderer, like the rest of its code; a handler that ignores the token still works, but it must check the token (or `IsCancellationRequested`) before it stores what it loaded, because a load that was overtaken by a later open can finish last and would otherwise overwrite the newer items. The menu draws its items again when the handler finishes; other parts of the page that the handler changes need the page's own `StateHasChanged`. |
| `KeepRendered` | `false` | Keep the items after the first open instead of removing them on close. `OnOpening` still runs on every open, and the old items stay visible while it does. |
| `Loading` | `false` | Marks the trigger busy and shows a spinner on it, for work your page is doing. |
| `LoadingText` | "Loading..." | The text of the loading row. |

The first open waits for one render. A WebAssembly page does that in the browser, so it is near-instant; the loading row covers a slow `OnOpening`. The loading row is hidden from assistive technology and a status region that is always in the page says the same text, because a live region that appears together with its text is not announced. A lazy menu needs the page script to hear that it opened; when the script cannot be reached the menu draws its items from the start instead of staying empty, and a menu with an `OnOpening` handler reports an error because that handler cannot run. Focus moves to the first item once the items are drawn, and returns to the trigger when a lazy menu closes with focus inside it.

**How it differs from Mud.** `MudMenu` has no async open hook (its members include `Open`, `OpenChanged`, `MaxHeight`, `PositionAtCursor` and the trigger options), so a page loads the data before it shows the menu. I did not check when Mud draws its items.

### Menu: type-ahead

With a menu open, typing letters moves focus to the next enabled item whose text starts with them. Type the same letter again to step through the items that start with it. The typed text resets after half a second. A letter typed first moves to the next item that starts with it, after the focused one, so pressing it again after a pause steps on. A space with nothing typed still activates the focused item; a space typed while text is being typed belongs to the text and never activates the focused item, whether or not an item matches. The item texts are read when typing starts, so a change of text while the menu stays open is picked up by the next run.

`MudMenu` has no type-ahead member; I did not test whether it behaves that way anyway.

### Menu: long menus scroll

A menu is at most `--quasar-menu-max-height` tall (default 360px) and never taller than 60% of the window, then scrolls, the same cap as a popover. Set `MaxHeight` for one menu:

```razor
<QuasarMenu Label="Servers" MaxHeight="20rem"> ... </QuasarMenu>
```

`MaxHeight` takes a CSS length with a unit (`20rem`, `50vh`, `40dvh`, `calc(100vh - 8rem)`; the units are `px`, `%`, `em`, `rem`, `ch`, `vw`, `vh`, `dvw`, `dvh`, `svw`, `svh`, `lvw`, `lvh`, `vmin` and `vmax`; the zero before a point may be left out, `.5rem`). A bare number such as `20` is not a length in CSS and is refused (a bare `0` is the one exception and is accepted), as is anything else (a function other than `calc`, a semicolon, a brace), because the value goes into a style attribute. A refused value is ignored, so the default cap applies, and it is written to the host's log as a warning once, naming the control, the parameter and the value: a mistake in a size never breaks the page. Table `Height` and skeleton `Width` and `Height` do the same. A submenu does not take its parent's `MaxHeight` or measured fit; it keeps the theme's cap.

When a menu opens, the page script also keeps it within the free space above or below its trigger, whichever is larger (`--quasar-menu-fit-height`, set on the menu; the cap above still applies). Nothing is moved: the browser still places the menu and flips it to the roomier side. In a short window, or at a high page zoom, a long menu then scrolls inside the window instead of running off its edge. The space is measured against the page layout, so a pinch zoom, which only magnifies, changes nothing. While the menu is open the space is measured again when the window is resized or scrolled, and a fit survives a change of the menu's own style. A menu without a trigger, such as a context menu opened at the pointer, is left as it is, and so is a menu the stylesheet centres in the window (a narrow window of 600 px or less, or a browser without anchor positioning), where the space beside the trigger does not limit it; when the window becomes wide again while the menu is open, the fit comes back. A scroll inside the open menu does not measure again, and a menu removed while open is let go. `MudMenu.MaxHeight` defaults to `null`, which means no limit; here a long menu fits the window without anyone setting a number.

## Navigation

```razor
<QuasarTabs Tabs="tabs" @bind-ActiveTab="tab" KeepAlive="true" OnClose="CloseTab" Position="QuasarPlacement.Start" />

<QuasarAccordion>
    <QuasarDisclosure Summary="Network">...</QuasarDisclosure>
    <QuasarDisclosure Summary="Storage">...</QuasarDisclosure>
</QuasarAccordion>

<QuasarStepper Items="steps" @bind-ActiveIndex="step" ShowButtons="true" CanAdvance="stepIsValid" OnFinish="Save" />

<QuasarTreeView T="Node" Label="Hosts" Items="roots" Key="n => n.Id" Children="n => n.Kids"
                HasChildren="n => n.HasMore" OnExpand="LoadMore" ShowCheckboxes="true" />
```

- Tabs: `Label` names the tab list for screen readers (`aria-label` on the `tablist`); give it when a page has more than one set of tabs. A tab with `Icon` and `Badge` (set on `QuasarTabItem`) shows them; `OnClose` adds a close button and the Delete key. An `ActiveTab` that names a tab not in `Tabs` yet shows the first tab until that tab arrives, then opens it, unless the user picked a tab first. When the shown tab leaves `Tabs`, for example after `OnClose`, the first tab is shown and `ActiveTabChanged` reports it, so a bound value stays in step. Focus moves after a close only once the tab is gone, so an `OnClose` that asks first does not move focus while it asks.
- Chip group: `ReadOnly` on a `QuasarChipGroup` shows the chips and which are pressed, keeps them focusable and does not let them change. It sets the new `ReadOnly` parameter of each `QuasarChip` (drawn `aria-disabled="true"`, with no click or close action); use `QuasarChip ReadOnly="true"` alone for the same on a single chip. `Disabled` is different: a disabled chip is not focusable.
- Accordion: only the disclosures placed straight in a `QuasarAccordion` are its members. A disclosure inside a member's body is not, so opening it keeps its parent open; put another `QuasarAccordion` inside the member to group those.
- Stepper: give a step `Content` and it is shown while that step is current.
- Right-to-left: when the page is laid out right to left (the computed direction is `rtl`, for example `dir="rtl"` on the page; the host does not set `dir` from the UI culture), the left and right arrow keys swap in tabs, the carousel, the tree, the calendar, toggle groups and column moves, and submenus open to the left.
- Tree: levels deeper than 64 are not shown, so data that loops back on itself cannot hang the page. `CheckedKeys` is an `IReadOnlyCollection<string>`, the same type as `CheckedKeysChanged` gives, so `@bind-CheckedKeys` works. A list the page changes in place is noticed the next time the page renders the tree.
- Reorder list: `QuasarReorderList<T>` raises `OnReorder` and the page applies the move. The move is read out to screen readers after `OnReorder` has finished without an error; a handler that throws gives no announcement. Only the grip (the handle) starts a drag, so text in an item can be selected and typed in; the move buttons are the keyboard way. While dragging, the whole row follows the pointer as the drag image, not only the grip.
- Duplicate keys: two sibling tree items with the same `Key`, or two tabs with the same `Id` under `KeepAlive`, are matched by position for that render and one warning is written, instead of the page failing.

### Tab tooltips and disabled tabs

`QuasarTabItem` has three more optional properties: `Tooltip`, `Disabled` and `DisabledReason`.

```razor
<QuasarTabs Tabs="_tabs" />

@code {
    private QuasarTabItem[] _tabs = [];

    // The tabs use members of the component, so they are made once the component exists.
    protected override void OnInitialized() =>
        _tabs =
        [
            new("general", "General", GeneralContent) { Tooltip = "Basic server settings" },
            new("mods", "Mods", ModsContent) { Disabled = !_hostConnected, DisabledReason = "Connect a host to manage mods" },
        ];
}
```

- **`Tooltip`** is shown on hover and on keyboard focus and is read as the tab's description. Only a tab that has tooltip text gets a tooltip element; tabs without one render exactly as before.
- **`Disabled`** turns a tab off. It stays in the keyboard order and is announced as disabled (`aria-disabled="true"`), so keyboard and screen reader users can reach it and read why. The arrow keys land on it but do not open it, and Enter, Space and a click do nothing. It cannot be closed either.
- **`DisabledReason`** is the tooltip and the description of a disabled tab. When it is not set, `Tooltip` is used.

How it differs from MudBlazor: `MudTabPanel` has `Disabled` and `ToolTip` (the tooltip applies only when its own tab content is not set). A truly disabled button gets no focus and no hover events in the browser, so its tooltip cannot be reached with the keyboard. A disabled tab of `QuasarTabs` (a `QuasarTabItem` with `Disabled`) is not disabled in the browser's sense; it is `aria-disabled`, so the reason is reachable.

Tokens: `--quasar-tab-disabled-color`, `--quasar-tab-disabled-opacity`, `--quasar-tab-disabled-cursor`. The tooltip uses the tooltip's own rules.

### Unsaved changes on tabs: `GuardDirty` and `OnTabChanging`

```razor
<QuasarTabs Tabs="_tabs" GuardDirty="true" />
```

With `GuardDirty`, leaving a tab that holds a `QuasarForm` with unsaved changes asks first, with the kit's message box (`IQuasarDialogService`), so the page needs `AddQuasarUi()`; without it, or with a blank `GuardTitle`, the guard stays off, tab changes keep working (the arrow keys still open tabs, as without a guard), and a warning is written to the log. "Stay" keeps the user on the tab. The dirty state is the form's own `IsDirty`, read once when the user tries to leave, so there is no polling.

```razor
<QuasarTabs Tabs="_tabs" OnTabChanging="Check" />

@code {
    private async Task Check(QuasarTabChangingEventArgs args)
    {
        if (args.To == "advanced" && !await CanOpenAdvancedAsync())
            args.Cancel = true;   // stay on the current tab
    }
}
```

| Parameter | Default | What it does |
|---|---|---|
| `GuardDirty` | `false` | Asks before leaving a tab whose form has unsaved changes. |
| `OnTabChanging` | none | Async veto. The argument has `From`, `To`, `IsDirty` and a settable `Cancel`. Runs before the guard's question, and a cancel skips the question. |
| `GuardTitle`, `GuardMessage`, `DiscardText`, `StayText` | English | The question and its two buttons. |

**Keyboard.** A tab bar with a guard or a handler uses manual activation: the arrow keys, Home and End move focus, and Enter or Space opens the focused tab, so moving around never starts a change that could prompt. Without either parameter the arrow keys select as they always did.

**Which form counts.** A form registers with the tab it is in, and only the tab being left is asked. With `KeepAlive`, hidden tabs keep their forms and their own state.

How it differs from MudBlazor: `MudTabs.OnPreviewInteraction` lets a page cancel a change, and the page writes the dirty check, the dialog and the cancel logic. `GuardDirty` does the common case with no handler code.

### Stepper: `NonLinear`, `Completed`, `Disabled` and `ValidateSteps`

```razor
<QuasarStepper Items="_steps" @bind-ActiveIndex="_step" ShowButtons="true"
               NonLinear="true" ValidateSteps="true" OnFinish="Save" />

@code {
    private int _step;
    private QuasarStepItem[] _steps = [];

    // The steps use members of the component, so they are made once the component exists.
    protected override void OnInitialized() =>
        _steps =
        [
            new("Host", "Connect a host") { Content = HostForm, Completed = _hasHost },
            new("Deploy") { Content = DeployForm, Disabled = !_hasHost, DisabledReason = "Connect a host first" },
        ];
}
```

| Member | What it does |
|---|---|
| `QuasarStepper.NonLinear` | Any step that is not disabled can be picked, not only steps before the current one. A handler (`OnStepClick` or `ActiveIndexChanged`) is still needed to make steps interactive. |
| `QuasarStepper.ValidateSteps` | Next, and a jump to a later step, validate every `QuasarForm` in the current step first. If one is not valid the stepper stays, focus moves to the first invalid field, and the form's summary shows when it has `ShowSummary`. Going back is never checked. Only the step being left is checked, so with `NonLinear` a jump over steps does not validate the steps in between: `OnFinish` is not a guarantee that every step is valid. A step that passed shows as completed and can be picked again. When the page moves the stepper itself, for example back to the first step, that step and the ones after it lose their pass; a new list of steps (other titles) loses them all. A step's forms register with the nearest `QuasarTabs` or `QuasarStepper` around them, and that container passes them on to any container around it, so a tab bar with `GuardDirty` inside a step still lets the stepper check the step's forms, and a stepper inside a guarded tab still makes that tab dirty. |
| `QuasarStepper.StepAnnouncement` | What a screen reader hears when the step changes: `"Step {0} of {1}: {2}"`. Spoken only with `NonLinear`, `ValidateSteps` or `ShowButtons`. |
| `QuasarStepItem.Completed` | `true` or `false` overrides what the stepper works out. `null` (the default) means: complete when before the current step, or when the step passed validation on the way out. |
| `QuasarStepItem.Disabled`, `DisabledReason` | A disabled step cannot be opened, and Back and Next skip it. In an interactive stepper it stays focusable and announced as disabled, and the reason is shown as a tooltip on hover and on keyboard focus, and the step points at it as its description. A step that is both the current one and marked `Error` says both. After Back or Next, focus moves to the row of buttons when the move disables the button that was pressed. |

A step that is current and completed keeps `is-current` and gets `is-done`; a screen reader hears "current step, completed".

How it differs from MudBlazor: `MudStepper` has `NonLinear`, `OnPreviewInteraction` and a per-step `Completed` flag (default false), and a page writes any validation itself. Here the form inside the step validates itself, and the completed state follows from it. Whether `MudStepper` integrates with `MudForm` validation is not verified.

Tokens: `--quasar-step-disabled-opacity`, `--quasar-step-disabled-cursor`, `--quasar-step-done-color`, `--quasar-step-done-ring-width`.

### QuasarListItem: icon tone and icon name

```razor
<QuasarListItem Icon="@QuasarIcons.CheckCircle" IconTone="QuasarTone.Success" IconLabel="Supported">
    Same major.minor version restores in full.
</QuasarListItem>
```

| Parameter | Meaning |
|---|---|
| `IconTone` | The icon's colour from the palette. It sets only the item's own token, `--quasar-list-item-icon-color`. |
| `IconLabel` | The icon's accessible name. When it is set the icon is exposed as an image with this name; when it is not, the icon stays hidden from assistive technology as before. The text is a parameter, so translate it. |
| `Target` | Where an `Href` link opens, for example `_blank`. Any target other than `_self` gets `rel="noopener noreferrer"`, as on `QuasarButton`, also when the target is passed as an extra attribute. |

Colour alone does not carry a state. If the icon is the only sign of a state, give it an `IconLabel`. If the item's text already says the state, leave it out.

**How it differs from Mud.** Mud's `IconColor` is the colour of the icon and nothing more. `IconLabel` is the addition; the tone matches what Mud offers.

### QuasarListbox<T>

A list the user picks from: one item or several, with the keyboard, an optional filter box and, for a long list, windowing. It is for pickers. `QuasarList` stays the navigation list of links and buttons.

```razor
<QuasarListbox T="Server" Label="Servers" Items="_servers" ItemKey="s => s.Id" ItemText="s => s.Name"
               @bind-SelectedValue="_server" Filterable="true" />

<QuasarListbox T="Server" Label="Servers" Items="_servers" ItemKey="s => s.Id" ItemText="s => s.Name"
               SelectionMode="QuasarListSelectionMode.Multiple" @bind-SelectedValues="_chosen" />
```

| Parameter | Default | What it does |
|---|---|---|
| `Items` | none | The items. |
| `ItemKey` | the item | A key that stays the same when the items are loaded again. The selection is kept by key, so it survives a reload. An item with a null key, or with the key of an earlier item, is left out of the list and written to the log as a warning; the rest of the list works. |
| `ItemText` | `ToString()` | The text used for the filter and for typing a letter to jump. |
| `ItemTemplate` | the text | How an item looks. Plain display content only. |
| `ItemDisabled` | none | Items that cannot be chosen. Asked once per item when the list is built, not on every render, so it should depend only on the item. The list is built again when `Items` is another list or its count changes, or when `ItemKey`, `ItemText` or `ItemDisabled` is another delegate (a lambda that uses a local variable or `this` is a new delegate on every render of the page). Changing an item inside the same list without changing the count is not noticed; pass a new list. |
| `SelectionMode` | `Single` | `Single` or `Multiple`. |
| `SelectedValue`, `SelectedValues` | none | The selection. Single mode binds `SelectedValue`; multiple mode binds `SelectedValues`. A `@bind-SelectedValue` in multiple mode is ignored and written to the log; a `SelectedValues` holding more than one item in single mode keeps only the first and is written to the log; a `SelectedValue` passed without a callback in multiple mode is ignored. When the page passes one of them in, the page owns the selection; with only a `...Changed` callback the list keeps its own. For a value type, a `SelectedValue` that is passed in always selects the item with that value (an `int` of `0` selects the item `0`): make the list a `QuasarListbox<int?>` when "nothing selected" must be possible. `SelectedValues` is in the order of `Items` and keeps a selected item that is not among them, for example while they load. |
| `Label` | required | The accessible name. A missing label is written to the log as a warning; the list still draws, but screen readers cannot name it. |
| `Disabled` | off | Nothing can be chosen and the list takes no focus. |
| `Filterable`, `FilterLabel`, `NoMatchesText`, `FilterCountText` | off, "Filter", "No matches", "Items shown: {0}" | A search box above the list. The text is limited to 200 characters. The shown count is announced. |
| `EmptyText` | "No items" | Shown when there are no items. |
| `Virtualize`, `ItemHeight` | off, 32 | Draws only the items in view. The list scrolls inside a box whose height comes from `--quasar-listbox-max-height`. Each drawn option carries `aria-setsize` and `aria-posinset`, so a screen reader announces the position in the whole list and not in the window. |
| `Class`, other attributes | | The class goes on the root, other attributes on the list element. An `id` you give is the id of the list. The component's own `role`, `tabindex`, `aria-activedescendant` and `data-quasar-listbox` cannot be replaced: they are what its keyboard handling relies on. |

Keyboard: one tab stop. Focus lands on the selected item, or the first one that can be chosen. Up and Down move the active item (the screen reader follows it through `aria-activedescendant`), Home, End, Page Up and Page Down jump, Enter or Space chooses. In a multiple list Shift plus an arrow key or Shift plus a click selects a range from the anchor to the active item, added to what was selected before the range began; moving back towards the anchor takes the items that left the range out again. Ctrl plus A selects every shown item that can be chosen (with a filter typed, only the matching ones), keeping what was already selected. Typing letters jumps to the next item that starts with them, and the same letter again moves to the next item with that letter; half a second of pause starts the word again. Choosing the selected item in a single list keeps it.

Compared with MudBlazor 9.4.0's `MudList`: Mud has `SelectionMode`, `SelectedValue`, `SelectedValues` and `Comparer`. Here the selection is matched by key and there is a filter and windowing for long lists, which Mud's list members do not have. Whether Mud's list has the same keyboard model was not checked.

Tokens: `--quasar-listbox-max-height`, `-gap`, `-padding`, `-radius`, `-background`, `-border-color`, `-font-size`, `-option-gap`, `-option-min-height`, `-option-padding`, `-option-radius`, `-filter-min-height`, `-filter-padding`, `-filter-border-color`, `-disabled-opacity`, `-empty-padding`.

## Tables

There are three table components. They share one engine, so what you learn on one works on the others.

| Component | Use it for |
| --- | --- |
| `QuasarTable` | A list of rows with paging, sorting, filters and selection. The simple one. |
| `QuasarDataGrid` | A table that people work in: totals, grouping, editing, moving and resizing, saved views. It is a `QuasarTable` with more switched on. |
| `QuasarCompareTable` | Records side by side, with the fields running down. It is a grid turned on its side. |

A feature that is off costs nothing: it adds no element, handler or component. The one exception is moving columns in a grid, which is on until you set `Reorderable="false"`.

### The shortest table

```razor
<QuasarTable T="Server" Items="servers" RowKey="s => s.Id">
    <HeaderContent>
        <QuasarTableColumn T="Server" Property="s => s.Name" />
        <QuasarTableColumn T="Server" Property="s => s.Players" Format="N0" />
        <QuasarTableColumn T="Server" Property="s => s.Owner.Name" Title="Run by" />
    </HeaderContent>
</QuasarTable>
```

`Property` gives a column its title (a `Display` attribute, or the property name in words), its key, its cell text, sorting, filtering and export. Set `Title`, `CellText`, `CellTemplate`, `SortBy` or `FilterBy` to change any one of them. A `Format` that the value's type does not accept (a date given `Q`, say) shows the plain value in the cell and in the filter text; it does not throw. A parent that is null shows an empty cell. A column with a custom cell uses `CellTemplate`:

```razor
<QuasarTableColumn T="Server" Title="Actions">
    <CellTemplate Context="s"><QuasarButton OnClick="() => Open(s)">Open</QuasarButton></CellTemplate>
</QuasarTableColumn>
```

The older way still works: write the cells yourself in a `RowTemplate`. A table that does so cannot move columns, because the table does not know which cell is which.

### What every table has

- Extra attributes on a `QuasarTableColumn` go on its heading cell, and on a `QuasarTableColumnGroup` on its group heading cell; the table's own attributes (`id`, `tabindex`, `scope`, `colspan`, `aria-sort`, `data-sort-rank`, `hidden`, the keys that move the column) win, in any letter case, and the extra with the same name is not drawn; `class` is added to. Unlike `RowAttributes` and `CellAttributes`, these extras (and those on `QuasarTablePager`, `QuasarTableToolbar` and `QuasarTableCell`) are not screened: like the extras of every other control they are trusted markup. Example: `<QuasarTableColumn Title="CPU" data-help="cpu" />`. To style or mark the body cells of a column use `CellClass` (`Func<T, string?>`, classes added after the table's own) and `CellAttributes` (`Func<T, IReadOnlyDictionary<string, object>?>`), which take the row like `RowClass` and `RowAttributes` and follow the same rules (names the table owns, `style`, names starting with `on` and bad names are left out with one warning). Example: `CellClass="@(s => s.Late ? "late" : null)"`. They apply to columns that give their own cell, not with a `RowTemplate`.
- Extra attributes on a table go on its wrapper element, and on a `QuasarTableCell` on the cell. The attributes the table sets itself win over an extra attribute of the same name: on the wrapper `aria-busy`, `tabindex`, `role`, `aria-label` and the `data-quasar-*` attributes, on the cell `data-label` and `hidden`. `class` is added to, and a `style` is kept.
- A filter box takes plain text, or `=exact`, `!leave out`, `>10`, `<=5`; a symbol with nothing after it filters nothing yet. Set `ShowFilters` to show them, for every column that has a `Property` or a `FilterBy`. A `Property` that is a yes/no or an enum gets a list to pick from instead of a box (`FilterAllLabel` is the text of its first choice); an enum with a `Format` or a `[Flags]` enum gets the box, because a pick could not match its cells. Filter text is kept to 200 characters. A filter goes when its box goes: when the page removes the column, turns its filter off or turns `ShowFilters` off.
- `<QuasarTableColumnGroup Title="Network">` around some columns puts a heading across them. It works for columns that give their own cell. Columns of the same title in different groups are separate columns: the column menu names them "Network › In" and "Disk › In", and hides and moves them one at a time. A column in a group that has no `Property` and no `SortKey` also gets the group's title in its key, "Network › In", so `LoadData` receives that key in `QuasarTableState` and a filter or sort on one does not touch the other. In a table with a `RowTemplate`, a `QuasarTableCell` knows its column only by its title, so give such columns different titles there.
- `RowKey` keeps a row's state (focus, typed text, selection) when rows move. Set it whenever rows can change. Two drawn rows with the same key, or a row whose key is null, are matched by position for that render and one warning is written; a row with no key cannot be selected. A click or a selection from an older render is checked against the rows the table shows now: with `RowKey` a row whose key is gone is refused; without `RowKey` the row object itself is the key, so a row rebuilt as a new object (data polled from a server) is taken as the click carried it. A filter can only be set on a column that is shown.
- `OnLoadError` receives the exception when `LoadData` fails.
- **Naming a table.** `Caption` is a visible title and also the table's name. `Label` is an accessible name for a table with no visible caption: it is written as `aria-label` on the table (and on the focusable wrapper when cell navigation is on) and wins over the caption as the name. The pager's navigation is called "Table pagination, {name}" from the `Label`, or the caption when there is no `Label`, so two paged tables on a page are told apart. A `QuasarTablePager` you draw yourself takes `Caption` for the same purpose. Example: `<QuasarTable T="Server" Items="_servers" Label="Servers" />`.
- **Selection follows what is shown.** When a selected row is no longer shown (a filter or search hides it, the user goes to another page, a new sort or load does not hold it, or the page removed it from `Items`), the table deselects it, quietly: no warning is written, `SelectedItemsChanged` reports the smaller selection and the screen reader hears the new count. Set `KeepHiddenSelection="true"` to keep those rows selected instead (default `false`); then `SelectedItems` also holds rows on other pages and rows a filter hides, so a bulk action may touch rows that are not on screen. With `LoadData` the table only knows the rows it has loaded, so set `RowKey`; without it a row that comes back as a new object counts as another row and is deselected. A scrolling grid that loads blocks from a server drops hidden rows when a sort, filter or first load replaces its rows, and keeps them while the user scrolls and on `ReloadAsync()`. The same rule applies to a `SelectedItems` you pass in: rows the table does not show are deselected.
- `Pin="QuasarColumnPin.Start"` keeps the first column in view while the table scrolls sideways, and `End` does the same for the last. Pin one column at each side at most. `Pin` and `Priority` work for columns that give their own cell, not with a `RowTemplate` and not in a compare table.
- `Priority="2"` hides a column below 700 pixels and `Priority="3"` below 1,000, so a narrow screen keeps the key columns. A group heading over such a column narrows with it.
- Screen readers hear a short message after a sort, page, filter or selection changes. Each message has a label parameter for translation (`SortAnnouncement` with `AscendingText` and `DescendingText`, `PageAnnouncement`, `FilterAnnouncement`, `SelectionAnnouncement`, and `CopiedAnnouncement` on `QuasarDataGrid`, default "Rows copied: {0}"). The few other fixed texts of the tables, such as "Columns", "Filter" and "Loading", are not translatable yet.
- The old rows stay on screen, dimmed, while a reload runs, also in a windowed grid.

### Live data

The table applies the user's sort and filters again whenever the page re-renders with changed rows: another list, rows added, removed or replaced, or a row whose sorted or filtered value changed in place. The order the user chose still holds. A re-render that changes none of that (a clock ticking elsewhere on the page) keeps the last result instead of filtering and sorting every row again; totals are still worked out again. What decides the result is the number of rows and the values the filters and sorts read from each row, so rows that come back as new objects with the same values (a page that rebuilds its list from fresh copies on each update) also keep the order, and the table shows the new objects. A value a column's selector returns is compared with `Equals`: a number, a string, a date or a record is compared by value, while a class without an `Equals` override that is built anew on each read is never equal, so such a table filters and sorts again on every render and still shows the right rows. For `LoadData`, call `ReloadAsync()` when new data arrives; the page and sort are kept.

### What a data grid adds

```razor
<QuasarDataGrid T="Server" Items="servers" RowKey="s => s.Id" StateKey="servers" ExportCsv="true"
                RowReorder="true" OnRowReorder="m => m.Apply(servers)">
    <HeaderContent>
        <QuasarTableColumn T="Server" Property="s => s.Name" />
        <QuasarTableColumn T="Server" Property="s => s.Players" Format="N0" Aggregate="QuasarAggregate.Sum" />
    </HeaderContent>
</QuasarDataGrid>
```

- `Aggregate` (Sum, Average, Count, Min, Max) on a `Property` column draws a footer total over every row that passes the filters. It needs in-memory `Items` and columns that give their own cells. The total uses the column's `Format`; a format that cannot apply to the total (`D3` on an average with a fraction) is left out for it, and a warning is written to the log. A total of `float` or `double` values is worked out at the precision of the type, so 0.1 + 0.2 shows as 0.3 (a total below about 1e-28 is still shown, not as 0). `Min` and `Max` need one type per column: the first value that can be compared sets the type and values of another type are skipped, so the result for a column that mixes types depends on the order of its rows. Text is compared by the viewer's language and ignores case, the order the column sorts by. The "Total" label (`TotalLabel`) goes under the first shown column when it has no total; when a narrow screen would hide that column (`Priority`), it goes under the most important column before the first total, so it stays on screen. A column the user has hidden never takes it.
- `FooterContent` is a footer you write yourself, one cell for each column.
- `GroupBy="r => r.Region"` puts rows with the same text under a heading row.
- Hold Shift while clicking a heading to sort by more than one column; click again to reverse it, and once more to drop it. (A plain `QuasarTable` sorts by one column; its heading tooltip does not mention Shift.) `Sortable="false"` stops a column from sorting even when it has a `SortBy`, or a `SortKey` with `LoadData`.
- `EditTemplate` is how a row looks while it is edited. Set `EditedItem` from an Edit button (or call `BeginEditAsync(row)`), and bind it with `@bind-EditedItem` so the page and the grid agree; the row is found by `RowKey`. Escape ends the edit; in a dialog it does not also close the dialog.
- `Resizable` lets the user drag the edge of a heading, or press the left and right arrow keys on it. A width the user sets is the whole heading box, padding included. Once a column of a table with `QuasarTableColumnGroup` headings is resized, the table takes the width its columns add up to, so it can grow wider than its container and scroll.
- Columns that own their cells can be moved: drag the grip in a heading, use the buttons in the column menu (it needs `ColumnChooser`), or press Alt and the left or right arrow on a heading (the table keeps the browser from also going back or forward in its history). In a compare table the keys are Alt and the up or down arrow. Moving is off with `Reorderable="false"`, and while `FooterContent` or `EditTemplate` is set.
- `RowReorder` gives each row a grip and two move buttons. The table does not change your list: it raises `OnRowReorder`, and you apply the move with `m.Apply(list)`. It needs `Items` and an `OnRowReorder` handler, and is not available with `Virtualize`. The controls are disabled, with the reason on them, while a sort, filter or grouping is active. A move button that takes the row past the edge of the page turns to the page the row is on now, so focus stays on the row's button.
- `Virtualize` draws only the rows in view. Give the grid a `Height` (without one the grid gets `max-height:70vh`, a cap of 70% of the window height rather than a fixed height; a compare table, which windows sideways, gets no cap). Rows may differ in height: each is measured once drawn, and `RowHeight` is only the first guess. With `LoadData` the grid asks the server for blocks of rows as they scroll into view (a page of `max(50, RowsPerPage)` rows), shows placeholders until they arrive, and keeps the recent blocks. There is no pager and no select-all. A block that fails to load shows a retry button on its rows, and a reload keeps the old rows until the new ones arrive (a block whose reload fails drops its old rows and shows the retry button). Keyboard movement with `CellNavigation` reaches every row: a row that is not drawn is scrolled into view first, then focused.
- `HighlightChanges` flashes a cell for about a second and a half when its text changes because the data changed (needs `RowKey`; without it nothing flashes and a warning is written to the log). It marks the cells the table draws, so it does nothing with a `RowTemplate`, and says so in the log. Anyone who asks their system for less motion gets a steady outline instead.
- `CopyRows` (needs `Items`) adds a button that copies the selected rows, or every row that passes the filters when none is selected, as tab-separated text for a spreadsheet. The selected rows are all of them that `Items` still holds (with `KeepHiddenSelection`, including selected rows a filter hides now; by default a hidden row is deselected, so it is not copied); a selected row the page has taken out of `Items` is not copied (CSV export does not write it either), so copying only such rows writes the heading line and announces "Rows copied: 0". The columns are the visible ones that have a `Text` or a `FilterBy` (an export uses `FilterBy` only, so a column with only `Text` is copied but not exported). Each cell has its tabs and line breaks replaced by spaces, a cell that a spreadsheet could run as a formula gets a leading apostrophe, and a cell with a quote in it is quoted (copy does not quote a cell for a comma, because the separator is a tab).
- `CellNavigation` lets the keyboard move between cells: Tab reaches the grid, then the arrow keys, Home, End, PageUp and PageDown move from cell to cell, Enter goes into a cell that has a control and Escape comes back out.
- `ExportCsv` (needs `Items`) saves the filtered and sorted rows of the visible columns that have a `Property` or a `FilterBy`, as comma-separated text. A cell that starts with `=`, `@`, a tab, a carriage return, or a `+` or `-` that does not begin a number gets an apostrophe in front, so a spreadsheet shows it as text instead of running it as a formula. Quotes in front of such a start are looked past (`"=1+1` gets one too). A number counts in the plain form (`-1.5`) and in the form the cells are written in for the reader's language (`-1,5`, `-1.234,50`), also with a percent sign (`-5%`), and gets none. The same is done for each part of a cell that follows a semicolon, a tab or a line break, because a spreadsheet set to the semicolon as its list separator (Excel in German or French, for example) splits the line there and would start a new cell with that part; such a cell then shows the apostrophe in the middle of its text. A cell that holds a comma, a semicolon, a tab, a quote or a line break is put in quotes. The file name keeps only its last part, and control characters, invisible format characters (such as text-direction marks, and the tag characters above U+FFFF), half of a character made of two halves and the characters Windows refuses become `_`. Leading and trailing dots and spaces are dropped, an empty name (or just `.csv`) becomes `export`, a name Windows reserves for a device (`CON`, `PRN`, `AUX`, `NUL`, `COM1` to `COM9`, `LPT1` to `LPT9`, with or without an extension) gets an underscore in front, and a name longer than 100 characters is cut there, never in the middle of a character made of two halves; `.csv` is added after the cut unless the name already ends in it, so a name can reach 104 characters.
- `StateKey` remembers the sort (with its tie-breakers), hidden columns (with `ColumnChooser`) and column order in this browser, and the text of the filters when you also set `RememberFilters="true"` (it is off by default, because the text is stored in plain text that every plugin and user of the browser can read; while it is off, filter text stored earlier is taken out of storage as soon as the table reads its saved view). The page size the user picked is remembered too (see `PageSizeOptions`); the page itself is not. A `LoadData` table reads the saved view before its first load, so it asks the server once, with the restored view. Everyone using the browser shares what is stored. In a panel served under its own address the saved view is kept per panel, as the host keeps its own settings, so two panels with the same `StateKey` do not share it. A saved view that cannot be read (too long, damaged) is replaced at once with the view the table opens with. Hidden columns and column order are stored by column, with the group's title in front for a column in a group.

### Comparing records side by side

```razor
<QuasarCompareTable T="Server" Items="servers" RowKey="s => s.Id" RowLabel="s => s.Name" HighlightDifferences="true">
    <HeaderContent>
        <QuasarTableColumn T="Server" Property="s => s.Version" />
        <QuasarTableColumn T="Server" Property="s => s.Players" Format="N0" />
    </HeaderContent>
</QuasarCompareTable>
```

It takes the same columns and nearly the same parameters as the grid; a `RowTemplate`, `DetailTemplate`, `EditTemplate`, `FooterContent`, `OnRowClick`, `Resizable`, `Pin`, `Priority` and `StateKey` have no meaning sideways. It also inherits `PageSizeOptions`, `PageSizeLabel`, `RowsPerPageChanged`, `RowClass` and `RowAttributes` from the table family. Setting `PageSizeOptions`, `RowsPerPageChanged`, `RowClass`, `RowAttributes` or `OnRowClick` on it has no effect and writes a warning to the host's log (its pager draws no rows-per-page list and its records are not rows to style); the page keeps working. `PageSizeLabel` has no effect there. Every record is a column, headed by its `RowLabel` (or its text form), and every field is a row. Paging pages the records, sorting by a field orders the records, a filter box filters them, selection puts a checkbox in each record heading, `GroupBy` puts a heading across the records of a group, and `Aggregate` adds a totals column. `HighlightDifferences` marks the fields whose text is not the same for every record on the page (every record when `Virtualize` is on). `Virtualize` draws only the record columns in view (`ColumnWidth` is the first guess; it needs `Items`). Fields must give their own cell (`Property`, `CellText` or `CellTemplate`); a `RowTemplate` is not used and a column without a cell is left out, each written to the log as a warning. `Virtualize` with `LoadData` instead of `Items` draws without windowing and writes a warning.

### Row classes and row attributes

Add a class to a row from your own data, and style row state with CSS alone.

```razor
<QuasarTable T="Server" Items="_servers"
             RowClass='server => server.IsOffline ? "is-offline" : null'
             RowAttributes="server => new Dictionary<string, object> { ["data-id"] = server.Id, ["title"] = server.Name }">
    ...
</QuasarTable>
```

```css
.my-table tr.is-offline { opacity: .6; }
.my-table tr.is-selected { background: color-mix(in srgb, var(--quasar-palette-primary) 10%, transparent); }
.my-table tr.is-expanded { font-weight: 600; }
```

| Parameter | Type | What it does |
|---|---|---|
| `RowClass` | `Func<T, string?>` | Classes added to the row after the table's own. Return `null` for none. It receives the item, not a row number, so the class follows the data when the order changes (sorting, filtering, paging). |
| `RowAttributes` | `Func<T, IReadOnlyDictionary<string, object>?>` | Attributes added to the row: `data-*`, `title`, `aria-label` and so on. Return `null` for none. |

The table's own classes are `quasar-table-row`, `quasar-table-row-clickable` (when `OnRowClick` is set), `is-selected` (a selected row) and `is-expanded` (a row whose `DetailTemplate` is shown). They always come first and in that order, and your class follows.

`RowAttributes` leaves out these names, writes a warning to the log that names the attribute, and keeps the row's other attributes:

- names the table writes or depends on: `class`, `aria-rowindex`, `role` and `tabindex` (a role would make every click on the row count as a click on a control, and a tabindex would add a tab stop to every row), every `data-quasar-*` name, every name that starts with `on` and is longer than two characters, and Blazor's own event settings (names that start with `__internal_`);
- the look of the row: `style`, and the old presentational attributes `background` (a background image the browser would fetch), `bgcolor`, `align`, `valign`, `height` and `width`;
- `aria-selected` and `aria-expanded`, which are not valid on a row of a table (only in a grid). The table does not write them either: the row's checkbox or radio button shows selection, and the button your page uses to open a `DetailTemplate` row should carry `aria-expanded`;
- any name that is not an attribute name: it must start with a letter or `_`, and hold only letters, digits, `-`, `_`, `:` and `.`.

A row's class goes through `RowClass`. The check is case-insensitive.

Both callbacks run once per drawn row (the current page, or the rows in view in a windowed grid), so keep them cheap. With both unset the table does no extra work. They apply to every row the table draws, in a normal table, in a windowed grid and in the stacked narrow layout, which restyles the same rows. Group header rows and detail rows are not item rows and do not get them.

**How this differs from MudBlazor.** `MudTable.RowClassFunc` gets the item and a row index and returns classes; there is nothing for attributes. Here the callback takes the item only, because a row's index changes with sorting, filtering and windowing, and `is-selected` / `is-expanded` replace the page-held selection set that a class function usually needs (`EntitiesView` keeps its own set only to add a selected class).

### Rows per page

The pager lets the user choose how many rows a page shows.

```razor
<QuasarTable T="Server" Items="_servers" @bind-RowsPerPage="_rowsPerPage" PageSizeOptions="@(new[] { 10, 25, 100 })" />
```

| Parameter | Default | What it does |
|---|---|---|
| `PageSizeOptions` | `10, 25, 50, 100` | The sizes on offer. Zero, negative and repeated entries are dropped, and the current `RowsPerPage` is added when it is missing. Pass a new list to change it. |
| `PageSizeLabel` | "Rows per page" | The label of the list. |
| `RowsPerPageChanged` | | Raised with the size the user picked, and with the size a saved view restores, so `@bind-RowsPerPage` keeps the page's value in step. |

- The list is **hidden** when there is a single size, when the table has no more rows than the smallest size, in a windowed grid, and when `ShowPager` is off.
- Picking a size keeps the first row that was on screen on screen: with 60 rows at 10 per page, picking 5 on page 3 (rows 21 to 30) lands on page 5, which starts at row 21. A server table is asked **once**, with the new `PageSize` in the `QuasarTableState` and the page that keeps that row; the page announcement is spoken as for any page change.
- A size the user picked lasts until the page passes a different `RowsPerPage`.
- A `QuasarDataGrid` with a `StateKey` remembers the choice with its other saved view settings (the key `size`). A stored size counts only when the pager offers it and the page's `RowsPerPage` is still the value it was chosen against: when a release changes `RowsPerPage`, the old choice is dropped and the page's new value wins.

**How this differs from MudBlazor.** `MudTablePager` shows a rows-per-page selector by default (10, 25, 50, 100) and can hide it with `HideRowsPerPage`. Here it also hides itself when it would offer nothing, remembers the choice in a grid, keeps the reader's place, and announces the change.

Tokens: `--quasar-table-pagesize-gap`, `--quasar-table-pagesize-height`, `--quasar-table-pagesize-padding`, `--quasar-table-pagesize-border-width`, `--quasar-table-pagesize-radius`, `--quasar-table-pagesize-focus-offset`.

### Clicking a row

`OnRowClick` now ignores a click that was meant for something inside the row.

- A click that starts inside a link, button, field, label, summary, popover or dialog, or inside anything with the role of a button, link, menu, menu item, checkbox, radio, switch, tab, option, listbox or dialog, or inside an element with the `data-quasar-no-row-click` attribute, is **not** a row click.
- A click that ends a text selection in the row is not a row click, so copying a value from a cell does not open the row.
- **The page script `quasar-ui.js` must be loaded** (the Quasar host page always loads it). It is the script that raises the row click; without it `OnRowClick` never runs, and a bUnit test has to raise the event itself (`TriggerEvent("onquasarrowclick")` on the row) because `Click()` does not reach the handler.
- A click inside a table drawn in a cell of another table raises only the inner row's `OnRowClick`; the outer row does not also run.
- It applies to markup you write yourself in the cells (a plain `<button>` or `<a>`) as well as to kit controls. You no longer wrap those in `@onclick:stopPropagation`.
- Only the elements named above are skipped by themselves. A cell that holds a `<span>`, `<div>` or `<img>` with its own `@onclick` is **not** protected, and neither is its `@onclick:stopPropagation`: Blazor applies that inside its own event handling and does not stop the script's listener, so both handlers run. Put `data-quasar-no-row-click` on such an element.

```razor
<QuasarTable T="Server" Items="_servers" OnRowClick="Open">
    <RowTemplate Context="s">
        <td>@s.Name</td>
        <td><button type="button" @onclick="() => Restart(s)">Restart</button></td>   @* does not open the row *@
        <td data-quasar-no-row-click>@s.Notes</td>                                    @* a cell that opts out *@
    </RowTemplate>
</QuasarTable>
```

How it works: a row with a handler carries `data-quasar-row-click`, and `quasar-ui.js` turns an accepted click into a `quasarrowclick` event on the row, which the table listens for in place of the raw `click`. A row without a handler has neither the attribute nor a listener. Pages that raise or test a row click by triggering a raw `click` on the row (for example bUnit's `Click()`) now trigger `quasarrowclick` instead.

A row click still has no keyboard equivalent. Give keyboard users a button or link in the row for the same action.

**How this differs from MudBlazor.** `MudTable.OnRowClick` fires for any click in the row, which is why controls inside carry `StopClickPropagation` or `@onclick:stop` wrappers (`EntitiesView` hand-writes two). Here the controls named above need no guard, and one added to a row later is safe by default; any other clickable element needs `data-quasar-no-row-click`. It also costs fewer events: a click on a button in a row used to reach .NET twice, once for the button and once for the row.

## Layout grid

`QuasarGrid` and `QuasarGridItem` replace MudBlazor's `MudGrid` and `MudItem`. The grid has 12 columns; each item says how many it takes, from the smallest width up (`Xs`), and from 600 (`Sm`), 960 (`Md`), 1280 (`Lg`), 1920 (`Xl`) and 2560 px (`Xxl`).

```razor
<QuasarGrid>
    <QuasarGridItem Xs="12" Md="6" Xl="4">...</QuasarGridItem>
    <QuasarGridItem Xs="12" Md="6" Xl="8">...</QuasarGridItem>
</QuasarGrid>
```

| `QuasarGrid` | Meaning |
|---|---|
| `Spacing` | The gap, in steps of 4 px (the theme's `--quasar-grid-unit`), 0 to 20: the same steps as `MudGrid.Spacing`. Not set: 3 steps, 12 px with the default step. Only the step count is written on the grid, so a theme that changes `--quasar-grid-unit` changes every grid, with or without `Spacing`, and a theme that sets `--quasar-grid-gap` forces that one gap on every grid. A grid inside another does not inherit its `Spacing`, `MinColumnWidth` or `IntrinsicWidth`. A `style` the page passes is added to the grid's own, not put in its place. |
| `FollowWindow` | Item widths follow the browser window instead of the grid's own box (MudBlazor's behaviour). Not set: the app default (below), which is the grid's own box unless the app changed it. |
| `MinColumnWidth` | Auto-fit: as many columns as fit, each at least this wide (`"16rem"`), and the items' column counts are ignored. |
| `IntrinsicWidth` | The width the grid takes inside a parent that sizes itself to its content (default `24rem`). A length without a percentage: the browser cannot use a percentage here, so one is logged and ignored. |
| `OnSizeChanged` | Raised when the measured width moves into another band (`QuasarViewportSize.Xs` to `Xxl`), see below. |
| `ReportInitialSize` | Also raises `OnSizeChanged` once for the first measurement (default true). |

`QuasarGridItem` takes `Xs`, `Sm`, `Md`, `Lg`, `Xl` and `Xxl` (1 to 12; 0 means not set). An item with none of them takes the whole row, like `Xs="12"`. A value outside its range (a `Spacing` of 25, an `Md` of 13, a `MinColumnWidth` that is not a plain length) is written to the log and ignored; it never throws while the page is drawn.

**Changing what the page shows by size.** CSS rearranges the items by itself. When the page's own code must change something, such as a shorter prompt on a narrow screen, fewer table columns, or cards instead of a table, handle `OnSizeChanged`:

```razor
<QuasarGrid OnSizeChanged="SizeChanged">
    <QuasarGridItem Xs="12">
        <QuasarTextField Label="Search" Placeholder="@_searchPrompt" @bind-Value="_search" />
    </QuasarGridItem>
</QuasarGrid>

@code {
    private string _search = string.Empty;
    private string _searchPrompt = "Search by name, owner or ID";

    private void SizeChanged(QuasarViewportSizeChange change) =>
        _searchPrompt = change.Size <= QuasarViewportSize.Sm ? "Search" : "Search by name, owner or ID";
}
```

The callback carries `Size`, `Previous`, `Width`, `Height` (CSS pixels, reported by the browser, so treat them as a hint: they are kept between 0 and 100000), `Orientation` (`Landscape` or `Portrait`) and `IsInitial`. The band is measured the way the layout measures: the window's width as a media query sees it (scrollbar included) with `FollowWindow`, otherwise the grid's content box as a container query sees it (padding and border excluded, a transform such as an opening animation ignored), so the band you are told is the band the items use. A grid that is hidden when the page draws (`display: none`, an inactive tab) first reports `Xs` with a size of 0 x 0, then the real band when it is shown. It is raised only when the band changes, at most once per animation frame, never for every pixel of a resize. The grid measures its own box (so opening a sidebar can change the band), or the window with `FollowWindow` (so turning a tablet changes it). Nothing is measured, and no script call is made, when no handler is set. It needs the page script `quasar-ui.js`, which the Quasar host page loads.

**App-wide default.** The host can make every grid follow the window unless a grid says otherwise:

```csharp
builder.Services.AddQuasarUi(configureToasts: null, configureGrid: grid => grid.FollowWindow = true);
```

**Migrating from MudBlazor.**

| MudBlazor | Quasar |
|---|---|
| `<MudGrid>` | `<QuasarGrid>` |
| `<MudGrid Spacing="2">` | `<QuasarGrid Spacing="2">` (same 4 px steps) |
| `<MudItem xs="12" md="6">` | `<QuasarGridItem Xs="12" Md="6">` |
| `sm`, `lg`, `xl`, `xxl` | `Sm`, `Lg`, `Xl`, `Xxl` |
| `Justify` | not offered (unused in this repository) |

A `MudGrid` without `Spacing` has a 24 px gap; a `QuasarGrid` without it has 12 px. At migration, review each grid and either set `Spacing="6"` to keep the 24 px look or let the 12 px default take over, whichever suits the page. Breakpoints follow the grid's own width by default; set `FollowWindow` where a page must keep the window-based layout.

The components draw the CSS classes below, which can also be used directly: `quasar-grid` on the container, `quasar-col-1` to `quasar-col-12` and the breakpoint columns `quasar-col-sm-*`, `-md-*`, `-lg-*`, `-xl-*`, `-xxl-*` on the items.

```razor
<div class="quasar-grid">
    <div class="quasar-col-12 quasar-col-md-6 quasar-col-xl-4">...</div>
    <div class="quasar-col-12 quasar-col-md-6 quasar-col-xl-8">...</div>
</div>
```

- **Breakpoints follow the grid, not the window.** The same widths MudBlazor uses (`sm` 600, `md` 960, `lg` 1280, `xl` 1920, `xxl` 2560 px) are measured against the width of the grid itself (a container query). A grid inside a plugin pane or a drawer, or beside the 200 px sidebar, lays out for the space it really has. A dialog (opened through `IQuasarDialogService`) that contains a grid takes the full width a dialog may have (up to `--quasar-dialog-max-width`) instead of fitting its other content, because the grid has no content width of its own. The unprefixed `quasar-col-N` classes apply at every width and take the place of MudBlazor's `xs`.
- **`quasar-grid-viewport`** on the grid measures the window instead, exactly as MudBlazor does, so a page being migrated can start there and change later.
- **`quasar-grid-auto`** makes as many columns as fit, each at least `--quasar-grid-min` wide (default `16rem`), with no breakpoints. Column classes on the items are ignored. It suits a wall of cards.
- Only direct children of the grid are grid items, so put the column classes on them: the breakpoint column rules reach only the grid's direct children. That is also what keeps a grid inside another grid on its own breakpoints: a grid that follows its own box, placed inside a grid that follows the window, measures itself and does not take the outer grid's window breakpoints.
- **Name your own container queries.** An unnamed `@container (...)` rule in your CSS answers to the nearest container above the element, and inside a grid cell that can be the grid. Give your container a name (`container: my-card / inline-size`) and query it by name (`@container my-card (...)`); the kit's own container rules are named.

Trade-off: at the same window width, a page can lay out differently from the MudBlazor page, because the content area is narrower than the window by the sidebar (and by any pane around the grid). Use `quasar-grid-viewport` where the old layout has to be kept.

Two more effects of the container query, from the CSS Containment rules (the width behaviour was checked in Chromium, Firefox and WebKit): the grid works best in a parent with a definite width, because an inline-size container has no content width of its own. Inside a shrink-to-fit parent such as a dialog of your own with an auto width, an inline-flex box or a flex item with `flex: 0 1 auto`, the grid takes `--quasar-grid-intrinsic-width` (default `24rem`) instead of collapsing; give that parent a width, or set the variable, for another size. A grid in a normal block parent still fills the line. The grid also becomes the containing block for fixed-position descendants and gets its own stacking context. A `QuasarTooltip` inside a grid is positioned against the grid, so near the grid's edge it flips even when the page has room, but it is not clipped. Menus, popovers and dialogs use the browser's top layer and are not affected.

Tokens: `--quasar-grid-gap` (not set by default; when a theme sets it, it forces one gap on every grid), `--quasar-grid-unit` (default `4px`, the step of `QuasarGrid.Spacing`), `--quasar-grid-min` (default `16rem`, `quasar-grid-auto` only), `--quasar-grid-intrinsic-width` (default `24rem`, the width in a shrink-to-fit parent).

**How this differs from MudBlazor.** `MudGrid` has `Spacing` and `Justify`, and `MudItem` has the breakpoint columns; its breakpoints are window-width media queries, its gap is made with negative margins, and it has no auto-fit mode and no size callback. `QuasarGrid` measures its own box by default (or the window), spaces items with a real CSS gap that themes control, offers auto-fit columns, and reports band changes to the page with `OnSizeChanged`.

## Testing your plugin's UI

Reference `Quasar.Ui.Testing` from your test project. Quasar does not publish it as a NuGet package or ship it in a release, so reference `Quasar.Ui.Testing/Quasar.Ui.Testing.csproj` from a Quasar source checkout of the same version as your host (it brings bUnit with it). Its context is a bUnit context that is already set up for the controls, with stand-ins for the dialog and toast services:

```csharp
await using var context = new QuasarUiTestContext();
var cut = context.Render<MyPluginPage>();
await cut.Find("button").ClickAsync();

Assert.Single(context.Toasts.Snapshot);                 // toasts the page raised
Assert.Equal("Delete?", context.Dialogs.Shown[0].Title); // dialogs it opened
```

`context.Dialogs.MessageBoxAnswer` says how a message box is answered, and a dialog's reference can be closed or cancelled from the test. As in the real host, `Close()` with no result counts as a cancel; pass a result, for example `Close(QuasarDialogResult.Ok(value))`, for an OK. A recorded toast's creation time, and the ids of toasts and dialogs, come from the `TimeProvider` in the context's services, as in the host. To use your own services in the test, such as a fake clock or your plugin's service, register them when you make the context. The context builds its services at that moment and accepts no new ones after it:

```csharp
var time = new FakeTimeProvider();   // from Microsoft.Extensions.Time.Testing
await using var context = new QuasarUiTestContext(services =>
{
    services.AddSingleton<TimeProvider>(time);
    services.AddSingleton<IMyPluginService>(new FakeMyPluginService());
});
var cut = context.Render<MyPluginPage>();
time.Advance(TimeSpan.FromMinutes(1));   // the controls and the recorded toasts use this clock
```

Your registration runs first; the context then adds its own toast and dialog stand-ins, so `context.Toasts` and `context.Dialogs` are always the ones a component gets. Without a registered `TimeProvider`, the system clock is used. The constructor with no argument works as before.

What the context does not do: it sets JavaScript interop to bUnit's `Loose` mode, so calls to `quasar-ui.js` succeed and return defaults without running any script (a test cannot see what the script would do), and the recording toast and dialog services only record (a toast is always kept: `PreventDuplicates` and `MaxVisibleToasts` have no effect, and a message box records its title and message, trimmed as the host does, and its button texts as `YesText` ("OK" when blank), `NoText` and `CancelText` (none when blank) on the `QuasarRecordedDialog`): the package has no toast host or dialog host component, so nothing of a toast or dialog is drawn. A test therefore does not exercise how a toast's message or icon is encoded, how a toast icon is trusted, or the guard that stops a toast action from running twice. Check those in a browser.
