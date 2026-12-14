using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Quasar.Ui;

namespace Quasar.Ui.Components;

/// <summary>
/// The shared engine of the table components: rows from <see cref="Items"/> or <see cref="LoadData"/>, paging,
/// sorting, filtering, selection, hidden columns and the column list that <see cref="QuasarTableColumn{T}"/>
/// registers with. It draws nothing itself. Use <see cref="QuasarTable{T}"/>,
/// <see cref="QuasarDataGrid{T}"/> or <see cref="QuasarCompareTable{T}"/>.
/// </summary>
/// <typeparam name="T">Row type.</typeparam>
public abstract class QuasarTableBase<T> : ComponentBase, IDisposable
{
    // The component's services, used only to find the host's logger for QuasarWarnings.
    [Inject] internal IServiceProvider? QuasarServices { get; set; }

    private QuasarWarnings? _warnings;

    // Reports mistakes in the page's parameters or data to the host's log, once per mistake; created on the first one.
    internal QuasarWarnings Warnings => _warnings ??= new QuasarWarnings(QuasarServices, GetType());

    /// <summary>The JavaScript runtime, for the few things the table asks the browser to do.</summary>
    [Inject]
    protected IJSRuntime Js { get; set; } = default!;

    // The wrapper element, so the browser keeps a spanning row's colspan equal to the columns CSS leaves visible.
    internal ElementReference TableHost;

    // The rich features live in QuasarDataGrid. A plain table has none of them, so this is null and they cost nothing.
    internal QuasarDataGrid<T>? Rich => this as QuasarDataGrid<T>;

    internal bool Virtualized => Rich?.Windowed == true;

    // Said to screen readers through a live region after the user changes the sort, page, filter or selection.
    internal string? _announcement;
    private bool _announceFlip;

    internal void Announce(string? format, string fallback, params string?[] values)
    {
        // A text the page left out (null or blank) is the default, so an announcement never throws.
        format = QuasarText.Fill(format, fallback, values);

        // The same words twice in a row would not change the page, and a screen reader would say nothing the second time.
        _announceFlip = !_announceFlip;
        _announcement = _announceFlip ? format : format + "\u200B";

        // The columns and the toolbar call in here, so the table asks for its own render to say it.
        StateHasChanged();
    }

    // Tells assistive technology how many rows the table really has when only some of them are drawn.
    internal int? AriaRowCount => Rich is { Windowed: true } windowed
        ? windowed.Window.Count + HeaderRowCount + (Rich.FooterContent is not null || (OwnsColumns && Rich.HasAggregates) ? 1 : 0)
        : null;

    // The heading rows drawn above the first row: none without HeaderContent, else the column heading and, when columns that
    // draw their own cells are grouped, the group heading (a table with a RowTemplate draws no group heading row).
    internal int HeaderRowCount => HeaderContent is null
        ? 0
        : 1 + (OwnsColumns && _ordered.Exists(column => column.Group is not null) ? 1 : 0);

    // Set on the wrapper of a grid with cell keyboard movement; the script looks for it.
    internal string? CellNavAttr => Rich is { CellNavigation: true } ? "grid" : null;

    // The group headings above the columns: runs of neighbouring visible columns that share a heading. A narrow screen hides
    // a column with Priority 2 or 3 through CSS, which cannot change a heading's colspan, so a run is also split where the
    // priority changes: each part carries its columns' priority class and goes with them. A run is also split where a
    // column's filter makes it stay visible below the breakpoint. Of the parts of one group, the one that stays visible at
    // the narrowest width shows the title (priority 1, then a filtered part, then the lowest priority number); the others
    // hold it for screen readers only, so a wide screen shows the title once and a narrow one still shows it.
    internal List<(string? Title, int Count, int Priority, bool ShowsTitle, bool Filtered, IReadOnlyDictionary<string, object>? Attributes)> GroupHeadings()
    {
        var runs = new List<(string? Title, int Count, int Priority, bool ShowsTitle, bool Filtered, IReadOnlyDictionary<string, object>? Attributes)>();
        foreach (var column in _ordered)
        {
            if (_hidden.Contains(column.ViewName))
                continue;

            var priority = PriorityClassOf(column);
            // Priority 1 is visible at every width, so its filter cannot change a run's visibility. Splitting there would
            // draw the group title over one column and leave a blank sibling heading at every width.
            var filtered = priority > 1 && IsFiltered(column.Key);
            if (runs.Count > 0 && string.Equals(runs[^1].Title, column.Group, StringComparison.Ordinal) && runs[^1].Priority == priority && runs[^1].Filtered == filtered)
                runs[^1] = (runs[^1].Title, runs[^1].Count + 1, priority, false, filtered, runs[^1].Attributes);
            else
                runs.Add((column.Group, 1, priority, false, filtered, column.GroupAttributes));
        }

        // Each group's parts are neighbours: mark the part that stays visible at the narrowest width as the one that shows
        // the title. Priority 1 is always visible. Below its breakpoint, a filtered column stays visible, so a filtered run
        // is preferred over an unfiltered one of the same or a lower priority. The others hold the title for screen readers.
        for (var start = 0; start < runs.Count;)
        {
            var end = start;
            while (end + 1 < runs.Count && string.Equals(runs[end + 1].Title, runs[start].Title, StringComparison.Ordinal))
                end++;

            var best = start;
            for (var index = start + 1; index <= end; index++)
            {
                if (GroupTitleRank(runs[index]) < GroupTitleRank(runs[best]))
                    best = index;
            }

            runs[best] = (runs[best].Title, runs[best].Count, runs[best].Priority, true, runs[best].Filtered, runs[best].Attributes);
            start = end + 1;
        }

        return runs;
    }

    // The most visible run of a group wins the one visible title. Priority 1 is the most important class, so it wins even
    // when it is not the group's first run. Otherwise a filtered run wins, because it stays visible below its breakpoint,
    // and then the lowest priority number, because it hides later.
    private static int GroupTitleRank((string? Title, int Count, int Priority, bool ShowsTitle, bool Filtered, IReadOnlyDictionary<string, object>? Attributes) run)
    {
        if (run.Priority == 1)
            return 0;

        return run.Filtered ? 1 : 2 + run.Priority;
    }

    // The priority class a column's heading and cells carry (see QuasarTableColumn.Priority): 1, 2 or 3.
    internal static int PriorityClassOf(QuasarTableColumnInfo<T> column) => column.Priority switch
    {
        2 => 2,
        >= 3 => 3,
        _ => 1,
    };

    // True for a table that lists the records across and the fields down. Its headings are row headings.
    internal virtual bool Sideways => false;

    // The grid saves the user's view; a plain table has nothing to save.
    internal virtual Task SaveStateAsync() => Task.CompletedTask;



    // The column order for this render, worked out once instead of once per row.
    internal List<QuasarTableColumnInfo<T>> _ordered = [];

    // A column can sort in-memory rows with a selector, or only name a key for LoadData to sort by, in which case the
    // selector is null. The owner is the column that registered the key, so a column that is going away cannot remove the
    // entry of the column that replaced it.
    internal readonly record struct SortRegistration(object Owner, Func<T, object?>? Selector);

    internal readonly Dictionary<string, SortRegistration> _sorters = new(StringComparer.Ordinal);

    private bool _disposed;

    // True once the table has been disposed, for a derived table's own awaits.
    internal bool IsDisposed => _disposed;
    internal readonly List<QuasarTableColumnInfo<T>> _columns = [];
    // The hidden columns, by view name (QuasarTableColumnInfo.ViewName), so two columns of the same title in different
    // groups are hidden one at a time.
    internal readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
    // A copy of _hidden, replaced (never changed) when the hidden columns change, for the cells the table draws itself.
    internal HashSet<string> _hiddenView = new(StringComparer.Ordinal);

    // The titles of the hidden columns, replaced (never changed) when they change. A QuasarTableCell in a RowTemplate
    // receives it as a read-only set and matches it by its Label, which is the column's title.
    internal HashSet<string> _hiddenTitles = new(StringComparer.Ordinal);

    // Takes a new copy of the hidden columns for the cells, and of their titles for a QuasarTableCell, when they differ.
    internal void RefreshHiddenView()
    {
        if (!_hiddenView.SetEquals(_hidden))
            _hiddenView = new HashSet<string>(_hidden, StringComparer.Ordinal);

        var titles = new HashSet<string>(StringComparer.Ordinal);
        if (_hidden.Count > 0)
        {
            foreach (var column in _columns)
            {
                if (_hidden.Contains(column.ViewName))
                    titles.Add(column.Title);
            }
        }

        if (!_hiddenTitles.SetEquals(titles))
            _hiddenTitles = titles;
    }
    internal IReadOnlyCollection<T>? _appliedSelection;
    internal readonly Dictionary<string, string> _filters = new(StringComparer.Ordinal);
    internal readonly Dictionary<object, T> _selected = new();
    internal readonly string _selectAllId = $"quasar-table-{Guid.NewGuid():n}";
    internal bool _columnsChanged;
    internal string? _syncedSelectAll;
    internal IReadOnlyList<T> _items = [];
    internal IReadOnlyList<T> _sortedAll = [];
    private CancellationTokenSource? _load;

    // The token of the load in flight, for the grid's block requests.
    internal CancellationToken? LoadToken => _load?.Token;
    internal int _generation;
    internal int _page = 1;
    internal int _totalItems;
    internal int _loadedPageSize;
    internal string? _sortKey;
    internal bool _descending;
    internal bool _loading;
    internal bool _initialized;
    internal string? _loadError;


    /// <summary>
    /// Raised with the exception when <see cref="LoadData"/> fails, so the page can log it or show more than
    /// the table's own "Could not load the table." message. The table does not rethrow it.
    /// </summary>
    [Parameter] public EventCallback<Exception> OnLoadError { get; set; }

    /// <summary>In-memory rows. Use either this or <see cref="LoadData"/>, never both.</summary>
    [Parameter] public IEnumerable<T>? Items { get; set; }

    /// <summary>
    /// The rows after the filters and the sort, before they are cut into pages. With <see cref="LoadData"/> it is the rows
    /// the loader returned; for a windowed grid it lists the blocks currently loaded, in item order. It is a view of what
    /// the table shows now; read it after a render.
    /// </summary>
    public IReadOnlyList<T> SortedItems => _sortedAll;

    /// <summary>
    /// Server-side loader, called for the first page and again whenever the page, sort, a filter or
    /// <see cref="RowsPerPage"/> changes, a filter is dropped because no visible box keeps it, or <see cref="ReloadAsync"/>
    /// is called. A grid that
    /// is windowed (<c language="text">Virtualize</c>) calls it once for each block of rows instead, as a page of
    /// <see cref="RowsPerPage"/> rows or 50, whichever is more. Use either this or <see cref="Items"/>, never both.
    /// </summary>
    [Parameter] public Func<QuasarTableState, CancellationToken, Task<QuasarTableData<T>>>? LoadData { get; set; }

    /// <summary>
    /// Stable, unique row key. Set it when rows contain popovers, inputs or other
    /// stateful content so the state follows the row when the page or sort
    /// changes. Without it rows are matched by position.
    /// </summary>
    [Parameter] public Func<T, string>? RowKey { get; set; }

    /// <summary>Header cells, normally <see cref="QuasarTableColumn{T}"/> elements.</summary>
    [Parameter] public RenderFragment? HeaderContent { get; set; }

    /// <summary>
    /// Row template rendering the cells for one row. Use
    /// <see cref="QuasarTableCell"/> so a stacked layout can label each value.
    /// </summary>
    [Parameter] public RenderFragment<T>? RowTemplate { get; set; }

    /// <summary>Content rendered below a row for which <see cref="IsExpanded"/> returns true.</summary>
    [Parameter] public RenderFragment<T>? DetailTemplate { get; set; }

    /// <summary>Tells the table whether to render the <see cref="DetailTemplate"/> for a row.</summary>
    [Parameter] public Func<T, bool>? IsExpanded { get; set; }

    /// <summary>
    /// Raised when a row is clicked. A row click has no keyboard equivalent, so
    /// give keyboard users a button or link in the row for the same action.
    /// A click that starts inside a link, button, field or other interactive element of the row, or that ends
    /// a text selection, does not count as a row click, so those controls need no click guard of their own.
    /// Any other clickable element, such as a <c language="text">span</c> or <c language="text">div</c> with its own click handler, is not skipped
    /// (and <c language="text">@onclick:stopPropagation</c> does not stop it): add the <c language="text">data-quasar-no-row-click</c>
    /// attribute to it.
    /// </summary>
    [Parameter] public EventCallback<T> OnRowClick { get; set; }

