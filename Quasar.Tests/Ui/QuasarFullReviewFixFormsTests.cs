using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The form findings of the full review (agent FA): nested forms, a cleared date and Enter, a caller's style on a field with
/// an anchor, an Immediate number field that reports "", the colour picker's typing mistake, model messages of disabled
/// fields, form redraws, the form scope, and the field timers on a fake clock.
/// </summary>
public sealed class QuasarFullReviewFixFormsTests
{
    private sealed class Person
    {
        [Required]
        public string Name { get; set; } = string.Empty;
    }

    private static BunitContext FakeClock(out FakeTimeProvider time) => QuasarFieldClock.Context(out time);

    private static Task Settle<T>(IRenderedComponent<T> cut) where T : IComponent => QuasarFieldClock.SettleAsync(cut);

    private static RenderFragment RequiredText(string label, string value = "") => builder =>
    {
        builder.OpenComponent<QuasarTextField>(0);
        builder.AddComponentParameter(1, nameof(QuasarTextField.Label), label);
        builder.AddComponentParameter(2, nameof(QuasarTextField.Required), true);
        builder.AddComponentParameter(3, nameof(QuasarTextField.Value), value);
        builder.CloseComponent();
    };

    private static RenderFragment Nested(RenderFragment content, bool showSummary = false) => builder =>
    {
        builder.OpenComponent<QuasarForm>(0);
        builder.AddComponentParameter(1, nameof(QuasarForm.ShowSummary), showSummary);
        builder.AddComponentParameter(2, nameof(QuasarForm.ChildContent), content);
        builder.CloseComponent();
    };

