using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Fixes after the stage 1 review of round dr3 for the kit outside the form fields (fix agent S1-K).
public sealed class QuasarS1FixKitTests
{
    private sealed record Server(string Name, string Region);

    private static readonly Server[] Servers = [new("Alpha", "West"), new("Bravo", "East"), new("Charlie", "West")];

    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static RenderFragment OwnedColumns => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Server>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "CellText", (Func<Server, string?>)(row => row.Name));
        builder.CloseComponent();
    };

    // ---- kit-1 CR-3, kit-3 CR-2 and SR-1: a colon is a scheme separator only before the first '/', '?' or '#' ----

    [Theory]
    [InlineData("servers?filter=status:running", true)]
    [InlineData("docs/a:b", true)]
    [InlineData("servers#a:b", true)]
    [InlineData("files/2026-11-29T10:00.log", true)]
    [InlineData("events?at=10:30", true)]
    [InlineData("/foo:bar", true)]
    [InlineData("#a:b", true)]
    [InlineData("https://example.com/a:b", true)]
    [InlineData("HTTP://example.com", true)]
    [InlineData("mailto:ops@example.com?subject=a:b", true)]
    [InlineData("tel:+4912345", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("JavaScript:alert(1)", false)]
    [InlineData("javascript:alert(1)//x", false)]
    [InlineData("javascript:alert('/')", false)]
    [InlineData("javascript:/*a:b*/alert(1)", false)]
    [InlineData("javascript:a?b", false)]
    [InlineData("jav\tascript:alert(1)", false)]
    [InlineData(" javascript:alert(1)", false)]
    [InlineData("data:text/html,<script>alert(1)</script>", false)]
    [InlineData("vbscript:msgbox(1)", false)]
    [InlineData("file:///c:/windows", false)]
    [InlineData("c:/windows/system32", false)]
    [InlineData("ftp://example.com/a", false)]
    [InlineData("//example.com/a", false)]
    [InlineData("a\\b:c", false)]
    [InlineData("", false)]
    public void ARelativeAddressMayHoldAColonAfterItsFirstSlashQuestionMarkOrHash(string href, bool expected)
    {
        Assert.Equal(expected, QuasarUrlSafety.IsSafeHref(href));
    }

    [Theory]
    [InlineData("images/a:b.png", true)]
    [InlineData("mailto:ops@example.com", false)]
    [InlineData("javascript:alert(1)", false)]
    public void AnImageSourceFollowsTheSameRule(string source, bool expected)
    {
        Assert.Equal(expected, QuasarUrlSafety.IsSafeImageSource(source));
    }

    [Fact]
    public void AButtonLinkToARelativeAddressWithAColonIsFollowable()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "servers?filter=status:running")
            .AddChildContent("Running"));

        Assert.Equal("servers?filter=status:running", cut.Find("a").GetAttribute("href"));
    }

    [Fact]
    public void AButtonLinkToAScriptAddressStaysADisabledLink()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "javascript:alert(1)//x")
            .AddChildContent("Bad"));

        Assert.Null(cut.Find("a").GetAttribute("href"));
        Assert.Equal("true", cut.Find("a").GetAttribute("aria-disabled"));
    }

    // ---- kit-1 CR-4: a skeleton label added later is drawn empty first ----

    [Fact]
    public void ASkeletonLabelSetAfterTheFirstRenderIsFilledByALaterRender()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarSkeleton>();
        Assert.Empty(cut.FindAll("[role=status]"));

        var before = cut.RenderCount;
        cut.Render(p => p.Add(x => x.Label, "Loading players"));

        // One render drew the status element empty and the next filled it.
        Assert.True(cut.RenderCount - before >= 2);
        Assert.Equal("Loading players", cut.Find("[role=status]").TextContent);
    }

    [Fact]
    public void ASkeletonLabelSetFromTheStartIsDrawnToo()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarSkeleton>(p => p.Add(x => x.Label, "Loading"));

        Assert.Equal("Loading", cut.Find("[role=status]").TextContent);
    }

    // ---- kit-3 CR-1: automatic column headings ----

    private sealed class Names
    {
        public string? IPv4Address { get; set; }

        public string? IPv6Enabled { get; set; }

        public string? URLs { get; set; }

        public string? CPULoad { get; set; }

        public string? RegionName { get; set; }

        public string? UserID { get; set; }

        public string? XMLHttpRequest { get; set; }
    }

    [Fact]
    public void AutomaticHeadingsKeepIPv4AndPluralAbbreviationsTogether()
    {
        Assert.Equal("IPv4 Address", QuasarMember.Of<Names>(row => row.IPv4Address).Title);
        Assert.Equal("IPv6 Enabled", QuasarMember.Of<Names>(row => row.IPv6Enabled).Title);
        Assert.Equal("URLs", QuasarMember.Of<Names>(row => row.URLs).Title);
        Assert.Equal("CPU Load", QuasarMember.Of<Names>(row => row.CPULoad).Title);
        Assert.Equal("Region Name", QuasarMember.Of<Names>(row => row.RegionName).Title);
        Assert.Equal("User ID", QuasarMember.Of<Names>(row => row.UserID).Title);
        Assert.Equal("XML Http Request", QuasarMember.Of<Names>(row => row.XMLHttpRequest).Title);
    }

    // ---- kit-3 CR-3 and kit-4 CR-kit4-4: every browser call has CancellationToken.None ----

    [Fact]
    public async Task TheMenuObserverCallsTheBrowserWithCancellationTokenNone()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, (Func<CancellationToken, Task>)(_ => Task.CompletedTask))
            .Add(x => x.ChildContent, (RenderFragment)(inner =>
            {
                inner.OpenComponent<QuasarMenuItem>(0);
                inner.AddAttribute(1, "ChildContent", (RenderFragment)(item => item.AddContent(0, "Edit")));
                inner.CloseComponent();
            })));
        Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.menuObserve");

        cut.Dispose();

        var observe = context.JSInterop.Invocations.Where(call => call.Identifier == "quasarUi.menuObserve").ToArray();
        Assert.NotEmpty(observe);
        Assert.All(context.JSInterop.Invocations.Where(call => call.Identifier.StartsWith("quasarUi.", StringComparison.Ordinal)),
            call => Assert.Equal(CancellationToken.None, call.CancellationToken));
    }

    [Fact]
    public async Task TheReorderListMovesFocusWithCancellationTokenNone()
    {
        await using var context = Loose();
        var items = new List<string> { "A", "B", "C" };
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, items)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, move => move.Apply(items))));

        await cut.Find("button[aria-label='Move B down']").ClickAsync();

        await cut.WaitForAssertionAsync(() =>
        {
            var focus = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus");
            Assert.Equal(CancellationToken.None, focus.CancellationToken);
        });
    }

    // ---- kit-4 CR-kit4-1: the rows of a tree keep their elements when a sibling changes ----

    private sealed record Node(string Id, Node[]? Kids = null);

    private static Node[] Roots(params string[] ids) => ids.Select(id => new Node(id)).ToArray();

    // Counts how many row contents were created, so a row that is drawn again from nothing shows up.
    private sealed class CountingItem : ComponentBase
    {
        public static int Created;

        [Parameter] public string? Text { get; set; }

        protected override void OnInitialized() => Interlocked.Increment(ref Created);

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder) => builder.AddContent(0, Text);
    }

    private static RenderFragment<Node> CountingTemplate => node => builder =>
    {
        builder.OpenComponent<CountingItem>(0);
        builder.AddComponentParameter(1, nameof(CountingItem.Text), node.Id);
        builder.CloseComponent();
    };

    [Fact]
    public void ATreeRowIsNotDrawnAgainWhenASiblingIsInsertedBeforeItOrTheFirstOneIsRemoved()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Items, Roots("a", "b", "c"))
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.ItemTemplate, CountingTemplate)
            .Add(x => x.Label, "Tree"));
        var created = CountingItem.Created;

        cut.Render(p => p.Add(x => x.Items, Roots("new", "a", "b", "c")));

        // Only the new row's content is made; the three rows after it are matched by their keys.
        Assert.Equal(created + 1, CountingItem.Created);
        Assert.Equal(["new", "a", "b", "c"], cut.FindAll("li").Select(row => row.TextContent.Trim()).ToArray());

        cut.Render(p => p.Add(x => x.Items, Roots("a", "b", "c")));

        Assert.Equal(created + 1, CountingItem.Created);
        Assert.Equal(["a", "b", "c"], cut.FindAll("li").Select(row => row.TextContent.Trim()).ToArray());
    }

    [Fact]
    public void ANestedTreeRowIsNotDrawnAgainWhenItsSiblingsChange()
    {
        using var context = Loose();
        Node[] Tree(params string[] kids) => [new Node("root", kids.Select(id => new Node(id)).ToArray())];
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Items, Tree("x", "y"))
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.ItemTemplate, CountingTemplate)
            .Add(x => x.Label, "Tree")
            .Add(x => x.InitiallyExpanded, ["root"]));
        var created = CountingItem.Created;

        cut.Render(p => p.Add(x => x.Items, Tree("w", "x", "y")));

        Assert.Equal(created + 1, CountingItem.Created);
    }

    // ---- kit-4 CR-kit4-2: only the handle starts a reorder ----

    [Fact]
    public async Task OnlyTheHandleOfAReorderRowStartsADrag()
    {
        await using var context = Loose();
        var items = new List<string> { "A", "B", "C" };
        var moves = new List<QuasarReorderEventArgs>();
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, items)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, move =>
            {
                moves.Add(move);
                move.Apply(items);
            })));
        var rows = cut.FindAll("li");

        // A drag that starts in the row's content (a link, an image, selected text) raises dragstart on the row's content.
        await Assert.ThrowsAsync<MissingEventHandlerException>(() => rows[0].QuerySelector(".quasar-reorder-content")!.TriggerEventAsync("ondragstart", new DragEventArgs()));
        await Assert.ThrowsAsync<MissingEventHandlerException>(() => rows[0].TriggerEventAsync("ondragstart", new DragEventArgs()));
        await rows[2].DropAsync(new DragEventArgs());
        Assert.Empty(moves);

        await cut.FindAll("li")[0].QuerySelector(".quasar-reorder-handle")!.TriggerEventAsync("ondragstart", new DragEventArgs());
        await cut.FindAll("li")[2].DropAsync(new DragEventArgs());
        Assert.Equal([new QuasarReorderEventArgs(0, 2)], moves);
    }

    // ---- kit-4 CR-kit4-3: the row or the heading, not the grip, is what the drag image is made of ----

    [Fact]
    public async Task TheReorderMarkIsOnTheRowAndNotOnTheGrip()
    {
        await using var context = Loose();
        var list = new List<Server>(Servers);
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, list)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, move => move.Apply(list)))
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        Assert.All(cut.FindAll("tbody tr"), row => Assert.NotNull(row.GetAttribute("data-quasar-reorder-item")));
        Assert.Empty(cut.FindAll(".quasar-table-grip[data-quasar-reorder-item]"));
        Assert.True(cut.FindAll(".quasar-table-grip").Count >= 3);
    }

    [Fact]
    public async Task TheCompareTableMarksTheRecordHeadingForTheDragImage()
    {
        await using var context = Loose();
        var list = new List<Server>(Servers);
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.Items, list)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, move => move.Apply(list)))
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll(".quasar-table-grip")));

        Assert.Empty(cut.FindAll(".quasar-table-grip[data-quasar-reorder-item]"));
        Assert.All(cut.FindAll(".quasar-table-grip"), grip => Assert.NotNull(grip.ParentElement!.GetAttribute("data-quasar-reorder-item")));
    }

    [Fact]
    public async Task AReorderableColumnHeadingCarriesTheMarkNotItsGrip()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.Reorderable, true)
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead th")));

        Assert.Empty(cut.FindAll(".quasar-table-grip[data-quasar-reorder-item]"));
        Assert.NotNull(cut.Find("thead th.quasar-table-heading").GetAttribute("data-quasar-reorder-item"));
    }

    // ---- kit-4 CR-kit4-5: the same copy result again is announced again ----

    [Fact]
    public async Task ASecondCopyWithTheSameResultDrawsTheStatusEmptyFirst()
    {
        await using var context = new QuasarBunitContext();
        using var copy = context.JSInterop.Setup<bool>("quasarUi.copyText", "/srv/one");
        copy.SetResult(true);
        using var cut = context.Render<QuasarCopyablePath>(p => p.Add(x => x.Value, "/srv/one"));

        await cut.Find("button").ClickAsync();
        await cut.WaitForAssertionAsync(() => Assert.Equal("Path copied to clipboard.", cut.Find("[role=status]").TextContent));

        var before = cut.RenderCount;
        await cut.Find("button").ClickAsync();

        await cut.WaitForAssertionAsync(() =>
        {
            // One render with the status cleared and one with the text, so the live region changes twice.
            Assert.True(cut.RenderCount - before >= 2);
            Assert.Equal("Path copied to clipboard.", cut.Find("[role=status]").TextContent);
        });
    }

    // ---- kit-4 SEC-kit4-1: a saved view with an unpaired surrogate is replaced, not thrown ----

    [Fact]
    public async Task ASavedViewWithAnUnpairedSurrogateIsReplacedAtOnce()
    {
        await using var context = Loose();
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:s1k-surrogate");
        read.SetResult("{\"filters\":{\"Name\":\"secret-s1k-\ud800\"}}");
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.StateKey, "s1k-surrogate")
            .Add(x => x.HeaderContent, OwnedColumns));

        await cut.WaitForAssertionAsync(() =>
        {
            var write = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.writeLocal");
            Assert.DoesNotContain("secret-s1k", (string)write.Arguments[1]!, StringComparison.Ordinal);
        });
        Assert.Equal(3, cut.FindAll("tbody tr").Count);
    }

    // ---- kit-5 C1: a class passed to the pager or the toolbar is added ----

    [Fact]
    public void ThePagerKeepsItsOwnClassBesideAnExtraClass()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarTablePager>(p => p
            .Add(x => x.TotalItems, 25)
            .AddUnmatched("class", "mine"));

        var classes = cut.Find("nav").ClassList;
        Assert.Contains("quasar-table-pager", classes, StringComparer.Ordinal);
        Assert.Contains("mine", classes, StringComparer.Ordinal);
    }

    [Fact]
    public async Task TheToolbarKeepsItsOwnClassBesideAnExtraClass()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.ExportCsv, true)
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll(".quasar-table-toolbar")));

        var toolbar = context.Render<QuasarTableToolbar<Server>>(p => p
            .Add(x => x.Table, cut.Instance)
            .AddUnmatched("class", "mine"));

        var classes = toolbar.Find("div").ClassList;
        Assert.Contains("quasar-table-toolbar", classes, StringComparer.Ordinal);
        Assert.Contains("mine", classes, StringComparer.Ordinal);
    }

    // ---- kit-5 C2: rows that nothing draws are reported ----

    [Fact]
    public async Task ATableWithRowsAndNoWayToDrawTheirCellsWarnsOnce()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = Loose();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Server>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.CloseComponent();
            })));
        await cut.WaitForAssertionAsync(() => Assert.Contains(capture.Messages, m => m.Contains("nothing draws their cells", StringComparison.Ordinal)));

        cut.Render(p => p.Add(x => x.Items, Servers.Take(2).ToArray()));
        Assert.Single(capture.Messages, m => m.Contains("nothing draws their cells", StringComparison.Ordinal));
    }

    // ---- kit-5 C4: the heading's own attributes win in any letter case ----

    [Fact]
    public async Task AColumnHeadingDoesNotDrawAnExtraWithTheNameOfItsOwnAttributeInAnotherLetterCase()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Server>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "CellText", (Func<Server, string?>)(row => row.Name));
                builder.AddAttribute(3, "SCOPE", "row");
                builder.AddAttribute(4, "Data-Help", "name");
                builder.AddAttribute(5, "class", "wide");
                builder.CloseComponent();
            })));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead th")));

        var heading = cut.Find("thead th.quasar-table-heading");
        Assert.Equal("col", heading.GetAttribute("scope"));
        Assert.Equal(1, heading.Attributes.Count(attribute => string.Equals(attribute.Name, "scope", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal("name", heading.GetAttribute("data-help"));
        Assert.Contains("wide", heading.ClassList, StringComparer.Ordinal);
    }

    // ---- kit-5 C5: the select-all state is recorded only after the script took it ----

    [Fact]
    public async Task AFailedSelectAllCallIsTriedAgainByTheNextRender()
    {
        await using var context = Loose();
        context.JSInterop.SetupVoid("quasarUi.setIndeterminate", _ => true).SetException(new JSException("missing"));
        var selected = new List<Server> { Servers[0] };
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.SelectedItems, selected)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Server>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "CellText", (Func<Server, string?>)(row => row.Name));
                builder.CloseComponent();
            })));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(context.JSInterop.Invocations.Where(call => call.Identifier == "quasarUi.setIndeterminate")));
        var first = context.JSInterop.Invocations.Count(call => call.Identifier == "quasarUi.setIndeterminate");

        cut.Render(p => p.Add(x => x.Class, "again"));

        await cut.WaitForAssertionAsync(() =>
            Assert.True(context.JSInterop.Invocations.Count(call => call.Identifier == "quasarUi.setIndeterminate") > first));
    }

    // ---- kit-3 CR-5: a drawer and its toggle without an id are reported and draw no empty ids ----

    [Fact]
    public void ADrawerWithoutAnIdDrawsNoEmptyIdAndWarnsOnce()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Loose();
        using var cut = context.Render<QuasarDrawer>(p => p.Add(x => x.Label, "Main navigation"));

        var drawer = cut.Find("aside");
        Assert.False(drawer.HasAttribute("id"));
        Assert.False(cut.Find(".quasar-drawer-scrim").HasAttribute("data-quasar-drawer-scrim"));
        Assert.Single(capture.Messages, m => m.Contains("QuasarDrawer: Id is empty", StringComparison.Ordinal));

        cut.Render(p => p.Add(x => x.Label, "Main navigation").Add(x => x.Class, "other"));
        Assert.Single(capture.Messages, m => m.Contains("QuasarDrawer: Id is empty", StringComparison.Ordinal));
    }

    [Fact]
    public void ADrawerToggleWithoutATargetDrawsNoEmptyAriaControlsAndWarns()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Loose();
        using var cut = context.Render<QuasarDrawerToggle>();

        var toggle = cut.Find("button");
        Assert.False(toggle.HasAttribute("aria-controls"));
        Assert.False(toggle.HasAttribute("data-quasar-drawer-toggle"));
        Assert.Contains(capture.Messages, m => m.Contains("QuasarDrawerToggle: For is empty", StringComparison.Ordinal));
    }

    [Fact]
    public void ADrawerWithAnIdStillDrawsIt()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarDrawer>(p => p.Add(x => x.Id, "nav").Add(x => x.Label, "Main"));

        Assert.Equal("nav", cut.Find("aside").Id);
        Assert.Equal("nav", cut.Find(".quasar-drawer-scrim").GetAttribute("data-quasar-drawer-scrim"));
    }

    // ---- kit-3 CR-6: the scroll offset of a window stays inside the list ----

    [Fact]
    public void AForgedScrollOffsetIsKeptInsideTheList()
    {
        var window = new QuasarWindowState();
        window.Reset(7, 40);

        window.Update(1e300, 400, 2);

        Assert.True(window.ScrollOffset <= window.OffsetOf(7));
        Assert.True(window.Before <= window.OffsetOf(7));
    }

    // ---- host-2 CR-1: the same snapshot given again is not compared again ----

    private sealed class CountedRow(string id, string name)
    {
        public static int Reads;

        public string Id { get; } = id;

        public string Name
        {
            get
            {
                Interlocked.Increment(ref Reads);
                return name;
            }
        }
    }

    [Fact]
    public void TheSameSnapshotGivenAgainIsAnsweredWithoutWritingTheRowsAsJson()
    {
        var rows = new QuasarStableRows<CountedRow>(row => row.Id);
        var first = rows.Reuse([new CountedRow("a", "A"), new CountedRow("b", "B")]);
        var snapshot = new List<CountedRow> { new("a", "A"), new("b", "B") };
        var second = rows.Reuse(snapshot);
        Assert.Same(first[0], second[0]);
        var reads = CountedRow.Reads;

        var third = rows.Reuse(snapshot);

        Assert.Equal(reads, CountedRow.Reads);
        Assert.Same(first[0], third[0]);
        Assert.Same(first[1], third[1]);
        Assert.NotSame(second, third);
    }

    [Fact]
    public void ASnapshotWhoseListChangedIsComparedAgain()
    {
        var rows = new QuasarStableRows<CountedRow>(row => row.Id);
        var a = new CountedRow("a", "A");
        var snapshot = new List<CountedRow> { a };
        rows.Reuse(snapshot);
        var added = new CountedRow("b", "B");
        snapshot.Add(added);

        var result = rows.Reuse(snapshot);

        Assert.Equal(2, result.Count);
        Assert.Same(added, result[1]);
    }
}
