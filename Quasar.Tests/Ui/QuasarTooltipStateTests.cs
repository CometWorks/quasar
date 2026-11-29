using Bunit;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>The tooltip's controlled state, click toggle, arrow and empty-text behaviour.</summary>
public sealed class QuasarTooltipStateTests
{
    [Fact]
    public void AutomaticIsTheDefaultAndAddsNoStateClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .AddChildContent("x"));

        var classes = cut.Find(".quasar-tip").ClassList;
        Assert.DoesNotContain("is-open", classes, StringComparer.Ordinal);
        Assert.DoesNotContain("is-off", classes, StringComparer.Ordinal);
        Assert.DoesNotContain("has-arrow", classes, StringComparer.Ordinal);
        Assert.False(cut.Find(".quasar-tip").HasAttribute("data-quasar-tip-click"));
    }

    [Fact]
    public void VisibleTruePinsTheTooltipOpen()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.Visible, true)
            .AddChildContent("x"));

        Assert.Contains("is-open", cut.Find(".quasar-tip").ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("is-off", cut.Find(".quasar-tip").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void VisibleFalseKeepsTheTooltipClosed()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.Visible, false)
            .AddChildContent("x"));

        Assert.Contains("is-off", cut.Find(".quasar-tip").ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("is-open", cut.Find(".quasar-tip").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void VisibleCanChangeAfterTheFirstRender()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.Visible, true)
            .AddChildContent("x"));

        // Parameters left out of a re-render keep their last value, so the new value is passed explicitly.
        cut.Render(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.Visible, (bool?)null)
            .AddChildContent("x"));

        // Back to automatic: neither pinned open nor kept closed, so hover and focus show it again.
        Assert.DoesNotContain("is-open", cut.Find(".quasar-tip").ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("is-off", cut.Find(".quasar-tip").ClassList, StringComparer.Ordinal);

        cut.Render(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.Visible, false)
            .AddChildContent("x"));
        Assert.Contains("is-off", cut.Find(".quasar-tip").ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("is-open", cut.Find(".quasar-tip").ClassList, StringComparer.Ordinal);

        cut.Render(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.Visible, true)
            .AddChildContent("x"));
        Assert.Contains("is-open", cut.Find(".quasar-tip").ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("is-off", cut.Find(".quasar-tip").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void ShowOnClickMarksTheWrapperForTheScript()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.ShowOnClick, true)
            .AddChildContent("x"));

        Assert.Equal("true", cut.Find(".quasar-tip").GetAttribute("data-quasar-tip-click"));
    }

    [Fact]
    public void ArrowAddsItsClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.Arrow, true)
            .Add(x => x.Placement, QuasarPlacement.Bottom)
            .AddChildContent("x"));

        var classes = cut.Find(".quasar-tip").ClassList;
        Assert.Contains("has-arrow", classes, StringComparer.Ordinal);
        Assert.Contains("quasar-tip-bottom", classes, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyTextDrawsNoTooltipAtAll(string text)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, text)
            .Add(x => x.Arrow, true)
            .Add(x => x.ShowDelay, 500)
            .AddChildContent("content"));

        var wrapper = cut.Find(".quasar-tip");
        Assert.Empty(cut.FindAll("[role=tooltip]"));
        Assert.Null(wrapper.GetAttribute("aria-describedby"));
        Assert.Null(wrapper.GetAttribute("style"));
        Assert.DoesNotContain("has-arrow", wrapper.ClassList, StringComparer.Ordinal);
        Assert.Equal("content", wrapper.TextContent);
    }

    [Fact]
    public void ClassAndPlacementStillWork()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.Class, "mine")
            .Add(x => x.Placement, QuasarPlacement.End)
            .AddChildContent("x"));

        var classes = cut.Find(".quasar-tip").ClassList;
        Assert.Contains("mine", classes, StringComparer.Ordinal);
        Assert.Contains("quasar-tip-end", classes, StringComparer.Ordinal);
    }
}
