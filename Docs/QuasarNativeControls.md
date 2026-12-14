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

These slices replace the display, form, navigation and table controls every dashboard page
uses. The whole page-parity set now comes from this library.

## Rules every control follows

- **One name for one idea.** `Label` names a control, `Text` is its text, `Tone` is its
  colour, `Variant` is its surface, `Size` is its scale, and `Disabled` turns it off.
- **Keyboard and screen readers work without setup.** Every control sets its role, name and
  state, and keeps its own focus behaviour.
- **Mistakes are reported, not fatal.** A bad parameter value or bad data is written to the
  host's log and the control carries on with a safe fallback. Data from the page is cleaned
  and shortened before it is logged.
- **Extra attributes are drawn on the control's main element.** The control's own class,
  state, `role`, `aria-*` and `data-quasar-*` win over an extra with the same name. The
  exception is a `QuasarListItem` link: an enabled link forwards `role` (so a menu row can say
  `menuitem`) but not `aria-disabled`, which would contradict a link that still follows its
  address; a disabled link keeps a caller `role` (default `link`) and always draws its own
  `aria-disabled="true"`. The enabled `QuasarButton` and `QuasarIconButton` links and their enabled
  button branches also drop a caller's `aria-disabled`; they forward other extras. Use `Disabled` for
  the state. Use
  `Class` and `Style` where the control has them. Names and values are trusted from the
  caller; a name must be a compile-time literal, never built from page or plugin data.
  Event handler names (`on*`), Blazor `__internal_*` directives, empty or malformed names, form
  submission overrides (`form`, `formaction`, `formmethod`, `formtarget`, `formenctype`,
  `formnovalidate`), `srcdoc`, `ping`, `attributionsrc` and `xlink:href` are dropped.
- **Links are checked.** `QuasarButton`, `QuasarIconButton` and `QuasarListItem` follow only relative,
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

## Navigation and popups

`QuasarDisclosure` and its `QuasarAccordion` group provide summary/content disclosures with
`Open`/`OpenChanged`; `QuasarListItem` is the link/button row with an icon tone and a
description. `QuasarMenu`, `QuasarMenuItem`, `QuasarSubmenu` and `QuasarContextMenu` cover
button menus, submenus and right-click regions, with placement, a height cap that fits the
window, lazy items and type-ahead. `QuasarPopover` is the anchored panel for custom content.
`QuasarTabs` accepts either a `Tabs` list of `QuasarTabItem` or declared `QuasarTabPanel`
children, and supports `ActiveTab`/`ActiveTabChanged` and `ActiveIndex`/`ActiveIndexChanged`
over the same state, keyboard wrapping, closing, keep-alive panels and the
`GuardDirty`/`OnTabChanging` unsaved-changes guard. The navigation assets ship in
`quasar-ui.css` and `quasar-ui.js`; the remaining navigation extras (breadcrumbs, pagination,
stepper, tree and carousel) are later slices.

A few behaviours come with these controls as the kit draws them:

- A disclosure opens and closes through `quasar-ui.js`: the script cancels the browser's
  own toggle for a click on the summary and raises `quasardisclosuretoggle`, which the
  component handles. A page that shows disclosures loads the script, and a bUnit test raises
  `onquasardisclosuretoggle` on the summary instead of clicking it.
- A menu passes its popover id to its items through the cascade named
  `QuasarMenuPopoverId`. A component that sets a menu item's `PopoverId` through an unnamed
  string cascade does not reach it.
- The open state a menu or popover shows comes from the browser through a JS-invokable
  callback, so a script on the same page can report it open or closed. `quasar-ui.js` installs
  its listeners once: including the script a second time is a no-op, so a page or plugin shell
  cannot double-toggle a disclosure or a menu. A disabled
  `QuasarPopover` stays closed while `quasar-ui.js` is loaded: `Open` does not open it,
  turning `Disabled` on closes an open panel, a report that opens it is closed again and not
  passed on, and the page script refuses `showPopover()` for a panel whose trigger is
  disabled (this holds for any menu or popover with a disabled trigger, such as a disabled
  `QuasarSubmenu`). When `Open` asks for a panel that stays closed, or a panel is closed
  because it was disabled, `OpenChanged` is raised with `false`, so a bound page follows.
  Without the script the panel is hidden by its markup while disabled; re-enabling clears that hidden
  state and a panel the browser still holds open may show again, because the component cannot close it.
  A code-driven open is reported closed and a warning is written. `QuasarMenu` has no disabled state of its own: a
  `disabled` attribute on the trigger disables only the trigger, so disable the items too when
  the menu is unavailable.
