using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using static Quasar.Ui.Components.QuasarTableParts;

namespace Quasar.Ui.Components;

/// <summary>
/// The rich table: everything <see cref="QuasarTable{T}"/> does, plus the features that a data-heavy page wants. It
/// groups rows, shows a footer, edits a row in place, sorts by several columns, lets the user resize and move columns and
/// move rows, draws only the rows in view, exports to a spreadsheet file and remembers the user's view. Each of these is
/// off until you set its parameter, except moving columns, which is on until <see cref="Reorderable"/> is false. A
/// feature that is off adds no element, handler or component.
/// </summary>
/// <typeparam name="T">Row type.</typeparam>
[CascadingTypeParameter(nameof(T))]
public class QuasarDataGrid<T> : QuasarTable<T>
{
    /// <summary>
    /// Lets the user change the order of the columns, from the column menu or with Alt and the left or right
    /// arrow key on a heading. It works for columns that give their own cell with
    /// <see cref="QuasarTableColumn{T}.CellTemplate"/> or <see cref="QuasarTableColumn{T}.CellText"/>, because
    /// then the table draws the cells and can put them in any order. It has no effect on a table that uses a
    /// <see cref="QuasarTableBase{T}.RowTemplate"/>, which writes the cells itself. Defaults to true.
    /// </summary>
    [Parameter] public bool Reorderable { get; set; } = true;
    // (Moving columns is switched off while FooterContent or EditTemplate is set: they list their cells in a fixed order.)

    /// <summary>
    /// Lets the user change the order of the rows: each row gets a grip to drag and two move buttons. The table does
    /// not change your list. It raises <see cref="OnRowReorder"/>, and you apply the move to the list you passed in
    /// <see cref="QuasarTableBase{T}.Items"/> with <see cref="QuasarReorderEventArgs.Apply{T}"/>. It needs <see cref="QuasarTableBase{T}.Items"/> and an
    /// <see cref="OnRowReorder"/> handler, is not available with <see cref="Virtualize"/>, and while a sort, a
    /// filter or <see cref="GroupBy"/> is active the controls stay but are disabled, because the order on screen is then not the
    /// order of the list. Set <see cref="QuasarTableBase{T}.RowKey"/> so a moved row keeps its state.
    /// </summary>
    [Parameter] public bool RowReorder { get; set; }

    /// <summary>
    /// Raised with the old and new position of a row in your list when the user moves it. Positions count
    /// from the first row of the list, not of the page.
    /// </summary>
    [Parameter] public EventCallback<QuasarReorderEventArgs> OnRowReorder { get; set; }

    /// <summary>Name of a move up button. {0} is the row's name from <see cref="QuasarTableBase{T}.RowLabel"/>, or "row".</summary>
    [Parameter] public string MoveRowUpLabel { get; set; } = "Move {0} up";

    /// <summary>Name of a move down button. {0} is the row's name from <see cref="QuasarTableBase{T}.RowLabel"/>, or "row".</summary>
    [Parameter] public string MoveRowDownLabel { get; set; } = "Move {0} down";

    // The move texts with the row's name; a null text (an unchecked resource lookup) falls back to the default.
    internal string MoveUpText(string name) => (MoveRowUpLabel ?? "Move {0} up").Replace("{0}", name, StringComparison.Ordinal);

    internal string MoveDownText(string name) => (MoveRowDownLabel ?? "Move {0} down").Replace("{0}", name, StringComparison.Ordinal);

    /// <summary>Shown on the row controls while a sort, filter or grouping stops rows from being moved.</summary>
    [Parameter] public string RowReorderBlockedLabel { get; set; } = "Clear the sort, filters and grouping to move rows";

    /// <summary>Tooltip of the row's drag grip.</summary>
    [Parameter] public string RowMoveHint { get; set; } = "Drag to move this row, or use the buttons";

    /// <summary>A row shown under the last row, such as a total. Give it one cell for each column.</summary>
    [Parameter] public RenderFragment? FooterContent { get; set; }

    /// <summary>
    /// Puts rows with the same text together under a heading row. The groups are ordered by that
    /// text, and the chosen sort order applies inside each group. It needs <see cref="QuasarTableBase{T}.Items"/>, and
    /// is not shown by a <see cref="Virtualize"/> table.
    /// </summary>
    [Parameter] public Func<T, string>? GroupBy { get; set; }

    /// <summary>
    /// How the row being edited looks, usually the same cells with inputs in them. The row stays in this
    /// form until <see cref="EditedItem"/> changes. Escape ends the edit.
    /// </summary>
    [Parameter] public RenderFragment<T>? EditTemplate { get; set; }

    /// <summary>
    /// The row being edited, or nothing. Set it from an Edit button, or call <see cref="BeginEditAsync"/>. For a row type that
    /// is a struct, the default value means no row.
    /// </summary>
    [Parameter] public T? EditedItem { get; set; }

    /// <summary>Raised when the edited row changes, including when it ends with Escape.</summary>
    [Parameter] public EventCallback<T?> EditedItemChanged { get; set; }

    /// <summary>
    /// Lets the user change column widths by dragging the edge of a heading, or with the left and right
    /// arrow keys on it. Widths last until the page is left.
    /// </summary>
    [Parameter] public bool Resizable { get; set; }

    /// <summary>
    /// Draws only the rows that are in view, so a table of thousands of rows stays quick. Give it a
    /// <see cref="QuasarTableBase{T}.Height"/> so the table scrolls inside its own box. Rows may differ in height: each row is measured once it
    /// has been drawn. With <see cref="QuasarTableBase{T}.Items"/> all the rows are in one list. With <see cref="QuasarTableBase{T}.LoadData"/> the grid asks for
    /// blocks of rows as they come into view (the block is the larger of 50 and <see cref="QuasarTableBase{T}.RowsPerPage"/>; the server gets
    /// it as a page of that size), shows placeholders until they arrive, and keeps the recent ones. There is no pager, and
    /// <see cref="QuasarTableBase{T}.DetailTemplate"/> rows and select-all are not available. A <see cref="QuasarCompareTable{T}"/> windows its
    /// record columns instead of rows and needs <see cref="QuasarTableBase{T}.Items"/>.
    /// </summary>
    [Parameter] public bool Virtualize { get; set; }

    /// <summary>
    /// The height in pixels a row is assumed to have until it has been drawn and measured, when <see cref="Virtualize"/> is on.
    /// The closer it is to the real height, the less the scroll bar moves as rows are measured.
    /// </summary>
    [Parameter] public int RowHeight { get; set; } = 40;

    /// <summary>
    /// The width in pixels a record column is assumed to have until it has been drawn and measured, for a
    /// <see cref="QuasarCompareTable{T}"/> with <see cref="Virtualize"/> on.
    /// </summary>
    [Parameter] public int ColumnWidth { get; set; } = 160;