    /// <summary>
    /// Raised with the clicked row, its index on the current page and the mouse details, alongside
    /// <see cref="OnRowClick"/>. It is the callback a page that needs the modifier keys uses. Unlike
    /// <see cref="OnRowClick"/> it is the browser's raw click on the row, so a click inside a control in the row also raises it;
    /// put <c language="text">@onclick:stopPropagation</c> on such a control when it must not select the row.
    /// </summary>
    [Parameter] public EventCallback<QuasarTableRowClickEventArgs<T>> OnRowMouseClick { get; set; }

    /// <summary>
    /// Adds CSS classes to a row, for example <c language="text">(item, index) => item.IsBad ? "bad" : null</c>. Return
    /// <see langword="null"/> for no extra class. The classes are added after the table's own row classes, which include
    /// <c language="text">is-selected</c> for a selected row and <c language="text">is-expanded</c> for a row whose
    /// <see cref="DetailTemplate"/> is shown, so row state can be styled with CSS alone. The callback runs once per drawn row
    /// and receives the item and its index on the current page; use the item, not the index, for state that must follow the
    /// data when the order changes.
    /// </summary>
    [Parameter] public Func<T, int, string?>? RowClass { get; set; }

    /// <summary>
    /// Adds attributes to a row, such as <c language="text">data-*</c>, <c language="text">title</c> or
    /// <c language="text">aria-label</c>. Return <see langword="null"/> for none. These are left out and written to the log as a
    /// warning, and the row keeps its other attributes: names the table writes or depends on (<c language="text">class</c>,
    /// <c language="text">aria-rowindex</c>, <c language="text">role</c> and <c language="text">tabindex</c>, which would break
    /// row clicks and keyboard movement, <c language="text">data-quasar-*</c>, every name starting with
    /// <c language="text">on</c>, and Blazor's own event settings, whose names start with <c language="text">__internal_</c>);
    /// the look of the row (<c language="text">style</c>, <c language="text">background</c>,
    /// <c language="text">bgcolor</c>, <c language="text">align</c>, <c language="text">valign</c>,
    /// <c language="text">height</c> and <c language="text">width</c>); <c language="text">aria-selected</c> and
    /// <c language="text">aria-expanded</c>, which are not valid on a row of a table (the row's checkbox shows selection,
    /// and the button that opens a <see cref="DetailTemplate"/> row should carry <c language="text">aria-expanded</c>); and
    /// names that are not attribute names. Use <see cref="RowClass"/> for classes.
    /// Keep the callback cheap: it runs once per drawn row.
    /// </summary>
    [Parameter] public Func<T, IReadOnlyDictionary<string, object>?>? RowAttributes { get; set; }

    /// <summary>Content shown when there are no rows.</summary>
    [Parameter] public RenderFragment? EmptyContent { get; set; }

    /// <summary>Optional table caption.</summary>
    [Parameter] public string? Caption { get; set; }

    /// <summary>
    /// The accessible name of the table, for a table that has no visible caption (or whose caption is not the name you want).
    /// It is written as <c language="text">aria-label</c> on the table and, with cell navigation, on the focusable wrapper, and
    /// it names the pager's navigation too. Without it the <see cref="Caption"/> is the name. Leave it blank when neither is set
    /// and the page names the table another way.
    /// </summary>
    [Parameter] public string? Label { get; set; }

    // The name the wrapper and the pager use: the Label, else the Caption, else none.
    internal string? AccessibleName => TableLabel ?? (string.IsNullOrWhiteSpace(Caption) ? null : Caption.Trim());

    // The name written on the table element itself: only a Label (a Caption already names it through its caption element).
    internal string? TableLabel => string.IsNullOrWhiteSpace(Label) ? null : Label.Trim();

    /// <summary>Uses tighter row spacing.</summary>
    [Parameter] public bool Dense { get; set; }

    /// <summary>Highlights rows on hover.</summary>
    [Parameter] public bool Hover { get; set; }

    /// <summary>Keeps the header visible while the body scrolls.</summary>
    [Parameter] public bool FixedHeader { get; set; }

    /// <summary>Optional height of the scroll container, a plain CSS length such as <c language="text">24rem</c>. Other values are ignored and written to the host's log as a warning.</summary>
    [Parameter] public string? Height { get; set; }

    /// <summary>Rows per page. In a windowed grid it is the size of a block asked of the server, with at least 50.</summary>
    [Parameter] public int RowsPerPage { get; set; } = 10;

    /// <summary>Shows the built-in pager. Without it, an in-memory table draws every row; a LoadData table still asks for one
    /// page. A windowed grid has none.</summary>
    [Parameter] public bool ShowPager { get; set; } = true;

    /// <summary>
    /// The page sizes the pager offers in its "rows per page" list. The default is 10, 25, 50 and 100; the current
    /// <see cref="RowsPerPage"/> is added when it is not in the list. The list is hidden when it has a single entry or
    /// when the table has no more rows than the smallest size. Pass a new list to change it.
    /// </summary>
    [Parameter] public IReadOnlyList<int>? PageSizeOptions { get; set; }

    /// <summary>Label of the "rows per page" list in the pager.</summary>
    [Parameter] public string PageSizeLabel { get; set; } = "Rows per page";

    /// <summary>
    /// Raised with the new size when the user picks another page size, so <c language="text">@bind-RowsPerPage</c> keeps the page's
    /// value in step. The table keeps the choice itself until <see cref="RowsPerPage"/> changes; a <see cref="QuasarDataGrid{T}"/>
    /// with a <c language="text">StateKey</c> also remembers it.
    /// </summary>
    [Parameter] public EventCallback<int> RowsPerPageChanged { get; set; }

    /// <summary>
    /// What the table does below <see cref="Breakpoint"/>. The default scrolls the
    /// table sideways inside its box.
    /// </summary>
    [Parameter] public QuasarTableNarrowLayout NarrowLayout { get; set; }

    /// <summary>The width below which <see cref="NarrowLayout"/> applies when it is Stack.</summary>
    [Parameter] public QuasarBreakpoint Breakpoint { get; set; }

    /// <summary>
    /// Adds a leading column of checkboxes (Multiple) or radio buttons (Single) so
    /// rows can be selected. A sort goes back to the first page, so only the selected rows that are on that page stay selected after it; paging and filtering deselect the rows they hide too, unless <see cref="KeepHiddenSelection"/> is set. It is matched
    /// by <see cref="RowKey"/> when it is set, otherwise by the row object.
    /// </summary>
    [Parameter] public QuasarTableSelectionMode SelectionMode { get; set; }

    /// <summary>
    /// What happens to a selected row the table no longer shows (a filter or search hides it, the user goes to another page, a new sort
    /// or load does not have it, or it was removed). By default such a row is deselected, quietly, and
    /// <see cref="SelectedItemsChanged"/> reports the smaller selection, so a bulk action never touches rows the user cannot see.
    /// Set it to true to keep those rows selected. A table that loads rows from a server with <see cref="LoadData"/> only knows the rows it
    /// has loaded, so give it a <see cref="RowKey"/>: without one a row is matched by its object, and a row that comes back as
    /// a new object counts as a different row. A scrolling grid that loads blocks from a server drops hidden rows when a sort,
    /// filter or reload replaces its rows, not while the user scrolls.
    /// </summary>
    [Parameter] public bool KeepHiddenSelection { get; set; }

    /// <summary>
    /// The selected rows. It is applied when you pass a different collection, so pass a new
    /// one to start with a selection or to change it from code, for example with
    /// <c language="text">@bind-SelectedItems</c>. Passing the same collection again does nothing.
    /// </summary>
    [Parameter] public IReadOnlyCollection<T>? SelectedItems { get; set; }


    /// <summary>
    /// Raised with every selected row when the selection changes: the user ticks a row, or the table deselects rows it no longer
    /// shows. With <see cref="KeepHiddenSelection"/> the list includes rows on other pages and rows a filter hides, so a bulk action may
    /// touch rows that are not on screen.
    /// </summary>
    [Parameter] public EventCallback<IReadOnlyCollection<T>> SelectedItemsChanged { get; set; }

    /// <summary>Text of the first choice of a yes/no or enum filter, which clears the filter.</summary>
    [Parameter] public string FilterAllLabel { get; set; } = "All";

    /// <summary>What a screen reader hears after the sort changes. {0} is the column, {1} the direction.</summary>
    [Parameter] public string SortAnnouncement { get; set; } = "Sorted by {0}, {1}";

    /// <summary>Direction word for {1} in <see cref="SortAnnouncement"/>.</summary>
    [Parameter] public string AscendingText { get; set; } = "ascending";

    /// <summary>Direction word for {1} in <see cref="SortAnnouncement"/>.</summary>
    [Parameter] public string DescendingText { get; set; } = "descending";

    /// <summary>What a screen reader hears when more than one column sorts. {0} is the whole order, such as "Name ascending, Load descending".</summary>
    [Parameter] public string SortChainAnnouncement { get; set; } = "Sorted by {0}";

    /// <summary>What a screen reader hears while the rows load.</summary>
    [Parameter] public string LoadingText { get; set; } = "Loading";

    /// <summary>The message shown when a load fails.</summary>
    [Parameter] public string LoadErrorText { get; set; } = "Could not load the table.";

    /// <summary>Screen-reader text of the selection column's heading when it has no select-all box.</summary>
    [Parameter] public string SelectHeaderLabel { get; set; } = "Select";

    /// <summary>Screen-reader text of the row-move column's heading.</summary>
    [Parameter] public string MoveHeaderLabel { get; set; } = "Move";

    /// <summary>Text of the column menu's trigger, which opens the visible-columns menu.</summary>
    [Parameter] public string ColumnsLabel { get; set; } = "Columns";

    /// <summary>Accessible name of the visible-columns menu.</summary>
    [Parameter] public string VisibleColumnsLabel { get; set; } = "Visible columns";

    /// <summary>Accessible name of the column menu's move-earlier button; {0} is the column's label.</summary>
    [Parameter] public string MoveEarlierLabel { get; set; } = "Move {0} earlier";

    /// <summary>Accessible name of the column menu's move-later button; {0} is the column's label.</summary>
    [Parameter] public string MoveLaterLabel { get; set; } = "Move {0} later";

    /// <summary>
    /// The column key the table is sorted by when it first appears. The column is still named by its own
    /// <see cref="QuasarTableColumn{T}.SortKey"/> or title. Use <see cref="InitialSortDescending"/> to sort downwards.
    /// </summary>
    [Parameter] public string? InitialSortKey { get; set; }

    /// <summary>Sorts by <see cref="InitialSortKey"/> in descending order.</summary>
    [Parameter] public bool InitialSortDescending { get; set; }

    /// <summary>What a screen reader hears after the page changes. {0} is the page, {1} the number of pages.</summary>
    [Parameter] public string PageAnnouncement { get; set; } = "Page {0} of {1}";

    /// <summary>What a screen reader hears after a filter changes. {0} is the number of matching rows.</summary>
    [Parameter] public string FilterAnnouncement { get; set; } = "Matching rows: {0}";

    /// <summary>What a screen reader hears after the selection changes. {0} is the number of selected rows.</summary>
    [Parameter] public string SelectionAnnouncement { get; set; } = "{0} selected";

    /// <summary>Accessible name of the select-all checkbox in the header.</summary>
    [Parameter] public string SelectAllLabel { get; set; } = "Select all rows on this page";

    /// <summary>Accessible name of a row checkbox.</summary>
    [Parameter] public string SelectRowLabel { get; set; } = "Select row";

    /// <summary>
    /// Names a row for its select control, so a screen reader can tell the rows apart.
    /// The text is appended to <see cref="SelectRowLabel"/>, for example "Select row Alpha".
    /// </summary>
    [Parameter] public Func<T, string>? RowLabel { get; set; }

    /// <summary>
    /// Shows a filter box under the title of every column that sets <see cref="QuasarTableColumn{T}.Filterable"/> or has a
    /// <see cref="QuasarTableColumn{T}.Property"/> or <see cref="QuasarTableColumn{T}.FilterBy"/>.
    /// </summary>
    [Parameter] public bool ShowFilters { get; set; }

    /// <summary>Shows a menu above the table to hide and show columns. In a grid that can move columns, it also moves them.</summary>
    [Parameter] public bool ColumnChooser { get; set; }

    /// <summary>Additional class applied to the table wrapper.</summary>
    [Parameter] public string? Class { get; set; }

    /// <summary>Additional attributes forwarded to the wrapper.</summary>
    [Parameter(CaptureUnmatchedValues = true)]
    public IReadOnlyDictionary<string, object>? AdditionalAttributes { get; set; }

    internal string ScrollClass => FixedHeader ? "quasar-table-viewport quasar-table-fixed" : "quasar-table-viewport";

    // The last refused Height, so a bad value is logged once when it arrives, not on every render.
    private string? _refusedHeight;

    // A window needs a box of its own to scroll in. Without a Height it gets a screenful, not the length of the whole list.
    // A Height that is not a plain CSS length is logged and ignored.
    internal string? HeightStyle
    {
        get
        {
            if (QuasarCssLength.SanitizeOrLog(Height, Warnings, nameof(Height), ref _refusedHeight) is { } height)
                return $"height:{height}";

            return Virtualized && !Sideways ? "max-height:70vh" : null;
        }
    }

