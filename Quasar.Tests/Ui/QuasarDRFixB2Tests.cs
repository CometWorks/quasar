using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Fixes after the deep review (stage 2) for the kit's internals and patterns (fix agent DR-B2).
public sealed class QuasarDRFixB2Tests
{
    private sealed class Row
    {
        public string Id { get; set; } = string.Empty;

        public double Ratio { get; set; }
    }

    // ---- B2-F1: a null list or key fails at the call, with a message that names the cause ----

    [Fact]
    public void AStableRowsWithoutAKeyFunctionThrowsAtTheConstructor() =>
        Assert.Throws<ArgumentNullException>(() => new QuasarStableRows<Row>(null!));

    [Fact]
    public void ReusingANullListThrowsAnArgumentNullException() =>
        Assert.Throws<ArgumentNullException>(() => new QuasarStableRows<Row>(row => row.Id).Reuse(null!));

    [Fact]
    public void AKeyThatIsNullThrowsAnArgumentExceptionNamingTheRow()
    {
        var rows = new QuasarStableRows<Row>(row => row.Id is "" ? null! : row.Id);

        var error = Assert.Throws<ArgumentException>(() => rows.Reuse([new Row { Id = "a" }, new Row()]));

        Assert.Contains("row 1", error.Message, StringComparison.Ordinal);
    }

    // ---- B2-F11: NaN and infinity do not make a row count as changed ----

    [Fact]
    public void ARowHoldingNaNOrInfinityKeepsItsInstance()
    {
        var rows = new QuasarStableRows<Row>(row => row.Id);
        var first = rows.Reuse([new Row { Id = "a", Ratio = double.NaN }, new Row { Id = "b", Ratio = double.PositiveInfinity }]);

        var second = rows.Reuse([new Row { Id = "a", Ratio = double.NaN }, new Row { Id = "b", Ratio = double.PositiveInfinity }]);

        Assert.Same(first[0], second[0]);
        Assert.Same(first[1], second[1]);
    }

    [Fact]
    public void ARowWhoseNumberChangedStillGetsItsFreshInstance()
    {
        var rows = new QuasarStableRows<Row>(row => row.Id);
        var first = rows.Reuse([new Row { Id = "a", Ratio = double.NaN }]);

        var second = rows.Reuse([new Row { Id = "a", Ratio = 1 }]);

        Assert.NotSame(first[0], second[0]);
    }

    // ---- B2-F2, B2-F3: the timeline is a list for every screen reader and says the state of a tone ----

    [Fact]
    public void ATimelineDrawsRoleListAndKeepsItsOwnRoleAndNameOverExtraAttributes()
    {
        using var context = new BunitContext();

        using var cut = context.Render<QuasarTimeline>(p => p
            .Add(x => x.Label, "History")
            .AddUnmatched("role", "presentation")
            .AddUnmatched("aria-label", "other")
            .AddUnmatched("data-x", "1"));

        var list = cut.Find("ol");
        Assert.Equal("list", list.GetAttribute("role"));
        Assert.Equal("History", list.GetAttribute("aria-label"));
        Assert.Equal("1", list.GetAttribute("data-x"));
    }

    [Fact]
    public void ATimelineWithoutALabelTakesTheNameThePageGave()
    {
        using var context = new BunitContext();

        using var cut = context.Render<QuasarTimeline>(p => p.AddUnmatched("aria-label", "From the page"));

        Assert.Equal("From the page", cut.Find("ol").GetAttribute("aria-label"));
    }

    [Theory]
    [InlineData(QuasarTone.Info, "Info: ")]
    [InlineData(QuasarTone.Success, "Success: ")]
    [InlineData(QuasarTone.Warning, "Warning: ")]
    [InlineData(QuasarTone.Error, "Error: ")]
    public void AToneItemReadsOutItsStateBeforeTheTitle(QuasarTone tone, string word)
    {
        using var context = new BunitContext();

        using var cut = context.Render<QuasarTimelineItem>(p => p.Add(x => x.Title, "Restart").Add(x => x.Tone, tone));

        Assert.Equal(word, cut.Find("li .quasar-sr-only").TextContent);
    }

    [Theory]
    [InlineData(QuasarTone.Default)]
    [InlineData(QuasarTone.Primary)]
    [InlineData(QuasarTone.Secondary)]
    public void AnItemWithAToneThatIsNoStateReadsOutNothingExtra(QuasarTone tone)
    {
        using var context = new BunitContext();

        using var cut = context.Render<QuasarTimelineItem>(p => p.Add(x => x.Title, "Restart").Add(x => x.Tone, tone));

        Assert.Empty(cut.FindAll(".quasar-sr-only"));
    }

