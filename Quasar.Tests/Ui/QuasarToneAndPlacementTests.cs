using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Per-control tone, label placement and the section tone on a card. Each control owns its own classes, so
/// toning one never touches another.
/// </summary>
public sealed class QuasarToneAndPlacementTests
{
    private static string[] Classes(AngleSharp.Dom.IElement element) => [.. element.ClassList];

    [Fact]
    public void CheckboxMarkupIsUnchangedAtTheDefaults()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCheckbox>(p => p.Add(x => x.Label, "Enabled"));

        Assert.Equal(["quasar-choice", "quasar-checkbox"], Classes(cut.Find("label.quasar-choice")));
    }

    [Theory]
    [InlineData(QuasarTone.Primary, "quasar-checkbox-tone-primary")]
    [InlineData(QuasarTone.Warning, "quasar-checkbox-tone-warning")]
    [InlineData(QuasarTone.Error, "quasar-checkbox-tone-error")]
    public void CheckboxToneAddsItsOwnClass(QuasarTone tone, string expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCheckbox>(p => p
            .Add(x => x.Label, "Delete data")
            .Add(x => x.Tone, tone));

        Assert.Contains(expected, Classes(cut.Find("label.quasar-choice")), StringComparer.Ordinal);
    }

    [Fact]
    public void TheDefaultToneAddsNoToneClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCheckbox>(p => p
            .Add(x => x.Label, "Plain")
            .Add(x => x.Tone, QuasarTone.Default));

        Assert.DoesNotContain(Classes(cut.Find("label.quasar-choice")), name => name.Contains("-tone-", StringComparison.Ordinal));
    }

    [Fact]
    public void ATonedControlDoesNotTouchItsNeighbours()
    {
        using var context = new BunitContext();
        using var toned = context.Render<QuasarCheckbox>(p => p.Add(x => x.Tone, QuasarTone.Error));
        using var plain = context.Render<QuasarSwitch>(p => p.Add(x => x.Label, "Other"));

        Assert.Contains("quasar-checkbox-tone-error", Classes(toned.Find("label.quasar-choice")), StringComparer.Ordinal);
        Assert.DoesNotContain(Classes(plain.Find("label.quasar-choice")), name => name.Contains("-tone-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(QuasarLabelPlacement.End, null)]
    [InlineData(QuasarLabelPlacement.Start, "is-label-start")]
    [InlineData(QuasarLabelPlacement.Top, "is-label-top")]
    [InlineData(QuasarLabelPlacement.Bottom, "is-label-bottom")]
    public void CheckboxLabelPlacementIsAClass(QuasarLabelPlacement placement, string? expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCheckbox>(p => p
            .Add(x => x.Label, "Label")
            .Add(x => x.LabelPlacement, placement));

        var classes = Classes(cut.Find("label.quasar-choice"));
        if (expected is null)
            Assert.DoesNotContain(classes, name => name.StartsWith("is-label-", StringComparison.Ordinal));
        else
            Assert.Contains(expected, classes, StringComparer.Ordinal);
    }

    [Fact]
    public void LabelPlacementNeverReordersTheMarkup()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCheckbox>(p => p
            .Add(x => x.Label, "Label")
            .Add(x => x.LabelPlacement, QuasarLabelPlacement.Start));

        var children = cut.Find("label.quasar-choice").Children;
        Assert.Equal("INPUT", children[0].TagName);
        Assert.Contains("quasar-choice-label", Classes(children[1]), StringComparer.Ordinal);
    }

    [Fact]
    public void FullWidthAddsItsClassOnEveryChoiceControl()
    {
        using var context = new BunitContext();
        using var checkbox = context.Render<QuasarCheckbox>(p => p.Add(x => x.FullWidth, true));
        using var toggle = context.Render<QuasarSwitch>(p => p
            .Add(x => x.FullWidth, true)
            .Add(x => x.LabelPlacement, QuasarLabelPlacement.Start));

        Assert.Contains("is-full-width", Classes(checkbox.Find("label.quasar-choice")), StringComparer.Ordinal);
        var switchClasses = Classes(toggle.Find("label.quasar-choice"));
        Assert.Contains("is-full-width", switchClasses, StringComparer.Ordinal);
        Assert.Contains("is-label-start", switchClasses, StringComparer.Ordinal);
        Assert.Contains("quasar-switch", switchClasses, StringComparer.Ordinal);
    }

    [Fact]
    public void SwitchToneAddsItsOwnClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSwitch>(p => p.Add(x => x.Tone, QuasarTone.Success));

        Assert.Contains("quasar-switch-tone-success", Classes(cut.Find("label.quasar-choice")), StringComparer.Ordinal);
    }

    [Fact]
    public void RadioGroupTonesTheGroupAndPlacesEachLabel()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarRadioGroup<string>>(p => p
            .Add(x => x.Label, "Mode")
            .Add(x => x.Items, new[] { new QuasarOption<string>("a", "A"), new QuasarOption<string>("b", "B") })
            .Add(x => x.Tone, QuasarTone.Warning)
            .Add(x => x.LabelPlacement, QuasarLabelPlacement.Top)
            .Add(x => x.FullWidth, true));

        Assert.Contains("quasar-radio-tone-warning", Classes(cut.Find("fieldset")), StringComparer.Ordinal);
        var labels = cut.FindAll("label.quasar-radio");
        Assert.Equal(2, labels.Count);
        foreach (var label in labels)
        {
            var classes = Classes(label);
            Assert.Contains("is-label-top", classes, StringComparer.Ordinal);
            Assert.Contains("is-full-width", classes, StringComparer.Ordinal);
            Assert.DoesNotContain(classes, name => name.Contains("-tone-", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void RadioGroupMarkupIsUnchangedAtTheDefaults()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarRadioGroup<string>>(p => p
            .Add(x => x.Items, new[] { new QuasarOption<string>("a", "A") }));

        Assert.Equal(["quasar-choice", "quasar-radio"], Classes(cut.Find("label.quasar-radio")));
    }

    [Theory]
    [InlineData(QuasarTone.Primary, "quasar-section-tone-primary")]
    [InlineData(QuasarTone.Success, "quasar-section-tone-success")]
    [InlineData(QuasarTone.Error, "quasar-section-tone-error")]
    public void CardToneSetsOnlyTheSectionClass(QuasarTone tone, string expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCard>(p => p
            .Add(x => x.Title, "Danger zone")
            .Add(x => x.Tone, tone)
            .AddChildContent("body"));

        var classes = Classes(cut.Find("section.quasar-card"));
        Assert.Contains(expected, classes, StringComparer.Ordinal);
        // A section tone must never recolour the text: the shared tone classes do, so they must not be used here.
        Assert.DoesNotContain(classes, name => name.StartsWith("quasar-tone-", StringComparison.Ordinal));
    }

    [Fact]
    public void CardWithoutToneHasNoSectionClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCard>(p => p.AddChildContent("body"));

        Assert.DoesNotContain(Classes(cut.Find("section.quasar-card")), name => name.StartsWith("quasar-section-tone-", StringComparison.Ordinal));
    }
}