    /// <summary>
    /// Adds an export button that saves the filtered and sorted rows as a spreadsheet file. It needs
    /// <see cref="QuasarTableBase{T}.Items"/>, and it writes the columns that have a cell text
    /// (a <see cref="QuasarTableColumn{T}.CellText"/> or a property) or a
    /// <see cref="QuasarTableColumn{T}.FilterBy"/> text, in the order they appear.
    /// </summary>
    [Parameter] public bool ExportCsv { get; set; }

    /// <summary>File name offered by the export button.</summary>
    [Parameter] public string ExportFileName { get; set; } = "export.csv";

    /// <summary>Text of the export button.</summary>
    [Parameter] public string ExportLabel { get; set; } = "Export CSV";

    /// <summary>
    /// Remembers the sort order (with Shift-click tie-breakers), hidden columns and column order in this browser under this
    /// name, and restores them the next time the table opens. Filter text is kept only with
    /// <see cref="RememberFilters"/>. Hidden columns are restored only with
    /// <see cref="QuasarTableBase{T}.ColumnChooser"/>, filters only with <see cref="QuasarTableBase{T}.ShowFilters"/>, and the
    /// order only when columns can be moved. The page is not remembered. The view is read after the first draw; a table that
    /// uses <see cref="QuasarTableBase{T}.LoadData"/> waits for it before its first load, so the server is asked once, with the
    /// restored view. Use a different name for each table. Everyone who uses the browser shares what is stored, so include
    /// something that tells people or plugins apart in the name when that matters. Treat the name as configuration, not data:
    /// do not derive it from a URL or another untrusted input. It does nothing in a compare table: the
    /// view is neither stored nor read there, and its first load does not wait.
    /// </summary>
    [Parameter] public string? StateKey { get; set; }

    /// <summary>
    /// Whether <see cref="StateKey"/> also remembers the text typed into the filter boxes. It is off by default,
    /// because filter text is kept in the browser's storage in plain text and can be private, such as player names. Sort
    /// order, hidden columns and column order are remembered without it. A saved filter is restored only when a visible
    /// filter box can show it: a text box, or a picker that offers the value. A filter whose column is hidden is kept
    /// only when another visible column on the same key can show it. The writer is not stored: with a visible text box
    /// it is treated as text, otherwise as a picker value. While it is off, filter text saved earlier (when it was on)
    /// is taken out of storage as soon as the table reads its saved view.
    /// </summary>
    [Parameter] public bool RememberFilters { get; set; }

    /// <summary>
    /// Flashes a cell for a moment when its text changes because the data changed, so a screen full of live values shows what
    /// just moved. People who ask their system for less motion get a steady outline instead. It needs a
    /// <see cref="QuasarTableBase{T}.RowKey"/> and columns that have a <see cref="QuasarTableColumn{T}.Property"/> or
    /// <see cref="QuasarTableColumn{T}.CellText"/>, drawn by the table: with a <see cref="QuasarTableBase{T}.RowTemplate"/> nothing
    /// is highlighted and a warning is written to the host's log.
    /// </summary>
    [Parameter] public bool HighlightChanges { get; set; }


    // A compare table draws its records as columns from one list, so it cannot window records it loads page by page. That is a
    // mistake in the page: the table is drawn without windowing and the log says so, instead of throwing while it draws.
    // Virtualize keeps the value the page gave it; the table follows Windowed.
    internal bool Windowed => Virtualize && !(Sideways && LoadData is not null);

    private void WarnWindowedLoadData()
    {
        if (Virtualize && Sideways && LoadData is not null)
        {
            Warnings.Once("loaddata",
                "Quasar QuasarCompareTable: Virtualize needs Items, because its record columns are all in one list. It is drawn without windowing.");
        }
    }

    /// <summary>
    /// Adds a button that copies the selected rows, or every row that passes the filters when none is selected, as
    /// tab-separated text that pastes into a spreadsheet. The selected rows are all of them that
    /// <see cref="QuasarTableBase{T}.Items"/> still holds, including selected rows a filter hides now; a selected row the page
    /// has taken out of <see cref="QuasarTableBase{T}.Items"/> is not copied (CSV export does not write it either). It needs
    /// <see cref="QuasarTableBase{T}.Items"/>.
    /// </summary>
    [Parameter] public bool CopyRows { get; set; }

    /// <summary>Text of the copy button.</summary>
    [Parameter] public string CopyLabel { get; set; } = "Copy";

    /// <summary>What a screen reader hears after rows are copied. {0} is the number of rows.</summary>
    [Parameter] public string CopiedAnnouncement { get; set; } = "Rows copied: {0}";

    /// <summary>Shown and announced when the browser refuses to copy the rows.</summary>
    [Parameter] public string CopyFailedText { get; set; } = "The rows could not be copied";

    /// <summary>
    /// Lets the keyboard move between cells: Tab reaches the table, then the arrow keys, Home, End, PageUp and PageDown move
    /// from cell to cell, Enter goes into a cell that has a control, and Escape comes back out.
    /// </summary>
    [Parameter] public bool CellNavigation { get; set; }

    /// <summary>
    /// Text of the totals row, for example "Total". It goes under the first shown column when that column has no total of its
    /// own. When that column has a <see cref="QuasarTableColumn{T}.Priority"/> that a narrow screen hides, the label goes under
    /// the most important column before the first total instead, so it stays on screen.
    /// </summary>
    [Parameter] public string TotalLabel { get; set; } = "Total";

    // The column whose footer cell shows TotalLabel: of the shown columns before the first one with a total, the first with
    // the lowest priority class. None when the first shown column has a total of its own. A column the user hid is skipped,
    // and so, when it can be, is one a narrow screen hides, so the label is not hidden with it.
    internal QuasarTableColumnInfo<T>? TotalLabelColumn(List<QuasarTableColumnInfo<T>> ordered, Dictionary<QuasarTableColumnInfo<T>, string> totals)
    {
        QuasarTableColumnInfo<T>? label = null;
        foreach (var column in ordered)
        {
            if (_hiddenView.Contains(column.ViewName))
                continue;

            if (totals.ContainsKey(column))
                break;

            if (label is null || PriorityClassOf(column) < PriorityClassOf(label))
                label = column;
        }

        return label;
    }

    // True when a column asked for a total and the rows are in memory, which is the only case the totals are exact.
    internal bool HasAggregates => Items is not null && LoadData is null && _columns.Exists(column => column.Aggregate != QuasarAggregate.None && column.Value is not null);

    private Dictionary<QuasarTableColumnInfo<T>, string>? _aggregateCache;

    internal override void OnDataApplied() => _aggregateCache = null;

