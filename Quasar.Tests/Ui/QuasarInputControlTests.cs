using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarInputControlTests
{
    private static readonly QuasarOption<string>[] Choices =
    [
        new("a", "Alpha"),
        new("b", "Bravo"),
        new("c", "Charlie") { Disabled = true },
        new("d", "Delta"),
    ];

    [Fact]
    public void ToggleGroupIsARadioGroupWithOneTabStop()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarToggleGroup<string>>(p => p
            .Add(x => x.Label, "View")
            .Add(x => x.Items, Choices)
            .Add(x => x.Value, "b"));

        Assert.Equal("radiogroup", cut.Find("[role=radiogroup]").GetAttribute("role"));
        var buttons = cut.FindAll("button[role=radio]");
        Assert.Equal(4, buttons.Count);
        Assert.Equal("true", buttons[1].GetAttribute("aria-checked"));
        Assert.Equal("0", buttons[1].GetAttribute("tabindex"));
        Assert.Equal("-1", buttons[0].GetAttribute("tabindex"));
        Assert.True(buttons[2].HasAttribute("disabled"));
    }

    [Fact]
    public void ToggleGroupWithNoSelectionPutsTheFirstOptionInTheTabOrder()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarToggleGroup<string>>(p => p.Add(x => x.Items, Choices));

        Assert.Equal("0", cut.FindAll("button[role=radio]")[0].GetAttribute("tabindex"));
    }

    [Fact]
    public void ToggleGroupClickCommitsTheValue()
    {
        string? committed = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarToggleGroup<string>>(p => p
            .Add(x => x.Items, Choices)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        cut.FindAll("button[role=radio]")[1].Click();

        Assert.Equal("b", committed);
    }

    [Fact]
    public void ToggleGroupArrowKeysSkipDisabledOptionsAndWrap()
    {
        string? committed = null;
        var callback = EventCallback.Factory.Create<string>(this, value => committed = value);
        using var context = new BunitContext();
        using var cut = context.Render<QuasarToggleGroup<string>>(p => p
            .Add(x => x.Items, Choices).Add(x => x.Value, "b").Add(x => x.ValueChanged, callback));

        // "c" is disabled, so the arrow skips it.
        cut.Find("[role=radiogroup]").KeyDown(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Equal("d", committed);

        // From the last option the arrow wraps to the first.
        cut.Render(p => p.Add(x => x.Items, Choices).Add(x => x.Value, "d").Add(x => x.ValueChanged, callback));
        cut.Find("[role=radiogroup]").KeyDown(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Equal("a", committed);

        cut.Render(p => p.Add(x => x.Items, Choices).Add(x => x.Value, "a").Add(x => x.ValueChanged, callback));
        cut.Find("[role=radiogroup]").KeyDown(new KeyboardEventArgs { Key = "End" });
        Assert.Equal("d", committed);

        cut.Render(p => p.Add(x => x.Items, Choices).Add(x => x.Value, "d").Add(x => x.ValueChanged, callback));
        cut.Find("[role=radiogroup]").KeyDown(new KeyboardEventArgs { Key = "Home" });
        Assert.Equal("a", committed);
    }

    [Fact]
    public void SliderRendersRangeAttributesAndTheCurrentValue()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSlider>(p => p
            .Add(x => x.Label, "Volume")
            .Add(x => x.Min, 10)
            .Add(x => x.Max, 50)
            .Add(x => x.Step, 5)
            .Add(x => x.Unit, "%")
            .Add(x => x.Value, 25));

        var input = cut.Find("input[type=range]");
        Assert.Equal("10", input.GetAttribute("min"));
        Assert.Equal("50", input.GetAttribute("max"));
        Assert.Equal("5", input.GetAttribute("step"));
        Assert.Equal("25", input.GetAttribute("value"));
        Assert.Equal("25%", cut.Find("output").TextContent);
        Assert.Equal(input.Id, cut.Find("label").GetAttribute("for"));
    }

    [Fact]
    public void SliderChangeCommitsTheValueClampedToTheRange()
    {
        double committed = -1;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSlider>(p => p
            .Add(x => x.Max, 10)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<double>(this, value => committed = value)));

        cut.Find("input").Change("7.5");
        Assert.Equal(7.5, committed);

        cut.Find("input").Change("99");
        Assert.Equal(10, committed);
    }

    [Fact]
    public void SliderIgnoresTextThatIsNotANumber()
    {
        double committed = -1;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSlider>(p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<double>(this, value => committed = value)));

        cut.Find("input").Change("abc");

        Assert.Equal(-1, committed);
    }

    [Fact]
    public void SliderCanHideItsValue()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSlider>(p => p.Add(x => x.ShowValue, false));

        Assert.Empty(cut.FindAll("output"));
    }

    [Fact]
    public void RatingRendersOneRadioPerStar()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarRating>(p => p
            .Add(x => x.Label, "Quality")
            .Add(x => x.Max, 5)
            .Add(x => x.Value, 3));

        var radios = cut.FindAll("input[type=radio]");
        Assert.Equal(5, radios.Count);
        Assert.True(radios[2].HasAttribute("checked"));
        Assert.Equal(3, cut.FindAll(".quasar-rating-star.is-filled").Count);
        Assert.Equal("radiogroup", cut.Find(".quasar-rating").GetAttribute("role"));
    }

    [Fact]
    public void RatingCommitsTheChosenStar()
    {
        var committed = 0;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarRating>(p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int>(this, value => committed = value)));

        cut.FindAll("input[type=radio]")[3].Change(true);

        Assert.Equal(4, committed);
    }

    [Fact]
    public void RatingCanBeClearedWhenAllowed()
    {
        var committed = 9;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarRating>(p => p
            .Add(x => x.AllowClear, true)
            .Add(x => x.Value, 2)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int>(this, value => committed = value)));

        cut.Find(".quasar-rating-clear").Click();

        Assert.Equal(0, committed);
    }

    [Fact]
    public void ReadOnlyRatingIsAnImageWithAReadableValue()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarRating>(p => p
            .Add(x => x.ReadOnly, true)
            .Add(x => x.Value, 4));

        var rating = cut.Find(".quasar-rating");
        Assert.Equal("img", rating.GetAttribute("role"));
        Assert.Equal("4 of 5", rating.GetAttribute("aria-label"));
        Assert.Empty(cut.FindAll("input"));
    }

    [Fact]
    public void RequiredRatingNeedsAtLeastOneStar()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarRating>(p => p
            .Add(x => x.Required, true)
            .Add(x => x.AllowClear, true)
            .Add(x => x.Value, 2));

        // Clearing the rating leaves it empty, which a required rating refuses.
        cut.Find(".quasar-rating-clear").Click();

        cut.WaitForAssertion(() => Assert.Contains(
            "This field is required.", cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal));
    }

    [Fact]
    public void OtpIsOneOneTimeCodeInputLimitedToItsLength()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarOtpField>(p => p.Add(x => x.Label, "Code").Add(x => x.Length, 4));

        var input = cut.Find("input.quasar-otp-input");
        Assert.Equal("one-time-code", input.GetAttribute("autocomplete"));
        // No maxlength: the browser would cut a pasted "12-34" before it can be cleaned.
        Assert.Null(input.GetAttribute("maxlength"));
        Assert.Equal("numeric", input.GetAttribute("inputmode"));
        Assert.Equal("--quasar-otp-length:4", input.GetAttribute("style"));
        Assert.Equal(input.Id, cut.Find("label").GetAttribute("for"));
    }

    [Fact]
    public void OtpShowsTheExistingValue()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarOtpField>(p => p.Add(x => x.Length, 4).Add(x => x.Value, "12"));

        Assert.Equal("12", cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public async Task OtpCommitsAtOnceWhenTheCodeIsComplete()
    {
        // The commit pause runs on a fake clock that is never moved: a partial code waits for it, a complete one does not.
        string? committed = null;
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarOtpField>(p => p
            .Add(x => x.Length, 3)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        await cut.Find("input").InputAsync("12");
        Assert.Null(committed);

        await cut.Find("input").InputAsync("123");

        Assert.Equal("123", committed);
    }

    [Fact]
    public void OtpDropsLettersWhenNumericAndCutsToLength()
    {
        string? committed = null;
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarOtpField>(p => p
            .Add(x => x.Length, 4)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        // A paste of "12-34-56" keeps the digits and stops at the length.
        cut.Find("input").Input("12-34-56");

        cut.WaitForAssertion(() => Assert.Equal("1234", committed));
    }

    [Fact]
    public void OtpAlphanumericUppercasesLetters()
    {
        string? committed = null;
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarOtpField>(p => p
            .Add(x => x.Length, 3)
            .Add(x => x.Numeric, false)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        cut.Find("input").Input("a7c");

        cut.WaitForAssertion(() => Assert.Equal("A7C", committed));
    }

    [Fact]
    public void OtpWritesTheCleanedTextIntoTheSameInputWithoutRecreatingIt()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarOtpField>(p => p.Add(x => x.Id, "code").Add(x => x.Length, 4));
        cut.Find("input").Input("1x");

        cut.WaitForAssertion(() => Assert.Contains(context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.resetInputValue" && Equals(call.Arguments[0], "code") && Equals(call.Arguments[1], "1")));
        // The text is written into the existing input (no new element is drawn), and focus is not moved by a script call.
        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus");
    }

    [Fact]
    public void RequiredOtpNeedsTheWholeCode()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarOtpField>(p => p
            .Add(x => x.Required, true)
            .Add(x => x.Length, 4)
            .Add(x => x.Value, "12"));

        cut.Find("input").TriggerEvent("onblur", new FocusEventArgs());

        cut.WaitForAssertion(() => Assert.Contains(
            "This field is required.", cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("(000) 000-0000", "5551234567", "(555) 123-4567")]
    [InlineData("(000) 000-0000", "55", "(55")]
    [InlineData("(000) 000-0000", "(555) 1", "(555) 1")]
    [InlineData("000-000", "12a3b456", "123-456")]
    [InlineData("aa-00", "ab12", "ab-12")]
    [InlineData("**-**", "a1b2", "a1-b2")]
    [InlineData("00-00", "", "")]
    [InlineData("00", "12345", "12")]
    public void MaskFormatsTypedText(string mask, string text, string expected) =>
        Assert.Equal(expected, QuasarMask.Apply(mask, text));

    [Fact]
    public void MaskDoesNotLeaveATrailingLiteral()
    {
        Assert.Equal("12", QuasarMask.Apply("00-00", "12"));
        Assert.Equal("12-3", QuasarMask.Apply("00-00", "123"));
    }

    [Theory]
    [InlineData("00-00", "12-34", true)]
    [InlineData("00-00", "1234", true)]
    [InlineData("00-00", "12-3", false)]
    [InlineData("00-00", "", false)]
    [InlineData("000-", "123", true)]
    public void MaskKnowsWhenItIsComplete(string mask, string text, bool expected) =>
        Assert.Equal(expected, QuasarMask.IsComplete(mask, text));

    [Fact]
    public void MaskCountsItsSlots() => Assert.Equal(4, QuasarMask.SlotCount("(00) a*"));

    [Fact]
    public void MaskedFieldCarriesTheMaskAndFormatsOnChange()
    {
        string? committed = null;
        using var context = new BunitContext();

        // The field puts its formatted text back into the input through a script call.
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMaskedField>(p => p
            .Add(x => x.Label, "Phone")
            .Add(x => x.Mask, "(000) 000-0000")
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        var input = cut.Find("input");
        Assert.Equal("(000) 000-0000", input.GetAttribute("data-quasar-mask"));
        Assert.Equal("(000) 000-0000", input.GetAttribute("placeholder"));

        input.Change("5551234567");

        Assert.Equal("(555) 123-4567", committed);
    }

    [Fact]
    public void RequiredMaskedFieldNeedsEverySlotFilled()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMaskedField>(p => p
            .Add(x => x.Mask, "00-00")
            .Add(x => x.Required, true)
            .Add(x => x.Value, "12-3"));

        cut.Find("input").TriggerEvent("onblur", new FocusEventArgs());

        cut.WaitForAssertion(() => Assert.Contains(
            "This field is required.", cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal));
    }

    [Fact]
    public void MaskedFieldDoesNotCutAPastedNumberBeforeFormattingIt()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMaskedField>(p => p.Add(x => x.Mask, "(000) 000-0000"));

        // A maxlength would cut "+1 (555) 123-4567" to 14 characters and lose digits.
        Assert.Null(cut.Find("input").GetAttribute("maxlength"));
        Assert.Equal(14, QuasarMask.Apply("(000) 000-0000", "+1 (555) 123-4567").Length);
    }

    [Fact]
    public async Task OtpDoesNotCommitTheSameCodeTwiceWhenTypingPastTheEnd()
    {
        var commits = new List<string>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarOtpField>(p => p
            .Add(x => x.Length, 3)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => commits.Add(value))));

        await cut.Find("input").InputAsync("123");
        await cut.WaitForAssertionAsync(() => Assert.Single(commits));

        await cut.Find("input").InputAsync("1234");

        await cut.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.resetInputValue" && Equals(call.Arguments[1], "123")));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Equal("123", Assert.Single(commits));
    }

    [Fact]
    public void SliderShowsTheValueTheThumbReallyHas()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSlider>(p => p
            .Add(x => x.Min, 10)
            .Add(x => x.Max, 50)
            .Add(x => x.Value, 0));

        Assert.Equal("10", cut.Find("input").GetAttribute("value"));
        Assert.Equal("10", cut.Find("output").TextContent);
    }

    [Fact]
    public void FileUploadNamesItsInputWhenThereIsNoLabel()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarFileUpload>();

        Assert.Equal("Choose files", cut.Find("input[type=file]").GetAttribute("aria-label"));
    }

    [Fact]
    public void ReadOnlyRatingNamesTheFieldInItsLabel()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarRating>(p => p
            .Add(x => x.Label, "Quality")
            .Add(x => x.ReadOnly, true)
            .Add(x => x.Value, 3));

        Assert.Equal("Quality: 3 of 5", cut.Find(".quasar-rating").GetAttribute("aria-label"));
    }

    [Fact]
    public void NumberFieldClearReturnsFocusAfterItsInputIsRecreated()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        // The page as it was drawn at the moment focus was asked for. The matcher runs when the call is made.
        Func<(int Renders, bool ClearButtonDrawn)>? drawnNow = null;
        var atFocus = new List<(int Renders, bool ClearButtonDrawn)>();
        using var focusCall = context.JSInterop.SetupVoid(call =>
        {
            if (call.Identifier != "quasarUi.focus" || drawnNow is null)
                return false;

            atFocus.Add(drawnNow());
            return true;
        });
        focusCall.SetVoidResult();

        using var cut = context.Render<QuasarNumberField<int?>>(p => p
            .Add(x => x.Id, "port")
            .Add(x => x.Clearable, true)
            .Add(x => x.Value, 5));
        drawnNow = () => (cut.RenderCount, cut.FindAll(".quasar-input-action.is-clear").Count > 0);
        var rendersBeforeClear = cut.RenderCount;

        cut.Find(".quasar-input-action.is-clear").Click();

        // Focus is requested after the render that replaced the input (the same render removes the clear button), not
        // inside the click, before it.
        cut.WaitForAssertion(() => Assert.Contains(context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.focus" && Equals(call.Arguments[0], "port")));
        Assert.NotEmpty(atFocus);
        Assert.All(atFocus, state =>
        {
            Assert.True(state.Renders > rendersBeforeClear, "Focus was asked for before the field drew again.");
            Assert.False(state.ClearButtonDrawn, "Focus was asked for while the old input was still drawn.");
        });
    }

    [Fact]
    public void MaskedFieldCanBeCleared()
    {
        string? committed = "unset";
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMaskedField>(p => p
            .Add(x => x.Mask, "00-00")
            .Add(x => x.Clearable, true)
            .Add(x => x.Value, "12-34")
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        cut.Find(".quasar-input-action.is-clear").Click();

        Assert.Equal(string.Empty, committed);
    }
}