    // M3: a Required field inside an inner handler-less form is validated by the outer form's submit.
    [Fact]
    public async Task OuterSubmitValidatesFieldsOfANestedContainerForm()
    {
        int submitted = 0, rejected = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(x => x.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++))
            .Add(x => x.ChildContent, Nested(RequiredText("Inner name"))));

        await cut.Find("form").SubmitAsync();

        Assert.Equal(0, submitted);
        Assert.Equal(1, rejected);
        Assert.False(cut.Instance.IsValid);
        Assert.Contains("This field is required.", cut.Markup, StringComparison.Ordinal);
    }

    // M3: the outer form's summary lists the inner form's fields, and the outer form is valid once they are.
    [Fact]
    public async Task OuterSummaryListsTheFieldsOfANestedFormAndItsValidityFollowsThem()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.ShowSummary, true)
            .Add(x => x.ChildContent, Nested(RequiredText("Inner name"))));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        var summary = cut.Find(".quasar-form-summary");
        Assert.Contains("Inner name: This field is required.", summary.TextContent, StringComparison.Ordinal);

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "Ada" });
        await cut.WaitForAssertionAsync(() => Assert.True(cut.Instance.IsValid));
        Assert.Empty(cut.FindAll(".quasar-form-summary"));
    }

    // M3: a nested form that shows its own summary is not listed twice.
    [Fact]
    public async Task ANestedFormWithItsOwnSummaryIsNotListedAgainByTheOuterSummary()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.ShowSummary, true)
            .Add(x => x.ChildContent, Nested(RequiredText("Inner name"), showSummary: true)));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        Assert.Single(cut.FindAll(".quasar-form-summary"));
        Assert.False(cut.Instance.IsValid);
    }

    // M4: a date field cleared with change("") and then submitted gives null to OnSubmit, not the old date.
    [Fact]
    public async Task ClearedDateThenSubmitDoesNotSubmitTheOldDate()
    {
        DateOnly? value = new DateOnly(2026, 1, 1);
        DateOnly? atSubmit = new DateOnly(1999, 1, 1);
        var submitted = 0;
        await using var context = FakeClock(out _);
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(this, () => { submitted++; atSubmit = value; }))
            .Add(x => x.ChildContent, (RenderFragment)(b =>
            {
                b.OpenComponent<QuasarDateField>(0);
                b.AddComponentParameter(1, "Label", "When");
                b.AddComponentParameter(2, "Value", value);
                b.AddComponentParameter(3, "ValueChanged", EventCallback.Factory.Create<DateOnly?>(this, v => value = v));
                b.CloseComponent();
            })));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = string.Empty });
        await cut.Find("form").SubmitAsync();

        Assert.Equal(1, submitted);
        Assert.Null(atSubmit);
    }

    // M4: an emptied date is held, not committed by a pause, and the input keeps its drawn text (writing "" would wipe the
    // parts of the date the user is retyping); leaving the field commits the clear.
    [Fact]
    public async Task AClearedDateWaitsForTheEndOfTheEditAndKeepsItsDrawnText()
    {
        var changes = new QuasarSyncList<DateOnly?>();
        await using var context = FakeClock(out var time);
        using var cut = context.Render<QuasarDateField>(p => p
            .Add(x => x.Value, new DateOnly(2026, 1, 1))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, changes.Add)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = string.Empty });
        time.Advance(TimeSpan.FromMinutes(1));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(0, changes.Count);
        Assert.Equal("2026-01-01", cut.Find("input").GetAttribute("value"));

        await cut.Find("input").TriggerEventAsync("onblur", new FocusEventArgs());

        Assert.Equal(new DateOnly?[] { null }, changes.Snapshot());
    }

    // M4: a complete date typed after the clear replaces it and is committed at once.
    [Fact]
    public async Task ADateTypedAfterAClearIsCommitted()
    {
        var changes = new QuasarSyncList<DateOnly?>();
        await using var context = FakeClock(out _);
        using var cut = context.Render<QuasarDateField>(p => p
            .Add(x => x.Value, new DateOnly(2026, 1, 1))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, changes.Add)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = string.Empty });
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "2026-02-03" });

        Assert.Equal(new DateOnly?[] { new DateOnly(2026, 2, 3) }, changes.Snapshot());
    }

    // M4: a date range commits a date the user emptied when the form validates it (its dates do not report to the form).
    [Fact]
    public async Task ADateRangeCommitsAnEmptiedDateBeforeTheFormChecksIt()
    {
        var value = new QuasarDateRange(new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 11));
        QuasarDateRange? atSubmit = null;
        await using var context = FakeClock(out _);
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(this, () => atSubmit = value))
            .Add(x => x.ChildContent, (RenderFragment)(b =>
            {
                b.OpenComponent<QuasarDateRangeField>(0);
                b.AddComponentParameter(1, "Value", value);
                b.AddComponentParameter(2, "ValueChanged", EventCallback.Factory.Create<QuasarDateRange>(this, v => value = v));
                b.CloseComponent();
            })));

        await cut.FindAll("input[type=date]")[0].ChangeAsync(new ChangeEventArgs { Value = string.Empty });
        await cut.Find("form").SubmitAsync();

        Assert.NotNull(atSubmit);
        Assert.Null(atSubmit!.Value.Start);
        Assert.Equal(new DateOnly(2026, 3, 11), atSubmit.Value.End);
    }

    // M5: a caller's style on the autocomplete joins the anchor its list is placed by instead of replacing it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CallerStyleKeepsTheAutocompleteAnchor(bool multiline)
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .AddUnmatched("style", "width:20rem")
            .Add(x => x.Multiline, multiline)
            .Add(x => x.SearchAsync, (text, token) => Task.FromResult<IEnumerable<string>>([])));

        var style = cut.Find(multiline ? "textarea" : "input").GetAttribute("style") ?? string.Empty;
        Assert.StartsWith("anchor-name:--quasar-autocomplete-", style, StringComparison.Ordinal);
        Assert.EndsWith(";width:20rem", style, StringComparison.Ordinal);
    }

    // M5: the same for the text field's grow limit and the code field's length.
    [Fact]
    public void CallerStyleJoinsTheTextAreaAndCodeFieldStyles()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var area = context.Render<QuasarTextField>(p => p
            .AddUnmatched("style", "color:red")
            .Add(x => x.Multiline, true)
            .Add(x => x.AutoGrow, true)
            .Add(x => x.MaxLines, 6));
        using var code = context.Render<QuasarOtpField>(p => p
            .AddUnmatched("style", "color:red")
            .Add(x => x.Length, 4));

        Assert.Equal("--quasar-input-max-lines:6;color:red", area.Find("textarea").GetAttribute("style"));
        Assert.Equal("--quasar-otp-length:4;color:red", code.Find("input").GetAttribute("style"));
    }

    // M6: an Immediate int field that reports "" (a number input holding "-") keeps its drawn value.
    [Fact]
    public async Task ImmediateIntFieldKeepsItsValueAttributeWhenTheInputReportsEmpty()
    {
        await using var context = FakeClock(out var time);
        var changes = new QuasarSyncList<int>();
        using var cut = context.Render<QuasarNumberField<int>>(p => p
            .Add(x => x.Immediate, true)
            .Add(x => x.Value, 0)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int>(this, changes.Add)));

        Assert.Equal("0", cut.Find("input").GetAttribute("value"));
        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = string.Empty });
        time.Advance(TimeSpan.FromMinutes(1));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal("0", cut.Find("input").GetAttribute("value"));
        Assert.Equal(0, changes.Count);

        // The positive control: a value the field can read is committed through the same field.
        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "3" });
        time.Advance(TimeSpan.FromMinutes(1));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Equal([3], changes.Snapshot());
    }

    // M6: a nullable Immediate field does not commit null for a reported "" (a half-typed "-"), and an edit typed before it
    // is not committed under the empty box either.
    [Fact]
    public async Task ImmediateNullableFieldDoesNotCommitNullForAReportedEmptyText()
    {
        var changes = new QuasarSyncList<int?>();
        await using var context = FakeClock(out var time);
        using var cut = context.Render<QuasarNumberField<int?>>(p => p
            .Add(x => x.Immediate, true)
            .Add(x => x.Value, 5)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, changes.Add)));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "7" });
        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = string.Empty });
        time.Advance(TimeSpan.FromMinutes(1));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(0, changes.Count);

        // The change that ends the edit with an empty box is a clear.
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = string.Empty });
        Assert.Equal(new int?[] { null }, changes.Snapshot());
    }

    // L17: Enter with a committed text different from the typed one puts the drawn text into the same input through the
    // script instead of recreating it (which took focus away).
    [Theory]
    [InlineData("150", "100")]
    [InlineData("007", "7")]
    public async Task AChangeThatRewritesTheTextKeepsTheInputAndResetsItsText(string typed, string shown)
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarNumberField<int>>(p => p
            .Add(x => x.Id, "port")
            .Add(x => x.Value, 5)
            .Add(x => x.Max, "100"));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = typed });
        await Settle(cut);

        Assert.Contains(
            context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.resetInputValue" && (string?)call.Arguments[0] == "port" && (string?)call.Arguments[1] == shown);
        Assert.Equal(shown, cut.Find("input").GetAttribute("value"));
    }

    // L23: in Culture mode a whole-number field is not marked for the script that blocks '.' and ',', so the grouping
    // separator it shows can be typed; without a culture the native number input is still marked.
    [Fact]
    public void AWholeNumberFieldWithACultureIsNotMarkedForTheKeyBlocker()
    {
        using var context = new BunitContext();
        using var grouped = context.Render<QuasarNumberField<int>>(p => p
            .Add(x => x.Culture, QuasarTestCultures.Get("de-DE"))
            .Add(x => x.Format, "N0")
            .Add(x => x.Value, 1234));
        using var native = context.Render<QuasarNumberField<uint>>(p => p.Add(x => x.Value, 5u));

        Assert.False(grouped.Find("input").HasAttribute("data-quasar-integer"));
        Assert.False(grouped.Find("input").HasAttribute("data-quasar-unsigned"));
        Assert.Equal("1.234", grouped.Find("input").GetAttribute("value"));
        Assert.True(native.Find("input").HasAttribute("data-quasar-integer"));
        Assert.True(native.Find("input").HasAttribute("data-quasar-unsigned"));
    }

    // L23: the grouped text is read back in the culture.
    [Fact]
    public async Task AGroupedWholeNumberIsReadInItsCulture()
    {
        var value = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarNumberField<int>>(p => p
            .Add(x => x.Culture, QuasarTestCultures.Get("de-DE"))
            .Add(x => x.Format, "N0")
            .Add(x => x.Value, value)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int>(this, next => value = next)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "12.345" });

        Assert.Equal(12345, value);
    }

    // L15: text that is not a colour is an error of the field: the form does not submit the previous colour while it shows.
    [Fact]
    public async Task AColourTypingMistakeStopsTheSubmit()
    {
        int submitted = 0, rejected = 0;
        var reports = new QuasarSyncList<QuasarFieldValidation>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(x => x.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++))
            .Add(x => x.ChildContent, (RenderFragment)(b =>
            {
                b.OpenComponent<QuasarColorPicker>(0);
                b.AddComponentParameter(1, "Id", "brand");
                b.AddComponentParameter(2, "Value", new QuasarColor(1, 2, 3));
                b.AddComponentParameter(3, "OnValidated", EventCallback.Factory.Create<QuasarFieldValidation>(this, reports.Add));
                b.CloseComponent();
            })));

        await cut.Find("input.quasar-colorpick-text").ChangeAsync(new ChangeEventArgs { Value = "banana" });

        Assert.False(cut.Instance.IsValid);
        Assert.False(Assert.Single(reports.Snapshot()).IsValid);
        Assert.Contains("Enter a colour", cut.Find("#brand-messages").TextContent, StringComparison.Ordinal);
        Assert.Equal("polite", cut.Find(".quasar-colorpick .quasar-input-reserve").GetAttribute("aria-live"));

        await cut.Find("form").SubmitAsync();
        Assert.Equal(0, submitted);
        Assert.Equal(1, rejected);

        // A colour typed afterwards clears the mistake, and the form submits.
        await cut.Find("input.quasar-colorpick-text").ChangeAsync(new ChangeEventArgs { Value = "#445566" });
        Assert.True(cut.Instance.IsValid);
        Assert.True(reports[^1].IsValid);
        await cut.Find("form").SubmitAsync();
        Assert.Equal(1, submitted);
    }

    // L16: a pick with the native colour input is taken and the text box shows it. (That the native input is no longer
    // recreated, which kept focus, is not visible in bUnit's markup: its @key was removed, checked by reading the component.)
    [Fact]
    public async Task PickingWithTheNativeInputTakesTheColourAndShowsItInTheTextBox()
    {
        var picked = new List<QuasarColor>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarColorPicker>(p => p
            .Add(x => x.Value, new QuasarColor(1, 2, 3))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<QuasarColor>(this, picked.Add)));

        await cut.Find("input[type=color]").ChangeAsync(new ChangeEventArgs { Value = "#aabbcc" });

        Assert.Equal([new QuasarColor(0xaa, 0xbb, 0xcc)], picked);
        Assert.Equal("#aabbcc", cut.Find("input[type=color]").GetAttribute("value"));
        Assert.Equal("#aabbcc", cut.Find("input.quasar-colorpick-text").GetAttribute("value"));
    }

    // L21: a model message about a property whose only field is disabled does not stop the submit; the field and the form
    // count it as valid, so a refused submit would have no field to point at.
    [Theory]
    [InlineData(true, 1, 0)]
    [InlineData(false, 0, 1)]
    public async Task AModelMessageOfADisabledFieldDoesNotStopTheSubmit(bool disabled, int expectedSubmits, int expectedRejects)
    {
        int submitted = 0, rejected = 0;
        var model = new Person();
        Expression<Func<string>> expression = () => model.Name;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.Model, model)
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(x => x.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++))
            .Add(x => x.ChildContent, (RenderFragment)(b =>
            {
                b.OpenComponent<DataAnnotationsValidator>(0);
                b.CloseComponent();
                b.OpenComponent<QuasarTextField>(1);
                b.AddComponentParameter(2, nameof(QuasarTextField.Value), model.Name);
                b.AddComponentParameter(3, nameof(QuasarTextField.ValueExpression), expression);
                b.AddComponentParameter(4, nameof(QuasarTextField.Disabled), disabled);
                b.CloseComponent();
            })));

        await cut.Find("form").SubmitAsync();

        Assert.Equal(expectedSubmits, submitted);
        Assert.Equal(expectedRejects, rejected);
    }

    // L22: an edit in a field does not draw the whole form again unless the form shows its summary.
    [Fact]
    public async Task AnEditDoesNotDrawTheWholeFormWithoutASummary()
    {
        // A probe beside the field takes a delegate, which always counts as changed, so it is set again exactly when the form
        // draws its content again; the field drawing itself does not touch it.
        var formDraws = 0;
        Action seen = () => formDraws++;
        await using var context = FakeClock(out _);
        using var cut = context.Render<QuasarForm>(p => p.Add(x => x.ChildContent, (RenderFragment)(b =>
        {
            b.OpenComponent<QuasarTextField>(0);
            b.AddComponentParameter(1, nameof(QuasarTextField.Immediate), true);
            b.AddComponentParameter(2, nameof(QuasarTextField.Required), true);
            b.CloseComponent();
            b.OpenComponent<DrawProbe>(3);
            b.AddComponentParameter(4, nameof(DrawProbe.Seen), seen);
            b.CloseComponent();
        })));
        await Settle(cut);
        var before = formDraws;

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "a" });
        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "ab" });
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(before, formDraws);
        Assert.Equal("ab", cut.Find("input").GetAttribute("value"));

        // The positive control: the probe does count when the form really draws its content again.
        cut.Render(p => p.Add(x => x.ShowSummary, true));
        Assert.True(formDraws > before);
    }

    private sealed class DrawProbe : ComponentBase
    {
        [Parameter] public Action? Seen { get; set; }

        protected override void OnParametersSet() => Seen?.Invoke();
    }

    // L22: with the summary on (after the first validation), a change that affects it still draws the form.
    [Fact]
    public async Task TheSummaryStillFollowsTheFields()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.ShowSummary, true)
            .Add(x => x.ChildContent, RequiredText("Name")));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        Assert.NotEmpty(cut.FindAll(".quasar-form-summary"));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "Ada" });

        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll(".quasar-form-summary")));
    }

    // L14: the scope validates every form, so the second invalid form shows its errors after the same press.
    [Fact]
    public async Task TheScopeValidatesEveryFormAndReturnsTheFirstInvalidOne()
    {
        var scope = new QuasarFormScope();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<CascadingValue<QuasarFormScope>>(p => p
            .Add(x => x.Value, scope)
            .Add(x => x.IsFixed, true)
            .Add(x => x.ChildContent, (RenderFragment)(b =>
            {
                b.OpenComponent<QuasarForm>(0);
                b.AddComponentParameter(1, nameof(QuasarForm.ChildContent), RequiredText("First"));
                b.CloseComponent();
                b.OpenComponent<QuasarForm>(2);
                b.AddComponentParameter(3, nameof(QuasarForm.ChildContent), RequiredText("Second"));
                b.CloseComponent();
            })));
        var forms = scope.Forms;

        Assert.Same(forms[0], await cut.InvokeAsync(() => scope.ValidateAsync().AsTask()));
        var fields = cut.FindComponents<QuasarTextField>();
        Assert.Equal(2, fields.Count);
        Assert.All(fields, field => Assert.Equal(["This field is required."], field.Instance.Errors));
    }

    // L18: the multiline autocomplete names its active suggestion, so arrow movement is heard.
    [Fact]
    public async Task TheMultilineAutocompleteNamesItsActiveSuggestion()
    {
        await using var context = FakeClock(out _);
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.Multiline, true)
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.SearchAsync, (text, token) => Task.FromResult<IEnumerable<string>>(["/save", "/say"])));

        await cut.Find("textarea").InputAsync(new ChangeEventArgs { Value = "/s" });
        await cut.Find("textarea").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        var first = cut.FindAll("li[role=option]")[0];
        Assert.Equal(first.Id, cut.Find("textarea").GetAttribute("aria-activedescendant"));
    }

    // L25: an open list closes, and a running search is ended, when the field locks.
    [Fact]
    public async Task TheAutocompleteListClosesWhenTheFieldLocks()
    {
        var release = new TaskCompletionSource<IEnumerable<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var context = FakeClock(out _);
        Func<string, CancellationToken, Task<IEnumerable<string>>> search = async (text, token) =>
            text == "/s" ? ["/save"] : await release.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System, CancellationToken.None);
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.SearchingDelay, -1)
            .Add(x => x.SearchAsync, search));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "/s" });
        Assert.Equal("true", cut.Find("input").GetAttribute("aria-expanded"));

        // A slower search is running when the page locks the field.
        var typing = cut.Find("input").InputAsync(new ChangeEventArgs { Value = "/sa" });
        cut.Render(p => p.Add(x => x.ReadOnly, true));
        Assert.Equal("false", cut.Find("input").GetAttribute("aria-expanded"));

        release.SetResult(["/save", "/say"]);
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await Settle(cut);

        Assert.Equal("false", cut.Find("input").GetAttribute("aria-expanded"));
        Assert.True(Equals(context.JSInterop.Invocations.Last(call => call.Identifier == "quasarUi.syncListbox").Arguments[1], false));
    }

    // L19: the line a field keeps for its messages is a polite live region, so a message that appears there is announced.
    [Fact]
    public void TheReservedMessageLineIsAPoliteLiveRegion()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(p => p.Add(x => x.Required, true));

        Assert.Equal("polite", cut.Find(".quasar-input-reserve").GetAttribute("aria-live"));
    }

    // L24: an arrow key moves focus at once, before an asynchronous rule on the new value finishes.
    [Fact]
    public async Task AToggleGroupMovesFocusBeforeItsRuleFinishes()
    {
        var gate = new TaskCompletionSource<QuasarValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        QuasarValidator<string?> slow = (_, _) => new ValueTask<QuasarValidationResult>(gate.Task);
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarToggleGroup<string?>>(p => p
            .Add(x => x.Items, [new QuasarOption<string?>("a", "A"), new QuasarOption<string?>("b", "B")])
            .Add(x => x.Value, "a")
            .Add(x => x.Validation, slow));
        await cut.InvokeAsync(() => gate.TrySetResult(QuasarValidationResult.Valid));
        // The gate resumes the first validation on the thread pool; the key is pressed only once that run has ended, so the
        // press is handled at once and not queued behind it.
        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll("[aria-busy]")));
        // The markup is clear while the continuation that cleared it can still hold the renderer's dispatcher (it goes on
        // to tell the form the field was validated). A key press made now would queue behind it and run after the
        // assertions below. An empty call on the dispatcher returns only when everything queued before it has run.
        await cut.InvokeAsync(() => { });
        gate = new TaskCompletionSource<QuasarValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var focusesBefore = FocusCalls(context);

        var pressing = cut.Find("[role=radiogroup]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Equal(focusesBefore + 1, FocusCalls(context));
        Assert.False(pressing.IsCompleted);
        gate.SetResult(QuasarValidationResult.Valid);
        await pressing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
    }

    // The same bug as the tab strip's: after the number of options changes, a kept button still takes focus.
    [Fact]
    public async Task AToggleGroupStillMovesFocusAfterAnOptionIsAdded()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarToggleGroup<string>>(p => p
            .Add(x => x.Items, [new QuasarOption<string>("a", "A"), new QuasarOption<string>("b", "B")])
            .Add(x => x.Value, "a"));
        cut.Render(p => p.Add(x => x.Items, [new QuasarOption<string>("a", "A"), new QuasarOption<string>("b", "B"), new QuasarOption<string>("c", "C")]));
        var focusesBefore = FocusCalls(context);

        await cut.Find("[role=radiogroup]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Equal(focusesBefore + 1, FocusCalls(context));
    }

    private static int FocusCalls(BunitContext context) =>
        context.JSInterop.Invocations.Count(call => call.Identifier.EndsWith("focus", StringComparison.OrdinalIgnoreCase));

    // Minor: a null NoMatchMessage still makes unmatched text an error, with the default text.
    [Fact]
    public async Task AComboboxWithoutANoMatchMessageStillRefusesUnmatchedText()
    {
        await using var context = FakeClock(out var time);
        using var cut = context.Render<QuasarCombobox<string>>(p => p
            .Add(x => x.Items, [new QuasarOption<string>("a", "Alpha")])
            .Add(x => x.NoMatchMessage, null!));

        // The search pause (150 ms by default) runs on the fake clock and the input event lasts through it, so the event's
        // task is kept, the clock is moved past the pause, and only then is the task awaited. Only the blur commits.
        var typing = cut.Find("input").InputAsync(new ChangeEventArgs { Value = "zzz" });
        await Settle(cut);
        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await cut.Find("input").TriggerEventAsync("onblur", new FocusEventArgs());

        await cut.WaitForAssertionAsync(() =>
            Assert.Contains("Choose one of the options.", cut.Markup, StringComparison.Ordinal));
        Assert.False(cut.FindComponent<QuasarAutocomplete>().Instance.IsValid);
    }

    // Minor: when a file that was too large is skipped, the message about the count says how many were left out.
    [Fact]
    public async Task TheFileCountMessageSaysHowManyWereLeftOut()
    {
        var picked = new List<IReadOnlyList<IBrowserFile>>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarFileUpload>(p => p
            .Add(x => x.Multiple, true)
            .Add(x => x.MaxFiles, 2)
            .Add(x => x.MaxFileSize, 10)
            .Add(x => x.OnFilesSelected, EventCallback.Factory.Create<IReadOnlyList<IBrowserFile>>(this, picked.Add)));

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromText("this one is far too large", "big.txt"),
            InputFileContent.CreateFromText("a", "a.txt"),
            InputFileContent.CreateFromText("b", "b.txt"),
            InputFileContent.CreateFromText("c", "c.txt"));

        await cut.WaitForAssertionAsync(() => Assert.Single(picked));
        Assert.Equal(["a.txt", "b.txt"], picked[0].Select(file => file.Name), StringComparer.Ordinal);
        var errors = cut.FindAll(".quasar-input-errors li").Select(item => item.TextContent).ToList();
        Assert.Contains(errors, text => text.StartsWith("big.txt is larger than", StringComparison.Ordinal));
        Assert.Contains("No more than 2 files can be chosen at a time; 1 more was not taken.", errors, StringComparer.Ordinal);
    }
}
