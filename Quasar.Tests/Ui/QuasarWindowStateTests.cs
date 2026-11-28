using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// The arithmetic that decides which rows of a long table are drawn. It holds no component, so it is tested alone.
public sealed class QuasarWindowStateTests
{
    private static QuasarWindowState Window(int count, double estimate)
    {
        var state = new QuasarWindowState();
        state.Reset(count, estimate);
        return state;
    }

    [Fact]
    public void AnEmptyListHasNothingToDraw()
    {
        var state = Window(0, 40);

        Assert.Equal(0, state.First);
        Assert.Equal(-1, state.Last);
        Assert.Equal(0, state.Before);
        Assert.Equal(0, state.After);
        Assert.False(state.Update(0, 600, 6));
    }

    [Fact]
    public void ABrandNewWindowFillsAScreenBeforeTheViewHasReported()
    {
        var state = Window(1000, 40);

        // 600 pixels of 40-pixel rows is 15 rows, plus 6 on the far side.
        Assert.Equal(0, state.First);
        Assert.Equal(21, state.Last);
    }

    [Fact]
    public void UnmeasuredItemsAreTheEstimateAndMeasuredOnesTheirOwnSize()
    {
        var state = Window(10, 10);
        Assert.Equal(30, state.OffsetOf(3));

        Assert.True(state.SetSize(1, 25));

        Assert.Equal(45, state.OffsetOf(3));
        Assert.Equal(25, state.OffsetOf(2) - state.OffsetOf(1));
        Assert.Equal(115, state.OffsetOf(10));
    }

    [Theory]
    [InlineData(10.2)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void ASizeThatSaysNothingIsIgnored(double size)
    {
        var state = Window(10, 10);

        Assert.False(state.SetSize(2, size));
        Assert.Equal(100, state.OffsetOf(10));
    }

    [Fact]
    public void AnItemOutsideTheListIsIgnored()
    {
        var state = Window(3, 10);

        Assert.False(state.SetSize(3, 50));
        Assert.False(state.SetSize(-1, 50));
    }

    [Fact]
    public void IndexAtFindsTheItemThatCoversAnOffset()
    {
        var state = Window(3, 10);
        state.SetSize(1, 20);
        state.SetSize(2, 30);

        // Items start at 0, 10 and 30 and end at 60.
        Assert.Equal(0, state.IndexAt(0));
        Assert.Equal(0, state.IndexAt(9.9));
        Assert.Equal(1, state.IndexAt(10));
        Assert.Equal(1, state.IndexAt(29));
        Assert.Equal(2, state.IndexAt(30));
        Assert.Equal(2, state.IndexAt(500));
    }

    [Fact]
    public void TheWindowFollowsTheScrollPositionWithAMarginOnBothSides()
    {
        var state = Window(1000, 40);

        Assert.True(state.Update(4000, 400, 5));

        // 4000 is the start of item 100, and 4400 the start of item 110.
        Assert.Equal(95, state.First);
        Assert.Equal(115, state.Last);
        Assert.Equal(95 * 40, state.Before);
        Assert.Equal((1000 - 116) * 40, state.After);
    }

    [Fact]
    public void ScrollingPastTheEndStopsAtTheLastItem()
    {
        var state = Window(50, 40);

        state.Update(1_000_000, 400, 5);

        Assert.Equal(49, state.Last);
        Assert.Equal(0, state.After);
    }

    [Fact]
    public void UpdateReportsWhetherTheRangeChanged()
    {
        var state = Window(1000, 40);
        Assert.True(state.Update(2000, 400, 5));

        Assert.False(state.Update(2000, 400, 5));
        Assert.False(state.Update(2010, 400, 5));
        Assert.True(state.Update(2400, 400, 5));
    }

    [Fact]
    public void ResizeKeepsTheSizesAlreadyMeasured()
    {
        var state = Window(5, 10);
        state.SetSize(2, 50);

        state.Resize(8);
        Assert.Equal(8, state.Count);
        Assert.Equal(70, state.OffsetOf(3));
        Assert.Equal(120, state.OffsetOf(8));

        state.Resize(2);
        Assert.Equal(2, state.Count);
        Assert.Equal(20, state.OffsetOf(2));
    }

    [Fact]
    public void ResizeKeepsTheTreeConsistentWithAFreshOne()
    {
        var grown = Window(4, 10);
        grown.SetSize(1, 30);
        grown.SetSize(3, 5);
        grown.Resize(9);

        var fresh = Window(9, 10);
        fresh.SetSize(1, 30);
        fresh.SetSize(3, 5);

        for (var index = 0; index <= 9; index++)
            Assert.Equal(fresh.OffsetOf(index), grown.OffsetOf(index));
    }

    [Fact]
    public void AResetForgetsEveryMeasurement()
    {
        var state = Window(5, 10);
        state.SetSize(0, 100);

        state.Reset(5, 10);

        Assert.Equal(50, state.OffsetOf(5));
    }

    [Fact]
    public void ManyMeasurementsGiveTheSameOffsetsAsAPlainSum()
    {
        var state = Window(200, 20);
        var sizes = new double[200];
        for (var index = 0; index < sizes.Length; index++)
        {
            sizes[index] = 20 + ((index * 7) % 31);
            state.SetSize(index, sizes[index]);
        }

        var running = 0d;
        for (var index = 0; index <= 200; index++)
        {
            Assert.Equal(running, state.OffsetOf(index), 6);
            if (index < 200)
                running += sizes[index];
        }
    }
}
