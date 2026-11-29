using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using Quasar.Ui;
using Quasar.Ui.Components;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Regression tests for the fixes made after the final code and security review of the rebased branch.</summary>
public sealed class QuasarRebasedReviewFixTests
{
    private sealed record Server(string Name, int Load, DateTime Seen);

    private static Server[] Many(int count) =>
        [.. Enumerable.Range(0, count).Select(index => new Server("S" + index.ToString(CultureInfo.InvariantCulture), index, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)))];

    private static RenderFragment Columns(params (Expression<Func<Server, object?>> Property, (string Name, object? Value)[] Extra)[] columns) => builder =>
    {
        foreach (var (property, extra) in columns)
        {
            builder.OpenComponent<QuasarTableColumn<Server>>(0);
            builder.AddAttribute(1, "Property", property);
            foreach (var (name, value) in extra)
                builder.AddAttribute(2, name, value);
            builder.CloseComponent();
        }
    };

    private static (Expression<Func<Server, object?>>, (string, object?)[]) Col(Expression<Func<Server, object?>> property, params (string, object?)[] extra) => (property, extra);

    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    // ----- CSV export (security F1, F2) -----

    [Theory]
    [InlineData("x;=1+1", "\"x;'=1+1\"")]
    [InlineData("Bob;@SUM(A1)", "\"Bob;'@SUM(A1)\"")]
    [InlineData("a\t=cmd", "\"a\t'=cmd\"")]
    [InlineData("a\n=1+1", "\"a\n'=1+1\"")]
    [InlineData("a;-5", "\"a;-5\"")]
    [InlineData("a;-x", "\"a;'-x\"")]
    [InlineData("one;two", "\"one;two\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("=SUM(A1)", "'=SUM(A1)")]
    [InlineData("plain", "plain")]
    public void ACsvCellIsDefusedWhereASpreadsheetCouldStartACellAndQuotedOnASemicolonOrTab(string value, string expected) =>
        Assert.Equal(expected, QuasarCsv.Cell(value));

    [Theory]
    [InlineData("report\u202Evsc.exe", "report_vsc.exe.csv")]
    [InlineData("a\u200Db", "a_b.csv")]
    [InlineData("line\u2028break", "line_break.csv")]
    public void ACsvFileNameLosesInvisibleFormatCharacters(string requested, string expected) =>
        Assert.Equal(expected, QuasarCsv.FileName(requested));

    // ----- Row attributes (security F3, F4; code L10) -----

    [Theory]
    [InlineData("background")]
    [InlineData("BGCOLOR")]
    [InlineData("align")]
    [InlineData("valign")]
    [InlineData("height")]
    [InlineData("width")]
    [InlineData("1x")]
    [InlineData("-x")]
    [InlineData(".x")]
    [InlineData(":x")]
    public void RowAttributesRefusePresentationalNamesAndNamesThatDoNotStartWithALetter(string name)
    {
        using var capture = new QuasarTraceCapture();
        using var context = Loose();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Many(1))
            .Add(x => x.HeaderContent, Columns(Col(s => s.Name)))
            .Add(x => x.RowAttributes, _ => new Dictionary<string, object>(StringComparer.Ordinal) { [name] = "http://example.invalid/x.png", ["data-kept"] = "yes" }));

        var row = cut.Find("tbody tr");
        Assert.Equal("yes", row.GetAttribute("data-kept"));
        Assert.Null(row.GetAttribute(name));
        Assert.Contains(capture.Messages, message => message.Contains($"RowAttributes cannot set '{name}'", StringComparison.Ordinal));
    }

    [Fact]
    public void RowAttributesTakeANameThatStartsWithALetterOrUnderscoreAndSayWhyAriaExpandedIsRefused()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Loose();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Many(1))
            .Add(x => x.HeaderContent, Columns(Col(s => s.Name)))
            .Add(x => x.RowAttributes, _ => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["x1"] = "a",
                ["_y"] = "b",
                ["aria-expanded"] = "true",
            }));

        var row = cut.Find("tbody tr");
        Assert.Equal("a", row.GetAttribute("x1"));
        Assert.Equal("b", row.GetAttribute("_y"));
        Assert.Null(row.GetAttribute("aria-expanded"));
        Assert.Contains(capture.Messages, message => message.Contains("RowAttributes cannot set 'aria-expanded' (it is not valid on a row of a table", StringComparison.Ordinal));
    }

    // ----- QuasarWarnings (code L3, security N6) -----

    private static (QuasarLogCapture Provider, FakeTimeProvider Time, ServiceProvider Services) Logging()
    {
        var provider = new QuasarLogCapture();
        var time = new FakeTimeProvider();
        var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(_ => new LoggerFactory([provider]))
            .AddSingleton<TimeProvider>(time)
            .BuildServiceProvider();
        return (provider, time, services);
    }

    [Fact]
    public void TheErrorLimitLineIsWrittenAgainWhenTheTableFillsAgainAfterOldErrorsAgedOut()
    {
        var (provider, time, services) = Logging();
        using var _ = services;
        var warnings = new QuasarWarnings(services, typeof(QuasarTable<string>));
        static string Text(string round, int index) => "rf1 " + round + " " + index.ToString(CultureInfo.InvariantCulture);

        for (var index = 0; index <= QuasarWarnings.MaxErrorKinds; index++)
            warnings.Error("rf1-a-" + index.ToString(CultureInfo.InvariantCulture), Text("a", index), null);

        time.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds + 1));
        for (var index = 0; index <= QuasarWarnings.MaxErrorKinds; index++)
            warnings.Error("rf1-b-" + index.ToString(CultureInfo.InvariantCulture), Text("b", index), null);

        // Each flood writes its 32 errors and one limit line; the 33rd of the second flood is not written.
        Assert.Equal(2, provider.Entries.Count(line => line.Message.Contains("different errors were written on this connection", StringComparison.Ordinal)));
        Assert.Equal(QuasarWarnings.MaxErrorKinds, provider.Entries.Count(line => line.Level == LogLevel.Error && line.Message.StartsWith("rf1 b ", StringComparison.Ordinal)));
        Assert.DoesNotContain(provider.Entries, line => line.Message == Text("b", QuasarWarnings.MaxErrorKinds));
    }

    [Fact]
    public void TheConnectionsWarningBudgetIsLiftedAnIntervalAfterItFilled()
    {
        var (provider, time, services) = Logging();
        using var _ = services;
        var warnings = new QuasarWarnings(services, typeof(QuasarTable<string>));

        // One key in each of 512 kinds fills the connection's budget without filling any one kind.
        for (var index = 0; index < QuasarWarnings.MaxScopeKeys; index++)
            Assert.True(warnings.Claim("rf1-kind-" + index.ToString(CultureInfo.InvariantCulture), "k"));

        Assert.False(warnings.Claim("rf1-late", "k"));
        Assert.Single(provider.Entries, line => line.Message.Contains("different mistakes; further warnings are not written on it", StringComparison.Ordinal));

        time.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds - 1));
        Assert.False(warnings.Claim("rf1-late", "k"));

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(warnings.Claim("rf1-late", "k"));

        // The remembered mistakes were forgotten with the budget, so one of them is reported once more.
        Assert.True(warnings.Claim("rf1-kind-0", "k"));
        Assert.False(warnings.Claim("rf1-kind-0", "k"));
    }

    // ----- QuasarCombobox (code M3) -----

    [Fact]
    public void AComboboxShowsItsValueWhenTheOptionsArriveAfterIt()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarCombobox<int?>>(p => p
            .Add(x => x.Value, 2)
            .Add(x => x.Items, Array.Empty<QuasarOption<int?>>()));
        Assert.Equal(string.Empty, cut.Find("input").GetAttribute("value") ?? string.Empty);

        cut.Render(p => p.Add(x => x.Items, new QuasarOption<int?>[] { new(1, "Alpha"), new(2, "Bravo") }));
        Assert.Equal("Bravo", cut.Find("input").GetAttribute("value"));

        // A renamed option follows too, while the text still shows the value.
        cut.Render(p => p.Add(x => x.Items, new QuasarOption<int?>[] { new(1, "Alpha"), new(2, "Bravo two") }));
        Assert.Equal("Bravo two", cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public async Task AComboboxKeepsTypedTextWhenItsOptionsChange()
    {
        // Both pauses run on a fake clock: the clock is moved past the 150 ms search pause, which the input event waits for,
        // but not to the 300 ms commit pause, so only leaving the field commits the text.
        await using var context = QuasarFieldClock.Context(out var time);
        var items = new QuasarOption<int?>[] { new(1, "Alpha"), new(2, "Bravo") };
        using var cut = context.Render<QuasarCombobox<int?>>(p => p
            .Add(x => x.Value, 2)
            .Add(x => x.Items, items));

        // Typed and committed (leaving the field commits it), but it matches no option, so the value stays 2.
        var typing = cut.Find("input").InputAsync(new ChangeEventArgs { Value = "Al" });
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMilliseconds(160));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await cut.Find("input").BlurAsync(new FocusEventArgs());
        cut.Render(p => p.Add(x => x.Items, new QuasarOption<int?>[] { new(1, "Alpha"), new(2, "Bravo"), new(3, "Charlie") }));

        Assert.Equal("Al", cut.Find("input").GetAttribute("value"));
    }

    // ----- Feedback (code m4, N2, N5) -----

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ASpinnerWithAValueThatIsNotANumberSpinsWithoutAValue(double value)
    {
        using var context = Loose();
        using var cut = context.Render<QuasarSpinner>(p => p.Add(x => x.Label, "Working").Add(x => x.Value, value));

        var spinner = cut.Find("[role=progressbar]");
        Assert.Null(spinner.GetAttribute("aria-valuenow"));
        Assert.Contains("is-indeterminate", spinner.ClassName, StringComparison.Ordinal);
        Assert.DoesNotContain("NaN", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void ANoticeWithButtonsAnnouncesOnlyItsMessage()
    {
        using var context = Loose();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarInlineNotice>(p => p
            .Add(x => x.Severity, QuasarSeverity.Warning)
            .Add(x => x.OnClose, EventCallback.Factory.Create(this, () => { }))
            .Add(x => x.ActionContent, builder => builder.AddContent(0, "Retry"))
            .Add(x => x.AdditionalAttributes, new Dictionary<string, object>(StringComparer.Ordinal) { ["aria-label"] = "Backups" })
            .Add(x => x.ChildContent, builder => builder.AddContent(0, "Backups are paused.")));

        var notice = cut.Find(".quasar-notice");
        Assert.Equal("group", notice.GetAttribute("role"));
        Assert.Null(notice.GetAttribute("aria-atomic"));
        Assert.Equal("Backups", notice.GetAttribute("aria-label"));

        var message = cut.Find(".quasar-notice-content");
        Assert.Equal("alert", message.GetAttribute("role"));
        Assert.Equal("true", message.GetAttribute("aria-atomic"));
        cut.WaitForAssertion(() => Assert.Equal("Warning: Backups are paused.", message.TextContent));

        // The buttons sit beside the live region, not in it.
        Assert.Null(cut.Find(".quasar-notice-close").Closest("[role=alert]"));
        Assert.Null(cut.Find(".quasar-notice-actions").Closest("[role=alert]"));
    }

    [Fact]
    public async Task AnOperationLoaderWorksWithoutAClockInTheServices()
    {
        await using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        Assert.Null(context.Services.GetService<TimeProvider>());

        using var loader = context.Render<QuasarOperationLoader>(p => p.Add(c => c.Title, "Preparing runtime"));

        Assert.Contains("Elapsed 00:00:", loader.Markup, StringComparison.Ordinal);
        Assert.Equal("Preparing runtime", loader.Find("progress").GetAttribute("aria-label"));
    }

    // ----- Forms (code L13, L14, m5, m6, L12, N1) -----

    [Theory]
    [InlineData(10_000_000L, "10 MB")]
    [InlineData(20_000L, "20 KB")]
    [InlineData(500L, "500 bytes")]
    public void AFileSizeLimitIsWrittenInAUnitThatShowsIt(long bytes, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            Assert.Equal(expected, QuasarFileUpload.SizeText(bytes));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task TheClearButtonGivesFocusBackWhileThePagesHandlerStillWaits()
    {
        await using var context = Loose();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Value, "text")
            .Add(x => x.Clearable, true)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, async _ => await gate.Task.WaitAsync(QuasarTestWait.Gate))));

        var clearing = cut.Find(".quasar-input-action.is-clear").ClickAsync(new MouseEventArgs());
        try
        {
            await cut.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus"));
        }
        finally
        {
            gate.TrySetResult();
        }

        await clearing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
    }

    [Fact]
    public async Task AFocusCallCancelledByTheBrowserIsACourtesyThatFailsQuietly()
    {
        await using var context = Loose();
        using var focusCall = context.JSInterop.SetupVoid("quasarUi.focus");
        focusCall.SetException(new TaskCanceledException("timed out"));
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Value, "text")
            .Add(x => x.Clearable, true));

        await cut.Find(".quasar-input-action.is-clear").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus"));
        Assert.Empty(cut.FindAll(".quasar-input-action.is-clear"));

        // The cancelled call is caught in the field, so nothing reaches the renderer as an unhandled failure.
        Assert.False(context.Renderer.UnhandledException.IsCompleted, "The cancelled focus call escaped the field.");
    }

    [Fact]
    public void AMultiSelectSeesABoundListChangedInPlace()
    {
        using var context = Loose();
        var selected = new List<string> { "a" };
        var options = new QuasarOption<string>[] { new("a", "Alpha"), new("b", "Bravo") };
        using var cut = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Items, options)
            .Add(x => x.Value, selected));
        Assert.Equal("Alpha", cut.Find(".quasar-multiselect-summary").TextContent);

        selected[0] = "b";
        cut.Render(p => p.Add(x => x.Value, selected));

        var boxes = cut.FindAll(".quasar-multiselect-options input[type=checkbox]");
        Assert.False(boxes[0].HasAttribute("checked"));
        Assert.True(boxes[1].HasAttribute("checked"));
        Assert.Equal("Bravo", cut.Find(".quasar-multiselect-summary").TextContent);
    }

    [Fact]
    public async Task AColourPickerDropsItsTypingMistakeWhenItLocks()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarColorPicker>(p => p.Add(x => x.Value, new QuasarColor(0x11, 0x22, 0x33)));

        await cut.Find("input.quasar-colorpick-text").ChangeAsync(new ChangeEventArgs { Value = "not a colour" });
        Assert.NotEmpty(cut.FindAll(".quasar-input-error"));
        Assert.False(cut.Instance.IsValid);

        cut.Render(p => p.Add(x => x.Disabled, true));

        Assert.Empty(cut.FindAll(".quasar-input-error"));
        Assert.True(cut.Instance.IsValid);
        Assert.Null(cut.Find("input.quasar-colorpick-text").GetAttribute("aria-invalid"));
        Assert.Equal("#112233", cut.Find("input.quasar-colorpick-text").GetAttribute("value"));
    }

    [Fact]
    public async Task AToggleGroupKeepsWorkingWhenMovingFocusFails()
    {
        await using var context = Loose();
        using var focusCall = context.JSInterop.SetupVoid(invocation => invocation.Identifier.EndsWith("focus", StringComparison.OrdinalIgnoreCase));
        focusCall.SetException(new JSException("the button is gone"));
        string? value = "a";
        using var cut = context.Render<QuasarToggleGroup<string>>(p => p
            .Add(x => x.Items, new QuasarOption<string>[] { new("a", "Alpha"), new("b", "Bravo") })
            .Add(x => x.Value, value)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, chosen => value = chosen)));

        await cut.Find(".quasar-toggle-group").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Equal("b", value);
    }

    // ----- Navigation (code L2, L17) -----

    private static DotNetObjectReference<QuasarOpenObserver> TheObserver(BunitContext context) =>
        (DotNetObjectReference<QuasarOpenObserver>)context.JSInterop.Invocations
            .Single(call => call.Identifier == "quasarUi.menuObserve" && call.Arguments[1] is not null)
            .Arguments[1]!;

    private static RenderFragment MenuItems => builder =>
    {
        builder.OpenComponent<QuasarMenuItem>(0);
        builder.AddAttribute(1, "ChildContent", (RenderFragment)(inner => inner.AddContent(0, "Edit")));
        builder.CloseComponent();
    };

    // With close the menu is closed while the page's open handler waits and the load never starts; without it the same flow
    // does start the load, so the zero is the close and not a load that cannot run.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMenuClosedWhileThePagesOpenHandlerWaitsDoesNotStartItsLoad(bool close)
    {
        var handler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        await using var context = Loose();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, _ =>
            {
                Interlocked.Increment(ref loads);
                return Task.CompletedTask;
            })
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, async open =>
            {
                if (open)
                    await handler.Task.WaitAsync(QuasarTestWait.Gate);
            }))
            .Add(x => x.ChildContent, MenuItems));

        var observer = TheObserver(context).Value;
        var opening = cut.InvokeAsync(async () => await observer.OnToggled(true));
        try
        {
            if (close)
                await cut.InvokeAsync(() => observer.OnToggled(false));
        }
        finally
        {
            // Released even when an assertion above fails, so the held handler never outlives the test.
            handler.TrySetResult();
        }

        await opening.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(close ? 0 : 1, Volatile.Read(ref loads));
        if (close)
            Assert.DoesNotContain("is-busy", cut.Markup, StringComparison.Ordinal);
    }

    private static readonly string[] Slides = ["one", "two", "three"];

    [Fact]
    public async Task ACarouselWithoutBindKeepsItsSlideWhenItsParentDrawsAgain()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.Items, Slides)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item)));

        await cut.Find("button[aria-label='Next slide']").ClickAsync(new MouseEventArgs());
        cut.Render(p => p.Add(x => x.ActiveIndex, 0).Add(x => x.Items, Slides));

        Assert.Equal("two", cut.Find(".quasar-carousel-slide:not([hidden])").TextContent.Trim());

        // A new value from the page is still taken.
        cut.Render(p => p.Add(x => x.ActiveIndex, 2));
        Assert.Equal("three", cut.Find(".quasar-carousel-slide:not([hidden])").TextContent.Trim());
    }

    [Fact]
    public void ACarouselKeepsTheSlideItWasGivenUntilTheSlidesArrive()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.Items, Array.Empty<string>())
            .Add(x => x.ActiveIndex, 2)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item)));

        cut.Render(p => p.Add(x => x.Items, Slides));

        Assert.Equal("three", cut.Find(".quasar-carousel-slide:not([hidden])").TextContent.Trim());
    }

    [Fact]
    public async Task APagerWithoutBindKeepsItsPageWhenItsParentDrawsAgain()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarPagination>(p => p.Add(x => x.Page, 1).Add(x => x.PageCount, 5));

        await cut.Find("button[aria-label='Page 2']").ClickAsync(new MouseEventArgs());
        cut.Render(p => p.Add(x => x.Page, 1).Add(x => x.PageCount, 5));

        Assert.Equal("Page 2", cut.Find("button[aria-current=page]").GetAttribute("aria-label"));
    }

    [Fact]
    public void APagerKeepsTheSavedPageUntilThePageCountIsKnown()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarPagination>(p => p.Add(x => x.Page, 4).Add(x => x.PageCount, 1));

        cut.Render(p => p.Add(x => x.Page, 4).Add(x => x.PageCount, 9));

        Assert.Equal("Page 4", cut.Find("button[aria-current=page]").GetAttribute("aria-label"));
    }

    // ----- Tables (code L1/F6, L4, L5, L6, L7, L8, L9, m3; security N4) -----

    [Fact]
    public async Task ATableRemovedWhileItReadsItsSavedViewAsksTheServerForNothing()
    {
        var loads = 0;
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            Interlocked.Increment(ref loads);
            return Task.FromResult(new QuasarTableData<Server>(Many(3), 3));
        }

        await using var context = Loose();
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:rf1");
        using var host = context.Render<Toggle>(p => p.Add(x => x.ChildContent, builder =>
        {
            builder.OpenComponent<QuasarDataGrid<Server>>(0);
            builder.AddAttribute(1, "LoadData", (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load);
            builder.AddAttribute(2, "StateKey", "rf1");
            builder.AddAttribute(3, "HeaderContent", Columns(Col(s => s.Name)));
            builder.CloseComponent();
        }));
        await host.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.readLocal"));
        Assert.Equal(0, Volatile.Read(ref loads));

        // A second table, kept on the page, reads its saved view at the same moment. Its load is the signal that the read
        // continuations have run, because the first table's read is completed before it.
        var sentinelLoads = 0;
        Task<QuasarTableData<Server>> SentinelLoad(QuasarTableState state, CancellationToken token)
        {
            Interlocked.Increment(ref sentinelLoads);
            return Task.FromResult(new QuasarTableData<Server>(Many(3), 3));
        }

        using var sentinelRead = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:rf1-sentinel");
        using var sentinel = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)SentinelLoad)
            .Add(x => x.StateKey, "rf1-sentinel")
            .Add(x => x.HeaderContent, Columns(Col(s => s.Name))));
        await sentinel.WaitForAssertionAsync(() => Assert.Equal(1, context.JSInterop.Invocations.Count(call => call.Identifier == "quasarUi.readLocal" && Equals(call.Arguments[0], "quasar-table:rf1-sentinel"))));
        Assert.Equal(0, Volatile.Read(ref sentinelLoads));

        // The page removes the table while the browser reads the saved view.
        host.Render(p => p.Add(x => x.Show, false));
        read.SetResult("{\"sort\":\"Name\"}");
        sentinelRead.SetResult("{\"sort\":\"Name\"}");

        await sentinel.WaitForAssertionAsync(() => Assert.Equal(1, Volatile.Read(ref sentinelLoads)));

        // The apply step of a saved view may take more than one dispatcher hop, so the dispatcher is drained (the shared
        // drain, the sentinel above having already shown the read continuations ran) before the absence of a load is asserted.
        await QuasarFieldClock.DrainAsync(host);

        Assert.Equal(0, Volatile.Read(ref loads));
    }

    // With remove the page removes the form while its field validates and the form's own rule never runs; without it the same
    // flow does run the rule after the field, so the unchanged count is the removal.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFormRemovedWhileAFieldValidatesDoesNotRunItsRule(bool remove)
    {
        var rules = 0;
        var fieldRuns = 0;
        var field = new TaskCompletionSource<QuasarValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        QuasarForm? form = null;
        await using var context = Loose();
        using var host = context.Render<Toggle>(p => p.Add(x => x.ChildContent, builder =>
        {
            builder.OpenComponent<QuasarForm>(0);
            builder.AddAttribute(1, "Validation", (QuasarFormValidator)(_ =>
            {
                Interlocked.Increment(ref rules);
                return ValueTask.FromResult(QuasarValidationResult.Valid);
            }));
            builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
            {
                inner.OpenComponent<QuasarTextField>(0);
                inner.AddAttribute(1, "Value", "x");
                inner.AddAttribute(2, "Validation", (QuasarValidator<string>)((_, _) =>
                {
                    Interlocked.Increment(ref fieldRuns);
                    return new ValueTask<QuasarValidationResult>(field.Task);
                }));
                inner.CloseComponent();
            }));
            builder.AddComponentReferenceCapture(3, reference => form = (QuasarForm)reference);
            builder.CloseComponent();
        }));
        Assert.NotNull(form);
        var rulesBefore = Volatile.Read(ref rules);
        var fieldBefore = Volatile.Read(ref fieldRuns);

        var validating = ValidateAsync(host, form!);
        try
        {
            await host.WaitForAssertionAsync(() => Assert.True(Volatile.Read(ref fieldRuns) > fieldBefore));

            // The page removes the form while its field still validates; the form's own rule would run next.
            if (remove)
                host.Render(p => p.Add(x => x.Show, false));
        }
        finally
        {
            // Released even when an assertion above fails, so the held rule never outlives the test.
            field.TrySetResult(QuasarValidationResult.Valid);
        }

        await validating.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        Assert.Equal(remove ? rulesBefore : rulesBefore + 1, Volatile.Read(ref rules));
    }

    private static Task ValidateAsync(IRenderedComponent<Toggle> host, QuasarForm form) =>
        host.InvokeAsync(() => form.ValidateAsync());

    // Draws its content while Show is true; set it false and the content is removed (and disposed) as a page would remove it.
    private sealed class Toggle : ComponentBase
    {
        [Parameter] public bool Show { get; set; } = true;

        [Parameter] public RenderFragment? ChildContent { get; set; }

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            if (Show)
                builder.AddContent(0, ChildContent);
        }
    }

    [Fact]
    public async Task ATieBreakerWhoseColumnIsRemovedNoLongerReachesLoadData()
    {
        var states = new ConcurrentQueue<QuasarTableState>();
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            states.Enqueue(state);
            return Task.FromResult(new QuasarTableData<Server>(Many(3), 3));
        }

        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.HeaderContent, Columns(Col(s => s.Name), Col(s => s.Load))));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(states));

        await cut.InvokeAsync(() => cut.Instance.SortAsync("Name", false));
        await cut.InvokeAsync(() => cut.Instance.SortAsync("Load", false, additive: true));
        Assert.Contains(states, state => state.AlsoSortBy is { Count: 1 } also && also[0].Key == "Load");
        var before = states.Count;

        cut.Render(p => p.Add(x => x.HeaderContent, Columns(Col(s => s.Name))));

        await cut.WaitForAssertionAsync(() => Assert.True(states.Count > before));
        var last = states.Last();
        Assert.Equal("Name", last.SortKey);
        Assert.Null(last.AlsoSortBy);
    }

    [Fact]
    public void ACountTotalIgnoresTheColumnsFormat()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(5))
            .Add(x => x.HeaderContent, Columns(
                Col(s => s.Name),
                Col(s => s.Seen, ("Format", "yyyy-MM-dd"), ("Aggregate", QuasarAggregate.Count)))));

        var cells = cut.FindAll("tfoot td");
        Assert.Equal("5", cells[1].TextContent.Trim());
    }

    [Fact]
    public async Task ASpanningRowCoversOnlyTheShownColumns()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(2))
            .Add(x => x.GroupBy, s => "All")
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.HeaderContent, Columns(Col(s => s.Name), Col(s => s.Load), Col(s => s.Seen))));
        Assert.Equal("3", cut.Find("tr.quasar-table-group th").GetAttribute("colspan"));

        await cut.InvokeAsync(() => cut.Instance.ToggleColumnAsync("Load", false));

        await cut.WaitForAssertionAsync(() => Assert.Equal("2", cut.Find("tr.quasar-table-group th").GetAttribute("colspan")));
    }

    [Fact]
    public async Task TurningVirtualizeOffLetsTheScrollWatcherGo()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(200))
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.HeaderContent, Columns(Col(s => s.Name))));
        await cut.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.windows.attach"));

        cut.Render(p => p.Add(x => x.Virtualize, false));

        await cut.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.windows.detach"));
        var first = cut.Instance.Window.First;
        await cut.InvokeAsync(() => cut.Instance.HandleScrollAsync(4000, 400));
        Assert.Equal(first, cut.Instance.Window.First);
    }

    [Fact]
    public async Task AWindowWhoseAttachFailedTriesAgainOnTheNextDraw()
    {
        await using var context = Loose();
        using var attachCall = context.JSInterop.SetupVoid("quasarUi.windows.attach", _ => true);
        attachCall.SetException(new JSException("not yet"));
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(200))
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.HeaderContent, Columns(Col(s => s.Name))));
        await cut.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.windows.attach"));

        cut.Render(p => p.Add(x => x.Height, "420px"));

        await cut.WaitForAssertionAsync(() => Assert.True(context.JSInterop.Invocations.Where(call => call.Identifier == "quasarUi.windows.attach").Skip(1).Any()));
    }

    [Fact]
    public void AWindowThatGrowsKeepsItsMeasuredSizesAndAShrinkForgetsTheOnesThatWent()
    {
        var window = new QuasarWindowState();
        window.Reset(10, 40);
        Assert.True(window.SetSize(2, 100));

        // Grows past its room, then within the room it doubled to.
        window.Resize(15);
        Assert.True(window.SetSize(12, 70));
        window.Resize(18);
        Assert.Equal(18, window.Count);
        Assert.Equal((18 * 40) + 60 + 30, window.OffsetOf(18), 3);
        Assert.Equal((13 * 40) + 60 + 30, window.OffsetOf(13), 3);

        // A shrink below item 12 forgets its size, so growing again starts it from the estimate.
        window.Resize(5);
        Assert.Equal((5 * 40) + 60, window.OffsetOf(5), 3);
        window.Resize(16);
        Assert.Equal((16 * 40) + 60, window.OffsetOf(16), 3);
    }

    [Fact]
    public async Task ACompareTableWithAStateKeyNeitherReadsNorWaitsForASavedView()
    {
        var loads = 0;
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            Interlocked.Increment(ref loads);
            return Task.FromResult(new QuasarTableData<Server>(Many(3), 3));
        }

        await using var context = Loose();
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.StateKey, "rf1-compare")
            .Add(x => x.RowLabel, s => s.Name)
            .Add(x => x.HeaderContent, Columns(Col(s => s.Load))));

        await cut.WaitForAssertionAsync(() => Assert.Equal(1, Volatile.Read(ref loads)));
        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier is "quasarUi.readLocal" or "quasarUi.writeLocal");
    }

    [Fact]
    public async Task ASelectAllCheckboxDrawnAgainGetsItsMixedLookAgain()
    {
        await using var context = Loose();
        var rows = Many(3);
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.SelectedItems, new[] { rows[0] })
            .Add(x => x.HeaderContent, Columns(Col(s => s.Name))));

        int MixedCalls() => context.JSInterop.Invocations.Count(call => call.Identifier == "quasarUi.setIndeterminate" && call.Arguments[1] is true);
        await cut.WaitForAssertionAsync(() => Assert.Equal(1, MixedCalls()));

        cut.Render(p => p.Add(x => x.SelectionMode, QuasarTableSelectionMode.Single));
        cut.Render(p => p.Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, MixedCalls()));
    }

    // ----- Test doubles (code L20) -----

    private sealed class Probe : ComponentBase;

    [Fact]
    public async Task TheRecordingDialogServiceChecksItsArgumentsAndHonoursCancellation()
    {
        var dialogs = new QuasarRecordingDialogService();
        await Assert.ThrowsAsync<ArgumentException>(() => dialogs.ShowMessageBoxAsync(" ", "body"));
        await Assert.ThrowsAsync<ArgumentNullException>(() => dialogs.ShowMessageBoxAsync("Title", null!));
        await Assert.ThrowsAsync<ArgumentException>(() => dialogs.ShowAsync(typeof(string)));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        Assert.Null(await dialogs.ShowMessageBoxAsync("Title", "body", cancellationToken: cancelled.Token));
        var alreadyCancelled = await dialogs.ShowAsync<Probe>(cancellationToken: cancelled.Token);
        Assert.True((await alreadyCancelled.Result.WaitAsync(QuasarTestWait.Gate, TimeProvider.System, CancellationToken.None)).Canceled);

        using var later = new CancellationTokenSource();
        var open = await dialogs.ShowAsync<Probe>(cancellationToken: later.Token);
        Assert.False(open.Result.IsCompleted);
        await later.CancelAsync();
        Assert.True((await open.Result.WaitAsync(QuasarTestWait.Gate, TimeProvider.System, CancellationToken.None)).Canceled);
    }

    [Fact]
    public void TheRecordingToastServiceCopiesTheOptionsAndHoldsTheDuration()
    {
        var toasts = new QuasarRecordingToastService();
        QuasarToastOptions? kept = null;
        toasts.Add("Saved", configure: options =>
        {
            options.Duration = TimeSpan.FromDays(3);
            kept = options;
        });
        toasts.Add("Negative", configure: options => options.Duration = TimeSpan.FromSeconds(-1));

        kept!.Class = "changed-later";
        var first = toasts.Snapshot[0];
        Assert.Equal(TimeSpan.FromHours(24), first.Options.Duration);
        Assert.Null(first.Options.Class);
        Assert.Equal(TimeSpan.Zero, toasts.Snapshot[1].Options.Duration);
    }
}