    // ---- B2-F5: a total that decimal cannot hold is still not shown as 0 ----

    [Fact]
    public void ATotalOfTinyDoublesIsNotZero()
    {
        object?[] rows = [1e-30d, 2e-30d];

        var sum = QuasarAggregates.Compute(rows, value => value, QuasarAggregate.Sum);
        var average = QuasarAggregates.Compute(rows, value => value, QuasarAggregate.Average);

        Assert.Equal(3e-30d, Assert.IsType<double>(sum), 1e-40);
        Assert.Equal(1.5e-30d, Assert.IsType<double>(average), 1e-40);
    }

    [Fact]
    public void ATotalThatReallyIsZeroStaysZero()
    {
        object?[] rows = [1e-30d, -1e-30d];

        Assert.Equal(0d, QuasarAggregates.Compute(rows, value => value, QuasarAggregate.Sum));
    }

    // ---- B2-F6: text in a minimum or maximum compares the way the column sorts, whatever the browser's string rule ----

    [Fact]
    public void AMinimumOfTextIgnoresCaseLikeTheColumnSort()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            object?[] rows = ["b", "A", "a"];

            // "A" and "a" are the same text for the sort, so the first of them stays.
            Assert.Equal("A", QuasarAggregates.Compute(rows, value => value, QuasarAggregate.Min));
            Assert.Equal("b", QuasarAggregates.Compute(rows, value => value, QuasarAggregate.Max));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // ---- B2-F7: a size is plain ASCII with calc() as the only function ----

    [Theory]
    [InlineData("calc(1px + log2(3px))")]
    [InlineData("calc(1px + min(3px, 2px))")]
    [InlineData("calc(1Kpx)")]
    [InlineData("calc(1px + 2PXK)")]
    public void ASizeWithAnotherFunctionOrANonAsciiLetterIsRefused(string size) =>
        Assert.Null(QuasarCssLength.Sanitize(size));

    [Theory]
    [InlineData("calc(100vh - 8rem)")]
    [InlineData("CALC(1PX + 2REM)")]
    [InlineData("calc(2 * (3px + 1px))")]
    [InlineData("20rem")]
    [InlineData(".5rem")]
    public void APlainSizeIsStillAccepted(string size) =>
        Assert.Equal(size, QuasarCssLength.Sanitize(size));

    // ---- B2-F8: a file name Windows reserves is not handed to the browser as it is ----

    [Theory]
    [InlineData("CON", "_CON.csv")]
    [InlineData("nul", "_nul.csv")]
    [InlineData("Prn.csv", "_Prn.csv")]
    [InlineData("aux.txt", "_aux.txt.csv")]
    [InlineData("COM1", "_COM1.csv")]
    [InlineData("lpt9", "_lpt9.csv")]
    [InlineData(".csv", "export.csv")]
    [InlineData("COM0", "COM0.csv")]
    [InlineData("COM10", "COM10.csv")]
    [InlineData("console", "console.csv")]
    [InlineData("servers", "servers.csv")]
    public void AReservedDeviceNameGetsAnUnderscoreAndADotCsvNameBecomesExport(string requested, string expected) =>
        Assert.Equal(expected, QuasarCsv.FileName(requested));

    // ---- B2-F9: the member cache still answers repeats from the first lookup ----

    [Fact]
    public void TheSameColumnPropertyGivesTheSameAccessEachTime()
    {
        var first = QuasarMember.Of<Row>(row => row.Id);
        var second = QuasarMember.Of<Row>(row => row.Id);

        Assert.Same(first, second);
    }

    // ---- B2-F10: a grid whose size script is missing says so once ----

    [Fact]
    public async Task AGridWhoseSizeScriptCannotStartWritesOneWarning()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = new BunitContext();
        context.JSInterop.SetupVoid("quasarUi.sizeObserve", _ => true).SetException(new JSException("quasarUi is not defined"));
        context.JSInterop.SetupVoid("quasarUi.sizeStop", _ => true).SetVoidResult();

        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, _ => { })));
        cut.Render();
        cut.Render();

        Assert.Single(capture.Messages, message => message.Contains("OnSizeChanged will not run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSizeObserverKeepsWhyItFailedUntilItIsReset()
    {
        await using var context = new BunitContext();
        context.JSInterop.SetupVoid("quasarUi.sizeObserve", _ => true).SetException(new JSException("missing"));
        var observer = new QuasarSizeObserver(context.JSInterop.JSRuntime, (_, _, _, _) => Task.CompletedTask);

        await observer.ObserveAsync(default, false, false);

        Assert.True(observer.HasFailed);
        Assert.IsType<JSException>(observer.Failure);
        observer.ResetFailure();
        Assert.Null(observer.Failure);
    }
}
