using Bunit;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>The progress bar: range, accessible value text, tone and threshold bands.</summary>
public sealed class QuasarProgressTests
{
    private static readonly string[] Expected1 = ["quasar-progress"];

    private static readonly QuasarProgressBand[] TrafficLight =
    [
        new(70, QuasarTone.Success),
        new(90, QuasarTone.Warning),
        new(100, QuasarTone.Error),
    ];

    [Fact]
    public void DefaultsMatchTheOldMarkup()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Setup")
            .Add(x => x.Value, 50));

        var bar = cut.Find("progress");
        Assert.Equal("100", bar.GetAttribute("max"));
        Assert.Equal("50", bar.GetAttribute("value"));
        Assert.Equal("Setup", bar.GetAttribute("aria-label"));
        Assert.Equal(Expected1, bar.ClassList.ToArray());
        Assert.Null(bar.GetAttribute("aria-valuetext"));
        Assert.Null(bar.GetAttribute("title"));
        Assert.Empty(cut.FindAll(".quasar-progress-wrap"));
    }

    [Fact]
    public void IndeterminateHasNoValue()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Working")
            .Add(x => x.Indeterminate, true)
            .Add(x => x.Value, 40));

        Assert.False(cut.Find("progress").HasAttribute("value"));
    }

    [Theory]
    [InlineData(-5, "0")]
    [InlineData(150, "100")]
    [InlineData(double.NaN, "0")]
    public void ValuesOutsideTheRangeArePulledToTheEnds(double value, string expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "x")
            .Add(x => x.Value, value));

        Assert.Equal(expected, cut.Find("progress").GetAttribute("value"));
    }

    [Fact]
    public void MinAndMaxAreConvertedToTheNativeRange()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Copied")
            .Add(x => x.Min, 10)
            .Add(x => x.Max, 30)
            .Add(x => x.Value, 20));

        var bar = cut.Find("progress");
        Assert.Equal("20", bar.GetAttribute("max"));
        Assert.Equal("10", bar.GetAttribute("value"));
    }

    // A page binds Max to a total that is 0 until its data has loaded: that draws an empty bar and must not end the circuit.
    [Theory]
    [InlineData(10, 10)]
    [InlineData(20, 10)]
    [InlineData(0, double.NaN)]
    [InlineData(double.NegativeInfinity, 5)]
    [InlineData(0, double.PositiveInfinity)]
    [InlineData(-double.MaxValue, double.MaxValue)]
    public void ARangeThatCannotBeMeasuredDrawsAnEmptyBarAndDoesNotThrow(double min, double max)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "x")
            .Add(x => x.Value, 7)
            .Add(x => x.Min, min)
            .Add(x => x.Max, max));

        var bar = cut.Find("progress");
        Assert.Equal("1", bar.GetAttribute("max"));
        Assert.Equal("0", bar.GetAttribute("value"));
    }

    [Fact]
    public void ABarWithEqualLimitsTakesTheFirstBandThatWasGiven()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "x")
            .Add(x => x.Value, 50)
            .Add(x => x.Bands, new[]
            {
                new QuasarProgressBand(70, QuasarTone.Success),
                new QuasarProgressBand(70, QuasarTone.Error),
                new QuasarProgressBand(100, QuasarTone.Warning),
            }));

        Assert.Contains("quasar-progress-tone-success", cut.Find("progress").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void ValueTextIsReadAloudAndNeverATooltipWhileItIsDrawnBesideTheBar()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Threads")
            .Add(x => x.ValueText, "12 of 16 threads")
            .Add(x => x.ShowValueText, true));

        var bar = cut.Find("progress");
        Assert.Equal("12 of 16 threads", bar.GetAttribute("aria-valuetext"));
        Assert.Null(bar.GetAttribute("title"));
    }

    [Fact]
    public void ValueTextBecomesTheAccessibleValueWithoutATooltip()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Threads")
            .Add(x => x.Value, 75)
            .Add(x => x.ValueText, "12 of 16 threads"));

        var bar = cut.Find("progress");
        Assert.Equal("12 of 16 threads", bar.GetAttribute("aria-valuetext"));
        Assert.Null(bar.GetAttribute("title"));
        Assert.Empty(cut.FindAll(".quasar-progress-text"));
    }

    [Fact]
    public void ShowValueTextDrawsTheTextBesideTheBar()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Threads")
            .Add(x => x.Value, 75)
            .Add(x => x.ValueText, "12 of 16 threads")
            .Add(x => x.ShowValueText, true)
            .Add(x => x.Class, "mine"));

        Assert.Equal("12 of 16 threads", cut.Find(".quasar-progress-wrap > .quasar-progress-text").TextContent);
        Assert.Equal("true", cut.Find(".quasar-progress-text").GetAttribute("aria-hidden"));
        // The caller's class sits on the wrapper, not on the bar as well.
        Assert.Contains("mine", cut.Find(".quasar-progress-wrap").ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("mine", cut.Find("progress").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void ShowValueTextWithoutTextDrawsNothingExtra()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "x")
            .Add(x => x.ShowValueText, true));

        Assert.Empty(cut.FindAll(".quasar-progress-wrap"));
    }

    [Fact]
    public void ToneAddsTheControlsOwnClassAndClassAndAttributesReachTheBar()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "x")
            .Add(x => x.Tone, QuasarTone.Warning)
            .Add(x => x.Class, "mine")
            .AddUnmatched("data-probe", "1"));

        var bar = cut.Find("progress");
        Assert.Contains("quasar-progress-tone-warning", bar.ClassList, StringComparer.Ordinal);
        Assert.Contains("mine", bar.ClassList, StringComparer.Ordinal);
        Assert.Equal("1", bar.GetAttribute("data-probe"));
    }

    [Theory]
    [InlineData(10, "quasar-progress-tone-success")]
    [InlineData(70, "quasar-progress-tone-success")]
    [InlineData(80, "quasar-progress-tone-warning")]
    [InlineData(90, "quasar-progress-tone-warning")]
    [InlineData(95, "quasar-progress-tone-error")]
    [InlineData(100, "quasar-progress-tone-error")]
    public void BandsPickTheToneFromTheValue(double value, string expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Disk")
            .Add(x => x.Value, value)
            .Add(x => x.Bands, TrafficLight));

        Assert.Contains(expected, cut.Find("progress").ClassList, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData(30, "quasar-progress-tone-success")]
    [InlineData(50, "quasar-progress-tone-warning")]
    [InlineData(150, "quasar-progress-tone-error")]
    public void BandsGivenOutOfOrderAreSortedAndTheLastBandCoversTheRest(double value, string expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "Disk")
            .Add(x => x.Max, 200)
            .Add(x => x.Value, value)
            .Add(x => x.Bands, new QuasarProgressBand[]
            {
                new(100, QuasarTone.Error),
                new(40, QuasarTone.Success),
                new(70, QuasarTone.Warning),
            }));

        // 150 is above every limit, so it takes the tone of the highest band; 50 and 30 show the sort put the low bands first.
        Assert.Contains(expected, cut.Find("progress").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void BandsOverrideToneButNotWhileIndeterminate()
    {
        using var context = new BunitContext();
        using var banded = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "x")
            .Add(x => x.Value, 10)
            .Add(x => x.Tone, QuasarTone.Error)
            .Add(x => x.Bands, TrafficLight));
        using var indeterminate = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "x")
            .Add(x => x.Indeterminate, true)
            .Add(x => x.Tone, QuasarTone.Error)
            .Add(x => x.Bands, TrafficLight));

        Assert.Contains("quasar-progress-tone-success", banded.Find("progress").ClassList, StringComparer.Ordinal);
        Assert.Contains("quasar-progress-tone-error", indeterminate.Find("progress").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void ChangingTheValueMovesTheBar()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarProgress>(p => p
            .Add(x => x.Label, "x")
            .Add(x => x.Value, 10)
            .Add(x => x.Bands, TrafficLight));

        cut.Render(p => p
            .Add(x => x.Label, "x")
            .Add(x => x.Value, 95)
            .Add(x => x.Bands, TrafficLight));

        Assert.Equal("95", cut.Find("progress").GetAttribute("value"));
        Assert.Contains("quasar-progress-tone-error", cut.Find("progress").ClassList, StringComparer.Ordinal);
    }
}