    internal string TableClass
    {
        get
        {
            var classes = "quasar-table";
            if (Dense)
                classes += " quasar-table-dense";
            if (Hover)
                classes += " quasar-table-hover";
            if (NarrowLayout == QuasarTableNarrowLayout.Stack)
            {
                classes += Breakpoint switch
                {
                    QuasarBreakpoint.Medium => " quasar-table-stack quasar-table-stack-md",
                    QuasarBreakpoint.Large => " quasar-table-stack quasar-table-stack-lg",
                    _ => " quasar-table-stack quasar-table-stack-sm",
                };
            }

            return classes;
        }
    }

    // The size the user picked in the pager, until RowsPerPage changes.
    internal int? _userPageSize;
    private int _seenRowsPerPage;

    // The size this table last reported through RowsPerPageChanged. With @bind-RowsPerPage the page sends it straight back, and
    // that echo must not count as the page asking for a new size, or the user's pick would be forgotten.
    private int? _raisedRowsPerPage;

    // The RowsPerPage the page itself asked for (not an echo of the user's pick). A saved view records this value, so after a
    // reload the saved size still counts while the page asks for the same RowsPerPage as before.
    internal int _pageRowsPerPage;

    // A size read from a saved view that the page has not been told about yet.
    private int? _storedSizeToReport;

    internal int EffectivePageSize => _userPageSize ?? Math.Max(1, RowsPerPage);

    private int[]? _choices;
    private IReadOnlyList<int>? _choicesFor;
    private int _choicesSize;

    // The page sizes on offer: the options (or the default list) plus the size in use, positive, distinct and sorted.
    internal int[] PageSizeChoices
    {
        get
        {
            IReadOnlyList<int> options = PageSizeOptions ?? QuasarTableStatics.DefaultPageSizes;
            var size = EffectivePageSize;
            if (_choices is not null && ReferenceEquals(_choicesFor, options) && _choicesSize == size)
                return _choices;

            var list = new List<int>(options.Count + 1);
            for (var index = 0; index < options.Count; index++)
            {
                var option = options[index];
                if (option > 0 && !list.Contains(option))
                    list.Add(option);
            }

            if (!list.Contains(size))
                list.Add(size);

            list.Sort();
            _choicesFor = options;
            _choicesSize = size;
            return _choices = [.. list];
        }
    }

    // The list is useless when there is one choice, or when every row already fits on the smallest page.
    internal IReadOnlyList<int>? PageSizeChoicesShown
    {
        get
        {
            if (Virtualized)
                return null;

            var choices = PageSizeChoices;
            return choices.Length > 1 && _totalItems > choices[0] ? choices : null;
        }
    }

    internal async Task SetPageSizeAsync(int size)
    {
        if (Virtualized || size < 1 || !PageSizeChoices.AsSpan().Contains(size))
            return;

        var previous = EffectivePageSize;
        if (size == previous)
            return;

        // Keep the first row that was on screen on screen. Counted in long: a server can report a total near int.MaxValue.
        var firstRow = (long)(_page - 1) * previous;
        _userPageSize = size;
        _page = (int)Math.Min(int.MaxValue, (firstRow / size) + 1);
        await LoadAsync();

        // A newer pick made while this one loaded has replaced it: that pick reports its own size.
        if (_userPageSize != size)
            return;

        var pagesNow = Math.Max(1, (int)Math.Ceiling(_totalItems / (double)EffectivePageSize));
        Announce(PageAnnouncement, "Page {0} of {1}", _page.ToString(CultureInfo.CurrentCulture), pagesNow.ToString(CultureInfo.CurrentCulture));
        // Only a page that listens can echo the size back, so only then is it remembered as raised.
        if (RowsPerPageChanged.HasDelegate)
            _raisedRowsPerPage = size;

        await RowsPerPageChanged.InvokeAsync(size);
        await SaveStateAsync();
    }

    // A size read from storage counts only when it is one the pager offers, because the stored text is the browser's.
    // A size chosen while the page asked for another RowsPerPage is out of date: the page's new value wins.
    internal void ApplyStoredPageSize(int size, int? storedRowsPerPage = null)
    {
        if (storedRowsPerPage is { } stored && stored != Math.Max(1, RowsPerPage))
            return;

        if (!Virtualized && size > 0 && PageSizeChoices.AsSpan().Contains(size))
        {
            _userPageSize = size;
            if (size != RowsPerPage)
                _storedSizeToReport = size;
        }
    }

    // Tells the page about a size read from a saved view, so a bound RowsPerPage shows what the table shows.
    internal async Task ReportStoredPageSizeAsync()
    {
        if (_storedSizeToReport is not { } size)
            return;

        _storedSizeToReport = null;
        if (!RowsPerPageChanged.HasDelegate)
            return;

        _raisedRowsPerPage = size;
        await RowsPerPageChanged.InvokeAsync(size);
    }

    // True when a saved view has to be read before the first load, so the server is asked once, with the saved sort and filters.
    internal virtual bool DeferFirstLoad => false;

    /// <inheritdoc />
    protected override async Task OnInitializedAsync()
    {
        if (!string.IsNullOrWhiteSpace(InitialSortKey))
        {
            _sortKey = InitialSortKey;
            _descending = InitialSortDescending;
        }

        if (LoadData is not null && !DeferFirstLoad)
            await LoadAsync();
        else if (LoadData is not null)
        {
            // The saved view is read first and loads once, with its own size. Until then the table is loading, not empty.
            _loadedPageSize = EffectivePageSize;
            _loading = true;
        }

        _initialized = true;
    }

    /// <inheritdoc />
    protected override async Task OnParametersSetAsync()
    {
        // Both is a mistake in the page: LoadData is used, Items is ignored, and the log says so (a throw while drawing would
        // end a Blazor Server user's connection).
        if (Items is not null && LoadData is not null)
        {
            if (Warnings.Claim("both"))
                Warnings.Warning($"Quasar {Warnings.Category}: Items and LoadData are both set. LoadData is used and Items is ignored.");
        }

        // A load that was in flight when the page switched to Items must not land afterwards and replace the local rows.
        if (LoadData is null && _load is not null)
            await CancelLoadAsync();

        // A chooser turned off cannot bring a hidden column back, so the table brings them all back instead of stranding them.
        if (!ColumnChooser && _hidden.Count > 0)
        {
            _hidden.Clear();
            _columnsChanged = true;
            ViewChanged?.Invoke();
            await SaveStateAsync();
        }

        SyncSelectionFromParameter();

        // A selection passed to a server table is checked against the rows it has loaded even when no load follows; the
        // initial selection waits for the first load (there are no rows yet) and is checked there.
        if (LoadData is not null && _selectionApplied && _items.Count > 0)
        {
            _selectionApplied = false;
            if (PruneHiddenSelection())
                RaisePrunedSelection();
        }

        // What the mode cannot show is dropped: None keeps no selection, and Single keeps the first row. A page that
        // changes the mode after rows were selected, or passes several rows to a Single table, hears about it through
        // SelectedItemsChanged (raised after this pass, as the table is still taking parameters).
        var prunedByMode = false;
        if (SelectionMode == QuasarTableSelectionMode.None && _selected.Count > 0)
        {
            _selected.Clear();
            prunedByMode = true;
        }
        else if (SelectionMode == QuasarTableSelectionMode.Single && _selected.Count > 1)
        {
            var kept = _selected.First();
            _selected.Clear();
            _selected[kept.Key] = kept.Value;
            prunedByMode = true;
        }

        if (prunedByMode)
            RaisePrunedSelection();

        // A new RowsPerPage from the page replaces the size the user picked. The page sending back the size this table just
        // reported (@bind-RowsPerPage) is not a new request: the pick and the page's own value stay as they were.
        if (RowsPerPage != _seenRowsPerPage)
        {
            _seenRowsPerPage = RowsPerPage;
            if (_raisedRowsPerPage == RowsPerPage)
            {
                _raisedRowsPerPage = null;
            }
            else
            {
                _raisedRowsPerPage = null;
                _userPageSize = null;
                _pageRowsPerPage = RowsPerPage;
            }
        }

        // A heading a column draws itself (a table with a RowTemplate) re-renders only when the column's own parameters
        // change, so the columns are told when a table parameter their headings show has changed.
        var headings = (ShowFilters, ColumnChooser, Rich?.Resizable == true, FilterAllLabel, UsesLoadData);
        if (headings != _headingParameters)
        {
            _headingParameters = headings;
            ViewChanged?.Invoke();

            // ShowFilters turned off takes every filter box away, and with it every filter.
            MaintainFiltersLater();
        }

        if (LoadData is null)
        {
            // A render of the page that changed nothing the rows are worked out from skips the filter and sort pass. The
            // totals and differences are worked out again, because they read values a row may have changed in place.
            var rows = LocalRows();
            if (LocalPassStillHolds(rows))
            {
                OnDataApplied();

                // Rows that came back as new objects are checked against the selection as a full pass would: a selected row
                // that is no longer shown is deselected, and one that is still shown is replaced by its new object.
                var replaced = _objectsReplaced;
                _objectsReplaced = false;

                // The page's selection is checked once, in the pass that read it: a later render of the page that changes
                // nothing keeps the selection as it is.
                var checkSelection = replaced || _selectionApplied;
                _selectionApplied = false;
                if (checkSelection && PruneHiddenSelection())
                    RaisePrunedSelection();
            }
            else
            {
                ApplyLocal(rows);
            }
        }
        else if (_initialized && EffectivePageSize != _loadedPageSize)
        {
            _page = 1;
            await LoadAsync();
        }
    }

    private (bool, bool, bool, string?, bool) _headingParameters;

    /// <summary>
    /// Reloads the current page, optionally returning to the first page. Call it from the component's own context (for
    /// example inside <c language="csharp">InvokeAsync</c> in the page): it loads the rows and re-renders the table.
    /// </summary>
    public Task ReloadAsync(bool resetPage = false)
    {
        if (resetPage)
            _page = 1;

        // A reload keeps the rows on screen until the new ones arrive.
        _keepRows = true;
        return LoadAsync();
    }

    // Set by a reload and read by the window that loads from a server, so the rows are replaced and not cleared.
    internal bool _keepRows;

    internal void RegisterColumn(QuasarTableColumnInfo<T> column)
    {
        if (_columns.Contains(column))
            return;

        _columns.Add(column);
        _columnsChanged = true;
        WarnWhenKeyIsShared(column.Key);
    }

    // Sorting, filtering and the saved filters know a column by its key, so two columns with one key (the same title, with no
    // Property or SortKey, in different groups) would sort and filter together. The page is told once, and gives one a SortKey.
    private void WarnWhenKeyIsShared(string key)
    {
        var count = 0;
        foreach (var other in _columns)
        {
            if (string.Equals(other.Key, key, StringComparison.Ordinal))
                count++;
        }

        if (count > 1 && Warnings.Claim("column-key", key))
        {
            Warnings.Warning(
                $"Quasar {Warnings.Category}: more than one column has the key '{QuasarWarnings.Clean(key)}', so they sort and filter together. Give each a Property or a SortKey of its own.");
        }
    }

    internal void UnregisterColumn(QuasarTableColumnInfo<T> column)
    {
        if (!_columns.Remove(column))
            return;

        _columnsChanged = true;
        MaintainFiltersLater();
    }

    internal void ColumnChanged()
    {
        _columnsChanged = true;

        // A column whose key changed, or that stopped offering a filter box, leaves its filter with no box.
        MaintainFiltersLater();
    }

    private bool _filterMaintenancePending;

    // The page took a filter's box away or changed the kind of box a column draws. A filter stays only while a visible
    // box of the kind it came from can show it; this waits for the render that changed the columns to finish.
    private void MaintainFiltersLater()
    {
        if (_disposed || _filterMaintenancePending || !NeedsFilterMaintenance())
            return;

        _filterMaintenancePending = true;
        _ = MaintainFiltersAsync();
    }

    private bool NeedsFilterMaintenance()
    {
        foreach (var key in _filters.Keys)
        {
            if (!ShowFilters || !IsFilterableColumn(key, shownOnly: true))
                return true;

            if (!_filters.TryGetValue(key, out var text))
                continue;

            if (!FilterFits(key, text))
                return true;
        }

        return false;
    }

    private async Task MaintainFiltersAsync()
    {
        try
        {
            await Task.Yield();
            await InvokeAsync(async () =>
            {
                _filterMaintenancePending = false;
                if (_disposed)
                    return;

                var removed = false;
                foreach (var key in _filters.Keys.ToArray())
                {
                    if (!ShowFilters || !IsFilterableColumn(key, shownOnly: true)
                        || !_filters.TryGetValue(key, out var text) || !FilterFits(key, text))
                    {
                        removed |= _filters.Remove(key);
                        _filterFromPicker.Remove(key);
                    }
                }

                if (!removed)
                    return;

                _page = 1;
                ViewChanged?.Invoke();
                await LoadAsync();

                // A saved view that remembers filters must not keep one the user can no longer see or clear.
                await SaveStateAsync();
            });
        }
        catch (Exception ex)
        {
            _filterMaintenancePending = false;
            await DispatchGuardedAsync(ex);
        }
    }