- A menu returns focus to its trigger when it closes; a context menu returns it to the
  element that opened it. A menu's first item takes focus when it opens.
- When no tab is active, the first enabled tab is shown. If every tab is disabled, the first tab is shown
  and is the focus stop, so the tab bar stays reachable. A page can still name a disabled tab explicitly with
  `ActiveTab` or `ActiveIndex`. `Disabled` is a UI state, not an authorization boundary: a disabled tab
  that is the shown fallback still draws its panel, so give the content its own guard when it must not
  exist while the tab is unavailable. With `GuardDirty` or `OnTabChanging` tracking the forms, a dirty form in
  the fallback panel stops the automatic yield; a page `ActiveTab`/`ActiveIndex` change, a user choice, or a
  guard that could not ask can still leave it.
- Extra attribute values, including `style` and `Class`, are trusted markup on every
  navigation control; do not pass server or plugin data. `MaxHeight` is the sanitized data
  slot for a menu's height, not a style escape. A caller's normal style declaration is placed
  before the control's anchor, so the anchor wins; an `!important` declaration or a CSS comment
  in the trusted style can still override it.
- `GuardDirty` needs `AddQuasarUi()` and a non-blank `GuardTitle`; otherwise it stays off and
  writes a warning. Closing a tab is not checked by `GuardDirty`; ask the question in
  `OnClose` when a closing tab can have unsaved changes.
- Disabled and hidden states are UI only. The server operation behind a control keeps its
  own permission check; do not use `Disabled` as the only authorization.
- The tab bar's script keeps no key from other listeners: a key typed on a tab reaches a
  handler on an element around the tabs, a shortcut script and the dialog's Escape as it
  would anywhere else. The bar acts only on the arrow keys along its direction (up and
  down when it is vertical), Home, End and, with `OnClose`, Delete, without Ctrl, Alt or
  Meta. Any other key still reaches the component, which does not draw the tabs again for it.

## Tables

The table family is `QuasarTable`, `QuasarDataGrid` and `QuasarCompareTable`. They share one
engine, so a parameter learned on one applies to the others where it makes sense. Every
feature is off until it is set, except moving columns in a data grid, which is on until
`Reorderable="false"`.

| Component | Use it for |
| --- | --- |
| `QuasarTable` | Rows with sorting, filters, paging and selection. The simple table. |
| `QuasarDataGrid` | A table people work in: totals, grouping, editing, moving and resizing, saved views. |
| `QuasarCompareTable` | Records side by side, with the fields running down. A grid turned on its side. |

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

`QuasarTable` learns `T` from its `T` attribute and passes it to the columns, so
`<QuasarTableColumn Title="Name" />` needs no `T` of its own. A column with a `Property` takes
its title (a `Display` attribute, or the property name in words), its key, its cell text,
sorting, filtering and export from the property. Set `Title`, `CellText`, `CellTemplate`,
`SortBy` or `FilterBy` to change any one of them. A `Format` the value's type cannot use
shows the plain value and does not throw. A null parent shows an empty cell.

A custom heading and extra heading class are set on the column itself:

```razor
<QuasarTableColumn T="Server" Title="Select" Class="narrow">
    <ChildContent><input type="checkbox" aria-label="Select all" /></ChildContent>
</QuasarTableColumn>
```

`Title` still names the column for sorting and the accessible name. The older way of writing
cells still works: give the table a `RowTemplate` and use `QuasarTableCell` with a `Label`.

### What every table has

- `ShowPager="false"` draws every in-memory row and no pager; a `LoadData` table still asks for one
  page. Leave it on for a paged table; the pager is hidden by itself when it would offer nothing.
- `InitialSortKey` and `InitialSortDescending` set the first sort before the columns register.
  `SortedItems` is the rows after the filters and the sort, across pages. For a windowed grid
  with `LoadData`, it lists the blocks currently loaded, in item order.
