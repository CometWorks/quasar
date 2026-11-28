using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>The icon of a list item: its own tone, and an accessible name so a state is not carried by colour alone.</summary>
public sealed class QuasarListItemIconTests
{
    [Fact]
    public void AnIconWithoutOptionsRendersAsBefore()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.Icon, QuasarIcons.Check)
            .AddChildContent("Supported"));

        var icon = cut.Find(".quasar-list-item .quasar-icon");
        Assert.Equal("true", icon.GetAttribute("aria-hidden"));
        Assert.Empty(cut.FindAll("[role=img]"));
        Assert.Empty(cut.FindAll(".quasar-list-item-icon"));
        Assert.DoesNotContain(icon.ClassList, name => name.Contains("-tone-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(QuasarTone.Success, "quasar-list-item-icon-tone-success")]
    [InlineData(QuasarTone.Error, "quasar-list-item-icon-tone-error")]
    [InlineData(QuasarTone.Warning, "quasar-list-item-icon-tone-warning")]
    public void IconToneAddsTheItemsOwnClassToTheIcon(QuasarTone tone, string expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.Icon, QuasarIcons.Check)
            .Add(x => x.IconTone, tone)
            .AddChildContent("Text"));

        Assert.Contains(expected, cut.Find(".quasar-list-item .quasar-icon").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void TheDefaultToneAddsNoClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.Icon, QuasarIcons.Check)
            .Add(x => x.IconTone, QuasarTone.Default)
            .AddChildContent("Text"));

        Assert.DoesNotContain(cut.Find(".quasar-list-item .quasar-icon").ClassList, name => name.Contains("-tone-", StringComparison.Ordinal));
    }

    [Fact]
    public void IconLabelExposesTheIconAsANamedImage()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.Icon, QuasarIcons.Check)
            .Add(x => x.IconTone, QuasarTone.Success)
            .Add(x => x.IconLabel, "Supported")
            .AddChildContent("Same major version restores in full"));

        var image = cut.Find(".quasar-list-item span.quasar-list-item-icon[role=img]");
        Assert.Equal("Supported", image.GetAttribute("aria-label"));
        // The drawn icon inside stays hidden, so the name is read once.
        Assert.Equal("true", image.QuerySelector(".quasar-icon")!.GetAttribute("aria-hidden"));
        Assert.Contains("quasar-list-item-icon-tone-success", image.QuerySelector(".quasar-icon")!.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void IconLabelWithoutAnIconDrawsNothing()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.IconLabel, "Supported")
            .AddChildContent("Text"));

        Assert.Empty(cut.FindAll("[role=img]"));
    }

    [Fact]
    public void ABlankIconLabelIsTheSameAsNone()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.Icon, QuasarIcons.Check)
            .Add(x => x.IconLabel, "  ")
            .AddChildContent("Text"));

        Assert.Empty(cut.FindAll("[role=img]"));
    }

    [Fact]
    public void TheIconWorksInsideAButtonAndALink()
    {
        using var context = new BunitContext();
        using var button = context.Render<QuasarListItem>(p => p
            .Add(x => x.Icon, QuasarIcons.Check)
            .Add(x => x.IconLabel, "Done")
            .Add(x => x.OnClick, EventCallback.Factory.Create(this, () => { }))
            .AddChildContent("Go"));
        using var link = context.Render<QuasarListItem>(p => p
            .Add(x => x.Icon, QuasarIcons.Check)
            .Add(x => x.IconLabel, "Done")
            .Add(x => x.Href, "/servers")
            .AddChildContent("Servers"));

        Assert.NotNull(button.Find("button.quasar-list-item [role=img]"));
        Assert.NotNull(link.Find("a.quasar-list-item [role=img]"));
    }
}
