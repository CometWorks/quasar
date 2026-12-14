using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>The filter that keeps a page's extra attributes from breaking or scripting a control.</summary>
public sealed class QuasarAttributesTests
{
    [Theory]
    [InlineData("")]
    [InlineData("onmouseover")]
    [InlineData("formaction")]
    [InlineData("formnovalidate")]
    [InlineData("srcdoc")]
    [InlineData("xlink:href")]
    [InlineData("__internal_onclick")]
    [InlineData("data ok")]
    [InlineData("a<b")]
    [InlineData("1bad")]
    [InlineData("-x")]
    [InlineData(".x")]
    [InlineData(":x")]
    public void ADangerousNameIsDroppedWhileAnOrdinaryOneStays(string name)
    {
        var filtered = QuasarAttributes.Safe(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [name] = "1",
            ["data-ok"] = "1",
        });

        Assert.NotNull(filtered);
        Assert.False(filtered.ContainsKey(name));
        Assert.Equal("1", filtered["data-ok"]);
    }

    [Fact]
    public void TheSameInstanceComesBackWhenNothingIsDropped()
    {
        var attributes = new Dictionary<string, object>(StringComparer.Ordinal) { ["data-ok"] = "1" };

        Assert.Same(attributes, QuasarAttributes.Safe(attributes));
    }
}
