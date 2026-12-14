# Milestone A parity report

Date: 2026-12-10
Branch: `test/ui-parity-verification`
Base: `main` at `28b12990` (includes the A4 merge `e8a81ddb`)

## Purpose

This is the Milestone A verification branch. It adds no product components. It fixes and
checks what the complete suite, the browser and the A4 review found, so the #477 page
migration can run on the native kit.

## A4 verification gaps

| Gap | Result |
| --- | --- |
| F1 Firefox drag | A real mouse drag of a column heading and a row grip now runs in Chromium and Firefox, including the drop path. The synthetic marker check remains for WebKit. |
| F2 Escape in an inline edit | Escape inside a grid row edit inside a dialog ends the edit and leaves the dialog open; the next Escape closes it. |
| F6 narrow colspan | A group row's `colspan` follows the priority-hidden columns at 390 px. |
| F3 zero-delta move | `MoveColumnAsync(name, 0)` completes when the named column is hidden. |
| F10 saved-view writer | Saving a view whose filter text contains an unpaired surrogate completes and writes valid JSON with the filter text. The current .NET writer replaces the surrogate, so the throwing branch itself remains unable to reproduce. |

## Fixes found by the A5 review

- The CSV export file-name guard now prefixes the Windows console aliases `CONIN$`,
  `CONOUT$` and `CLOCK$`, and the superscript forms such as `COM¹` and `LPT²`. The A4 guard
  covered only the ASCII device names.
- A tooltip first seen inside a closed disclosure, hidden tab or closed popover now adopts its
  control and adds its text to the control's description when the ancestor opens. A click
  tooltip no longer leaves the wrapper as a second tab stop.
- The operation loader creates its redraw timer only in an interactive render and checks for
  disposal before dispatching.
- Long error text in a native notice wraps instead of widening the page.
- At 390 px the topbar lets its tunnel status shrink with an ellipsis and hides the user name;
  the action icons stay fixed, so the shell no longer scrolls sideways.
- The chip text keeps its ellipsis rule; the later duplicate rule no longer overrides it.
- Warning summaries say "1 more time" instead of "1 more times".
- Removing a form-level `Validation` rule clears its old error and `IsValid` recovers without
  a field edit. A throwing cancellation callback no longer escapes field disposal.
- `QuasarSubmenu` warns once for a blank label, like the other navigation controls.
- A bool or enum property column with a custom `CellText` gets the text filter box instead of
  a True/False picker that matched nothing.
- The table span synchronizer skips an edit row and ignores nested tables; a reload prunes
  selected rows the new first block no longer holds, and a failed first fetch clears the busy
  state.
- The compare table names record moves earlier/later and uses a record hint; column-move
  hints no longer name an axis. Difference shading is cached by the current `CellText`
  delegate and cleared when data is applied: a rebuilt delegate misses the cache and cannot
  loop, while internal renders reuse a stable delegate's result. A stable delegate is expected
  to be pure for the applied data.
- A failed windowed reload keeps the selection, and a successful retry re-checks it; the table
  drops a picker-written filter when no visible picker offers it and refuses a saved filter a
  picker cannot offer before the first load; a matching `=choice` survives a new picker, a
  text-written filter stays while a visible box can interpret it, a shared key keeps a
  text-written filter while a visible box can interpret it, and a picker on a shared key shows
  the text it cannot offer. The drop is a caught fire-and-forget task; a throwing cancellation
  callback no longer escapes form disposal; a totally edit-only table uses the heading row for
  span synchronization; and a tooltip under a class or inline-style hidden ancestor adopts when
  it appears.
- The route smoke now fails on unexpected asset 404s and non-200 route responses, and ignores
  only the known fixture URLs and the deliberate hosted-prefix integrity fallback.
- The A5 route smoke requires a real page heading and now watches page/asset 5xx and console
  errors, instead of accepting any alert as a rendered page. The UI Plugins and Updates pages
  now draw their heading before their loaded state, so a slow or failed load still names the
  page.
