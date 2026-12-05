# Native controls: page-parity set

The native display and form controls come with `Quasar.Ui.Abstractions`. Add these lines to a component:

```razor
@using Quasar.Ui
@using Quasar.Ui.Components
```

The enums and value types such as `QuasarTone`, `QuasarVariant`, `QuasarSize`,
`QuasarSeverity` and `QuasarPlacement` are in `Quasar.Ui`; the components are in
`Quasar.Ui.Components`. A plugin needs nothing else: the host already loads
`quasar-ui.css` and `quasar-ui.js`.

These first slices replace the display controls every dashboard page already uses and the
form controls its pages bind. The navigation and table controls are still the ones the page
migration in #477 shipped; they move to this library in the following slices.

## Rules every control follows

- **One name for one idea.** `Label` names a control, `Text` is its text, `Tone` is its
  colour, `Variant` is its surface, `Size` is its scale, and `Disabled` turns it off.
- **Keyboard and screen readers work without setup.** Every control sets its role, name and
  state, and keeps its own focus behaviour.
- **Mistakes are reported, not fatal.** A bad parameter value or bad data is written to the
  host's log and the control carries on with a safe fallback. Data from the page is cleaned
  and shortened before it is logged.
- **Extra attributes are drawn on the control's main element.** The control's own class,
  state, `role`, `aria-*` and `data-quasar-*` win over an extra with the same name. Use
  `Class` and `Style` where the control has them. Names and values are trusted from the
  caller; a name must be a compile-time literal, never built from page or plugin data.
  Event handler names (`on*`), Blazor `__internal_*` directives, empty or malformed names, form
  submission overrides (`form`, `formaction`, `formmethod`, `formtarget`, `formenctype`,
  `formnovalidate`), `srcdoc` and `xlink:href` are dropped.
- **Links are checked.** `QuasarButton` and `QuasarIconButton` follow only relative,
  `http`, `https`, `mailto` and `tel` addresses. A refused address is logged without the
  address and the control does not follow it.
- **A busy control does nothing.** A `QuasarButton` with `Loading` keeps its keyboard focus,
  is announced as busy and draws a spinner; a click or Enter on it is refused.

## Controls in this slice

| Control | What it does |
| --- | --- |
| `QuasarButton` | Native button or link with `Tone`, `Variant`, `Size`, `StartIcon`, `EndIcon`, `Href`, `Target`, `Disabled` and `Loading`. |
| `QuasarIconButton` | Icon-only button or link with `Label`, `Icon`, `ShowLabel`, `Text`, `Target`, `Disabled`, `Expanded` and `ClosePopover`. |
| `QuasarChip` | Small status or filter tag with `Tone`, `Variant`, `Size`, `Icon`, `Selected`, `ReadOnly`, `Disabled`, `OnClick` and `OnClose`. |
| `QuasarTooltip` | Hover and focus tooltip with `Placement`, `Arrow`, `ShowDelay`, `ShowOnClick`, `Visible` and `Disabled`. `Disabled` hides it while keeping the wrapped content. |
| `QuasarInlineNotice` | Inline page or form notice with `Severity`, `Variant`, `Dense`, `Icon`, `ShowSeverityIcon`, `ActionContent`, `OnClose` and `CloseLabel`. |
| `QuasarProgress` | Progress bar with `Value`, `Min`, `Max`, `Indeterminate`, `Tone`, `Bands` and `ShowValueText`. A band list changes the tone at thresholds. |
| `QuasarOperationLoader` | Named long-operation panel with `Title`, `Message` and `Percent`. It shows elapsed time, never invents a percentage, and adds a note after 30 seconds. |

## Form controls in this slice

| Control | What it does |
| --- | --- |
| `QuasarTextField` | Native text input or textarea with `Multiline`, `Lines`, `MaxLength`, counters, `AutoGrow`, `Immediate`, `StartIcon`, `EndIcon`, `Clearable`, `OnBlur` and `OnKeyDown`. |
| `QuasarNumberField` | Number input with culture, `Min`, `Max`, `Step` and `Format`. |
| `QuasarSelect` | Native select with `Items` or child `QuasarSelectItem` options, groups, `Clearable` and `EmptyText`. |
| `QuasarCheckbox` | Checkbox with `Indeterminate` and `Tone`. |
| `QuasarSwitch` | `role="switch"` toggle with label placement. |
| `QuasarRadioGroup` | Fieldset of radio options. |
| `QuasarForm` | Form with `Model`, `OnSubmit`, a validation summary and `QuasarFormScope`. |
| `QuasarDateOnlyField` / `QuasarTimeOnlyField` | Native `DateOnly` / `TimeOnly` inputs. |
| `QuasarDateField` / `QuasarTimeField` | `DateTime?` / `TimeSpan?` convenience inputs kept for the #477 pages. |

