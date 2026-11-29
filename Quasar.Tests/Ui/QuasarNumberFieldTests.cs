using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarNumberFieldTests
{
    // A change whose committed text differs from the typed text (a clamp, a restored value) asks the page script to show the
    // committed text in the same input, so these tests accept any script call.
    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    [Fact]
    public void ChangeParsesTheInvariantValue()
    {
        // The native number input reports an invariant number. Under a culture with a decimal comma and "." as the group
        // separator, a culture-sensitive parse would read "1.5" as 15; the field must read 1.5.
        var value = 0d;
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = QuasarTestCultures.Get("de-DE");
        try
        {
            using var context = Loose();
            using var cut = Render<double>(context, value, next => value = next);

            cut.Find("input").Change("1.5");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        Assert.Equal(1.5, value);
    }

    [Fact]
    public void RendersNumericAttributes()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, 5)
            .Add(p => p.Min, "1")
            .Add(p => p.Max, "65535")
            .Add(p => p.Step, "1"));

        var input = cut.Find("input");
        Assert.Equal("number", input.GetAttribute("type"));
        Assert.Equal("1", input.GetAttribute("min"));
        Assert.Equal("65535", input.GetAttribute("max"));
        Assert.Equal("1", input.GetAttribute("step"));
    }

    [Fact]
    public void WholeNumberFieldMarksItselfAndStepsByOne()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, 5));

        var input = cut.Find("input");
        Assert.True(input.HasAttribute("data-quasar-integer"));
        Assert.Equal("1", input.GetAttribute("step"));
        Assert.Equal("numeric", input.GetAttribute("inputmode"));
    }

    [Fact]
    public void WholeNumberFieldKeepsAStepTheCallerSets()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, 5)
            .Add(p => p.Step, "10"));

        Assert.Equal("10", cut.Find("input").GetAttribute("step"));
    }

    [Fact]
    public void EveryWholeNumberTypeIsMarked()
    {
        using var context = Loose();
        Assert.True(IsMarkedWholeNumber<sbyte>(context));
        Assert.True(IsMarkedWholeNumber<byte>(context));
        Assert.True(IsMarkedWholeNumber<short>(context));
        Assert.True(IsMarkedWholeNumber<ushort>(context));
        Assert.True(IsMarkedWholeNumber<int>(context));
        Assert.True(IsMarkedWholeNumber<uint>(context));
        Assert.True(IsMarkedWholeNumber<long>(context));
        Assert.True(IsMarkedWholeNumber<ulong>(context));
        Assert.True(IsMarkedWholeNumber<int?>(context));
    }

    [Fact]
    public void DecimalTypesAreNotMarkedAndUseTheDecimalKeyboard()
    {
        using var context = Loose();
        Assert.False(IsMarkedWholeNumber<float>(context));
        Assert.False(IsMarkedWholeNumber<double>(context));
        Assert.False(IsMarkedWholeNumber<decimal>(context));
        Assert.False(IsMarkedWholeNumber<double?>(context));

        using var cut = context.Render<QuasarNumberField<double>>();
        var input = cut.Find("input");
        // A decimal field steps from where it is: with no step attribute a browser would use 1 and snap 1.5 to a whole number.
        Assert.Equal("any", input.GetAttribute("step"));
        Assert.Equal("decimal", input.GetAttribute("inputmode"));
    }

    [Fact]
    public void UnsignedTypeOrNonNegativeMinimumBlocksTheMinusSign()
    {
        using var context = Loose();

        using var signed = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, 5)
            .Add(p => p.Min, "-5"));
        Assert.False(signed.Find("input").HasAttribute("data-quasar-unsigned"));

        using var unsignedMinimum = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, 5)
            .Add(p => p.Min, "0"));
        Assert.True(unsignedMinimum.Find("input").HasAttribute("data-quasar-unsigned"));

        using var unsignedType = context.Render<QuasarNumberField<uint>>(parameters => parameters
            .Add(p => p.Value, 5u));
        Assert.True(unsignedType.Find("input").HasAttribute("data-quasar-unsigned"));
    }

    [Fact]
    public void DecimalTextInAWholeNumberFieldRestoresTheLastValue()
    {
        var value = 7;

        using var context = Loose();
        using var cut = Render<int>(context, value, next => value = next);

        cut.Find("input").Change("70.5");

        Assert.Equal(7, value);
        Assert.Equal("7", cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public void ChangeClampsToMinAndMax()
    {
        var value = 10;

        using var context = Loose();
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, value)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<int>(this, next => value = next))
            .Add(p => p.Min, "1")
            .Add(p => p.Max, "100"));

        cut.Find("input").Change("500");
        Assert.Equal(100, value);

        cut.Find("input").Change("-5");
        Assert.Equal(1, value);
    }

    [Fact]
    public void EmptyChangeRestoresTheLastValueForANonNullableType()
    {
        var value = 7;

        using var context = Loose();
        using var cut = Render<int>(context, value, next => value = next);

        cut.Find("input").Change(string.Empty);

        Assert.Equal(7, value);
        Assert.Equal("7", cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public void EmptyChangeClearsANullableValue()
    {
        int? value = 7;

        using var context = Loose();
        using var cut = context.Render<QuasarNumberField<int?>>(parameters => parameters
            .Add(p => p.Value, value)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<int?>(this, next => value = next)));

        cut.Find("input").Change(string.Empty);

        Assert.Null(value);
    }

    [Fact]
    public async Task ImmediateTypingKeepsAHalfTypedValueAndCommitsAfterAPause()
    {
        var value = 5;

        // The pause runs on a fake clock, so "nothing was committed" is checked after the pause really passed.
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, value)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<int>(this, next => value = next))
            .Add(p => p.Immediate, true)
            .Add(p => p.Min, "10"));

        // A half-typed "-" reads as empty and must neither reach the model nor
        // rewrite the input: the drawn value stays as it was.
        await cut.Find("input").InputAsync(string.Empty);
        time.Advance(TimeSpan.FromSeconds(1));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Equal(5, value);
        Assert.Equal("5", cut.Find("input").GetAttribute("value"));

        // A value outside Min and Max is not committed while typing (it is clamped only by the change that ends the edit), and a
        // value inside them commits after the pause.
        await cut.Find("input").InputAsync("1");
        time.Advance(TimeSpan.FromSeconds(1));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Equal(5, value);

        await cut.Find("input").InputAsync("15");
        time.Advance(TimeSpan.FromMilliseconds(299));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Equal(5, value);
        time.Advance(TimeSpan.FromMilliseconds(1));
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Equal(15, value);
    }

    [Fact]
    public void ChangeAfterImmediateTypingClampsTheFinalValue()
    {
        var value = 50;

        using var context = Loose();
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, value)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<int>(this, next => value = next))
            .Add(p => p.Immediate, true)
            .Add(p => p.Min, "10"));

        cut.Find("input").Input("1");
        cut.Find("input").Change("1");

        Assert.Equal(10, value);
    }

    [Fact]
    public void NotImmediateRegistersNoInputHandler()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, 5));

        Assert.DoesNotContain("blazor:oninput", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("blazor:onchange", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsupportedTypeFailsClearly()
    {
        using var context = Loose();

        var exception = Assert.ThrowsAny<Exception>(() =>
        {
            using var cut = context.Render<QuasarNumberField<string>>(parameters => parameters
                .Add(p => p.Value, "x"));
        });

        Assert.Contains("not supported", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequiredNeverFailsForANonNullableType()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, 0)
            .Add(p => p.Required, true));

        await cut.Find("input").BlurAsync(new Microsoft.AspNetCore.Components.Web.FocusEventArgs());
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Empty(cut.FindAll(".quasar-input-error"));

        // The control: the nullable twin with no value, blurred the same way, does show the required message, so the blur is
        // wired and "no message" above is not "blur did nothing".
        using var twin = context.Render<QuasarNumberField<int?>>(parameters => parameters
            .Add(p => p.Value, null)
            .Add(p => p.Required, true));

        await twin.Find("input").BlurAsync(new Microsoft.AspNetCore.Components.Web.FocusEventArgs());
        await twin.WaitForAssertionAsync(() => Assert.NotEmpty(twin.FindAll(".quasar-input-error")));
    }

    private static bool IsMarkedWholeNumber<T>(BunitContext context)
    {
        using var cut = context.Render<QuasarNumberField<T>>();
        return cut.Find("input").HasAttribute("data-quasar-integer");
    }

    private IRenderedComponent<QuasarNumberField<T>> Render<T>(
        BunitContext context,
        T value,
        Action<T> changed) =>
        context.Render<QuasarNumberField<T>>(parameters => parameters
            .Add(p => p.Value, value)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<T>(this, changed)));
}
