using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarFieldAdornmentTests
{
    [Fact]
    public void PlainFieldKeepsItsBareInput()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Label, "Name"));

        Assert.Empty(cut.FindAll(".quasar-input-control"));
        Assert.NotNull(cut.Find(".quasar-input > input"));
    }

    [Fact]
    public void StartIconIsDecorativeAndPrecedesTheInput()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Label, "Search")
            .Add(p => p.StartIcon, QuasarIcons.Search));

        var control = cut.Find(".quasar-input-control");
        Assert.Contains("has-start", control.ClassName, StringComparison.Ordinal);
        var adornment = cut.Find(".quasar-input-adornment.is-start");
        Assert.Equal("true", adornment.GetAttribute("aria-hidden"));
        Assert.NotNull(adornment.QuerySelector("svg"));
        Assert.Equal("input", control.LastElementChild!.LocalName);
    }

    [Fact]
    public void EndIconWithoutAHandlerIsDecorative()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.EndIcon, QuasarIcons.Key));

        Assert.Empty(cut.FindAll("button"));
        Assert.NotNull(cut.Find(".quasar-input-adornment.is-end"));
    }

    [Fact]
    public void EndIconWithAHandlerIsAnAccessibleButton()
    {
        var clicks = 0;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.EndIcon, QuasarIcons.Refresh)
            .Add(p => p.EndIconLabel, "Refresh list")
            .Add(p => p.OnEndIconClick, EventCallback.Factory.Create(this, () => clicks++)));

        var button = cut.Find("button.quasar-input-action.is-end");
        Assert.Equal("Refresh list", button.GetAttribute("aria-label"));
        Assert.Equal("button", button.GetAttribute("type"));
        button.Click();

        Assert.Equal(1, clicks);
    }

    [Fact]
    public void ClearButtonOnlyAppearsWhileTheFieldHasAValue()
    {
        using var context = new BunitContext();
        using var empty = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Clearable, true));
        using var filled = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Clearable, true)
            .Add(p => p.Value, "abc"));

        Assert.Empty(empty.FindAll(".quasar-input-action.is-clear"));
        var clear = filled.Find(".quasar-input-action.is-clear");
        Assert.Equal("Clear", clear.GetAttribute("aria-label"));
    }

    [Fact]
    public void ClearCommitsTheEmptyValueAndReturnsFocus()
    {
        string? committed = "unset";
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Id, "name")
            .Add(p => p.Clearable, true)
            .Add(p => p.Value, "abc")
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        cut.Find(".quasar-input-action.is-clear").Click();

        Assert.Equal(string.Empty, committed);
        var focus = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus");
        Assert.Equal("name", Assert.Single(focus.Arguments));
    }

    [Fact]
    public void ClearIsHiddenWhenTheFieldIsReadOnlyOrDisabled()
    {
        using var context = new BunitContext();
        using var readOnly = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Clearable, true)
            .Add(p => p.ReadOnly, true)
            .Add(p => p.Value, "abc"));
        using var disabled = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Clearable, true)
            .Add(p => p.Disabled, true)
            .Add(p => p.Value, "abc"));

        Assert.Empty(readOnly.FindAll(".quasar-input-action.is-clear"));
        Assert.Empty(disabled.FindAll(".quasar-input-action.is-clear"));
    }

    [Fact]
    public void ClearAndEndIconTogetherUseThePairLayout()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Clearable, true)
            .Add(p => p.EndIcon, QuasarIcons.Search)
            .Add(p => p.Value, "abc"));

        Assert.Contains("has-end-pair", cut.Find(".quasar-input-control").ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public void NullableNumberFieldClearsToNull()
    {
        int? committed = 5;
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarNumberField<int?>>(parameters => parameters
            .Add(p => p.Clearable, true)
            .Add(p => p.Value, 5)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<int?>(this, value => committed = value)));

        cut.Find(".quasar-input-action.is-clear").Click();

        Assert.Null(committed);
    }

    [Fact]
    public void NonNullableNumberFieldNeverOffersClear()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Clearable, true)
            .Add(p => p.Value, 5));

        Assert.Empty(cut.FindAll(".quasar-input-action.is-clear"));
    }

    [Fact]
    public void NumberFieldShowsStartIcon()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.StartIcon, QuasarIcons.Search)
            .Add(p => p.Value, 5));

        Assert.NotNull(cut.Find(".quasar-input-adornment.is-start"));
        Assert.Equal("5", cut.Find("input").GetAttribute("value"));
    }
}
