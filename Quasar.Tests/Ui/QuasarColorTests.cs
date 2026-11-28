using MudBlazor.Utilities;
using Quasar.Ui;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarColorTests
{
    [Theory]
    [InlineData("#00c0fd", 0, 192, 253, 255)]
    [InlineData("#00C0FD", 0, 192, 253, 255)]
    [InlineData("#00c0fd33", 0, 192, 253, 51)]
    [InlineData("#0cf", 0, 204, 255, 255)]
    [InlineData("#0cf8", 0, 204, 255, 136)]
    [InlineData("  #FFFFFF  ", 255, 255, 255, 255)]
    [InlineData("rgb(1, 2, 3)", 1, 2, 3, 255)]
    [InlineData("RGB(1,2,3)", 1, 2, 3, 255)]
    [InlineData("rgba(30, 40, 50, 0.2)", 30, 40, 50, 51)]
    [InlineData("rgba(30 40 50 / 20%)", 30, 40, 50, 51)]
    [InlineData("rgb(100%, 0%, 50%)", 255, 0, 128, 255)]
    [InlineData("rgb(300, -5, 3)", 255, 0, 3, 255)]
    [InlineData("rgba(0,0,0,0)", 0, 0, 0, 0)]
    [InlineData("rgba(0,0,0,2)", 0, 0, 0, 255)]
    public void ParsesSupportedText(string text, int r, int g, int b, int a)
    {
        Assert.True(QuasarColor.TryParse(text, out var color));
        Assert.Equal(new QuasarColor((byte)r, (byte)g, (byte)b, (byte)a), color);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("red")]
    [InlineData("#12")]
    [InlineData("#12345")]
    [InlineData("#1234567")]
    [InlineData("#gggggg")]
    [InlineData("rgb(1, 2)")]
    [InlineData("rgb(1, 2, 3, 4, 5)")]
    [InlineData("rgb(a, b, c)")]
    [InlineData("hsl(0, 0%, 0%)")]
    [InlineData("rgb(1, 2, 3")]
    [InlineData("rgbx(1, 2, 3)")]
    public void RejectsUnsupportedText(string? text)
    {
        Assert.False(QuasarColor.TryParse(text, out var color));
        Assert.Equal(default, color);
    }

    [Fact]
    public void ParseThrowsForBadText() =>
        Assert.Throws<FormatException>(() => QuasarColor.Parse("nope"));

    [Fact]
    public void FormatsLowerCaseHexWithAndWithoutAlpha()
    {
        var color = new QuasarColor(0, 192, 253, 51);

        Assert.Equal("#00c0fd", color.ToHex());
        Assert.Equal("#00c0fd33", color.ToHexA());
        Assert.Equal("#00c0fd33", color.ToCss());
        Assert.Equal("#00c0fd", color.WithAlpha(255).ToCss());
        Assert.Equal("#00c0fd33", color.ToString());
        Assert.True(color.HasAlpha);
        Assert.False(color.WithAlpha(255).HasAlpha);
    }

    [Theory]
    [InlineData("#00c0fd")]
    [InlineData("#00c0fd33")]
    [InlineData("#faf0d4ff")]
    [InlineData("rgba(30, 40, 50, 0.2)")]
    [InlineData("#0cf")]
    public void AgreesWithMudColorOnStoredBrandingValues(string text)
    {
        // The palette adapter used MudColor until now. Stored colors must keep
        // the same channels, so existing branding files read the same.
        var mud = new MudColor(text);
        Assert.True(QuasarColor.TryParse(text, out var native));

        Assert.Equal(mud.R, native.R);
        Assert.Equal(mud.G, native.G);
        Assert.Equal(mud.B, native.B);
        Assert.Equal(mud.A, native.A);
        Assert.Equal(mud.ToString(MudColorOutputFormats.HexA), native.ToHexA());
        Assert.Equal(mud.ToString(MudColorOutputFormats.Hex), native.ToHex());
    }

    [Fact]
    public void HexRoundTripsEveryChannel()
    {
        for (var value = 0; value < 256; value += 5)
        {
            var color = new QuasarColor((byte)value, (byte)(255 - value), (byte)(value / 2), (byte)value);
            Assert.Equal(color, QuasarColor.Parse(color.ToHexA()));
        }
    }
}