- `OnRowClick` raises when a click was meant for the row rather than a control in it.
  `OnRowMouseClick` raises a raw click on the row with the row, its index on the page and the
  mouse details, which a page uses for Ctrl/Shift multi-selection. Unlike `OnRowClick`, it does
  not filter controls inside the row, so a page that uses it and also puts buttons in its rows
  keeps the page's own `@onclick:stopPropagation` on those controls. A click that starts in a
  link, button, field, label, summary, popover or dialog, or that ends a text selection, is not
  a row click for `OnRowClick`. The page script `quasar-ui.js` raises the row-click event; a
  bUnit test raises `TriggerEvent("onquasarrowclick", EventArgs.Empty)` on the row instead of
  calling `Click()`.
- `RowClass` is `Func<T, int, string?>`: the row and its index on the current page, then the
  extra classes. `RowAttributes` adds checked `data-*`, `title` and other row attributes.
  The table's own classes are `quasar-table-row`, `quasar-table-row-clickable` (when either
  row click callback is set), `is-selected` and `is-expanded`. Row and cell attributes are
  for data and accessible labels; script and style names are removed, but structural names
  such as `id`, `colspan` and `hidden` are the page's own, so do not build them from
  untrusted data.
- `RowKey` keeps a row's focus, typed text and selection when rows move. Give it a unique,
  stable value whenever rows can change. Without it rows are matched by position for drawing
  and by the row object's own equality for selection: two equal records (for example two
  identical values of a record type) are selected together, so give them a `RowKey`.
- `Caption` is a visible title and the table's name; `Label` is an accessible name for a
  table without a caption. The pager takes the same name.
- A selected row that is no longer shown is deselected quietly, and `SelectedItemsChanged`
  reports the smaller selection. `KeepHiddenSelection` keeps rows on other pages and rows a
  filter hides. With `LoadData`, set `RowKey`.
- `Pin="QuasarColumnPin.Start"` or `End` keeps a column in view while the table scrolls
  sideways, one at each side. `Priority="2"` hides a column below 700 px and `Priority="3"`
  below 1,000 px. A column with an active filter stays visible below its breakpoint, so the
  filter box can be seen and cleared. They need columns that draw their own cells and do not
  apply with a `RowTemplate` or in a compare table.
- Screen readers hear a short message after a sort, page, filter or selection change; each
  message has a label parameter (`SortAnnouncement`, `SortChainAnnouncement`,
  `PageAnnouncement`, `FilterAnnouncement`, `SelectionAnnouncement`). With more than one sort
  column, the chain announcement names every column and direction. The filter, resize, column
  menu, loading, error, copy and header texts are string parameters with English defaults. The
  old rows stay on screen, dimmed, while a reload runs.
- A filter box takes plain text or `=exact`, `!leave out`, `>10`, `<=5`. Set `ShowFilters`
  for every column with a `Property` or a `FilterBy`; a yes/no or enum property gets a list
  of values. The box and the CSV export match the text the cell shows unless `FilterBy` is
  set. Filter text is limited to 200 characters and goes away with its column, unless another
  visible box can interpret it: a text box, or a picker that offers the value. A column that
  takes over a key with the other kind of control (a picker replaced by a text box, or the
  reverse, through an `@if` or a new `@key`) keeps a value a picker wrote only while a visible
  picker offers it; a value a text box wrote stays while a visible box can interpret it. A
  filter a picker cannot offer goes as well, including one from a saved view, before the first
  load is sent. A key that two visible filter boxes share keeps a text-written filter as long as
  one of them can interpret it; a picker-written filter needs a visible picker that offers it. A
  picker on such a key shows the text it cannot offer as an option
  (`SharedFilterLabel`, `{0} (text)` by default), so a filter another box wrote can be seen and
  cleared, though the option does not keep it. With `LoadData`,
  treat the filter text as untrusted: parameterize it in your query and re-check permissions on
  the server.
- `QuasarTableColumnGroup Title="Network"` puts a heading across some columns and gives a
  column with no property a distinct key ("Network > In"). Columns in different groups with
  the same title are separate columns.
- `OnLoadError` receives the exception when `LoadData` fails.

### Live data and server paging

The table applies the chosen sort and filters again when the page passes changed rows. A
render that changes none of the values keeps the last result. For `LoadData`, call
`ReloadAsync()` when data changes; the page and sort are kept. `LoadData` receives a
`QuasarTableState` (one-based page, page size, sort key, direction, filters and tie-breakers)
and returns `QuasarTableData<T>` with its rows and total. `Items` and `LoadData` cannot both
be set.

