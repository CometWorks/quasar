using System.Globalization;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Fixes after the second deep review (stage 2), part A1: the form controls.</summary>
public sealed class QuasarDRFixA1Tests
{
    private sealed class Person
    {
        public string Name { get; set; } = string.Empty;

        public string Other { get; set; } = string.Empty;

        public Person? Inner { get; set; }
    }

    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static string? Attr<T>(BunitContext context, string selector, string attribute, Action<ComponentParameterCollectionBuilder<T>> parameters)
        where T : IComponent
    {
        using var cut = context.Render<T>(parameters);
        return cut.Find(selector).GetAttribute(attribute);
    }

    private static IEnumerable<QuasarOption<string>> Options(params string[] values) =>
        values.Select(value => new QuasarOption<string>(value, value.ToUpperInvariant())).ToArray();

    // A1-F1, P17C-1: a required field says so on the element that carries the role, because the asterisk is hidden from
    // assistive technology.
    [Fact]
    public void ARequiredFieldSaysRequiredOnTheElementThatCarriesTheRole()
    {
        using var context = Loose();

        Assert.Equal("true", Attr<QuasarTextField>(context, "input", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarTextField>(context, "textarea", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true).Add(x => x.Multiline, true)));
        Assert.Equal("true", Attr<QuasarNumberField<int>>(context, "input", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarSelect<string>>(context, "select", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarCheckbox>(context, "input", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarSwitch>(context, "input", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarRadioGroup<string>>(context, "fieldset", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarToggleGroup<string>>(context, "[role=radiogroup]", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarRating>(context, "[role=radiogroup]", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarAutocomplete>(context, "input", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarAutocomplete>(context, "textarea", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true).Add(x => x.Multiline, true)));
        Assert.Equal("true", Attr<QuasarCombobox<string>>(context, "input", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarMaskedField>(context, "input", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Mask, "000").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarOtpField>(context, "input", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));
        Assert.Equal("true", Attr<QuasarColorPicker>(context, "input.quasar-colorpick-text", "aria-required", p => p.Add(x => x.Label, "A").Add(x => x.Required, true)));

        // Not required: nothing is drawn.
        Assert.Null(Attr<QuasarTextField>(context, "input", "aria-required", p => p.Add(x => x.Label, "A")));
        Assert.Null(Attr<QuasarSelect<string>>(context, "select", "aria-required", p => p.Add(x => x.Label, "A")));
        Assert.Null(Attr<QuasarCheckbox>(context, "input", "aria-required", p => p.Add(x => x.Label, "A")));
        Assert.Null(Attr<QuasarRadioGroup<string>>(context, "fieldset", "aria-required", p => p.Add(x => x.Label, "A")));
    }

    // A1-F1: a date or time input, a date range and the multiple-choice button have no role that takes aria-required, so a
    // hidden-from-sight word in the label says it.
    [Fact]
    public void AControlWithNoRoleForItSaysRequiredInItsLabel()
    {
        using var context = Loose();

        using var date = context.Render<QuasarDateField>(p => p.Add(x => x.Label, "Day").Add(x => x.Required, true));
        Assert.Equal("required", date.Find("label .quasar-sr-only").TextContent);
        Assert.Null(date.Find("input").GetAttribute("aria-required"));

        using var range = context.Render<QuasarDateRangeField>(p => p.Add(x => x.Label, "Stay").Add(x => x.Required, true));
        Assert.Equal("required", range.Find("legend .quasar-sr-only").TextContent);

        using var many = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Label, "Tags").Add(x => x.Required, true).Add(x => x.Items, Options("a")));
        Assert.Equal("required", many.Find("label .quasar-sr-only").TextContent);

        using var plain = context.Render<QuasarDateField>(p => p.Add(x => x.Label, "Day"));
        Assert.Empty(plain.FindAll("label .quasar-sr-only"));
    }

    // A1-F2: a Format that .NET refuses must not take the page down.
    [Fact]
    public void ARefusedFormatShowsTheGeneralFormatAndIsLoggedOnce()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Loose();
        var german = QuasarTestCultures.Get("de-DE");

        using var cut = context.Render<QuasarNumberField<double>>(p => p
            .Add(x => x.Culture, german)
            .Add(x => x.Format, "Q")
            .Add(x => x.Value, 1234.5));

        Assert.Equal("1234,5", cut.Find("input").GetAttribute("value"));
        cut.Render(p => p.Add(x => x.Class, "again"));
        Assert.Single(capture.Messages, message => message.Contains("Format \"Q\"", StringComparison.Ordinal));
    }

    // A1-F12: a Min or Max that is not a number sets no limit, and the log says so once.
    [Fact]
    public void AMinOrMaxThatIsNotANumberIsLoggedOnce()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Loose();

        using var cut = context.Render<QuasarNumberField<double>>(p => p
            .Add(x => x.Min, "abc")
            .Add(x => x.Max, "1,5"));
        cut.Render(p => p.Add(x => x.Class, "again"));

        Assert.Single(capture.Messages, message => message.Contains("Min \"abc\"", StringComparison.Ordinal));
        Assert.Single(capture.Messages, message => message.Contains("Max \"1,5\"", StringComparison.Ordinal));

        using var fine = new QuasarTraceCapture();
        using var valid = context.Render<QuasarNumberField<double>>(p => p.Add(x => x.Min, "1.5").Add(x => x.Max, "10"));
        Assert.DoesNotContain(fine.Messages, message => message.Contains("is not a number", StringComparison.Ordinal));
    }

    // P17D2-5: a decimal field takes any value; a whole-number field steps by one.
    [Fact]
    public void ADecimalFieldDefaultsToStepAnyAndAWholeNumberFieldToOne()
    {
        using var context = Loose();

        Assert.Equal("any", Attr<QuasarNumberField<double>>(context, "input", "step", p => { }));
        Assert.Equal("any", Attr<QuasarNumberField<decimal>>(context, "input", "step", p => { }));
        Assert.Equal("any", Attr<QuasarNumberField<float?>>(context, "input", "step", p => { }));
        Assert.Equal("1", Attr<QuasarNumberField<int>>(context, "input", "step", p => { }));
        Assert.Equal("0.5", Attr<QuasarNumberField<double>>(context, "input", "step", p => p.Add(x => x.Step, "0.5")));
    }

    private sealed class Holder
    {
        public Person? Model { get; set; }

        public Person Field = new();
    }

    // A1-F3: the field reads the bound expression without compiling it, and the answer is the framework's.
    [Fact]
    public void TheBoundExpressionIsReadWithoutCompilingAndMatchesTheFramework()
    {
        var model = new Person();
        var holder = new Holder { Model = model };
        Expression<Func<string>> captured = () => model.Name;
        Expression<Func<string>> property = () => holder.Model!.Other;
        Expression<Func<string>> field = () => holder.Field.Name;
        Expression<Func<object>> boxed = () => model.Name;
        Expression<Func<int>> member = () => model.Name.Length;

        Assert.True(QuasarFieldExpression.TryRead(member, out var memberModel, out var memberName));
        Assert.Equal(model.Name, memberModel);
        Assert.Equal("Length", memberName);
        Assert.Equal(FieldIdentifier.Create(member), new FieldIdentifier(memberModel!, memberName!));

        Assert.True(QuasarFieldExpression.TryRead(captured, out var capturedModel, out var capturedName));
        Assert.Same(model, capturedModel);
        Assert.Equal(FieldIdentifier.Create(captured), new FieldIdentifier(capturedModel!, capturedName!));

        Assert.True(QuasarFieldExpression.TryRead(property, out var propertyModel, out var propertyName));
        Assert.Same(model, propertyModel);
        Assert.Equal(FieldIdentifier.Create(property), new FieldIdentifier(propertyModel!, propertyName!));

        Assert.True(QuasarFieldExpression.TryRead(field, out var fieldModel, out var fieldName));
        Assert.Same(holder.Field, fieldModel);
        Assert.Equal(FieldIdentifier.Create(field), new FieldIdentifier(fieldModel!, fieldName!));

        Assert.True(QuasarFieldExpression.TryRead(boxed, out var boxedModel, out var boxedName));
        Assert.Same(model, boxedModel);
        Assert.Equal("Name", boxedName);

        // Shapes it does not read are left to the framework.
        Expression<Func<string>> constant = () => "x";
        Expression<Func<char>> indexer = () => model.Name[0];
        Assert.False(QuasarFieldExpression.TryRead(constant, out _, out _));
        Assert.False(QuasarFieldExpression.TryRead(indexer, out _, out _));

        // A model that is null gives no answer here either, so the framework's own failure is the one the page sees.
        var nobody = new Holder();
        Expression<Func<string>> missing = () => nobody.Model!.Name;
        Assert.False(QuasarFieldExpression.TryRead(missing, out _, out _));
    }

    // A1-F3: a field still follows the property it is handed when the page hands it another one.
    [Fact]
    public async Task AFieldReconnectsWhenItIsHandedAnotherProperty()
    {
        var model = new Person();
        var editContext = new EditContext(model);
        var store = new ValidationMessageStore(editContext);
        store.Add(editContext.Field(nameof(Person.Name)), "Name message.");
        store.Add(editContext.Field(nameof(Person.Other)), "Other message.");
        Expression<Func<string>> name = () => model.Name;
        Expression<Func<string>> other = () => model.Other;

        await using var context = Loose();
        using var cut = context.Render<QuasarTextField>(p => p
            .AddCascadingValue(editContext)
            .Add(x => x.Value, string.Empty)
            .Add(x => x.ValueExpression, name));
        await cut.InvokeAsync(editContext.NotifyValidationStateChanged);
        await cut.WaitForAssertionAsync(() => Assert.Contains("Name message.", cut.Markup, StringComparison.Ordinal));

        // Handed an expression for the same property again (a new expression object each draw): nothing changes.
        cut.Render(p => p.Add(x => x.ValueExpression, (Expression<Func<string>>)(() => model.Name)));
        Assert.Contains("Name message.", cut.Markup, StringComparison.Ordinal);

        cut.Render(p => p.Add(x => x.ValueExpression, other));
        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Contains("Other message.", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Name message.", cut.Markup, StringComparison.Ordinal);
        });
    }

    // A1-F4: Down Arrow opens the list of a field that has no suggestions yet (the combobox pattern).
    [Fact]
    public async Task DownArrowOpensTheListOfAComboboxBeforeAnythingWasTyped()
    {
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarCombobox<string>>(p => p
            .Add(x => x.Label, "Pick")
            .Add(x => x.Items, Options("a", "b")));

        Assert.Empty(cut.FindAll("li[role=option]"));
        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        Assert.Equal(2, cut.FindAll("li[role=option]").Count);
        Assert.Equal("true", cut.Find("input").GetAttribute("aria-expanded"));
    }

    // A1-F4: a field with a minimum length keeps it, and a textarea keeps Down Arrow for its caret.
    [Fact]
    public async Task DownArrowSearchesOnlyWhenTheFieldCanAndIsASingleLine()
    {
        var searches = 0;
        Task<IEnumerable<string>> Search(string text, CancellationToken token)
        {
            searches++;
            return Task.FromResult<IEnumerable<string>>(["one"]);
        }

        await using var context = QuasarFieldClock.Context(out _);
        using var single = context.Render<QuasarAutocomplete>(p => p.Add(x => x.SearchAsync, Search));
        await single.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal(0, searches);

        using var multi = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.Multiline, true).Add(x => x.MinCharacters, 0).Add(x => x.SearchAsync, Search));
        await multi.Find("textarea").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal(0, searches);

        using var ready = context.Render<QuasarAutocomplete>(p => p.Add(x => x.MinCharacters, 0).Add(x => x.SearchAsync, Search));
        await ready.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal(1, searches);
    }

    // A1-F14, P17C-11: the multiline field says the suggestion the arrow keys reach.
    [Fact]
    public async Task TheMultilineAutocompleteSaysTheSuggestionTheArrowKeysReach()
    {
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.Multiline, true)
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.SearchAsync, (text, token) => Task.FromResult<IEnumerable<string>>(["/save", "/say"])));

        await cut.Find("textarea").InputAsync(new ChangeEventArgs { Value = "/s" });
        await cut.Find("textarea").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal("/save", cut.Find(".quasar-sr-only[role=status]").TextContent);

        await cut.Find("textarea").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal("/say", cut.Find(".quasar-sr-only[role=status]").TextContent);
    }

    // A1-F5, P17-06: a fieldset has no role that takes aria-invalid, so the range does not draw it; the message is still
    // linked as its description.
    [Fact]
    public void TheDateRangeFieldsetDoesNotDrawAriaInvalid()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarDateRangeField>(p => p
            .Add(x => x.Label, "Stay")
            .Add(x => x.ErrorText, "Pick your dates."));

        var fieldset = cut.Find("fieldset");
        Assert.Null(fieldset.GetAttribute("aria-invalid"));
        Assert.Contains("-messages", fieldset.GetAttribute("aria-describedby"), StringComparison.Ordinal);
        Assert.Contains("is-invalid", fieldset.ClassList);
    }

    // A1-F6: the mixed state of a native checkbox is its indeterminate property, not aria-checked.
    [Fact]
    public void AMixedCheckboxHasNoAriaCheckedAndSetsItsProperty()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarCheckbox>(p => p.Add(x => x.Label, "All").Add(x => x.Indeterminate, true));

        Assert.Null(cut.Find("input").GetAttribute("aria-checked"));
        Assert.Contains(context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.setIndeterminate" && Equals(call.Arguments[1], true));
    }

    // A1-F7: on every control the kit's own attributes win over an extra attribute of the same name.
    [Fact]
    public void TheControlsOwnAttributesWinOverAnExtraAttribute()
    {
        using var context = Loose();

        // A hint gives the input its description; the extra one is ignored.
        using var text = context.Render<QuasarTextField>(p => p
            .Add(x => x.Label, "A").Add(x => x.Hint, "Help")
            .AddUnmatched("aria-describedby", "elsewhere").AddUnmatched("data-keep", "1").AddUnmatched("title", "tip"));
        var input = text.Find("input");
        Assert.Equal(input.Id + "-hint", input.GetAttribute("aria-describedby"));
        Assert.Equal("1", input.GetAttribute("data-keep"));
        Assert.Equal("tip", input.GetAttribute("title"));

        using var area = context.Render<QuasarTextField>(p => p
            .Add(x => x.Label, "A").Add(x => x.Hint, "Help").Add(x => x.Multiline, true)
            .AddUnmatched("aria-describedby", "elsewhere").AddUnmatched("style", "color:red"));
        Assert.Equal(area.Find("textarea").Id + "-hint", area.Find("textarea").GetAttribute("aria-describedby"));
        Assert.Contains("color:red", area.Find("textarea").GetAttribute("style"), StringComparison.Ordinal);

        // A field that is not invalid has no aria-invalid and is not disabled, whatever the extras say.
        using var box = context.Render<QuasarCheckbox>(p => p
            .Add(x => x.Label, "A").AddUnmatched("aria-invalid", "true").AddUnmatched("type", "text"));
        Assert.Null(box.Find("input").GetAttribute("aria-invalid"));
        Assert.Equal("checkbox", box.Find("input").GetAttribute("type"));

        using var toggle = context.Render<QuasarSwitch>(p => p.Add(x => x.Label, "A").AddUnmatched("role", "checkbox"));
        Assert.Equal("switch", toggle.Find("input").GetAttribute("role"));

        using var select = context.Render<QuasarSelect<string>>(p => p
            .Add(x => x.Label, "A").Add(x => x.Items, Options("a")).AddUnmatched("aria-invalid", "true").AddUnmatched("data-keep", "1"));
        Assert.Null(select.Find("select").GetAttribute("aria-invalid"));
        Assert.Equal("1", select.Find("select").GetAttribute("data-keep"));

        using var number = context.Render<QuasarNumberField<int>>(p => p.Add(x => x.Label, "A").AddUnmatched("type", "text").AddUnmatched("inputmode", "email"));
        Assert.Equal("number", number.Find("input").GetAttribute("type"));
        Assert.Equal("numeric", number.Find("input").GetAttribute("inputmode"));

        using var group = context.Render<QuasarRadioGroup<string>>(p => p
            .Add(x => x.Label, "A").Add(x => x.Items, Options("a")).AddUnmatched("role", "group"));
        Assert.Equal("radiogroup", group.Find("fieldset").GetAttribute("role"));

        using var slider = context.Render<QuasarSlider>(p => p.Add(x => x.Label, "A").AddUnmatched("type", "text").AddUnmatched("data-quasar-slider", "no"));
        Assert.Equal("range", slider.Find("input").GetAttribute("type"));
        Assert.Equal(string.Empty, slider.Find("input").GetAttribute("data-quasar-slider"));

        using var mask = context.Render<QuasarMaskedField>(p => p.Add(x => x.Label, "A").Add(x => x.Mask, "000").AddUnmatched("data-quasar-mask", "x"));
        Assert.Equal("000", mask.Find("input").GetAttribute("data-quasar-mask"));

        using var otp = context.Render<QuasarOtpField>(p => p.Add(x => x.Label, "A").AddUnmatched("autocomplete", "off").AddUnmatched("style", "color:red"));
        Assert.Equal("one-time-code", otp.Find("input").GetAttribute("autocomplete"));
        Assert.Contains("--quasar-otp-length", otp.Find("input").GetAttribute("style"), StringComparison.Ordinal);
        Assert.Contains("color:red", otp.Find("input").GetAttribute("style"), StringComparison.Ordinal);

        using var date = context.Render<QuasarDateField>(p => p.Add(x => x.Label, "A").AddUnmatched("type", "text"));
        Assert.Equal("date", date.Find("input").GetAttribute("type"));

        using var auto = context.Render<QuasarAutocomplete>(p => p.Add(x => x.Label, "A").AddUnmatched("role", "textbox").AddUnmatched("autocomplete", "on"));
        Assert.Equal("combobox", auto.Find("input").GetAttribute("role"));
        Assert.Equal("off", auto.Find("input").GetAttribute("autocomplete"));

        using var combo = context.Render<QuasarCombobox<string>>(p => p
            .Add(x => x.Label, "A").Add(x => x.Items, Options("a")).AddUnmatched("role", "textbox").AddUnmatched("data-keep", "1"));
        Assert.Equal("combobox", combo.Find("input").GetAttribute("role"));
        Assert.Equal("1", combo.Find("input").GetAttribute("data-keep"));

        using var color = context.Render<QuasarColorPicker>(p => p.Add(x => x.Label, "A").AddUnmatched("type", "number"));
        Assert.Equal("text", color.Find("input.quasar-colorpick-text").GetAttribute("type"));

        using var calendar = context.Render<QuasarCalendar>(p => p.AddUnmatched("role", "presentation").AddUnmatched("data-keep", "1"));
        Assert.Equal("group", calendar.Find(".quasar-calendar").GetAttribute("role"));
        Assert.Equal("1", calendar.Find(".quasar-calendar").GetAttribute("data-keep"));

        using var rating = context.Render<QuasarRating>(p => p.Add(x => x.Label, "A").AddUnmatched("role", "group"));
        Assert.Equal("radiogroup", rating.Find(".quasar-rating").GetAttribute("role"));

        using var toggles = context.Render<QuasarToggleGroup<string>>(p => p
            .Add(x => x.Label, "A").Add(x => x.Items, Options("a")).AddUnmatched("role", "group"));
        Assert.Equal("radiogroup", toggles.Find(".quasar-toggle-group").GetAttribute("role"));

        using var form = context.Render<QuasarForm>(p => p
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(context, () => { }))
            .AddUnmatched("novalidate", false).AddUnmatched("data-keep", "1").AddUnmatched("style", "color:red"));
        Assert.True(form.Find("form").HasAttribute("novalidate"));
        Assert.Equal("1", form.Find("form").GetAttribute("data-keep"));
        Assert.Equal("color:red", form.Find("form").GetAttribute("style"));
    }

    // A1-F8: a form inside another form is checked as part of it, so its rule runs once for one press.
    [Fact]
    public async Task ANestedFormInAScopeRunsItsRuleOnce()
    {
        var scope = new QuasarFormScope();
        int outerRuns = 0, innerRuns = 0;
        var innerError = false;
        QuasarFormValidator outerRule = _ =>
        {
            outerRuns++;
            return ValueTask.FromResult(QuasarValidationResult.Valid);
        };
        QuasarFormValidator innerRule = _ =>
        {
            innerRuns++;
            return ValueTask.FromResult<QuasarValidationResult>(innerError ? "Inner is wrong." : QuasarValidationResult.Valid);
        };

        await using var context = Loose();
        using var cut = context.Render<CascadingValue<QuasarFormScope>>(p => p
            .Add(x => x.Value, scope)
            .Add(x => x.IsFixed, true)
            .Add(x => x.ChildContent, (RenderFragment)(outer =>
            {
                outer.OpenComponent<QuasarForm>(0);
                outer.AddComponentParameter(1, nameof(QuasarForm.Validation), outerRule);
                outer.AddComponentParameter(2, nameof(QuasarForm.ChildContent), (RenderFragment)(inner =>
                {
                    inner.OpenComponent<QuasarForm>(0);
                    inner.AddComponentParameter(1, nameof(QuasarForm.Validation), innerRule);
                    inner.CloseComponent();
                }));
                outer.CloseComponent();
            })));
        var forms = cut.FindComponents<QuasarForm>().Select(f => f.Instance).ToArray();
        Assert.Equal(2, scope.Forms.Count);

        Assert.Null(await cut.InvokeAsync(() => scope.ValidateAsync().AsTask()));
        Assert.Equal(1, outerRuns);
        Assert.Equal(1, innerRuns);

        // The inner form is not valid: the form around it is the one the scope names.
        innerError = true;
        var firstInvalid = await cut.InvokeAsync(() => scope.ValidateAsync().AsTask());
        Assert.Same(forms[0], firstInvalid);
        Assert.Equal(2, innerRuns);
    }

    // A1-F10, P17C-9: a slider with a unit says the unit.
    [Fact]
    public void ASliderWithAUnitSaysItsValueWithTheUnit()
    {
        using var context = Loose();

        Assert.Equal("70%", Attr<QuasarSlider>(context, "input", "aria-valuetext", p => p.Add(x => x.Value, 70d).Add(x => x.Unit, "%")));
        Assert.Null(Attr<QuasarSlider>(context, "input", "aria-valuetext", p => p.Add(x => x.Value, 70d)));

        using var range = context.Render<QuasarRangeSlider>(p => p
            .Add(x => x.Value, new QuasarRange(20, 70)).Add(x => x.Unit, "%"));
        Assert.Equal(["20%", "70%"], range.FindAll("input[type=range]").Select(input => input.GetAttribute("aria-valuetext")).ToArray());

        using var plain = context.Render<QuasarRangeSlider>(p => p.Add(x => x.Value, new QuasarRange(20, 70)));
        Assert.All(plain.FindAll("input[type=range]"), input => Assert.Null(input.GetAttribute("aria-valuetext")));
    }

    // A1-F10: the script keeps the spoken value in step with the thumb while it moves. No browser runs here, so this pins the code.
    [Fact]
    public async Task TheScriptKeepsTheSpokenValueInStepWithTheThumb()
    {
        var script = QuasarSourceText.Code(await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js"));

        Assert.Contains("target.type === 'range' && target.dataset.unit", script, StringComparison.Ordinal);
        Assert.Contains("target.setAttribute('aria-valuetext', target.value + target.dataset.unit)", script, StringComparison.Ordinal);
    }

    // A1-F11: a length or a count outside what the control draws is said in the log, once.
    [Fact]
    public void ALengthOrCountOutsideTheRangeIsLoggedOnce()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Loose();

        using var otp = context.Render<QuasarOtpField>(p => p.Add(x => x.Length, 20));
        otp.Render(p => p.Add(x => x.Class, "again"));
        Assert.Contains("--quasar-otp-length:12", otp.Find("input").GetAttribute("style"), StringComparison.Ordinal);
        Assert.Single(capture.Messages, message => message.Contains("Length 20", StringComparison.Ordinal));

        using var rating = context.Render<QuasarRating>(p => p.Add(x => x.Max, 50));
        rating.Render(p => p.Add(x => x.Class, "again"));
        Assert.Equal(20, rating.FindAll("label.quasar-rating-star").Count);
        Assert.Single(capture.Messages, message => message.Contains("Max 50", StringComparison.Ordinal));

        using var fine = context.Render<QuasarRating>(p => p.Add(x => x.Max, 7));
        Assert.Equal(7, fine.FindAll("label.quasar-rating-star").Count);
        Assert.Single(capture.Messages, message => message.Contains("Max 50", StringComparison.Ordinal));
    }

    // A1-F13: two options with the same value (a select) or the same text (a combobox) are said in the log.
    [Fact]
    public void ADuplicateOptionIsLoggedByTheSelectAndTheCombobox()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Loose();

        using var select = context.Render<QuasarSelect<string>>(p => p
            .Add(x => x.Label, "A")
            .Add(x => x.Items, (IEnumerable<QuasarOption<string>>)[new("a", "First"), new("a", "Second")]));
        Assert.Single(capture.Messages, message => message.Contains("same Value", StringComparison.Ordinal));

        using var combo = context.Render<QuasarCombobox<int>>(p => p
            .Add(x => x.Label, "A")
            .Add(x => x.Items, (IEnumerable<QuasarOption<int>>)[new(1, "Same"), new(2, "Same")]));
        Assert.Single(capture.Messages, message => message.Contains("same Text", StringComparison.Ordinal));
    }

    private sealed class Counted(int id) : IEquatable<Counted>
    {
        public static int Hashes;

        public int Id => id;

        public bool Equals(Counted? other) => other is not null && other.Id == id;

        public override bool Equals(object? obj) => Equals(obj as Counted);

        public override int GetHashCode()
        {
            Interlocked.Increment(ref Hashes);
            return id;
        }
    }

    // A1-F15: a list longer than 2,048 options does not rebuild its table of ids on every parameter set.
    [Fact]
    public void ALongSelectListDoesNotRebuildItsIdsOnEveryParameterSet()
    {
        const int count = 3000;
        var items = Enumerable.Range(0, count).Select(index => new QuasarOption<Counted>(new Counted(index), "Option " + index)).ToArray();
        using var context = Loose();
        using var cut = context.Render<QuasarSelect<Counted>>(p => p.Add(x => x.Label, "A").Add(x => x.Items, (IEnumerable<QuasarOption<Counted>>)items));
        var before = cut.FindAll("option").Select(option => option.GetAttribute("value")).ToArray();

        Interlocked.Exchange(ref Counted.Hashes, 0);
        cut.Render(p => p.Add(x => x.Hint, "again"));
        var hashes = Volatile.Read(ref Counted.Hashes);

        // One look-up for each option; a rebuild adds two more for each.
        Assert.True(hashes <= 2 * count, $"{hashes} hashes for {count} options");
        Assert.Equal(before, cut.FindAll("option").Select(option => option.GetAttribute("value")).ToArray());
    }

    // A1-F16: DisabledDate is not asked again for a draw that changes nothing about the days.
    [Fact]
    public async Task TheCalendarDoesNotAskDisabledDateAgainForEachDraw()
    {
        var calls = 0;
        await using var context = Loose();
        using var cut = context.Render<QuasarCalendar>(p => p
            .Add(x => x.Value, new DateOnly(2026, 3, 10))
            .Add(x => x.DisabledDate, day =>
            {
                calls++;
                return day.DayOfWeek == DayOfWeek.Sunday;
            }));
        var first = calls;
        Assert.True(first >= 31);

        // A key press moves the focus inside the month and draws the calendar again.
        await cut.Find("table").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Equal(first, calls);
        Assert.Contains("is-disabled", cut.Find("button[id$='20260315']").ClassList);

        // The page sets its parameters again: the answers are asked for again.
        cut.Render(p => p.Add(x => x.Label, "Other"));
        Assert.True(calls >= first + 31);
    }

    // A1-F17: a text the script did not format is put back into the same input, so the focus stays.
    [Fact]
    public async Task AMaskedFieldKeepsItsInputWhenTheServerFormatsTheText()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarMaskedField>(p => p.Add(x => x.Label, "Phone").Add(x => x.Mask, "(000) 000"));
        var id = cut.Find("input").Id;

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "123456" });

        var formatted = QuasarMask.Apply("(000) 000", "123456");
        Assert.NotEqual("123456", formatted);
        Assert.Contains(context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.resetInputValue" && Equals(call.Arguments[0], id) && Equals(call.Arguments[1], formatted));
        Assert.Equal(formatted, cut.Find("input").GetAttribute("value"));
    }

    // P17C-10: a read-only rating that holds an error can be reached by the summary's link.
    [Fact]
    public async Task AReadOnlyRatingWithAnErrorCarriesItsIdAndCanTakeScriptFocus()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarRating>(p => p
            .Add(x => x.Id, "rate").Add(x => x.Label, "Rate").Add(x => x.ReadOnly, true).Add(x => x.Required, true));

        var image = cut.Find("[role=img]");
        Assert.Equal("rate", image.Id);
        Assert.Null(image.GetAttribute("tabindex"));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        await cut.WaitForAssertionAsync(() => Assert.Equal("-1", cut.Find("[role=img]").GetAttribute("tabindex")));
        Assert.Null(cut.Find("[role=img]").GetAttribute("aria-invalid"));
    }

    // P17-07: the summary is an alert that is read out in parts, so fixing one field does not read the whole list again.
    [Fact]
    public async Task TheSummaryIsReadOutInPartsNotWholeEachTimeItChanges()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.ShowSummary, true)
            .Add(x => x.ChildContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Label), "First");
                builder.AddComponentParameter(2, nameof(QuasarTextField.Required), true);
                builder.CloseComponent();
                builder.OpenComponent<QuasarTextField>(3);
                builder.AddComponentParameter(4, nameof(QuasarTextField.Label), "Second");
                builder.AddComponentParameter(5, nameof(QuasarTextField.Required), true);
                builder.CloseComponent();
            })));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll(".quasar-form-summary li").Count));
        var summary = cut.Find(".quasar-form-summary");
        Assert.Equal("alert", summary.GetAttribute("role"));
        Assert.Equal("false", summary.GetAttribute("aria-atomic"));

        await cut.FindAll("input")[0].ChangeAsync(new ChangeEventArgs { Value = "x" });
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll(".quasar-form-summary li")));
        Assert.Equal("alert", cut.Find(".quasar-form-summary").GetAttribute("role"));
        Assert.Equal("false", cut.Find(".quasar-form-summary").GetAttribute("aria-atomic"));
    }

    // P17C-15: a rule that fails because the user moved on is not a failing rule and is not logged.
    [Fact]
    public async Task ARuleThatFailsAfterItWasCancelledIsNotLogged()
    {
        using var capture = new QuasarTraceCapture();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        QuasarValidator<string> rule = async (value, token) =>
        {
            if (value != "a")
                return QuasarValidationResult.Valid;

            started.TrySetResult();
            await gate.Task;
            throw new InvalidOperationException("the request was aborted");
        };

        await using var context = Loose();
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Label, "A").Add(x => x.Value, "a").Add(x => x.Validation, rule));

        // The positive control: the rule for "a" is running before the user types again, so there is a run to cancel.
        await started.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System, CancellationToken.None);

        // The user types again: the first run is cancelled. It then fails because of that.
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "b" });
        gate.SetResult();
        await QuasarFieldClock.DrainAsync(cut);

        Assert.DoesNotContain(capture.Messages, message => message.Contains("validation rule threw", StringComparison.Ordinal));
    }

    // P17C-15: the same failure with nobody cancelling it is a failing rule, and is logged (the control for the test above).
    [Fact]
    public async Task ARuleThatFailsWithoutBeingCancelledIsLogged()
    {
        using var capture = new QuasarTraceCapture();
        QuasarValidator<string> rule = (value, token) => throw new InvalidOperationException("broken");

        await using var context = Loose();
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Label, "A").Add(x => x.Value, "a").Add(x => x.Validation, rule));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Contains(capture.Messages, message => message.Contains("validation rule threw", StringComparison.Ordinal));
    }

    // P17C-15: a search that fails because the user typed again is not logged either.
    [Fact]
    public async Task ASearchThatFailsAfterItWasCancelledIsNotLogged()
    {
        using var capture = new QuasarTraceCapture();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<IEnumerable<string>> search(string text, CancellationToken token) => text == "a"
            ? Wait()
            : Task.FromResult<IEnumerable<string>>(["ab"]);

        async Task<IEnumerable<string>> Wait()
        {
            started.TrySetResult();
            await gate.Task;
            throw new InvalidOperationException("the request was aborted");
        }

        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.DebounceMilliseconds, 0).Add(x => x.SearchingDelay, -1).Add(x => x.SearchAsync, search));

        var first = cut.Find("input").InputAsync(new ChangeEventArgs { Value = "a" });

        // The positive control: the first search is running before the user types again.
        await started.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System, CancellationToken.None);
        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "ab" });
        gate.SetResult();
        await first.WaitAsync(QuasarTestWait.Gate, TimeProvider.System, CancellationToken.None);
        await QuasarFieldClock.DrainAsync(cut);

        Assert.DoesNotContain(capture.Messages, message => message.Contains("its search threw", StringComparison.Ordinal));
    }

    // P17C-16: a field with no Label and no aria-label is said in the log, once.
    [Fact]
    public void AFieldWithNoNameIsLoggedOnce()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Loose();

        using var bare = context.Render<QuasarTextField>();
        using var again = context.Render<QuasarTextField>();
        Assert.Single(capture.Messages, message => message.Contains("has no Label", StringComparison.Ordinal));

        using var named = new QuasarTraceCapture();
        using var withLabel = context.Render<QuasarNumberField<int>>(p => p.Add(x => x.Label, "Count"));
        using var withAria = context.Render<QuasarSelect<string>>(p => p.AddUnmatched("aria-label", "Pick one"));
        using var group = context.Render<QuasarRadioGroup<string>>();
        using var rating = context.Render<QuasarRating>();
        Assert.DoesNotContain(named.Messages, message => message.Contains("has no Label", StringComparison.Ordinal));
    }

    // P17C-3: a model message that no field shows stops the submit, and the log says why.
    [Fact]
    public async Task AModelMessageThatNoFieldShowsIsLogged()
    {
        using var capture = new QuasarTraceCapture();
        var model = new Person();
        var editContext = new EditContext(model);
        var store = new ValidationMessageStore(editContext);
        editContext.OnValidationRequested += (_, _) =>
        {
            store.Clear();
            store.Add(editContext.Field(nameof(Person.Name)), "Server is required.");
            editContext.NotifyValidationStateChanged();
        };
        var rejected = 0;

        await using var context = Loose();
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.EditContext, editContext)
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(context, () => { }))
            .Add(x => x.OnInvalidSubmit, EventCallback.Factory.Create(context, () => rejected++))
            .Add(x => x.ChildContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarCombobox<string>>(0);
                builder.AddComponentParameter(1, nameof(QuasarCombobox<string>.Label), "Server");
                builder.CloseComponent();
            })));

        await cut.Find("form").SubmitAsync();

        Assert.Equal(1, rejected);
        Assert.Contains(capture.Messages, message => message.Contains("no field of the form shows", StringComparison.Ordinal));
        Assert.Contains(capture.Messages, message => message.Contains("Server is required.", StringComparison.Ordinal));
    }
}