    // The keys whose filter a picker wrote; a text box's exact "=choice" is not mistaken for a picker's leftover.
    internal readonly HashSet<string> _filterFromPicker = new(StringComparer.Ordinal);

    // A filter is kept only while a visible box can interpret it: a text box, or a picker offering its exact "=choice".
    // A value a picker wrote also needs a visible picker, so a "=choice" left in a text box goes.
    internal bool FilterFits(string key, string text) =>
        !_filterFromPicker.Contains(key) ? CanInterpret(key, text) : AnyVisiblePickerOffers(key, text);

    internal bool CanInterpret(string key, string text) => AnyVisibleTextBox(key) || AnyVisiblePickerOffers(key, text);

    // A saved filter is only taken for a visible control that can interpret it; its writer is decided after the saved
    // hidden columns are applied.
    internal bool FilterFitsColumn(string key, string text) => CanInterpret(key, text);

    // A saved filter's writer is unknown: a visible text box could have written it, otherwise a picker did.
    internal void NoteRestoredFilter(string key)
    {
        if (AnyVisibleTextBox(key))
            _filterFromPicker.Remove(key);
        else
            _filterFromPicker.Add(key);
    }

    private bool AnyVisibleTextBox(string key)
    {
        foreach (var column in _columns)
        {
            if (DrawsFilterBox(column) && column.FilterChoices is null
                && !_hidden.Contains(column.ViewName)
                && string.Equals(column.Key, key, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private bool AnyVisiblePickerOffers(string key, string text)
    {
        foreach (var column in _columns)
        {
            if (!DrawsFilterBox(column) || _hidden.Contains(column.ViewName)
                || !string.Equals(column.Key, key, StringComparison.Ordinal)
                || column.FilterChoices is not { } choices)
                continue;

            if (Array.Exists(choices, choice => string.Equals(text, "=" + choice, StringComparison.Ordinal)))
                return true;
        }

        return false;
    }

    // The compare table draws records as columns and leaves out a column with no cell; such a column draws no filter box.
    private bool DrawsFilterBox(QuasarTableColumnInfo<T> column) =>
        column.Filterable && !(Sideways && column.Cell is null);

    // A table task can outlive its renderer; with no renderer left there is no one to rethrow to, so the failure is logged.
    // Logging itself reaches the component's services, which a closed server circuit may already have disposed, so a
    // failure there falls back to the trace.
    internal async Task DispatchGuardedAsync(Exception error)
    {
        try
        {
            await DispatchExceptionAsync(error);
        }
        catch (Exception dispatchFailure)
        {
            try
            {
                Warnings.Error($"Quasar {Warnings.Category}: a table task failed and its exception could not reach the renderer.", error);
            }
            catch (Exception loggingFailure)
            {
                try
                {
                    System.Diagnostics.Trace.TraceError(
                        $"Quasar {Warnings.Category}: a table task failed and its exception could not reach the renderer ({error.GetType().Name}; "
                        + $"{dispatchFailure.GetType().Name}; {loggingFailure.GetType().Name}).");
                }
                catch (Exception traceFailure)
                {
                    // A listener threw; nothing is left to report to, so the failure is consumed and the task stays quiet.
                    GC.KeepAlive(traceFailure);
                }
            }
        }
    }

    internal bool FiltersVisible => ShowFilters;

    internal bool IsFiltered(string key) => _filters.ContainsKey(key);

    internal string FilterText(string key) => _filters.TryGetValue(key, out var text) ? text : string.Empty;

    internal async Task SetFilterAsync(string key, string? text, bool fromPicker = false)
    {
        // An earlier handler id or a forged event can name a column that offers no filter box, or arrive after the filter
        // boxes were turned off. A new filter is only taken for a column that shows a box; clearing one is always allowed.
        // A hidden column keeps its filter box in the page, but a filter set there could not be seen or cleared.
        if (!string.IsNullOrWhiteSpace(text) && !(ShowFilters && IsFilterableColumn(key, shownOnly: true)))
            return;

        if (string.IsNullOrWhiteSpace(text))
        {
            _filterFromPicker.Remove(key);
            if (!_filters.Remove(key))
                return;
        }
        else
        {
            // As long as a saved view keeps (the box's maxlength): a longer text would make the saved view too large to be
            // read back, and it would then stay in the browser's storage.
            var trimmed = QuasarTableStatics.CutFilterText(text.Trim());

            // A stale handler or a forged event can name a value the visible box cannot show; it is not taken.
            if (fromPicker ? !AnyVisiblePickerOffers(key, trimmed) : !CanInterpret(key, trimmed))
                return;

            if (fromPicker)
                _filterFromPicker.Add(key);
            else
                _filterFromPicker.Remove(key);

            if (_filters.TryGetValue(key, out var existing) && existing == trimmed)
                return;
            _filters[key] = trimmed;
        }

        _page = 1;
        ViewChanged?.Invoke();
        await LoadAsync();
        Announce(FilterAnnouncement, "Matching rows: {0}", _totalItems.ToString(System.Globalization.CultureInfo.CurrentCulture));
        await SaveStateAsync();
    }

    // By the column's view name (QuasarTableColumnInfo.ViewName).
    internal bool IsHidden(string name) => _hidden.Contains(name);

    internal bool IsFilterableColumn(string key, bool shownOnly = false)
    {
        foreach (var column in _columns)
        {
            if (column.Filterable && string.Equals(column.Key, key, StringComparison.Ordinal)
                && !(shownOnly && _hidden.Contains(column.ViewName)))
            {
                return true;
            }
        }

        return false;
    }

    // Hidden columns are told to their header and cells by view name (the title, with the group's title in front for a
    // column in a group), and to a QuasarTableCell by title, through a cascading value, so no cell has to know its position.
    internal async Task ToggleColumnAsync(string name, bool visible)
    {
        // The checkbox of a column that cannot be hidden is drawn disabled, and the chooser only when ColumnChooser is set, but
        // an earlier handler id or a forged change can still arrive, so both are checked here.
        if (!ColumnChooser)
            return;

        // The menu passes the view name; a column's plain title reaches the first column that has it, as in MoveColumnAsync.
        name = ViewNameOf(name) ?? name;

        // Only a column the table has can be hidden, and only when every column of that name allows it.
        if (!visible && (!_columns.Exists(column => column.ViewName == name)
                         || _columns.Exists(column => column.ViewName == name && !column.Hideable)))
        {
            return;
        }

        var filterRemoved = false;
        if (visible)
        {
            _hidden.Remove(name);
        }
        else
        {
            _hidden.Add(name);

            // A filter on a column the user can no longer see would leave rows hidden with no way to clear it, unless
            // another visible filter box on the same key still shows it.
            foreach (var column in _columns.Where(column => column.ViewName == name))
            {
                if (_filters.TryGetValue(column.Key, out var text) && FilterFits(column.Key, text))
                    continue;

                filterRemoved |= _filters.Remove(column.Key);
                _filterFromPicker.Remove(column.Key);
            }
        }

        RefreshHiddenView();

        // The menu belongs to the toolbar, so the table has to ask for its own render to hide the headings and cells, and a
        // column that draws its own heading has to be told.
        StateHasChanged();
        ViewChanged?.Invoke();
        if (filterRemoved)
        {
            _page = 1;
            await LoadAsync();
        }

        await SaveStateAsync();
    }

    internal bool IsSelected(T item) =>
        SelectionMode != QuasarTableSelectionMode.None && SelectionKeyOf(item) is { } key && _selected.ContainsKey(key);

    // The same, for a row whose RowKey text the caller already has (RawKeyOf), so a render asks RowKey once for each row.
    internal bool IsSelected(T item, string? rawKey)
    {
        if (SelectionMode == QuasarTableSelectionMode.None || item is null)
            return false;

        object? key = RowKey is null ? item : rawKey;
        return key is not null && _selected.ContainsKey(key);
    }

    // What RowKey gives for a row: null without RowKey, for a null row, or when RowKey gave null.
    internal string? RawKeyOf(T item) => RowKey is null || item is null ? null : RowKey(item);

    // A row with no key (RowKey gave null, or a null row without RowKey) cannot be selected: it has nothing to be found by.
    internal object? SelectionKeyOf(T item)
    {
        if (item is null)
            return null;

        if (RowKey is null)
            return item;

        return RowKey(item);
    }

    // Written once per connection when a row with no key is met where selection needs one.
    private void ReportNoSelectionKey()
    {
        if (Warnings.Claim("selection-key", "null"))
            Warnings.Warning($"Quasar {Warnings.Category}: a row has no key (a null row, or RowKey gave null), so it cannot be selected.");
    }

    internal string RowClassFor(T item, int index, bool selected, bool expanded)
    {
        var builtIn = QuasarTableStatics.BuiltInRowClasses[(OnRowClick.HasDelegate || OnRowMouseClick.HasDelegate ? 1 : 0) | (selected ? 2 : 0) | (expanded ? 4 : 0)];
        if (RowClass is null)
            return builtIn;

        var extra = RowClass(item, index)?.Trim();
        return string.IsNullOrEmpty(extra) ? builtIn : $"{builtIn} {extra}";
    }

    // The row's own attributes: the caller's RowAttributes, checked, plus the row-click handler. The handler goes in
    // here and not in the markup as @onquasarrowclick: written that way in this project the Razor compiler printed it as
    // literal text and wired no handler (seen in a bUnit render), and registering the event with an [EventHandler]
    // attribute on a type in this assembly did not change that (tried: the row had no handler at all). A handler passed
    // as an attribute value is wired as an event (seen in a bUnit render), which is what the quasarrowclick event from
    // quasar-ui.js needs.
    //
    // The markup reads the dictionary straight away, row by row, and the renderer copies each entry into its own
    // frames, so one scratch dictionary serves every row instead of a new one for each row on each render.
    internal IReadOnlyDictionary<string, object>? RowAttributesFor(T item, int index, object? key = null)
    {
        var attributes = RowAttributes?.Invoke(item);
        attributes = attributes is not null && attributes.Count > 0 ? DropRefusedAttributes(attributes, ref _keptRowAttributes, "RowAttributes", "RowClass") : null;

        if (!OnRowClick.HasDelegate && !OnRowMouseClick.HasDelegate)
            return attributes;

        var combined = _rowAttributeScratch ??= new Dictionary<string, object>(StringComparer.Ordinal);
        combined.Clear();
        if (attributes is not null)
        {
            foreach (var (name, value) in attributes)
                combined[name] = value;
        }

        if (OnRowClick.HasDelegate)
        {
            // The row's click handler as the object the attribute list holds. A row with a usable key keeps one box while it is
            // drawn, so a table of many rows boxes no handler on each render.
            if (key is string text)
            {
                var handlers = HandlersFor(text);
                var boxed = handlers.ClickBoxed ??= RowClickHandler(item, text);
                combined[RowClickEventName] = boxed;
            }
            else
            {
                combined[RowClickEventName] = RowClickHandler(item, null);
            }

            // The row's own handler ends the event there, so a table drawn inside a cell of this row does not also raise
            // this row's OnRowClick. This is the attribute that @onclick:stopPropagation writes for a click.
            combined[RowClickStopName] = QuasarTableStatics.BoxedTrue;
        }

        if (OnRowMouseClick.HasDelegate)
        {
            if (key is string mouseText)
            {
                var handlers = HandlersFor(mouseText);
                handlers.MouseClickIndex = index;
                var boxed = handlers.MouseClickBoxed ??= EventCallback.Factory.Create<MouseEventArgs>(this, args => MouseRowClickByKeyAsync(mouseText, handlers.MouseClickIndex, args));
                combined[RowMouseClickEventName] = boxed;
            }
            else
            {
                combined[RowMouseClickEventName] = EventCallback.Factory.Create<MouseEventArgs>(this, args => MouseRowClickAsync(item, index, args));
            }
        }

        return combined;
    }

    private Dictionary<string, object>? _rowAttributeScratch;
    private Dictionary<string, object>? _keptCellAttributes;

    // The extra class of a body cell of a column that has a CellClass. The page's function is called for each cell as the table draws it.
    internal string? CellClassFor(QuasarTableColumnInfo<T> column, T item) =>
        column.CellClass is null ? null : column.CellClass(item)?.Trim();

    // The extra attributes of a body cell of a column that has CellAttributes, checked as RowAttributes are. The cell's own class,
    // data-label and hidden are drawn after them and win.
    internal IReadOnlyDictionary<string, object>? CellAttributesFor(QuasarTableColumnInfo<T> column, T item)
    {
        var attributes = column.CellAttributes?.Invoke(item);
        return attributes is not null && attributes.Count > 0
            ? DropRefusedAttributes(attributes, ref _keptCellAttributes, "CellAttributes", "CellClass")
            : null;
    }
    private Dictionary<string, object>? _keptRowAttributes;

    private const string RowClickEventName = "onquasarrowclick";
    private const string RowClickStopName = "__internal_stopPropagation_onquasarrowclick";
    private const string RowMouseClickEventName = "onclick";

    // An attribute the table owns, or a name that is not an attribute name, is dropped and written to the log; the row draws
    // with the others. The rows of a page share their attribute names, so the common case, nothing to drop, allocates nothing.
    private IReadOnlyDictionary<string, object>? DropRefusedAttributes(IReadOnlyDictionary<string, object> attributes, ref Dictionary<string, object>? scratch, string source, string classSource)
    {
        var refused = false;
        foreach (var name in attributes.Keys)
        {
            if (RefusalOf(name, classSource) is not null)
            {
                refused = true;
                break;
            }
        }

        if (!refused)
            return attributes;

        // One reused dictionary: the renderer copies the attributes into the row while it draws it, before the next row asks,
        // so a mistake that lasts allocates nothing per row or per render (the same reason the row-click scratch is reused).
        var kept = scratch ??= new Dictionary<string, object>(StringComparer.Ordinal);
        kept.Clear();
        foreach (var (name, value) in attributes)
        {
            var reason = RefusalOf(name, classSource);
            if (reason is null)
            {
                kept[name] = value;
                continue;
            }

            if (Warnings.Claim(source == "RowAttributes" ? "attribute" : "cell-attribute", name))
            {
                Warnings.Warning(
                    $"Quasar {Warnings.Category}: {source} cannot set '{QuasarWarnings.Clean(name)}' ({reason}). It is left out; the {(source == "RowAttributes" ? "row" : "cell")} keeps its other attributes.");
            }
        }

        return kept.Count > 0 ? kept : null;
    }

    private static string? RefusalOf(string name, string classSource)
    {
        if (QuasarTableStatics.ReservedRowAttributes.Contains(name)
            || name.AsSpan().StartsWith("data-quasar-", StringComparison.OrdinalIgnoreCase)
            || name.AsSpan().StartsWith("__internal_", StringComparison.OrdinalIgnoreCase))
        {
            return $"the table owns that attribute; use {classSource} to add classes";
        }

        // Every name that starts with "on" is refused, so no event handler can be written in as an attribute. That also
        // covers a name that is no event, such as "online", and the message says so.
        if (name.Length > 2 && name.AsSpan().StartsWith("on", StringComparison.OrdinalIgnoreCase))
            return $"a name that starts with 'on' is refused, because it could be an event handler; use {classSource} to add classes";

        if (QuasarTableStatics.PresentationalRowAttributes.Contains(name))
            return $"the table owns the look of its rows; use {classSource} and a CSS class";

        if (QuasarTableStatics.GridOnlyRowAttributes.Contains(name))
            return "it is not valid on a row of a table; the row's checkbox shows selection, and the button that opens a detail row carries aria-expanded";

        // A name is written into the page as it is, so it may hold only the characters an attribute name can.
        return name.Length == 0 || !IsAttributeName(name)
            ? "an attribute name starts with a letter or '_' and may hold only letters, digits, '-', '_', ':' and '.'"
            : null;
    }

    // The first character is a letter or '_': the browser's setAttribute refuses a name that starts with a digit, '-', '.'
    // or ':', and that would stop the whole render.
    private static bool IsAttributeName(string name)
    {
        if (!(char.IsAsciiLetter(name[0]) || name[0] == '_'))
            return false;

        foreach (var character in name)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or ':' or '.'))
                return false;
        }

        return true;
    }

    // The marker the row-click script looks for, present only when the table has a row click handler.
    internal string? RowClickMarker => OnRowClick.HasDelegate ? "true" : null;

    // "all", "mixed" or "none", for the rows on the current page.
    internal string PageSelectionState
    {
        get
        {
            if (_items.Count == 0)
                return "none";

            int count = 0, selectable = 0;
            foreach (var item in _items)
            {
                if (SelectionKeyOf(item) is not { } key)
                    continue;

                selectable++;
                if (_selected.ContainsKey(key))
                    count++;
            }

            if (count == 0)
                return "none";

            return count == selectable ? "all" : "mixed";
        }
    }

    // The select-all state a render drew, kept for the sync that follows that render, so the rows are walked once for both.
    private string? _drawnPageSelection;

    // The state to draw now. It is remembered for OnAfterRenderAsync, which pushes it to the checkbox.
    internal string DrawnPageSelectionState => _drawnPageSelection = PageSelectionState;

    internal Task SelectRowAsync(T item, bool selected)
    {
        // A click on an earlier handler id or a forged event can arrive after selection was turned off, name a row the table
        // no longer shows (filtered out or deleted), or carry a row object from an older render. A row is selected only when
        // the table shows it now, and the selection keeps the row object the table shows, not the one the handler captured.
        if (SelectionMode == QuasarTableSelectionMode.None)
            return Task.CompletedTask;

        if (SelectionKeyOf(item) is not { } key)
        {
            ReportNoSelectionKey();
            return Task.CompletedTask;
        }

        if (selected)
        {
            // Without RowKey the key is the row object itself, so a table whose rows are rebuilt as new objects would refuse
            // every click that arrives just after a refresh: there the captured row is used. With RowKey a row whose key is
            // gone is refused.
            if (TryCurrentRow(key, out var current))
                item = current;
            else if (RowKey is not null)
                return Task.CompletedTask;
        }

        if (SelectionMode == QuasarTableSelectionMode.Single)
            _selected.Clear();

        if (selected)
            _selected[key] = item;
        else
            _selected.Remove(key);

        Announce(SelectionAnnouncement, "{0} selected", _selected.Count.ToString(System.Globalization.CultureInfo.CurrentCulture));
        return SelectedItemsChanged.InvokeAsync(_selected.Values.ToList());
    }

    internal Task SelectPageAsync(bool selected)
    {
        // Select all exists only in multiple selection; an earlier handler id can still arrive after the mode changed.
        if (SelectionMode != QuasarTableSelectionMode.Multiple)
            return Task.CompletedTask;

        foreach (var item in _items)
        {
            if (SelectionKeyOf(item) is not { } key)
                continue;

            if (selected)
                _selected[key] = item;
            else
                _selected.Remove(key);
        }

        Announce(SelectionAnnouncement, "{0} selected", _selected.Count.ToString(System.Globalization.CultureInfo.CurrentCulture));
        return SelectedItemsChanged.InvokeAsync(_selected.Values.ToList());
    }

    // The parameter is applied when the caller passes a different collection, so a
    // parent that keeps passing its starting selection does not undo the user's clicks.
    // The row the table shows now for this key: the rows of this render (a paged table's page, or every filtered row of a
    // local windowed table), or the loaded blocks of a server window.
    internal bool TryCurrentRow(object key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T row)
    {
        foreach (var item in _items)
        {
            if (Equals(SelectionKeyOf(item), key))
            {
                row = item;
                return true;
            }
        }

        return TryLoadedRow(key, out row);
    }

    // A table that loads rows in blocks looks in them; others have no rows outside _items.
    internal virtual bool TryLoadedRow(object key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T row)
    {
        row = default;
        return false;
    }

    // Deselects the rows the table does not show now, unless the page asked to keep them. "Shown" is the rows the table holds after
    // a filter, search, sort and page: _items (a local table keeps every filtered row of a scrolling grid there), and a server
    // window's loaded blocks. A row that is still shown but is now a different object (same RowKey) is refreshed to it. Returns
    // true when the selection got smaller; the caller then raises SelectedItemsChanged through RaisePrunedSelection.
    internal bool PruneHiddenSelection()
    {
        if (KeepHiddenSelection || SelectionMode == QuasarTableSelectionMode.None || _selected.Count == 0)
            return false;

        // One pass over the rows shown, so a large selection and a large table do not cost one scan per selected row.
        var shown = new Dictionary<object, T>();
        foreach (var item in ShownRows())
        {
            if (SelectionKeyOf(item) is { } shownKey)
                shown[shownKey] = item;
        }

        List<object>? gone = null;
        List<(object Key, T Row)>? fresh = null;
        foreach (var (key, selected) in _selected)
        {
            if (shown.TryGetValue(key, out var current))
            {
                if (!ReferenceEquals(current, selected))
                    (fresh ??= []).Add((key, current));
            }
            else
            {
                (gone ??= []).Add(key);
            }
        }

        if (fresh is not null)
        {
            foreach (var (key, row) in fresh)
                _selected[key] = row;
        }

        if (gone is null)
            return false;

        foreach (var key in gone)
            _selected.Remove(key);

        return true;
    }

    // The rows the table shows now: the rows of this render (a paged table's page, or every filtered row of a local scrolling
    // grid). A grid that loads blocks from a server adds the blocks it holds.
    internal virtual IEnumerable<T> ShownRows() => _items;

    // Tells the page the selection got smaller after PruneHiddenSelection. The table is drawing or loading when it prunes, so the
    // callback runs after that, and a handler that throws is logged and does not end the connection.
    internal void RaisePrunedSelection()
    {
        Announce(SelectionAnnouncement, "{0} selected", _selected.Count.ToString(System.Globalization.CultureInfo.CurrentCulture));
        _ = InvokeAsync(async () =>
        {
            try
            {
                await SelectedItemsChanged.InvokeAsync(_selected.Values.ToList());
            }
            catch (Exception ex)
            {
                Warnings.Error($"Quasar {Warnings.Category}: the SelectedItemsChanged handler threw.", ex);
            }
        });
    }

    // Set when the page passed a new SelectedItems, so a local table prunes it against the rows it shows even when its rows did not change.
    internal bool _selectionApplied;

    internal void SyncSelectionFromParameter()
    {
        if (SelectedItems is null || ReferenceEquals(SelectedItems, _appliedSelection))
            return;

        _appliedSelection = SelectedItems;
        _selectionApplied = true;
        _selected.Clear();
        foreach (var item in SelectedItems)
        {
            if (SelectionKeyOf(item) is { } key)
                _selected[key] = item;
            else
                ReportNoSelectionKey();
        }
    }

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        ForgetUnusedRowHandlers();

        if (_columnsChanged)
        {
            // The columns take their parameters after the table has drawn, so totals and differences worked out in that draw
            // may come from a column's old Property, Format or Aggregate, or miss a column that just arrived.
            // A column that arrived or changed its title or group also changes which titles a QuasarTableCell hides.
            _columnsChanged = false;
            RefreshHiddenView();
            OnDataApplied();
            StateHasChanged();
        }

        if (_sortSelectorChanged)
        {
            _sortSelectorChanged = false;
            if (LoadData is null)
            {
                var rows = LocalRows();
                if (!LocalPassStillHolds(rows))
                {
                    ApplyLocal(rows);
                    StateHasChanged();
                }
            }
        }

        // Rows with no way to draw their cells: no RowTemplate, and not every column has a cell. The columns register after the
        // table's first draw, so this is asked once they have; a draw before that would call a table with property columns empty.
        // A table that lists the records across has its own warning for this.
        if (!Sideways && _items.Count > 0 && RowTemplate is null && !OwnsColumns && Warnings.Claim("no-cells"))
        {
            Warnings.Warning(
                "Quasar " + Warnings.Category + ": the table has rows but nothing draws their cells, so its body is empty. Give the table a RowTemplate, or give every column a Property, CellText or CellTemplate.");
        }

        if (_focusColumnId is { } focusId)
        {
            _focusColumnId = null;
            try
            {
                await Js.InvokeVoidAsync("quasarUi.focus", CancellationToken.None, focusId);
            }
            catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
            {
                // Focus is a courtesy; the column has already moved.
            }
        }

        // A native checkbox shows the mixed state only through a script property. A windowed table has no select-all. While
        // the checkbox is not drawn, what was pushed is forgotten: the one drawn again later is a new element with no mixed
        // look, and must be told again.
        // (A table draws it in its header row, which needs HeaderContent; a compare table draws it in its corner cell.)
        if (SelectionMode != QuasarTableSelectionMode.Multiple || Virtualized || (HeaderContent is null && !Sideways))
        {
            _syncedSelectAll = null;
            _drawnPageSelection = null;
        }
        else
        {
            var state = _drawnPageSelection ?? PageSelectionState;
            _drawnPageSelection = null;
            if (!string.Equals(state, _syncedSelectAll, StringComparison.Ordinal))
            {
                try
                {
                    await Js.InvokeVoidAsync("quasarUi.setIndeterminate", CancellationToken.None, _selectAllId, state == "mixed");

                    // Recorded only once the script has taken it, so a failed call is tried again by the next render.
                    _syncedSelectAll = state;
                }
                catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or OperationCanceledException)
                {
                    // The mixed look is a refinement; the checked state is still reported.
                }
            }
        }