    // One pass over the rows that pass the filters, kept until the rows are taken again.
    internal Dictionary<QuasarTableColumnInfo<T>, string> AggregateTexts() => _aggregateCache ??= ComputeAggregateTexts();

    private Dictionary<QuasarTableColumnInfo<T>, string> ComputeAggregateTexts()
    {
        IEnumerable<T> source = Items ?? [];
        if (_filters.Count > 0)
            source = source.Where(FilterPredicate());

        var rows = source as IReadOnlyList<T> ?? source.ToList();
        var texts = new Dictionary<QuasarTableColumnInfo<T>, string>();
        foreach (var column in _columns)
        {
            if (column.Aggregate != QuasarAggregate.None && column.Value is { } value)
                texts[column] = AggregateText(column, QuasarAggregates.Compute(rows, value, column.Aggregate));
        }

        return texts;
    }

    // A total is not always of the column's own type (an average of whole numbers has a fraction), so a format made for the
    // column, such as D3 or X2, may not fit it. Such a total is shown with the default format and the log says why, instead of
    // the format exception stopping the whole table from drawing.
    private string AggregateText(QuasarTableColumnInfo<T> column, object? total)
    {
        var format = AggregateFormat(column);
        try
        {
            return QuasarMember.Text(total, format);
        }
        catch (FormatException)
        {
            if (Warnings.Claim("aggregate-format", column.Title))
            {
                Warnings.Warning(
                    $"Quasar {Warnings.Category}: the {column.Aggregate} under column '{QuasarWarnings.Clean(column.Title)}' cannot use the Format '{QuasarWarnings.Clean(format)}', so it is shown without it.");
            }

            return QuasarMember.Text(total, column.Aggregate == QuasarAggregate.Average ? "0.##" : null);
        }
    }

    // A count is a number of rows, not a value of the column, so the column's Format (a date pattern, a currency) does not
    // apply to it.
    private static string? AggregateFormat(QuasarTableColumnInfo<T> column) => column.Aggregate switch
    {
        QuasarAggregate.Count => null,
        QuasarAggregate.Average => column.Format ?? "0.##",
        _ => column.Format,
    };

    /// <inheritdoc />
    protected override Task OnInitializedAsync()
    {
        // Said before anything is loaded; Windowed is false for that combination, so it never starts a windowed load.
        WarnWindowedLoadData();
        return base.OnInitializedAsync();
    }

    // The windowing of the last parameter set, to see the page turn Virtualize on or off. Null before the first one.
    private bool? _seenWindowed;

    /// <inheritdoc />
    protected override async Task OnParametersSetAsync()
    {
        WarnWindowedLoadData();

        // A window onto a server keeps its rows in blocks and a paged table keeps them in _items, so turning Virtualize on or
        // off has to load the rows again, from the first page (or block 0). Nothing else would: the size the server is asked
        // for has not changed. The blocks of a window that was turned off are let go.
        var windowingChanged = _seenWindowed is { } seen && seen != Windowed;
        _seenWindowed = Windowed;
        if (windowingChanged && !Windowed)
        {
            _blocks.Clear();
            _fresh.Clear();
            _failedBlocks.Clear();
            _requested.Clear();
            _sortedAll = [];
        }
        else if (windowingChanged && LoadData is not null)
        {
            // The page the paged table showed is not part of the window, and a selection must not find its rows there.
            _items = [];
        }

        // Without a RowKey no cell can be matched to its row, so nothing is highlighted; the log says why.
        if (HighlightChanges && RowKey is null)
        {
            if (Warnings.Claim("rowkey"))
                Warnings.Warning($"Quasar {Warnings.Category}: HighlightChanges needs a RowKey, so it can tell which row a cell belongs to. Nothing is highlighted.");
        }

        // A RowTemplate draws its own cells, so the table has no cell of its own to mark; the log says so.
        if (HighlightChanges && RowTemplate is not null && !Sideways)
        {
            if (Warnings.Claim("highlight-template"))
                Warnings.Warning($"Quasar {Warnings.Category}: HighlightChanges marks cells the table draws, so it does nothing with a RowTemplate. Give the columns a Property or CellText instead.");
        }

        // The base reloads by itself when the page size changed; a second load is not started then.
        var generation = _generation;
        await base.OnParametersSetAsync();
        if (windowingChanged && LoadData is not null && generation == _generation && !IsDisposed)
        {
            _page = 1;
            await LoadAsync();
        }
    }

    // The text each cell showed on the previous render and shows on this one, by row key and column key.
    private Dictionary<(string Row, string Column), string?> _previousText = [];
    private Dictionary<(string Row, string Column), string?> _nextText = [];

    // How long a changed cell stays marked, and which of two classes it wears. The class changes with every new change,
    // so a value that keeps changing keeps flashing: the same class would not restart the animation.
    private const int FlashMilliseconds = 1500;
    private readonly Dictionary<(string Row, string Column), (long Started, bool Odd)> _flash = [];
    private readonly List<(string Row, string Column)> _expiredFlashes = [];

    // The clock comes from the app's services (tests register a fake one), as for the other timed parts of the kit.
    private TimeProvider? _time;

    private TimeProvider Time => _time ??= QuasarServices?.GetService(typeof(TimeProvider)) as TimeProvider ?? TimeProvider.System;

    private bool FlashOver(long started) => Time.GetElapsedTime(started).TotalMilliseconds >= FlashMilliseconds;

    // Draws the table again when the oldest flash is over. The class is only dropped by a render, and a steady outline (for
    // people who ask for less motion) would otherwise stay until something else drew the table. Its time comes from the
    // app's TimeProvider, like the flash itself.
    private ITimer? _flashTimer;

