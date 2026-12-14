using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// An address passed as an extra attribute never replaces the checked Href of a button or a list item.
/// </summary>
public sealed class QuasarC2FixGXPTests
{
    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static Dictionary<string, object> Attributes(params (string Name, object Value)[] items) =>
        items.ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal);

    // ---- A link's address, target and rel ----

    [Fact]
    public void AnAddressPassedAsAnExtraAttributeNeverReplacesTheCheckedHrefOfAButtonOrAListItem()
    {
        var bad = Attributes(("href", "javascript:alert(1)"));
        using var context = Loose();

        using var button = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.AdditionalAttributes, bad));
        Assert.Equal("/safe", button.Find("a").GetAttribute("href"));

        using var disabledButton = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.Disabled, true)
            .Add(x => x.AdditionalAttributes, bad));
        Assert.False(disabledButton.Find("a").HasAttribute("href"));

        using var unsafeButton = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "javascript:alert(1)")
            .Add(x => x.AdditionalAttributes, bad));
        Assert.False(unsafeButton.Find("a").HasAttribute("href"));

        using var item = context.Render<QuasarListItem>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.AdditionalAttributes, bad));
        Assert.Equal("/safe", item.Find("a").GetAttribute("href"));

        using var disabledItem = context.Render<QuasarListItem>(p => p
            .Add(x => x.Href, "/safe")
            .Add(x => x.Disabled, true)
            .Add(x => x.AdditionalAttributes, bad));
        Assert.False(disabledItem.Find("a").HasAttribute("href"));
    }
}