`QuasarOperationLoader` and `QuasarProgress` replace the old
`Quasar.Components.Shared` copies. A plugin built against the old namespace has to be
rebuilt; the new components keep the old `Label`, `Value`, `Indeterminate`, `Title`,
`Message` and `Percent` parameters.

## Button loading

```razor
<QuasarButton Tone="QuasarTone.Primary" Loading="@_saving" OnClick="SaveAsync">Save</QuasarButton>
```

The button draws `quasar-button-spinner`, keeps focus and refuses its own clicks while
`Loading` is set. A disabled or busy submit button is not a gate for the form: the page's
`OnSubmit` still checks the page's own state.

## Tooltip and notice

```razor
<QuasarTooltip Text="Delete this backup" Placement="QuasarPlacement.Bottom">
    <QuasarIconButton Label="Delete" Icon="@QuasarIcons.Delete" OnClick="DeleteAsync" />
</QuasarTooltip>

<QuasarInlineNotice Severity="QuasarSeverity.Warning" OnClose="DismissAsync">
    The server stops before the update starts.
</QuasarInlineNotice>
```

An empty `Text` draws no tooltip at all. `Disabled` hides the tip while the control stays
usable, for a reason that is sometimes empty. A click-only tooltip (`ShowOnClick`) also
works on a touch screen and closes with Escape or a press elsewhere. Around an icon it
takes the tooltip text as the button's accessible name; around a control that has its own
name, that name stays and the text is its description.

## Operation loader

```razor
<QuasarOperationLoader Title="Preparing runtime"
                       Message="@_message"
                       Percent="@_percent" />
```

The bar is indeterminate until `Percent` is a finite number. A percentage outside 0–100 is
clamped. After 30 seconds the panel adds a note that some operations take several minutes.

## Form fields

All fields share the same base: `Value`/`ValueChanged`, `Label`, `Hint`, `ErrorText`,
`Required`, `Disabled`, `ReadOnly`, `Validation`, `ShowMessages`, `OnBlur` and the extra
attributes. `@bind-Value` works as with the #477 fields. A field with `Immediate` commits
after a short pause in typing; Enter commits at once and then calls `OnKeyDown`.

```razor
<QuasarTextField @bind-Value="_name" Label="Name" Required="true" Hint="Shown to players." />
<QuasarNumberField @bind-Value="_slots" Label="Slots" Min="1" Max="64" />
<QuasarCheckbox @bind-Value="_public" Label="Public listing" />
```

`Validation` takes a `QuasarValidator<T>`; `QuasarValidators.From<T>(rule)` wraps a
synchronous rule that returns an error message or `null`:

```razor
<QuasarTextField @bind-Value="_name"
                 Validation="@QuasarValidators.From<string>(name => name.Length < 3 ? "Too short." : null)" />
```

The required marker is a `*`; the field also exposes `aria-required`. The date and time
fields add a screen-reader word for the marker. A validation message appears in the
field's message region and the field is marked invalid. `ShowMessages="false"` hides the
region (the form summary still sees the errors).

## Select options

Both forms work and can be mixed:

```razor
<QuasarSelect @bind-Value="_mode" Label="Mode" Items="@Modes" />

<QuasarSelect @bind-Value="_mode" Label="Mode">
    <QuasarSelectItem Value="Mode.Survival">Survival</QuasarSelectItem>
    <QuasarSelectItem Value="Mode.Creative">Creative</QuasarSelectItem>
</QuasarSelect>
```

A child `QuasarSelectItem` registers its value with the select, so the selected option and
the change event use the same identity as an `Items` entry. `Clearable` adds an empty
choice for a nullable value type; on a non-nullable type the empty choice is not drawn and
a warning is logged. `EmptyText` names it.

## Date and time fields

- `QuasarDateOnlyField` / `QuasarTimeOnlyField` bind `DateOnly?` / `TimeOnly?` and are the
  types for new code.
- `QuasarDateField` / `QuasarTimeField` bind `DateTime?` / `TimeSpan?` and keep the #477
  pages source-compatible. A page that used our old `QuasarDateField`/`QuasarTimeField`
  names for the DateOnly/TimeOnly types must switch to the `*Only` names.

`Min`, `Max` and `StepSeconds` (time fields) clamp or format the value; the date input
uses the invariant `yyyy-MM-dd` representation and the time input uses `HH:mm` (or
`HH:mm:ss` with a sub-minute step).

## Form submission

```razor
<QuasarForm Model="_model" OnSubmit="SaveAsync">
    ...
</QuasarForm>
```

`QuasarForm` validates the fields, focuses the first invalid one, and lists the errors in
its summary. It cascades its `EditContext` to the fields inside it (from `Model`, an
explicit `EditContext`, or a surrounding `EditForm`); `QuasarFormScope` only lets a
container find the forms in its content. `OnSubmit` is raised with no arguments — read the
model from the page field. The form does not replace the page's own checks: a disabled or
busy submit button is not a gate.