    private void ScheduleFlashEnd()
    {
        if (!HighlightChanges || _flash.Count == 0)
        {
            _flash.Clear();
            _flashTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        var remaining = TimeSpan.MaxValue;
        foreach (var (started, _) in _flash.Values)
        {
            var left = TimeSpan.FromMilliseconds(FlashMilliseconds) - Time.GetElapsedTime(started);
            if (left < remaining)
                remaining = left;
        }

        // A flash that is already over (it ended while the table drew) is drawn away at once.
        if (remaining < TimeSpan.Zero)
            remaining = TimeSpan.Zero;

        if (_flashTimer is null)
        {
            _flashTimer = Time.CreateTimer(static state => ((QuasarDataGrid<T>)state!).OnFlashEnded(), this, remaining, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _flashTimer.Change(remaining, Timeout.InfiniteTimeSpan);
        }
    }

    // On the timer's thread: the render runs on the renderer's.
    private void OnFlashEnded() => _ = InvokeAsync(() =>
    {
        if (!IsDisposed)
            StateHasChanged();
    });

    internal void BeginRender()
    {
        _retryShown.Clear();

        if (!HighlightChanges)
            return;

        // The two dictionaries trade places, and the one that is now to be filled is emptied, so a render allocates none.
        (_previousText, _nextText) = (_nextText, _previousText);
        _nextText.Clear();

        _expiredFlashes.Clear();
        foreach (var (key, flash) in _flash)
        {
            if (FlashOver(flash.Started))
                _expiredFlashes.Add(key);
        }

        foreach (var expired in _expiredFlashes)
            _flash.Remove(expired);
    }

    internal string? ChangedClass(T item, QuasarTableColumnInfo<T> column) =>
        HighlightChanges && RowKey is { } rowKey && column.Text is not null ? ChangedClass(item, rowKey(item), column) : null;

    // The same, for a row key the caller already has (a compare table draws one row's key in every field).
    internal string? ChangedClass(T item, string? rowKey, QuasarTableColumnInfo<T> column)
    {
        if (!HighlightChanges || RowKey is null || column.Text is not { } text)
            return null;

        var key = (rowKey ?? string.Empty, column.Key);
        var shown = text(item);
        _nextText[key] = shown;

        if (_previousText.TryGetValue(key, out var before) && !string.Equals(before, shown, StringComparison.Ordinal))
        {
            var odd = !(_flash.TryGetValue(key, out var last) && last.Odd);
            _flash[key] = (Time.GetTimestamp(), odd);
            return odd ? "quasar-table-changed" : "quasar-table-changed-b";
        }

        if (!_flash.TryGetValue(key, out var active) || FlashOver(active.Started))
            return null;

        return active.Odd ? "quasar-table-changed" : "quasar-table-changed-b";
    }

    internal bool CanCopy => CopyRows && LoadData is null && Items is not null;

    // What the last copy did, drawn next to the Copy button until the next copy so a sighted user sees it too. The screen
    // reader hears the same words through the table's status region.
    internal string? CopyStatus { get; private set; }

    private void SayCopy(string? format, string fallback, params string?[] values)
    {
        CopyStatus = QuasarText.Fill(format, fallback, values);
        Announce(format, fallback, values);
    }

    internal async Task CopyAsync()
    {
        // An earlier handler id can arrive after the page turned copying off.
        if (!CanCopy)
            return;

        var columns = OrderedColumns()
            .Where(column => (column.Text ?? column.FilterBy) is not null && !_hidden.Contains(column.ViewName))
            .ToList();
        // A selection left over from before selection was turned off is not one the user can see.
        var rows = SelectionMode != QuasarTableSelectionMode.None && _selected.Count > 0 ? SelectedRows() : AllRows();

        var text = new System.Text.StringBuilder();
        text.AppendJoin('\t', columns.Select(column => QuasarCsv.TsvCell(column.Title))).Append('\n');
        foreach (var row in rows)
            text.AppendJoin('\t', columns.Select(column => QuasarCsv.TsvCell((column.Text ?? column.FilterBy)!(row)))).Append('\n');

        try
        {
            if (await Js.InvokeAsync<bool>("quasarUi.copyText", CancellationToken.None, text.ToString()))
                SayCopy(CopiedAnnouncement, "Rows copied: {0}", rows.Count.ToString(System.Globalization.CultureInfo.CurrentCulture));
            else
                SayCopy(null, CopyFailedText);
        }
        catch (JSException)
        {
            // The browser refused the copy: the user is told, as when it answers false.
            SayCopy(null, CopyFailedText);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSDisconnectedException or OperationCanceledException)
        {
            // Without a browser there is no clipboard to copy to.
        }
    }

    // Every selected row that Items still holds, in the chosen order and as the objects Items holds now; the ones a filter
    // hides too, as they were selected. A selected row Items no longer holds is not copied, as export does not write it: the
    // table does not show it, and what the page took out of the list must not come back through the clipboard.
    private List<T> SelectedRows() => Ordered((Items ?? []).Where(IsSelected)).ToList();

    // ---- The window: which rows (or, sideways, which record columns) are drawn ----

    // Records per block asked of the server.
    internal int BlockSize => Math.Max(50, EffectivePageSize);

    internal QuasarWindowState Window { get; } = new();

    internal string WindowId { get; } = "quasar-window-" + Guid.NewGuid().ToString("n");

    private readonly Dictionary<int, IReadOnlyList<T>> _blocks = [];

    internal override IEnumerable<T> ShownRows() =>
        LoadData is not null && Virtualized ? _blocks.Values.SelectMany(static block => block) : _items;

    // A windowed server grid keeps its rows in blocks, not in _items. SortedItems then lists the blocks it holds, in item order,
    // so the documented "the rows the loader returned" answers with the rows the grid holds instead of an empty list.
    private void RefreshWindowSortedItems()
    {
        if (LoadData is null || !Virtualized)
            return;

        var list = new List<T>();
        foreach (var block in _blocks.OrderBy(static pair => pair.Key))
            list.AddRange(block.Value);

        _sortedAll = list;
    }

    // A server-windowed grid keeps its rows in loaded blocks, not in _items.
    internal override bool TryLoadedRow(object key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T row)
    {
        if (LoadData is not null && Virtualized)
        {
            foreach (var block in _blocks.Values)
            {
                foreach (var item in block)
                {
                    if (Equals(SelectionKeyOf(item), key))
                    {
                        row = item;
                        return true;
                    }
                }
            }
        }

        row = default;
        return false;
    }
    private readonly HashSet<int> _requested = [];

    // Blocks that arrived in this generation (a reload keeps the old rows until these replace them), and blocks that failed.
    private readonly HashSet<int> _fresh = [];
    private readonly HashSet<int> _failedBlocks = [];

    /// <summary>Text of the button on rows whose block of rows could not be loaded.</summary>
    [Parameter] public string RetryLabel { get; set; } = "Could not load these rows. Try again";

    internal bool IsBlockFailed(int index) => _failedBlocks.Contains(index / BlockSize);

    // One retry control per failed block in a render: the first placeholder of the block draws it, the others stay hidden.
    private readonly HashSet<int> _retryShown = [];

    internal bool ShowBlockRetry(int index)
    {
        if (!IsBlockFailed(index))
            return false;

        return _retryShown.Add(index / BlockSize);
    }

    internal async Task RetryBlock(int index)
    {
        var block = index / BlockSize;
        _failedBlocks.Remove(block);

        // A first block that failed left the window with no rows to draw, so asking for the blocks in view would ask for none.
        // Ask for the retried block directly; its answer tells the total and gives the window rows again. A successful
        // retry can then prune a selection the server no longer returns.
        if (LoadToken is { } token && !_fresh.Contains(block) && _requested.Add(block)
            && await FetchBlockAsync(block, _generation, token))
        {
            _selectionApplied = false;
            if (PruneHiddenSelection())
                RaisePrunedSelection();
        }

        RequestBlocks();
        StateHasChanged();
    }
    private DotNetObjectReference<QuasarWindowCallback<T>>? _windowReference;

    // Attached: the watcher runs. Attach started: a call was made, so the watcher may run and must be let go.
    private bool _windowAttached;
    private bool _windowAttachStarted;

    // Set when the window dropped its sizes (a new estimate, or a list that shrank), so the next measure reports every
    // drawn item again instead of only the sizes that changed.
    private bool _windowSizesDropped;

    private string WindowAxis => Sideways ? "x" : "y";

    // How many items the window covers: all the rows of the list, or the number the server reported.
    private int WindowCount => Math.Min(LoadData is null ? _items.Count : _totalItems, QuasarWindowState.MaxCount);

    /// <summary>Brings the window up to date with the list. Called at the start of a draw.</summary>
    internal void SyncWindow()
    {
        if (!Windowed)
            return;

        var estimate = Math.Clamp(Sideways ? ColumnWidth : RowHeight, 16, 4000);
        if (Math.Abs(Window.Estimate - estimate) > 0.5)
        {
            Window.Reset(WindowCount, estimate);
            _windowSizesDropped = true;
        }
        else if (Window.Count != WindowCount)
        {
            // A shrink forgets the sizes of the items that left, so a later growth measures them again.
            if (WindowCount < Window.Count)
                _windowSizesDropped = true;
            Window.Resize(WindowCount);
        }
        else if (Window.Last < Window.First && Window.Count > 0)
        {
            Window.Update(Window.ScrollOffset, Window.Viewport, WindowOverscan);
        }
    }

    // The item for a place in the window. Server rows that have not arrived yet have none, and are drawn as placeholders.
    internal bool TryWindowItem(int index, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T item)
    {
        if (LoadData is null)
        {
            if (index >= 0 && index < _items.Count)
            {
                item = _items[index];
                return true;
            }
        }
        else if (_blocks.TryGetValue(index / BlockSize, out var block) && index % BlockSize < block.Count)
        {
            item = block[index % BlockSize];
            return true;
        }

        item = default;
        return false;
    }

    internal Task HandleScrollAsync(double offset, double size)
    {
        return InvokeAsync(() =>
        {
            // A report that was on its way when Virtualize was turned off, or the table removed, changes nothing.
            if (!Windowed || IsDisposed || !Window.Update(offset, size, WindowOverscan))
                return;

            RequestBlocks();
            StateHasChanged();
        });
    }

    // Asks for the blocks the window needs and does not have. Each arrives on its own and asks for a redraw.
    private void RequestBlocks()
    {
        if (LoadData is null || LoadToken is not { } token)
            return;

        var generation = _generation;
        for (var block = Window.First / BlockSize; block <= Window.Last / BlockSize; block++)
        {
            // A few at a time: the rest are asked for as these arrive.
            if (_requested.Count >= MaxBlockRequests)
                break;

            if (!_fresh.Contains(block) && !_failedBlocks.Contains(block) && _requested.Add(block))
                _ = FetchBlockAsync(block, generation, token);
        }
    }

    private async Task<bool> FetchBlockAsync(int block, int generation, CancellationToken token)
    {
        try
        {
            var data = await LoadData!(
                new QuasarTableState(
                    block + 1,
                    BlockSize,
                    _sortKey,
                    _descending,
                    _filters.Count == 0 ? null : new Dictionary<string, string>(_filters, StringComparer.Ordinal),
                    _thenBy.Count == 0 ? null : [.. _thenBy.Select(entry => new QuasarSortKey(entry.Key, entry.Descending))]),
                token);

            var applied = false;
            await InvokeAsync(() =>
            {
                if (generation != _generation)
                    return;

                _blocks[block] = RowsOf(data);
                _fresh.Add(block);
                _failedBlocks.Remove(block);
                _totalItems = Math.Max(0, data.TotalItems);
                // A block that arrives after a failed first load makes the table usable again; the alert must go with it.
                _loadError = null;
                OnDataApplied();
                TrimBlocks(Window.First / BlockSize);
                RefreshWindowSortedItems();
                _requested.Remove(block);
                RequestBlocks();
                StateHasChanged();
                applied = true;
            });
            return applied;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Another sort or filter replaced this request.
            return false;
        }
        catch (Exception ex)
        {
            await InvokeAsync(async () =>
            {
                if (generation != _generation)
                    return;

                // The rows of this block show a retry button. Rows a reload kept from before are dropped, or they would look
                // current and hide the button. Only when nothing at all is known is it an error of the whole table.
                _failedBlocks.Add(block);
                if (_blocks.Remove(block))
                {
                    OnDataApplied();
                    RefreshWindowSortedItems();
                }

                if (_blocks.Count == 0 && _totalItems == 0)
                    _loadError = LoadErrorText;

                Warnings.Error($"Quasar {Warnings.Category}: LoadData threw for a block of rows.", ex);
                if (OnLoadError.HasDelegate)
                    await ReportLoadErrorAsync(ex);

                StateHasChanged();
            });
            return false;
        }
        finally
        {
            // A request of an earlier generation must not clear the mark of the same block in the current one.
            if (generation == _generation)
                _requested.Remove(block);
        }
    }

    // Keeps the blocks nearest the one just loaded, so a long scroll does not keep every block in memory.
    private void TrimBlocks(int near)
    {
        const int Keep = 40;
        while (_blocks.Count > Keep)
        {
            var far = _blocks.Keys.MaxBy(block => Math.Abs(block - near));
            _blocks.Remove(far);
            _fresh.Remove(far);
        }
    }

    // The server-side window: a sort or filter starts again with block 0, which also tells the total.
    internal async Task LoadWindowAsync()
    {
        var generation = ++_generation;
        _loadError = null;
        _loadedPageSize = EffectivePageSize;

        // A sort or a filter shows other rows, so the old ones go. A reload shows the same rows again, so they stay until the new ones arrive.
        if (!_keepRows)
        {
            _blocks.Clear();
            _sortedAll = [];
        }

        _keepRows = false;
        _fresh.Clear();
        _failedBlocks.Clear();
        _requested.Clear();

        var token = await StartLoadAsync();
        if (generation != _generation || token.IsCancellationRequested)
            return;

        _loading = true;
        Announce(null, LoadingText);

        _requested.Add(0);
        var loaded = false;
        try
        {
            loaded = await FetchBlockAsync(0, generation, token);
        }
        finally
        {
            if (generation == _generation)
                _loading = false;
        }

        if (generation != _generation)
            return;

        // The new first block was applied. A selected row it no longer holds is gone, also on a reload; selected
        // rows in blocks that were not refetched are still loaded and stay selected. A failed first block does
        // not replace the rows, so the selection survives the retry state. This uses the fetch result, not the
        // block cache, because trimming can remove block 0 after a successful load.
        _selectionApplied = false;
        if (loaded && PruneHiddenSelection())
            RaisePrunedSelection();

        SyncWindow();
        RequestBlocks();
        StateHasChanged();
    }

    // After a draw: start watching the scroll container once, then measure what was drawn. With Virtualize turned off the
    // watcher is let go, so scrolling no longer redraws the table or asks the server for blocks.
    private async Task AfterWindowDrawAsync()
    {
        if (!Windowed)
        {
            if (_windowAttachStarted)
            {
                _windowAttachStarted = false;
                _windowAttached = false;
                await DetachWindowAsync();
            }

            return;
        }

        try
        {
            if (!_windowAttached)
            {
                _windowReference ??= DotNetObjectReference.Create(new QuasarWindowCallback<T>(this));

                // Marked before the call, so a dispose that arrives while the call is in flight still lets the watcher go.
                _windowAttachStarted = true;
                await Js.InvokeVoidAsync("quasarUi.windows.attach", CancellationToken.None, WindowId, WindowAxis, _windowReference);

                // Only an attach that ran counts: if it threw, the next draw tries again.
                _windowAttached = true;
            }

            var flat = await Js.InvokeAsync<double[]>("quasarUi.windows.measure", CancellationToken.None, WindowId, WindowAxis, !_windowSizesDropped);
            _windowSizesDropped = false;
            if (flat is null || flat.Length < 2)
                return;

            // The script keeps the first item in view where it is while the table draws other items, so this only records the sizes.
            var changed = false;
            for (var pair = 0; pair + 1 < flat.Length; pair += 2)
                changed |= Window.SetSize((int)flat[pair], flat[pair + 1]);

            if (!changed)
                return;

            // The sizes may have changed how many items fit, and a window onto a server may now need other blocks.
            if (Window.Update(Window.ScrollOffset, Window.Viewport, WindowOverscan))
                RequestBlocks();

            StateHasChanged();
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
        {
            // Without a browser nothing scrolls, and the first rows stay drawn.
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_windowAttachStarted)
            {
                _windowAttachStarted = false;
                _windowAttached = false;
                _ = DetachWindowAsync();
            }

            _windowReference?.Dispose();
            _flashTimer?.Dispose();
            _flashTimer = null;
        }

        base.Dispose(disposing);
    }

    // Dispose cannot wait for the browser. The call is awaited here so that a failure is seen and dropped, not left
    // unobserved; the same way another windowed list lets its watcher go.
    private async Task DetachWindowAsync()
    {
        try
        {
            await Js.InvokeVoidAsync("quasarUi.windows.detach", CancellationToken.None, WindowId);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
        {
            // The page is already gone.
        }
    }

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await base.OnAfterRenderAsync(firstRender);

        // The grid can be removed while the base call waits for the browser: after that nothing it starts can be used or
        // released any more.
        if (IsDisposed)
            return;

        if (HighlightChanges || _flash.Count > 0)
            ScheduleFlashEnd();

        await AfterWindowDrawAsync();

        if (firstRender && UsesStateKey)
            await RestoreStateAsync();

        if (_focusRowButton is { } rowButton)
        {
            // The moved row is a new element, so focus goes to the same button on it, or to the other one at an end.
            _focusRowButton = null;
            var atEnd = rowButton.Direction == RowUp ? rowButton.Position == 0 : rowButton.Position >= _totalItems - 1;
            var direction = rowButton.Direction;
            if (atEnd)
                direction = rowButton.Direction == RowUp ? RowDown : RowUp;
            try
            {
                await Js.InvokeVoidAsync("quasarUi.focus", CancellationToken.None, RowButtonId(rowButton.Position, direction));
            }
            catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
            {
                // Focus is a courtesy; the row has already moved.
            }
        }
    }

    internal readonly string _rowReorderId = "quasar-table-rows-" + Guid.NewGuid().ToString("n");
    internal (int Position, string Direction)? _focusRowButton;

    // Whether the row controls are drawn at all, and whether they work right now.
    internal bool RowReorderShown => RowReorder && Items is not null && LoadData is null && !Windowed && OnRowReorder.HasDelegate;

    internal bool CanMoveRows => RowReorderShown && _sortKey is null && _filters.Count == 0 && GroupBy is null;

    // The first row of the page in the whole list. Without a pager every row is on the one page, even if the table was on a
    // later page before the page set ShowPager to false.
    private int PageOffset => ShowPager ? (_page - 1) * EffectivePageSize : 0;

    // The row's place in the whole list, not just on this page.
    internal int RowPosition(int index) => PageOffset + index;

    internal string RowButtonId(int position, string direction) => $"{_rowReorderId}-{direction}-{position.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    // A row with a usable key (the text KeyOf gave) keeps one start and one drop handler while it is drawn, and they find the row by
    // its key when the event comes. A row without one (no RowKey, or a key that is missing or given twice) gets handlers that hold
    // its place. The end of a drag does not depend on the row, so one handler serves every row.
    internal EventCallback<DragEventArgs> RowDragStartHandler(int index, T item, object? key = null)
    {
        if (!CanMoveRows)
            return default;

        if (key is string text)
        {
            var handlers = HandlersFor(text);
            return handlers.DragStart ??= EventCallback.Factory.Create<DragEventArgs>(this, () => BeginRowDrag(text));
        }

        return EventCallback.Factory.Create<DragEventArgs>(this, () =>
        {
            _dragRow = RowPosition(index);
            _dragItem = item;
        });
    }

    private void BeginRowDrag(string key)
    {
        if (!TryCurrentIndex(key, out var local))
            return;

        _dragRow = RowPosition(local);
        _dragItem = _items[local];
    }

    private EventCallback<DragEventArgs>? _dragEndHandler;

    internal EventCallback<DragEventArgs> RowDragEndHandler => CanMoveRows
        ? _dragEndHandler ??= EventCallback.Factory.Create<DragEventArgs>(this, EndDrag)
        : default;

    internal EventCallback<DragEventArgs> RowDropHandler(int index, object? key = null)
    {
        if (!CanMoveRows)
            return default;

        if (key is string text)
        {
            var handlers = HandlersFor(text);
            return handlers.Drop ??= EventCallback.Factory.Create<DragEventArgs>(this, () => DropRowByKeyAsync(text));
        }

        return EventCallback.Factory.Create<DragEventArgs>(this, () => DropRowAsync(RowPosition(index)));
    }

    // A row that is gone by the time of the drop ends the drag and moves nothing.
    private Task DropRowByKeyAsync(string key)
    {
        if (TryCurrentIndex(key, out var local))
            return DropRowAsync(RowPosition(local));

        EndDrag();
        return Task.CompletedTask;
    }

    internal async Task DropRowAsync(int target)
    {
        var from = _dragRow;
        var item = _dragItem;
        EndDrag();
        if (from >= 0 && item is not null)
            await MoveRowAsync(from, target, item, null);
    }

    internal async Task MoveRowAsync(int from, int to, T item, string? direction)
    {
        if (!CanMoveRows || from == to || from < 0 || to < 0 || from >= _totalItems || to >= _totalItems)
            return;

        // The page can change between the press and this call, so act only on the row that was picked.
        var local = from - PageOffset;
        if (local < 0 || local >= _items.Count || !EqualityComparer<T>.Default.Equals(_items[local], item))
            return;

        if (direction is not null)
            _focusRowButton = (to, direction);

        try
        {
            await OnRowReorder.InvokeAsync(new QuasarReorderEventArgs(from, to));
        }
        catch
        {
            // A handler that threw moved nothing, so the next render must not send focus to a row button.
            _focusRowButton = null;
            throw;
        }

        // A move button that takes the row past the edge of the page follows the row to the page it is on now, so focus
        // stays on the row's button instead of falling to the page body. Without a pager every row is on page 1.
        var targetPage = ShowPager ? (to / EffectivePageSize) + 1 : 1;
        var pageChanged = ShowPager && direction is not null && targetPage != _page;
        if (pageChanged)
            _page = targetPage;

        // The page has changed its list by now; show the new order.
        ApplyLocal();

        // Focus follows the row only when the page applied the move: the row is now where it was sent.
        if (_focusRowButton is not null)
        {
            var arrived = to - PageOffset;
            if (arrived < 0 || arrived >= _items.Count || !EqualityComparer<T>.Default.Equals(_items[arrived], item))
                _focusRowButton = null;
        }

        StateHasChanged();
        if (pageChanged)
        {
            var pages = Math.Max(1, (int)Math.Ceiling(_totalItems / (double)EffectivePageSize));
            Announce(PageAnnouncement, "Page {0} of {1}", _page.ToString(System.Globalization.CultureInfo.CurrentCulture), pages.ToString(System.Globalization.CultureInfo.CurrentCulture));
        }
    }

    // True while a row is being edited. A struct row is never null, so for a struct row type the default value means no row.
    private bool HasEditedItem =>
        EditedItem is not null && !(typeof(T).IsValueType && EqualityComparer<T>.Default.Equals(EditedItem, default!));

    // By RowKey when there is one, so a reload that returns new row objects keeps the row in its edit form.
    internal bool IsEditing(T item) =>
        HasEditedItem
        && (RowKey is null
            ? EqualityComparer<T>.Default.Equals(EditedItem, item)
            : Equals(RowKey(EditedItem!), RowKey(item)));

    /// <summary>Puts a row into its edit form.</summary>
    public async Task BeginEditAsync(T item)
    {
        EditedItem = item;
        await EditedItemChanged.InvokeAsync(item);

        // Called from code, nothing else asks the table to draw the edit form.
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>Takes the edited row out of its edit form.</summary>
    public async Task EndEditAsync()
    {
        if (!HasEditedItem)
            return;

        EditedItem = default;
        await EditedItemChanged.InvokeAsync(default);
        await InvokeAsync(StateHasChanged);
    }

    // An empty callback registers no event, so only the row being edited listens for keys.
    internal EventCallback<KeyboardEventArgs> EditKeyHandler(T item) =>
        EditTemplate is not null && IsEditing(item)
            ? EventCallback.Factory.Create<KeyboardEventArgs>(this, args => args.Key == "Escape" ? EndEditAsync() : Task.CompletedTask)
            : default;

    internal bool CanExport => ExportCsv && LoadData is null && Items is not null;

    // Every row that passes the filters, in the chosen order, not just the page on screen.
    internal List<T> AllRows()
    {
        IEnumerable<T> source = Items ?? [];
        if (_filters.Count > 0)
            source = source.Where(FilterPredicate());
        return Ordered(source).ToList();
    }

    internal async Task ExportAsync()
    {
        // An earlier handler id can arrive after the page turned export off.
        if (!CanExport)
            return;

        var columns = OrderedColumns()
            .Where(column => (column.Text ?? column.FilterBy) is not null && !_hidden.Contains(column.ViewName))
            .ToList();
        var text = new System.Text.StringBuilder("\uFEFF");
        text.AppendJoin(',', columns.Select(column => QuasarCsv.Cell(column.Title))).Append("\r\n");
        foreach (var row in AllRows())
            text.AppendJoin(',', columns.Select(column => QuasarCsv.Cell((column.Text ?? column.FilterBy)!(row)))).Append("\r\n");

        try
        {
            await Js.InvokeVoidAsync("quasarUi.downloadText", CancellationToken.None, QuasarCsv.FileName(ExportFileName), text.ToString(), "text/csv;charset=utf-8");
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
        {
            // Without a browser there is nothing to save to.
        }
    }

    internal string StorageKey => "quasar-table:" + StateKey;

    // A compare table has no view to remember (StateKey has no meaning sideways).
    private bool UsesStateKey => !Sideways && !string.IsNullOrWhiteSpace(StateKey);

    // Reads only what it knows and ignores the rest: the stored text is the browser's, not ours.
    internal override bool DeferFirstLoad => LoadData is not null && UsesStateKey;

    internal async Task RestoreStateAsync()
    {
        // With LoadData and a StateKey the first load waited for this, so the server is asked once, with the saved view.
        var deferred = DeferFirstLoad;
        var applied = await ApplyStoredStateAsync();

        // The page may have gone while the browser read the saved view; a gone table loads nothing.
        if (IsDisposed || (!applied && !deferred))
            return;

        if (applied)
            _page = 1;

        await LoadAsync();
        await ReportStoredPageSizeAsync();
        StateHasChanged();
    }

    // True when a saved view was found and applied.
    private async Task<bool> ApplyStoredStateAsync()
    {
        string? json;
        try
        {
            json = await Js.InvokeAsync<string?>("quasarUi.readLocal", CancellationToken.None, StorageKey);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
        {
            return false;
        }

        if (string.IsNullOrEmpty(json))
            return false;

        // A saved view that cannot be read (too long, not JSON, not an object) is never restored, and whatever it holds, filter
        // text among it, would stay in the browser's storage until the user next changed the view. It is replaced at once with
        // the view the table opens with.
        if (json.Length > 20_000)
        {
            await SaveStateAsync();
            return false;
        }

        // Filter text saved while RememberFilters was on, read now that it is off: it is taken out of storage at once, not
        // left there until the user next changes the view. The rest of the saved view is written back as it was.
        string? withoutFilters = null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                await SaveStateAsync();
                return false;
            }

            if (!RememberFilters && root.TryGetProperty("filters", out var storedFilters)
                && storedFilters.ValueKind == System.Text.Json.JsonValueKind.Object && FirstProperties(storedFilters, 1).Count > 0)
            {
                withoutFilters = await WithoutFiltersAsync(root);
            }

            if (root.TryGetProperty("sort", out var sort) && sort.ValueKind == System.Text.Json.JsonValueKind.String
                && sort.GetString() is { } sortKey && _sorters.ContainsKey(sortKey))
            {
                _sortKey = sortKey;
                _descending = root.TryGetProperty("desc", out var descending) && descending.ValueKind == System.Text.Json.JsonValueKind.True;
                _thenBy.Clear();
                if (root.TryGetProperty("also", out var also) && also.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var entry in FirstElements(also, 10))
                    {
                        if (entry.ValueKind == System.Text.Json.JsonValueKind.Object
                            && entry.TryGetProperty("k", out var tieKey) && tieKey.ValueKind == System.Text.Json.JsonValueKind.String
                            && tieKey.GetString() is { } tie && _sorters.ContainsKey(tie)
                            && !string.Equals(tie, _sortKey, StringComparison.Ordinal)
                            && !_thenBy.Exists(existing => string.Equals(existing.Key, tie, StringComparison.Ordinal)))
                        {
                            _thenBy.Add((tie, entry.TryGetProperty("d", out var tieDesc) && tieDesc.ValueKind == System.Text.Json.JsonValueKind.True));
                        }
                    }
                }
            }

            if (root.TryGetProperty("size", out var size) && size.ValueKind == System.Text.Json.JsonValueKind.Number
                && size.TryGetInt32(out var storedSize))
            {
                ApplyStoredPageSize(
                    storedSize,
                    root.TryGetProperty("rows", out var rows) && rows.ValueKind == System.Text.Json.JsonValueKind.Number
                        && rows.TryGetInt32(out var storedRows) ? storedRows : null);
            }

            if (ShowFilters && RememberFilters && root.TryGetProperty("filters", out var filters) && filters.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var entry in FirstProperties(filters, 20))
                {
                    if (entry.Value.ValueKind == System.Text.Json.JsonValueKind.String
                        && entry.Value.GetString()?.Trim() is { Length: > 0 and <= QuasarTableStatics.MaxFilterLength } text
                        && IsFilterableColumn(entry.Name)
                        && FilterFitsColumn(entry.Name, text))
                    {
                        // The saved view comes from the browser, so a filter is only taken for a column that offers one.
                        _filters[entry.Name] = text;
                    }
                }
            }

            if (CanReorder && root.TryGetProperty("order", out var order) && order.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var entry in FirstElements(order, 100))
                {
                    if (entry.ValueKind == System.Text.Json.JsonValueKind.String
                        && entry.GetString() is { } name
                        && _columns.Exists(column => string.Equals(column.ViewName, name, StringComparison.Ordinal))
                        && !_order.Contains(name))
                    {
                        _order.Add(name);
                    }
                }
            }

            if (ColumnChooser && root.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var entry in FirstElements(hidden, 100))
                {
                    if (entry.ValueKind == System.Text.Json.JsonValueKind.String
                        && entry.GetString() is { } name
                        && _columns.Exists(column => column.Hideable && string.Equals(column.ViewName, name, StringComparison.Ordinal)))
                    {
                        _hidden.Add(name);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
        {
            // ArgumentException: text with an unpaired surrogate cannot be turned into JSON bytes, so it is no readable view either.
            await SaveStateAsync();
            return false;
        }

        // The saved hidden columns decide which boxes are visible, so the retained filters' writer is judged again,
        // before a filter without a visible box is removed.
        foreach (var key in _filters.Keys.ToArray())
        {
            if (_filters.ContainsKey(key))
                NoteRestoredFilter(key);
        }

        // A restored filter must have a visible filter box that can show it: one on a hidden column or one a visible
        // picker cannot offer would leave rows hidden with no way to clear it.
        foreach (var key in _filters.Keys.ToArray())
        {
            if (_filters.TryGetValue(key, out var text) && !FilterFits(key, text))
            {
                _filters.Remove(key);
                _filterFromPicker.Remove(key);
            }
        }

        RefreshHiddenView();

        // The restored sort, filters and hidden columns must show in a heading a column draws itself.
        RaiseViewChanged();

        if (withoutFilters is not null)
        {
            try
            {
                await Js.InvokeVoidAsync("quasarUi.writeLocal", CancellationToken.None, StorageKey, withoutFilters);
            }
            catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
            {
                // Without a browser there is nothing stored to clear.
            }
        }

        return true;
    }

    // The saved view with an empty filters object in place of the stored one, every other entry kept as it was.
    private static async Task<string> WithoutFiltersAsync(System.Text.Json.JsonElement root)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        await using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            using var properties = root.EnumerateObject();
            while (properties.MoveNext())
            {
                var property = properties.Current;
                if (property.NameEquals("filters"))
                {
                    writer.WriteStartObject("filters");
                    writer.WriteEndObject();
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal override async Task SaveStateAsync()
    {
        if (!UsesStateKey)
            return;

        string json;
        try
        {
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            await using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
            {
            writer.WriteStartObject();
            if (_sortKey is not null)
            {
                writer.WriteString("sort", _sortKey);
                writer.WriteBoolean("desc", _descending);
                writer.WriteStartArray("also");
                foreach (var (key, descendingTie) in _thenBy)
                {
                    writer.WriteStartObject();
                    writer.WriteString("k", key);
                    writer.WriteBoolean("d", descendingTie);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (_userPageSize is { } pageSize)
            {
                writer.WriteNumber("size", pageSize);
                writer.WriteNumber("rows", Math.Max(1, _pageRowsPerPage));
            }

            writer.WriteStartObject("filters");
            if (RememberFilters)
            {
                foreach (var (key, text) in _filters)
                    writer.WriteString(key, text);
            }

            writer.WriteEndObject();
            writer.WriteStartArray("hidden");
            foreach (var title in _hidden)
                writer.WriteStringValue(title);
            writer.WriteEndArray();
            writer.WriteStartArray("order");
            foreach (var title in _order)
                writer.WriteStringValue(title);
            writer.WriteEndArray();
            writer.WriteEndObject();
            }

            json = System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException)
        {
            // The stored text is browser input and can hold a lone surrogate; a view that cannot be written as JSON is not saved.
            if (Warnings.Claim("state-json"))
                Warnings.Warning($"Quasar {Warnings.Category}: the saved view could not be written as JSON, so it was not saved.");
            return;
        }

        try
        {
            await Js.InvokeVoidAsync("quasarUi.writeLocal", CancellationToken.None, StorageKey, json);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
        {
            // Saving the view is a courtesy.
        }
    }
}