- The F6 check asserts that the Priority 3 column is actually hidden before comparing the
  group-row `colspan`.
- The F10 check parses the saved JSON and asserts the filter text, not only that a write
  happened.
- The dialog browser check closes the dialog through its footer button again after the
  Escape-in-edit case.

## Verification added

- Every static top-level dashboard route is rendered at both prefixes. The check requires the
  page heading, the shell's loaded state and no unexpected page/asset 5xx or console/script
  error. The deliberate hosted-prefix SRI fallback and fixture-only operation responses are
  excluded; the full suite covers those operations. The parameterized cluster detail and
  conversion routes are covered by their page tests, not this browser sweep.
- Post-install setup, Security and Updates are checked at 390, 1440 and 1920 px. Raw semantic
  lists keep the 1.5 rem indent and their markers; `.quasar-list`, `.quasar-stepper` and
  `.quasar-activity` keep their own zero padding; paragraphs and headings keep no global
  margin; the pages do not overflow to the right.
- Screenshots are recorded at those widths when `QUASAR_SHOTS` is set.
- A5 unit checks cover the F3 guard and the F10 save path. The F10 throwing branch remains
  unreachable on the current .NET writer, which replaces the surrogate.

## Results

- Windows xUnit: 3,572 passed, 0 failed, 58 skipped (3,630 total).
- Plugin Playwright: 6/6 on Chromium, Firefox and WebKit at `/` and `/test-panel/`.
- Dashboard Playwright: passed on Chromium and Firefox at both prefixes, including the route
  smoke, base reset at 390/1,440/1,920 px, and the stored screenshots.
- Gate: `gate-a5-worktree-16` reports **0 in-diff findings in the A1-A5 UI slice**, production and
  tests, for the code that becomes the final commit. The one earlier in-diff finding was an empty
  catch in a filter-clear guard (`ERP022` in `gate-a5-commit-4`), replaced by a table-level rule
  that logs. The repository-wide verdict stays FAIL on 18,669 issues (18,655 diagnostics; 232
  pre-existing in the UI prefixes) plus the five language/tool gaps (MagnetarLegacy, Torch, Batch,
  C and Go).

## Remaining differences

- Dialog and toast hosts remain the upstream implementation until B1.
- `QuasarList`, `QuasarDialogFrame`, the old compatibility `QuasarProgress` and
  `QuasarOperationLoader`, `StableRows` and `Eventually.cs` remain upstream files.
- No MudBlazor package or component is used. Historical design documents still describe the
  removal, and the release layout keeps empty `_content/MudBlazor` placeholder paths so older
  installed packages can update.
- Table cells align to the top of a row; the old Mud table centred them. This is deliberate
  and documented.
- `QuasarTableState`'s four-argument constructor is removed and `QuasarTableColumn<T>.Table` is
  a cascading parameter of `QuasarTableBase<T>`. `Docs/QuasarPluginSystem.md` documents both.
- The date/time convenience components bind `DateTime?`/`TimeSpan?`; the older same-named
  components are now `QuasarDateOnlyField`/`QuasarTimeOnlyField` (`DateOnly`/`TimeOnly`).

## Evidence

Evidence is recorded outside the repository in
`C:\Development\Development\Public\quasar-notes\work-2026-12-10\`:

- `a5-wt20-full.log`: full Windows suite, 3,572 passed / 0 failed / 58 skipped.
- `a5-wt20-plugin.log`: plugin Playwright 6/6 on Chromium, Firefox and WebKit at both prefixes.
- `a5-wt20-dashboard.log` and `wt20-shots/`: dashboard route smoke and base reset at 390/1,440/1,920 px.
- `gate-a5-commit-4/`, `gate-a5-commit-5/` and `gate-a5-worktree-16/`: gate records and tools
  reports; the last one covers the final code and tests.

The handbook record names the branch's base commit; re-record it when the branch merges.