        // A spanning row's colspan counts the columns the server drew; CSS priority hiding removes some of them without C#
        // knowing the viewport, so the browser narrows the span to the columns actually visible.
        try
        {
            await Js.InvokeVoidAsync("quasarUi.syncTableSpans", CancellationToken.None, TableHost);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The span sync is a refinement: a browser without the script, or a test host with strict interop, keeps the
            // colspan the server drew.
        }
    }


    // True when the columns draw the cells and the headings themselves, which is what lets them be moved.
    internal bool OwnsColumns => RowTemplate is null && _columns.Count > 0 && _columns.TrueForAll(column => column.Cell is not null);

    // A footer or an edit row is written in a fixed order, so columns stay put when either is used.
    internal bool CanReorder => OwnsColumns && Rich is { Reorderable: true, FooterContent: null, EditTemplate: null };

    // The column order the user chose, by view name (QuasarTableColumnInfo.ViewName).
    internal readonly List<string> _order = [];
    internal string? _focusColumnId;

    // The columns in the order the user chose, then any new ones in the order they were written.
    internal List<QuasarTableColumnInfo<T>> OrderedColumns()
    {
        var ordered = _columns.ToList();
        if (_order.Count == 0 || !CanReorder)
            return ordered;

        return [.. ordered.OrderBy(column =>
        {
            var index = _order.IndexOf(column.ViewName);
            return index < 0 ? int.MaxValue : index;
        })];
    }

    internal List<QuasarTableColumnInfo<T>> ChooserColumns() =>
        (CanReorder ? OrderedColumns() : _columns.Where(column => column.Hideable).ToList())
            .DistinctBy(column => column.ViewName, StringComparer.Ordinal).ToList();

    // What the column menu calls a column: its title, or, when another column of the menu has the same title (columns of
    // the same name in different groups), the group's title and its own, so the entries can be told apart.
    internal static string ChooserLabel(QuasarTableColumnInfo<T> column, List<QuasarTableColumnInfo<T>> listed)
    {
        foreach (var other in listed)
        {
            if (!ReferenceEquals(other, column) && string.Equals(other.Title, column.Title, StringComparison.Ordinal))
                return column.ViewName;
        }

        return column.Title;
    }

    /// <summary>
    /// Moves the column with this title one place earlier (-1) or later (1), past any column that is hidden. When columns
    /// in different <see cref="QuasarTableColumnGroup"/> elements share a title, name one with the group's title in front,
    /// as the column menu shows it, for example "CPU › Max".
    /// Call it from the component's own context (for example inside <c language="csharp">InvokeAsync</c> in the page), as
    /// it changes the table and re-renders it.
    /// </summary>
    public Task MoveColumnAsync(string title, int delta) =>
        MoveColumnCoreAsync(ViewNameOf(title) ?? title, delta, fromMenu: false);

    // A page names a column by its title. A column in a group is known to the view by the group's title and its own, so
    // the name is looked up: as a view name first, then as the title of the first column that has it.
    private string? ViewNameOf(string title) =>
        _columns.Find(column => string.Equals(column.ViewName, title, StringComparison.Ordinal))?.ViewName
        ?? _columns.Find(column => string.Equals(column.Title, title, StringComparison.Ordinal))?.ViewName;

    internal async Task MoveColumnCoreAsync(string name, int delta, bool fromMenu)
    {
        if (!CanReorder)
            return;

        var names = OrderedColumns().Select(column => column.ViewName).Distinct(StringComparer.Ordinal).ToList();
        var index = names.IndexOf(name);
        var step = Math.Sign(delta);
        if (step == 0)
            return;

        var target = index + step;

        // A hidden column takes no room, so a move from a heading steps over it. The menu lists every column.
        while (!fromMenu && target >= 0 && target < names.Count && _hidden.Contains(names[target]))
            target += step;

        if (index < 0 || target < 0 || target >= names.Count)
            return;

        (names[index], names[target]) = (names[target], names[index]);
        var moved = _columns.Find(column => string.Equals(column.ViewName, name, StringComparison.Ordinal));
        await ApplyColumnOrderAsync(names, fromMenu && moved is not null ? moved.Id + (step < 0 ? "-up" : "-down") : moved?.Id);
    }

    internal Task ApplyColumnOrderAsync(List<string> names, string? focusId)
    {
        _order.Clear();
        _order.AddRange(names);
        _focusColumnId = focusId;

        // A heading's key press reaches here through the column, so the table has to ask for its own render.
        StateHasChanged();
        return SaveStateAsync();
    }

    internal string? _dragColumn;
    internal int _dragRow = -1;
    internal T? _dragItem;

    internal void BeginColumnDrag(string name) => _dragColumn = name;

    internal void EndDrag()
    {
        _dragColumn = null;
        _dragRow = -1;
        _dragItem = default;
    }

    // The dragged column takes the place of the one it is dropped on, and the columns between shift over by one.
    internal async Task DropColumnAsync(string target)
    {
        var from = _dragColumn;
        EndDrag();
        if (from is null || !CanReorder || string.Equals(from, target, StringComparison.Ordinal))
            return;

        var names = OrderedColumns().Select(column => column.ViewName).Distinct(StringComparer.Ordinal).ToList();
        var source = names.IndexOf(from);
        var destination = names.IndexOf(target);
        if (source < 0 || destination < 0)
            return;

        names.RemoveAt(source);
        names.Insert(destination, from);
        await ApplyColumnOrderAsync(names, null);
    }


    // The columns a spanning row (detail, group heading, window spacer, placeholder) covers: the shown ones only, because a
    // hidden cell is taken out of the table's grid, plus the selection and reorder columns.
    internal int ColumnSpan => Math.Max(1, ShownColumnCount + (SelectionMode != QuasarTableSelectionMode.None ? 1 : 0) + (Rich is { RowReorderShown: true } ? 1 : 0));

    private int ShownColumnCount
    {
        get
        {
            // A hidden column's heading is hidden, and so are its cells (the table's own cells and a QuasarTableCell in a
            // RowTemplate), so the shown headings are the columns of the table's grid.
            if (_hiddenView.Count == 0)
                return _columns.Count;

            var shown = 0;
            foreach (var column in _columns)
            {
                if (!_hiddenView.Contains(column.ViewName))
                    shown++;
            }

            return shown;
        }
    }


    internal readonly List<(string Key, bool Descending)> _thenBy = [];

    internal bool SecondarySortDescending(string key) =>
        _thenBy.Exists(entry => entry.Descending && string.Equals(entry.Key, key, StringComparison.Ordinal));

    internal int SecondarySortRank(string key)
    {
        var index = _thenBy.FindIndex(entry => string.Equals(entry.Key, key, StringComparison.Ordinal));
        return index < 0 ? 0 : index + 2;
    }

    // The chosen order, with the groups first when the table is grouped.
    internal IEnumerable<T> Ordered(IEnumerable<T> source)
    {
        var groupBy = Rich?.GroupBy;
        IOrderedEnumerable<T>? ordered = groupBy is null ? null : source.OrderBy(groupBy, StringComparer.CurrentCultureIgnoreCase);

        void Add(string? key, bool descending)
        {
            if (key is null || !_sorters.TryGetValue(key, out var registration) || registration.Selector is not { } selector)
                return;

            var comparer = descending ? QuasarNullsLastComparer.Descending : QuasarNullsLastComparer.Ascending;
            ordered = ordered is null ? source.OrderBy(selector, comparer) : ordered.ThenBy(selector, comparer);
        }

        Add(_sortKey, _descending);
        foreach (var (key, descending) in _thenBy)
            Add(key, descending);

        return ordered ?? source;
    }


    // A handler that throws must not turn a load error into an unhandled one.
    internal async Task ReportLoadErrorAsync(Exception error)
    {
        try
        {
            await OnLoadError.InvokeAsync(error);
        }
        catch (Exception handlerError) when (handlerError is not OperationCanceledException)
        {
            Warnings.Error($"Quasar {Warnings.Category}: the OnLoadError handler threw.", handlerError);
        }
    }

    /// <summary>
    /// Raised when something a column's heading shows changes outside the column's own parameters: the sort, a filter, the
    /// hidden columns, a restored saved view, or a table parameter the heading reads (ShowFilters, ColumnChooser, Resizable,
    /// FilterAllLabel, LoadData). A column re-renders only when its own parameters change, which is never true for one with
    /// only plain values such as a Title, so columns listen to this to keep the heading they draw current.
    /// </summary>
    internal event Action? ViewChanged;

    // For a derived table that changes the view itself (the grid's saved view).
    internal void RaiseViewChanged() => ViewChanged?.Invoke();

    /// <summary>True when rows come from <see cref="LoadData"/>, whose callback sorts them.</summary>
    internal bool UsesLoadData => LoadData is not null;

    /// <summary>
    /// Records that <paramref name="owner"/> can sort by <paramref name="key"/>. The selector sorts in-memory rows; it is
    /// null when <see cref="LoadData"/> sorts.
    /// </summary>
    internal void RegisterSort(object owner, string key, Func<T, object?>? selector)
    {
        var registered = _sorters.TryGetValue(key, out var previous) && previous.Selector is not null;
        if (_sorters.TryGetValue(key, out var existing) && !ReferenceEquals(existing.Owner, owner))
            WarnWhenKeyIsShared(key);

        // A new selector for the key the rows are ordered by is read by the pass that follows this render, because the pass of
        // this render read the old one (the column takes its parameters after the table has set its own).
        if (_sorters.TryGetValue(key, out previous) && ReferenceEquals(previous.Owner, owner) && !Equals(previous.Selector, selector)
            && (string.Equals(_sortKey, key, StringComparison.Ordinal) || _thenBy.Exists(entry => string.Equals(entry.Key, key, StringComparison.Ordinal))))
        {
            _sortSelectorChanged = true;
        }

        _sorters[key] = new SortRegistration(owner, selector);

        // The initial sort is set before the columns exist. Once its column provides a selector, sort the in-memory rows by it.
        if (!registered && selector is not null && LoadData is null
            && string.Equals(_sortKey, key, StringComparison.Ordinal))
        {
            _ = InvokeAsync(async () =>
            {
                if (_disposed)
                    return;

                try
                {
                    ApplyLocal();
                    ViewChanged?.Invoke();
                    StateHasChanged();
                }
                catch (Exception ex)
                {
                    await DispatchGuardedAsync(ex);
                }
            });
        }
    }

    private bool _sortSelectorChanged;

    /// <summary>
    /// Withdraws <paramref name="owner"/>'s registration of <paramref name="key"/>. When the active sort uses that key and
    /// no column provides it any more, the sort is cleared (with its Shift-click tie-breakers) and the rows are refreshed. A
    /// tie-breaker whose column is gone is taken out of the sort the same way.
    /// </summary>
    internal void UnregisterSort(object owner, string key)
    {
        if (_sorters.TryGetValue(key, out var registration) && ReferenceEquals(registration.Owner, owner))
            _sorters.Remove(key);

        if (!_disposed
            && (string.Equals(_sortKey, key, StringComparison.Ordinal)
                || _thenBy.Exists(entry => string.Equals(entry.Key, key, StringComparison.Ordinal))))
        {
            _ = DropSortWithoutColumnAsync();
        }
    }

    private async Task DropSortWithoutColumnAsync()
    {
        try
        {
            // Let the render that withdrew the key finish first, so a column that took the key over has registered it by
            // the time this checks.
            await Task.Yield();
            await InvokeAsync(async () =>
            {
                if (_disposed)
                    return;

                // A key no column offers would otherwise still reach LoadData and still order the rows.
                var changed = _thenBy.RemoveAll(entry => !_sorters.ContainsKey(entry.Key)) > 0;
                if (_sortKey is not null && !_sorters.ContainsKey(_sortKey))
                {
                    _sortKey = null;
                    _descending = false;
                    _thenBy.Clear();
                    changed = true;
                }

                if (!changed)
                    return;

                _page = 1;
                ViewChanged?.Invoke();
                await LoadAsync();
            });
        }
        catch (Exception ex)
        {
            await DispatchGuardedAsync(ex);
        }
    }

    internal string SortDirection(string key)
    {
        if (!string.Equals(_sortKey, key, StringComparison.Ordinal))
            return "none";
        return _descending ? "descending" : "ascending";
    }

    internal async Task SortAsync(string key, bool initialDescending, bool additive = false)
    {
        // Only a key a sortable column registered: an earlier handler id can arrive after the column stopped sorting, and the
        // key would otherwise reach LoadData.
        if (!_sorters.ContainsKey(key))
            return;

        if (additive && Rich is not null && _sortKey is not null && !string.Equals(_sortKey, key, StringComparison.Ordinal))
        {
            // Shift-click: add the column, then reverse it, then take it out again.
            var index = _thenBy.FindIndex(entry => string.Equals(entry.Key, key, StringComparison.Ordinal));
            if (index < 0)
            {
                _thenBy.Add((key, initialDescending));
            }
            else if (_thenBy[index].Descending == initialDescending)
            {
                _thenBy[index] = (key, !initialDescending);
            }
            else
            {
                _thenBy.RemoveAt(index);
            }
        }
        else if (string.Equals(_sortKey, key, StringComparison.Ordinal))
        {
            _descending = !_descending;
        }
        else
        {
            _sortKey = key;
            _descending = initialDescending;
            _thenBy.Clear();
        }

        _page = 1;
        ViewChanged?.Invoke();
        await LoadAsync();
        AnnounceSort();
        await SaveStateAsync();
    }

    // Announces the whole sort chain, so a tie-breaker added, reversed or removed is reported as the table now sorts.
    private void AnnounceSort()
    {
        if (_sortKey is null)
            return;

        var title = _columns.Find(column => string.Equals(column.Key, _sortKey, StringComparison.Ordinal))?.Title ?? _sortKey;
        if (_thenBy.Count == 0)
        {
            Announce(SortAnnouncement, "Sorted by {0}, {1}", title, _descending ? (DescendingText ?? "descending") : (AscendingText ?? "ascending"));
            return;
        }

        var parts = new List<string> { $"{title} {(_descending ? (DescendingText ?? "descending") : (AscendingText ?? "ascending"))}" };
        foreach (var (key, descending) in _thenBy)
        {
            var then = _columns.Find(column => string.Equals(column.Key, key, StringComparison.Ordinal))?.Title ?? key;
            parts.Add($"{then} {(descending ? (DescendingText ?? "descending") : (AscendingText ?? "ascending"))}");
        }

        Announce(SortChainAnnouncement, "Sorted by {0}", string.Join(", ", parts));
    }

    internal async Task SetPageAsync(int page)
    {
        var pageCount = Math.Max(1, (int)Math.Ceiling(_totalItems / (double)EffectivePageSize));
        page = Math.Clamp(page, 1, pageCount);
        if (page == _page)
            return;

        _page = page;
        await LoadAsync();
        var pagesNow = Math.Max(1, (int)Math.Ceiling(_totalItems / (double)EffectivePageSize));
        Announce(PageAnnouncement, "Page {0} of {1}", _page.ToString(System.Globalization.CultureInfo.CurrentCulture), pagesNow.ToString(System.Globalization.CultureInfo.CurrentCulture));
    }

    // The row listens for the quasarrowclick event that quasar-ui.js raises for a click that did not start in an
    // interactive element of the row, not for the raw click. The tests call this form for a row without a key.
    internal EventCallback<EventArgs> RowClickHandler(T item) => RowClickHandler(item, null);

    // A row with a usable key (the text KeyOf gave) keeps one handler for as long as it is drawn, and the handler finds the row by
    // its key when the click comes, so a table of many rows builds no handler per row on each render. A row without a usable key
    // (no RowKey, or a key that is missing or given twice) gets a handler that holds the row itself.
    internal EventCallback<EventArgs> RowClickHandler(T item, object? key)
    {
        if (!OnRowClick.HasDelegate)
            return default;

        if (key is string text)
        {
            var handlers = HandlersFor(text);
            return handlers.Click ??= EventCallback.Factory.Create<EventArgs>(this, () => ClickRowByKeyAsync(text));
        }

        return EventCallback.Factory.Create<EventArgs>(this, () => ClickRowAsync(item));
    }

    // The handlers of the rows drawn by the last render, by row key. A pass is one drawn set of rows (BeginRowKeys starts it); a row
    // not drawn in the latest pass loses its handlers once the render is done.
    internal sealed class RowHandlers
    {
        internal int Pass;
        internal EventCallback<EventArgs>? Click;

        // The same handler as Click, boxed once for the attribute list the row is drawn from.
        internal object? ClickBoxed;

        // The mouse click handler, boxed once for the attribute list the row is drawn from.
        internal object? MouseClickBoxed;

        // The row's place in the list as the last draw saw it, for the boxed handler above.
        internal int MouseClickIndex;
        internal EventCallback<DragEventArgs>? DragStart;
        internal EventCallback<DragEventArgs>? Drop;
    }

    private readonly Dictionary<string, RowHandlers> _rowHandlers = new(StringComparer.Ordinal);
    private readonly List<string> _unusedHandlerKeys = [];
    private int _drawPass;

    internal RowHandlers HandlersFor(string key)
    {
        if (!_rowHandlers.TryGetValue(key, out var handlers))
            _rowHandlers[key] = handlers = new RowHandlers();

        handlers.Pass = _drawPass;
        return handlers;
    }

    private void ForgetUnusedRowHandlers()
    {
        if (_rowHandlers.Count == 0)
            return;

        _unusedHandlerKeys.Clear();
        foreach (var (key, handlers) in _rowHandlers)
        {
            if (handlers.Pass != _drawPass)
                _unusedHandlerKeys.Add(key);
        }

        foreach (var key in _unusedHandlerKeys)
            _rowHandlers.Remove(key);
    }

    // The row with this key, as the table shows it now; a key that is gone is refused.
    private Task ClickRowByKeyAsync(string key) =>
        TryCurrentRow(key, out var current) ? OnRowClick.InvokeAsync(current) : Task.CompletedTask;

    // The place of the row with this key among the rows the table holds now.
    internal bool TryCurrentIndex(string key, out int index)
    {
        for (index = 0; index < _items.Count; index++)
        {
            if (Equals(SelectionKeyOf(_items[index]), key))
                return true;
        }

        index = -1;
        return false;
    }

    // The row the table shows now is passed on. Without RowKey a row rebuilt as a new object cannot be found again, so the
    // captured row is used; with RowKey a row whose key is gone is refused.
    private Task ClickRowAsync(T item)
    {
        if (SelectionKeyOf(item) is { } key && TryCurrentRow(key, out var current))
            return OnRowClick.InvokeAsync(current);

        return RowKey is null ? OnRowClick.InvokeAsync(item) : Task.CompletedTask;
    }

    // The mouse click callback. A row with a usable key keeps one handler while it is drawn and finds the row again when the
    // click comes; the index is the one its last draw used, which is also the item's place in a windowed list.
    private Task MouseRowClickByKeyAsync(string key, int index, MouseEventArgs args)
    {
        if (!TryCurrentRow(key, out var current))
            return Task.CompletedTask;

        return OnRowMouseClick.InvokeAsync(new QuasarTableRowClickEventArgs<T>(current, index, args));
    }

    private Task MouseRowClickAsync(T item, int index, MouseEventArgs args) =>
        OnRowMouseClick.InvokeAsync(new QuasarTableRowClickEventArgs<T>(item, index, args));

    // Rows are matched by position unless the caller supplies a stable key.
    // Using the row object itself would throw when two rows compare equal.
    // Blazor throws while drawing when two siblings have the same key, so a key given twice in one drawn set (or not given)
    // is replaced by the row's position for that render. BeginRowKeys starts each drawn set.
    // Without RowKey a row has no key at all: Blazor then matches rows by position, which is what the position as a key did, and
    // the position is not boxed for every row on every render.
    internal object? KeyOf(T item, int index)
    {
        if (RowKey is null)
            return null;

        return KeyFor(item is null ? null : RowKey(item), index);
    }

    // The same, for a key the caller already asked RowKey for, so a table that draws a row's key in several places asks once.
    internal object? KeyFor(string? key, int index)
    {
        if (RowKey is null)
            return null;

        if (key is not null && _drawnKeys.Add(key))
            return key;

        if (Warnings.Claim("row-key", key is null ? "null" : "duplicate"))
        {
            Warnings.Warning(key is null
                ? $"Quasar {Warnings.Category}: RowKey gave no key for a row; rows without a key are matched by position."
                : $"Quasar {Warnings.Category}: RowKey gave the same key for more than one row; those rows are matched by position.");
        }

        return new QuasarDrawnPosition(index);
    }

    private readonly HashSet<object> _drawnKeys = [];

    // Starts a set of rows drawn side by side, whose keys must differ.
    internal void BeginRowKeys()
    {
        _drawnKeys.Clear();
        _drawPass++;
    }

    // Anything worked out from the rows (the totals, the differences) is forgotten when the rows are taken again.
    internal virtual void OnDataApplied()
    {
    }

    // The number of rows there are, which for a window onto a server is the total the server reported.
    internal int VisibleCount => Rich is { Windowed: true } && LoadData is not null ? _totalItems : _items.Count;

    internal void ApplyLocal() => ApplyLocal(LocalRows());

    private void ApplyLocal(IReadOnlyList<T> rows)
    {
        ApplyLocalCore(rows);
        OnDataApplied();
        _selectionApplied = false;
        if (PruneHiddenSelection())
            RaisePrunedSelection();
    }

    // The rows a load returned. A load that returns no list is a mistake in the page: it is written to the log and shown as no rows,
    // not thrown while drawing.
    internal IReadOnlyList<T> RowsOf(QuasarTableData<T> data)
    {
        if (data.Items is null && Warnings.Claim("load-items"))
            Warnings.Warning($"Quasar {Warnings.Category}: LoadData returned no list of rows, so the table shows none. Return an empty list for an empty page.");

        return data.Items ?? [];
    }

    // The in-memory rows as a list, read once per pass: a list as it is, any other sequence copied.
    private IReadOnlyList<T> LocalRows() => Items as IReadOnlyList<T> ?? (Items is null ? [] : Items.ToList());

    // One thing the in-memory rows are filtered or ordered by: a filter (Needle set) or the group or a sort key (Order set).
    // The filter text is read once here, so matching a row cuts no text and parses no rule for each row.
    private readonly record struct LocalRule(Func<T, object?> Read, string? Needle, IComparer<object?>? Order, QuasarTableFilter.Rule Filter = default);

    // What the last pass over in-memory rows worked from: the rows, its rules (as a list of plain values), the value every
    // rule read from every row, and the page. A later render of the page that changes none of them keeps the result.
    private T[] _localRows = [];
    private object?[] _localValues = [];

    // The place in the rows of every row the pass kept, in the order it shows them, so a render of equal values in new objects
    // can put the new objects in the same order without sorting again.
    private int[] _localOrder = [];

    // Lists the check on every render of the page fills and empties again, so it allocates none.
    private readonly List<LocalRule> _ruleScratch = [];
    private readonly List<object?> _signatureScratch = [];
    private object?[] _readScratch = [];
    private readonly List<object?> _localSignature = [];
    private int _localPage;
    private int _localPageSize;
    private bool _localVirtualized;
    private bool _localShowPager;

    // The rules of a pass: the filters first, then the group, then the sort and its tie-breakers, which is the order the
    // rows were always filtered and sorted in. The signature lists what each rule is, without its delegate.
    // The lists the caller gives are filled, so neither a pass nor the check that runs on every render of the page
    // allocates them: the filter and the group are handed on as the delegates they already are (a Func returning string is
    // a Func returning object), and the sort is a method, not a local function that would capture the lists.
    private void FillLocalRules(List<LocalRule> rules, List<object?> signature)
    {
        foreach (var (key, needle) in _filters)
        {
            if (FindColumn(key)?.FilterBy is { } filterBy)
            {
                rules.Add(new LocalRule(filterBy, needle, null, QuasarTableFilter.Rule.Parse(needle)));
                signature.Add("filter");
                signature.Add(key);
                signature.Add(needle);
            }
        }

        if (Rich?.GroupBy is { } groupBy)
        {
            rules.Add(new LocalRule(groupBy, null, QuasarTableParts.GroupOrder));
            signature.Add("group");
        }

        AddSortRule(rules, signature, _sortKey, _descending);
        foreach (var (key, descending) in _thenBy)
            AddSortRule(rules, signature, key, descending);
    }

    private QuasarTableColumnInfo<T>? FindColumn(string key)
    {
        foreach (var column in _columns)
        {
            if (string.Equals(column.Key, key, StringComparison.Ordinal))
                return column;
        }

        return null;
    }

    private void AddSortRule(List<LocalRule> rules, List<object?> signature, string? key, bool descending)
    {
        if (key is null || !_sorters.TryGetValue(key, out var registration) || registration.Selector is not { } selector)
            return;

        rules.Add(new LocalRule(selector, null, descending ? QuasarNullsLastComparer.Descending : QuasarNullsLastComparer.Ascending));
        signature.Add("sort");
        signature.Add(key);
        signature.Add(descending ? QuasarTableStatics.BoxedTrue : QuasarTableStatics.BoxedFalse);
    }

    // Reads the value of every rule for one row, and says whether the row passes the filters. A row that fails a filter is
    // read no further, as before.
    private static bool ReadRow(T item, List<LocalRule> rules, Span<object?> into)
    {
        var passed = true;
        for (var index = 0; index < rules.Count; index++)
        {
            if (!passed)
            {
                into[index] = QuasarTableParts.NotRead;
                continue;
            }

            var rule = rules[index];
            var value = rule.Read(item);
            into[index] = value;
            if (rule.Needle is not null && !QuasarTableFilter.Matches(value as string, rule.Filter))
                passed = false;
        }

        return passed;
    }

    // The order of two rows by the group and the sort keys; rows that tie keep their order in the list, as a stable sort does.
    private static int CompareRows(List<LocalRule> rules, object?[] values, int width, int left, int right)
    {
        for (var index = 0; index < width; index++)
        {
            if (rules[index].Order is not { } order)
                continue;

            var result = order.Compare(values[(left * width) + index], values[(right * width) + index]);
            if (result != 0)
                return result;
        }

        return left.CompareTo(right);
    }

    private void ApplyLocalCore(IReadOnlyList<T> rows)
    {
        // The check that runs on every render of the page fills the same lists, so a pass here allocates no new ones.
        var signature = _signatureScratch;
        var rules = _ruleScratch;
        signature.Clear();
        rules.Clear();
        FillLocalRules(rules, signature);
        IReadOnlyList<T> shown;
        if (rules.Count == 0)
        {
            // Nothing to filter or order: the rows are paged in place, without copying the whole list.
            shown = rows;
            _localRows = [];
            _localValues = [];
            _localOrder = [];
        }
        else
        {
            // Every value a rule needs is read once, kept for the sort, and kept to tell a later render what this pass used.
            var width = rules.Count;
            var values = new object?[rows.Count * width];
            var kept = new List<int>(rows.Count);
            for (var row = 0; row < rows.Count; row++)
            {
                if (ReadRow(rows[row], rules, values.AsSpan(row * width, width)))
                    kept.Add(row);
            }

            if (rules.Exists(static rule => rule.Order is not null))
                kept.Sort((left, right) => CompareRows(rules, values, width, left, right));

            var list = new List<T>(kept.Count);
            foreach (var row in kept)
                list.Add(rows[row]);

            shown = list;
            _localRows = [.. rows];
            _localValues = values;
            _localOrder = [.. kept];
        }

        // What this pass worked from, in a list the table owns: it is read by the check on the next render.
        _localSignature.Clear();
        _localSignature.AddRange(signature);
        _totalItems = shown.Count;
        _sortedAll = shown;
        _page = ClampPage(_page);
        _items = ShowPager || Virtualized ? Slice(shown) : shown;
        _localPage = _page;
        _localPageSize = EffectivePageSize;
        _localVirtualized = Virtualized;
        _localShowPager = ShowPager;
    }

    // True when the number of rows, the rules, every value the rules read from each row and the page are what the last pass used,
    // so its result still holds. What the pass decides (which rows are shown and in what order) depends on those values and nothing
    // else, so rows that are new objects with the same values do not need the pass again: they are put in the order it found. A row
    // changed in place reads a new value and fails the check. A pass without rules only pages the list, which costs less than this
    // check, so it is never skipped.
    private bool LocalPassStillHolds(IReadOnlyList<T> rows)
    {
        if (_localRows.Length == 0 || rows.Count != _localRows.Length
            || _page != _localPage || EffectivePageSize != _localPageSize || Virtualized != _localVirtualized
            || ShowPager != _localShowPager)
        {
            return false;
        }

        _ruleScratch.Clear();
        _signatureScratch.Clear();
        FillLocalRules(_ruleScratch, _signatureScratch);
        var rules = _ruleScratch;
        if (rules.Count == 0 || !SameSignature(_signatureScratch, _localSignature))
            return false;

        var width = rules.Count;
        if (_readScratch.Length < width)
            _readScratch = new object?[width];

        var read = _readScratch.AsSpan(0, width);
        var newObjects = false;
        for (var row = 0; row < rows.Count; row++)
        {
            var item = rows[row];
            var same = typeof(T).IsValueType
                ? EqualityComparer<T>.Default.Equals(item, _localRows[row])
                : ReferenceEquals(item, _localRows[row]);
            newObjects |= !same;

            ReadRow(item, rules, read);
            for (var index = 0; index < width; index++)
            {
                if (!Equals(read[index], _localValues[(row * width) + index]))
                    return false;
            }
        }

        // The scratch values hold the rows' values until the next check; they are let go so the table does not keep rows alive.
        read.Clear();
        if (newObjects)
            ShowNewObjectsInTheSameOrder(rows);

        return true;
    }

    private static bool SameSignature(List<object?> now, List<object?> before)
    {
        if (now.Count != before.Count)
            return false;

        for (var index = 0; index < now.Count; index++)
        {
            if (!Equals(now[index], before[index]))
                return false;
        }

        return true;
    }

    // The same rows, in the same order and on the same page, as new objects: the page is built again from them.
    private void ShowNewObjectsInTheSameOrder(IReadOnlyList<T> rows)
    {
        for (var row = 0; row < rows.Count; row++)
            _localRows[row] = rows[row];

        var total = _localOrder.Length;
        var allRows = Virtualized || !ShowPager;
        var start = allRows ? 0 : (_page - 1) * EffectivePageSize;
        var end = allRows ? total : Math.Min(total, start + EffectivePageSize);
        var page = new List<T>(Math.Max(0, end - start));
        var sorted = new List<T>(total);
        for (var position = 0; position < total; position++)
        {
            var row = rows[_localOrder[position]];
            sorted.Add(row);
            if (position >= start && position < end)
                page.Add(row);
        }

        _sortedAll = sorted;
        _items = page;
        _objectsReplaced = true;
    }

    // Set when the last check that kept its result put new row objects in place, so the selection is checked against them.
    private bool _objectsReplaced;

    // The filters as they are now, resolved to the columns and parsed once, so a pass over thousands of rows does not search
    // the columns or parse the rule for each row.
    internal Func<T, bool> FilterPredicate()
    {
        var rules = new List<(Func<T, string?> Selector, QuasarTableFilter.Rule Rule)>();
        foreach (var (key, needle) in _filters.ToArray())
        {
            var column = _columns.Find(candidate => string.Equals(candidate.Key, key, StringComparison.Ordinal));
            if (column?.FilterBy is { } selector)
                rules.Add((selector, QuasarTableFilter.Rule.Parse(needle)));
        }

        return item =>
        {
            foreach (var (selector, rule) in rules)
            {
                if (!QuasarTableFilter.Matches(selector(item), rule))
                    return false;
            }

            return true;
        };
    }

    internal int ClampPage(int page)
    {
        var pageCount = Math.Max(1, (int)Math.Ceiling(_totalItems / (double)EffectivePageSize));
        return Math.Clamp(page, 1, pageCount);
    }

    internal IReadOnlyList<T> Slice(IReadOnlyList<T> list)
    {
        // A virtual table draws only what is in view, so it keeps every row on its one page, and the list is not copied.
        if (Virtualized)
            return list;

        var start = (_page - 1) * EffectivePageSize;
        var end = Math.Min(list.Count, start + EffectivePageSize);
        var page = new List<T>(Math.Max(0, end - start));
        for (var index = start; index < end; index++)
            page.Add(list[index]);
        return page;
    }

    internal async Task LoadAsync()
    {
        // A table that is gone asks the server for nothing; a load started after the dispose would have no one to cancel it.
        if (_disposed)
            return;

        // Only a window onto a server uses the keep-rows mark (it reads and clears it in LoadWindowAsync). A reload that no
        // window reads must not leave it set, or a window turned on later would show the rows of the old sort.
        if (LoadData is null || Rich is not { Windowed: true })
            _keepRows = false;

        if (LoadData is null)
        {
            // A reload after the page switched to Items cancels any server load still holding the table.
            await CancelLoadAsync();
            ApplyLocal();
            StateHasChanged();
            return;
        }

        // A scrolling table asks the server for blocks of rows as they come into view, not for one page.
        if (Rich is { Windowed: true } windowed)
        {
            await windowed.LoadWindowAsync();
            return;
        }

        var generation = ++_generation;
        _loadError = null;
        _loadedPageSize = EffectivePageSize;

        var token = await StartLoadAsync();
        if (generation != _generation || _disposed || token.IsCancellationRequested)
            return;

        _loading = true;

        // Said through the live region that is always in the page: one that is inserted together with its text is often not read out.
        Announce(null, LoadingText);

        try
        {
            var data = await LoadData(
                new QuasarTableState(
                    _page,
                    EffectivePageSize,
                    _sortKey,
                    _descending,
                    _filters.Count == 0 ? null : new Dictionary<string, string>(_filters, StringComparer.Ordinal),
                    _thenBy.Count == 0 ? null : [.. _thenBy.Select(entry => new QuasarSortKey(entry.Key, entry.Descending))]),
                token);

            if (generation != _generation || token.IsCancellationRequested)
                return;

            // The total is the server's word: a negative one counts as none.
            _items = RowsOf(data);
            _sortedAll = _items;
            _totalItems = Math.Max(0, data.TotalItems);
            OnDataApplied();
            _selectionApplied = false;
            if (PruneHiddenSelection())
                RaisePrunedSelection();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (generation == _generation)
            {
                _items = [];
                _sortedAll = [];
                _totalItems = 0;
                OnDataApplied();
                _loadError = LoadErrorText;

                // The host's log gets the exception; the trace fallback only its kind. A page can also take it from OnLoadError.
                Warnings.Error($"Quasar {Warnings.Category}: loading the rows threw.", ex);
                if (OnLoadError.HasDelegate)
                    await ReportLoadErrorAsync(ex);
            }
        }
        finally
        {
            if (generation == _generation)
                _loading = false;
        }

        // The server may now have fewer rows than the current page needs, for example after the last row of the
        // last page was deleted. Go to the last page that exists, once.
        if (generation == _generation && _loadError is null && _items.Count == 0 && _totalItems > 0 && _page > ClampPage(_page))
        {
            _page = ClampPage(_page);
            await LoadAsync();
            return;
        }

        if (generation == _generation)
            StateHasChanged();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Cancels the load in flight. A derived table lets go of what it owns and then calls this.</summary>
    /// <param name="disposing">True when called from <see cref="Dispose()"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
        _disposed = true;

        // A load that is still on its way finds a newer generation and drops what it gets.
        _generation++;
        if (!disposing)
            return;

        // Whoever takes the source out of the field owns it, so it is cancelled and released exactly once. Dispose cannot
        // wait, so the cancel is the synchronous one: the load's token is cancelled when Dispose returns.
        var load = Interlocked.Exchange(ref _load, null);
        if (load is null)
            return;

        try
        {
            load.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Released already: only the owner disposes a source, and the owner took it out of the field first.
        }
        catch (AggregateException ex)
        {
            Warnings.Error($"Quasar {Warnings.Category}: cancelling the load threw.", ex);
        }
        finally
        {
            load.Dispose();
        }
    }

    // Cancels a load left in flight when the page switched from LoadData to Items. The generation changes first, so the old
    // load's completion cannot write its rows or clear the busy state; this method clears the busy state instead.
    private async Task CancelLoadAsync()
    {
        var previous = Interlocked.Exchange(ref _load, null);
        if (previous is null)
            return;

        _generation++;
        try
        {
            await previous.CancelAsync();
        }
        catch (AggregateException ex)
        {
            Warnings.Error($"Quasar {Warnings.Category}: cancelling the load threw.", ex);
        }
        finally
        {
            previous.Dispose();
        }

        _loading = false;
        _loadError = null;
    }

    // Cancels the load in flight and starts a source for the next one. The new source is put in the field first, so a load
    // or a dispose that comes while this one waits for the old source's callbacks takes (and cancels) this source instead of
    // leaving a source that nobody owns. The token is cancelled already when the table was disposed meanwhile, and the
    // caller checks it before it calls LoadData.
    internal async Task<CancellationToken> StartLoadAsync()
    {
        var source = new CancellationTokenSource();
        var token = source.Token;
        var previous = Interlocked.Exchange(ref _load, source);
        if (_disposed)
        {
            // Disposed before this load started: nothing will cancel this source later, so it is released here. Its token
            // reads as cancelled as soon as CancelAsync is called, before the caller checks it.
            var own = Interlocked.Exchange(ref _load, null);
            if (own is not null)
            {
                try
                {
                    await own.CancelAsync();
                }
                catch (AggregateException ex)
                {
                    Warnings.Error($"Quasar {Warnings.Category}: cancelling the load threw.", ex);
                }
                finally
                {
                    own.Dispose();
                }
            }
        }

        if (previous is not null)
        {
            // The old load's token callbacks run here (HttpClient registers one). One that throws is the page's failure,
            // written to the log; it must not stop the new load.
            try
            {
                await previous.CancelAsync();
            }
            catch (AggregateException ex)
            {
                Warnings.Error($"Quasar {Warnings.Category}: cancelling the previous load threw.", ex);
            }
            finally
            {
                previous.Dispose();
            }
        }

        return token;
    }
}