### What a data grid adds

```razor
<QuasarDataGrid T="Server" Items="servers" RowKey="s => s.Id" StateKey="servers"
                ExportCsv="true" RowReorder="true" OnRowReorder="m => m.Apply(servers)">
    <HeaderContent>
        <QuasarTableColumn T="Server" Property="s => s.Name" />
        <QuasarTableColumn T="Server" Property="s => s.Players" Format="N0" Aggregate="QuasarAggregate.Sum" />
    </HeaderContent>
</QuasarDataGrid>
```

- `Aggregate` draws a footer total (Sum, Average, Count, Min or Max) over every row that
  passes the filters. It needs in-memory `Items` and columns that draw their own cells.
- `GroupBy` puts rows with the same text under a heading. Shift-click a heading for a second
  sort key, again to reverse it, and once more to drop it.
- `EditTemplate` and `EditedItem` (or `BeginEditAsync`) edit a row in place; Escape ends it.
- `Resizable` lets the user drag a heading edge or use the arrow keys. `Reorderable` moves
  columns with the grip, the column menu or Alt plus an arrow. `Reorderable="false"` turns
  the moves off.
- `RowReorder` draws a grip and two move buttons. The grid does not change your list: it
  raises `OnRowReorder`, and `m.Apply(list)` applies the move. The controls are disabled
  with a reason while a sort, filter or grouping is active.
- `Virtualize` draws only the rows in view. Set `Height`; `RowHeight` is the first guess.
  With `LoadData`, the grid asks for blocks of rows as they scroll and draws placeholders
  until they arrive. A failed block shows one retry button and the rest keeps working. A
  server total above 200,000 items is capped at 200,000.
- `HighlightChanges` flashes a changed cell; it needs `RowKey` and columns that draw their
  own cells. Reduced-motion users get a steady outline instead.
- `CopyRows` copies selected rows (or every filtered row when none is selected) as
  tab-separated text. `ExportCsv` saves the filtered and sorted rows as CSV. Both guard
  cells that a spreadsheet could run as a formula.
- `CellNavigation` makes the grid one tab stop; the arrow keys, Home, End, PageUp and
  PageDown move between cells, Enter enters a control, and Escape comes back out.
- `StateKey` remembers the sort, hidden columns, column order and page size in the browser.
  `RememberFilters="true"` also stores filter text, in plain text, so it is off by default.
  Use a stable key that is configuration, not data: do not derive it from a URL or another
  untrusted input. Everyone who uses the browser shares what is stored.

### Comparing records side by side

```razor
<QuasarCompareTable T="Server" Items="servers" RowKey="s => s.Id" RowLabel="s => s.Name"
                    HighlightDifferences="true">
    <HeaderContent>
        <QuasarTableColumn T="Server" Property="s => s.Version" />
        <QuasarTableColumn T="Server" Property="s => s.Players" Format="N0" />
    </HeaderContent>
</QuasarCompareTable>
```

A compare table takes the same columns and most of the grid parameters. Each record is a
column headed by `RowLabel`, each field is a row, and `HighlightDifferences` marks values
that are not the same for every record. `Virtualize` windows the record columns and needs
`Items`. `RowTemplate`, `DetailTemplate`, `EditTemplate`, `FooterContent`, `OnRowClick`,
`OnRowMouseClick`, `Resizable`, `Pin`, `Priority`, `StateKey`, `MoveRowUpLabel`,
`MoveRowDownLabel`, `MoveHeaderLabel` and `RowMoveHint` have no meaning sideways; setting one
writes a warning to the host's log and the page keeps working. Use `RecordMoveEarlierLabel`, `RecordMoveLaterLabel`
and `RecordMoveHint` for the record moves. `CellText` is expected to be pure for the applied data: when the state it captures changes, pass a new delegate or reload the table so the difference shading matches the new values.

### Tables in a plugin

The table family and its helpers ship in `Quasar.Ui.Abstractions.dll`. The host loads
`quasar-ui.css` and `quasar-ui.js`; the script adds row-click isolation, cell navigation,
column resizing, column moves, windowing and saved views. Without the script the table still
renders and sorts in memory; the browser-only features do nothing. A plugin that uses a table
in its own shell must load both files, as the host does. A plugin that calls
`quasarUi.downloadText` directly must sanitize its file name as the library export does.
