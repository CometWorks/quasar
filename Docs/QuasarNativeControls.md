# Native controls: page-parity set

The native display controls come with `Quasar.Ui.Abstractions`. Add these lines to a component:

```razor
@using Quasar.Ui
@using Quasar.Ui.Components
```

The enums and value types such as `QuasarTone`, `QuasarVariant`, `QuasarSize`,
`QuasarSeverity` and `QuasarPlacement` are in `Quasar.Ui`; the components are in
`Quasar.Ui.Components`. A plugin needs nothing else: the host already loads
`quasar-ui.css` and `quasar-ui.js`.

This first slice replaces the display controls that every dashboard page already uses.
The form, navigation and table controls are still the ones the page migration in #477
shipped; they move to this library in the following slices.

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
