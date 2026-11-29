using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Fix pass after review round C1, agent FXA (kit forms, controls, feedback, icons and styles): nested forms and the shared
/// edit context, the combobox's disabled current value, the calendar's clock, stale validation runs, chip selection after an
/// in-place change, a field handed another property, the operation loader's elapsed time and NaN percent, number fields of
/// the smaller integer types, a repeated Immediate commit, rule messages of a switch that is off, stale select positions, the
/// date clamp while typing, the multi-select filter clock, a repeated autocomplete announcement and the icon button guard.
/// </summary>
public sealed class QuasarC1FixFormsTests
{
    private sealed class TwoNames
    {
        [Required]
        public string A { get; set; } = string.Empty;

        [Required]
        public string B { get; set; } = "set";
    }

    private sealed class Row
    {
        public string Name { get; set; } = string.Empty;
    }

    private static RenderFragment BoundText(Expression<Func<string>> expression, Func<string> read, Action<string> write, bool disabled = false) => builder =>
    {
        builder.OpenComponent<QuasarTextField>(0);
        builder.AddComponentParameter(1, nameof(QuasarTextField.Value), read());
        builder.AddComponentParameter(2, nameof(QuasarTextField.ValueChanged), EventCallback.Factory.Create<string>(new object(), write));
        builder.AddComponentParameter(3, nameof(QuasarTextField.ValueExpression), expression);
        builder.AddComponentParameter(4, nameof(QuasarTextField.Disabled), disabled);
        builder.CloseComponent();
    };

    private static RenderFragment InnerForm(RenderFragment content) => builder =>
    {
        builder.OpenComponent<QuasarForm>(0);
        builder.AddComponentParameter(1, nameof(QuasarForm.ChildContent), content);
        builder.CloseComponent();
    };

    private static readonly RenderFragment Annotations = builder =>
    {
        builder.OpenComponent<DataAnnotationsValidator>(0);
        builder.CloseComponent();
    };

    // A1-F1 (a): a disabled field outside an inner form, whose property has a model message, does not stop the outer submit.
    [Fact]
    public async Task ADisabledFieldOutsideAnInnerFormDoesNotBlockTheOuterSubmit()
    {
        var model = new TwoNames();
        int submitted = 0, rejected = 0;
        await using var context = QuasarFieldClock.Context(out _);
        RenderFragment content = builder =>
        {
            builder.AddContent(0, Annotations);
            builder.AddContent(1, BoundText(() => model.A, () => model.A, value => model.A = value, disabled: true));
            builder.AddContent(2, InnerForm(BoundText(() => model.B, () => model.B, value => model.B = value)));
        };
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.Model, model)
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(x => x.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++))
            .Add(x => x.ChildContent, content));

        await cut.Find("form").SubmitAsync();

        Assert.Equal(1, submitted);
        Assert.Equal(0, rejected);
        Assert.True(cut.Instance.IsValid);
    }

    // A1-F1 (b): after a refused submit, fixing the field makes the outer form valid again without another submit.
    [Fact]
    public async Task TheOuterFormIsValidAgainAfterAFixWhenAnotherFieldSitsInAnInnerForm()
    {
        var model = new TwoNames();
        int submitted = 0, rejected = 0;
        await using var context = QuasarFieldClock.Context(out _);
        RenderFragment content = builder =>
        {
            builder.AddContent(0, Annotations);
            builder.AddContent(1, BoundText(() => model.A, () => model.A, value => model.A = value));
            builder.AddContent(2, InnerForm(BoundText(() => model.B, () => model.B, value => model.B = value)));
        };
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.Model, model)
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(x => x.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++))
            .Add(x => x.ChildContent, content));

        await cut.Find("form").SubmitAsync();
        Assert.Equal(1, rejected);
        Assert.False(cut.Instance.IsValid);

        await cut.FindAll("input")[0].ChangeAsync(new ChangeEventArgs { Value = "fixed" });

        await cut.WaitForAssertionAsync(() => Assert.True(cut.Instance.IsValid));
        await cut.Find("form").SubmitAsync();
        Assert.Equal(1, submitted);
    }

    // A1-F3: a stored value whose option is disabled shows its text without an error, and the form submits untouched.
    [Fact]
    public async Task AComboboxWhoseValueIsADisabledOptionIsNotAnError()
    {
        int submitted = 0, rejected = 0;
        await using var context = QuasarFieldClock.Context(out _);
        RenderFragment combo = builder =>
        {
            builder.OpenComponent<QuasarCombobox<int>>(0);
            builder.AddComponentParameter(1, nameof(QuasarCombobox<int>.Label), "Plan");
            builder.AddComponentParameter(2, nameof(QuasarCombobox<int>.Value), 2);
            builder.AddComponentParameter(3, nameof(QuasarCombobox<int>.Items),
                new[] { new QuasarOption<int>(1, "Basic"), new QuasarOption<int>(2, "Legacy") { Disabled = true } });
            builder.CloseComponent();
        };
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(x => x.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++))
            .Add(x => x.ChildContent, combo));

        Assert.Equal("Legacy", cut.Find("input").GetAttribute("value"));
        Assert.DoesNotContain("Choose one of the options.", cut.Markup, StringComparison.Ordinal);
        Assert.True(cut.Instance.IsValid);

        await cut.Find("form").SubmitAsync();
        Assert.Equal(1, submitted);
        Assert.Equal(0, rejected);
    }

    // A1-F3: typing the text of a disabled option that is not the current value still changes nothing and is an error.
    [Fact]
    public async Task AComboboxStillRefusesTheTextOfAnotherDisabledOption()
    {
        var raised = new List<int>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarCombobox<int>>(p => p
            .Add(x => x.Value, 1)
            .Add(x => x.Items, new[] { new QuasarOption<int>(1, "Basic"), new QuasarOption<int>(2, "Legacy") { Disabled = true } })
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int>(this, raised.Add)));

        // The typing starts a search pause on the fake clock; leaving the field ends it, so the input task is awaited after.
        var typing = cut.Find("input").InputAsync(new ChangeEventArgs { Value = "Legacy" });
        await cut.Find("input").BlurAsync(new FocusEventArgs());
        await typing;

        Assert.Empty(raised);
        await cut.WaitForAssertionAsync(() => Assert.Contains("Choose one of the options.", cut.Markup, StringComparison.Ordinal));
    }

    // A1-F4: "today" comes from the app's clock.
    [Fact]
    public async Task TheCalendarTakesTodayFromTheAppsClock()
    {
        var time = new FakeTimeProvider();
        time.SetUtcNow(new DateTimeOffset(2031, 5, 17, 12, 0, 0, TimeSpan.Zero));
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<TimeProvider>(time);

        using var cut = context.Render<QuasarCalendar>();

        var today = cut.Find("button[aria-current='date']");
        Assert.EndsWith("-20310517", today.Id, StringComparison.Ordinal);
        Assert.Contains("is-today", today.ClassName, StringComparison.Ordinal);
        Assert.Equal("0", today.GetAttribute("tabindex"));
    }

    // A1-F5: a validation still running for the old value is dropped when a control commits a new value, so its result is
    // never applied to the new value while ValueChanged runs.
    [Fact]
    public async Task ACommittedValueDropsTheValidationStillRunningForThePreviousValue()
    {
        var gate = new TaskCompletionSource<QuasarValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new QuasarSyncList<QuasarFieldValidation>();
        QuasarValidator<bool> rule = async (value, _) =>
        {
            if (!value)
                return QuasarValidationResult.Valid;

            entered.TrySetResult();
            return await gate.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System, CancellationToken.None);
        };
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarCheckbox>(p => p
            .Add(x => x.Label, "Agree")
            .Add(x => x.Validation, rule)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<bool>(this, async value =>
            {
                if (!value)
                    await hold.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
            }))
            .Add(x => x.OnValidated, EventCallback.Factory.Create<QuasarFieldValidation>(this, reported.Add)));

        // The first commit's rule waits on the gate; the second commit's ValueChanged waits on the hold.
        var first = cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = true });
        var second = cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = false });

        // The positive control: the rule for the first value really was entered before it is released, so the check that its
        // result is dropped is about a result that existed.
        await entered.Task.WaitAsync(QuasarTestWait.Gate);
        gate.SetResult("Checked is not allowed.");
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Empty(cut.Instance.Errors);
        Assert.DoesNotContain(reported.Snapshot(), validation => !validation.IsValid);

        hold.SetResult();
        await first;
        await second;
        await QuasarFieldClock.SettleAsync(cut);
        Assert.True(cut.Instance.IsValid);
        Assert.DoesNotContain("Checked is not allowed.", cut.Markup, StringComparison.Ordinal);
    }

    // A1-F6: a list changed in place (same list, same length) shows the new selection after the page draws again.
    [Fact]
    public async Task AChipGroupFollowsAListChangedInPlace()
    {
        var selected = new List<int> { 1 };
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarChipGroup<int>>(p => p
            .Add(x => x.Multiple, true)
            .Add(x => x.Items, new[] { new QuasarOption<int>(1, "One"), new QuasarOption<int>(2, "Two") })
            .Add(x => x.Value, (IReadOnlyList<int>)selected));

        Assert.Equal("true", cut.FindAll("button[aria-pressed]")[0].GetAttribute("aria-pressed"));

        selected[0] = 2;
        cut.Render(p => p.Add(x => x.Value, (IReadOnlyList<int>)selected));

        var chips = cut.FindAll("button[aria-pressed]");
        Assert.Equal("false", chips[0].GetAttribute("aria-pressed"));
        Assert.Equal("true", chips[1].GetAttribute("aria-pressed"));
    }

    // A1-F7: a field handed another property (an unkeyed list that lost a row) shows that property's model messages.
    [Fact]
    public async Task AFieldHandedAnotherPropertyShowsThatPropertysModelMessages()
    {
        var first = new Row { Name = "first" };
        var second = new Row { Name = "second" };
        var editContext = new EditContext(new object());
        var store = new ValidationMessageStore(editContext);
        store.Add(() => first.Name, "First row message.");
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.EditContext, editContext)
            .Add(x => x.ChildContent, BoundText(() => first.Name, () => first.Name, value => first.Name = value)));

        await cut.WaitForAssertionAsync(() => Assert.Contains("First row message.", cut.Markup, StringComparison.Ordinal));

        cut.Render(p => p.Add(x => x.ChildContent, BoundText(() => second.Name, () => second.Name, value => second.Name = value)));
        await cut.WaitForAssertionAsync(() => Assert.DoesNotContain("First row message.", cut.Markup, StringComparison.Ordinal));

        await cut.InvokeAsync(() =>
        {
            store.Add(() => second.Name, "Second row message.");
            editContext.NotifyValidationStateChanged();
        });
        await cut.WaitForAssertionAsync(() => Assert.Contains("Second row message.", cut.Markup, StringComparison.Ordinal));
    }

    // A clock whose time the test sets, with timers that never fire, so a long elapsed time needs no ticks.
    private sealed class SetClock : TimeProvider
    {
        public long Now { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new IdleTimer();

        private sealed class IdleTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // A1-F9: the elapsed time counts hours past a day.
    [Fact]
    public async Task TheOperationLoaderCountsHoursPastADay()
    {
        var clock = new SetClock();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<TimeProvider>(clock);
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarOperationLoader>(p => p
            .Add(x => x.Title, "Backup")
            .Add(x => x.Message, "Working"));

        clock.Now = (TimeSpan.FromHours(25) + TimeSpan.FromSeconds(5)).Ticks;
        cut.Render();

        Assert.Contains("Elapsed 25:00:05", cut.Markup, StringComparison.Ordinal);
    }

    // A1-F10: a percent that is not a number is treated as unset.
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task TheOperationLoaderTreatsANonNumberPercentAsUnset(double percent)
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<TimeProvider>(new SetClock());
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarOperationLoader>(p => p
            .Add(x => x.Title, "Backup")
            .Add(x => x.Message, "Working")
            .Add(x => x.Percent, percent));

        Assert.DoesNotContain("NaN", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("100%", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("∞", cut.Markup, StringComparison.Ordinal);

        // A positive check: the loader draws exactly what it draws for a percent that is not set at all.
        using var unset = context.Render<QuasarOperationLoader>(p => p
            .Add(x => x.Title, "Backup")
            .Add(x => x.Message, "Working"));
        // Each loader draws its own id for its title; the rest of the markup is the same.
        static string WithoutIds(string markup) => System.Text.RegularExpressions.Regex.Replace(markup, "quasar-loader-[0-9a-f]{32}", "quasar-loader-id");
        Assert.Equal(WithoutIds(unset.Markup), WithoutIds(cut.Markup));
    }

    // A2-F1: text the smaller integer types cannot hold restores the last value instead of throwing.
    [Fact]
    public async Task NumberFieldsOfTheSmallerIntegerTypesRefuseTextTheyCannotHold()
    {
        await AssertRefusedAsync<byte>("300");
        await AssertRefusedAsync<byte>("12.5");
        await AssertRefusedAsync<sbyte>("200");
        await AssertRefusedAsync<ushort>("70000");
        await AssertRefusedAsync<ushort?>("70000");
        await AssertRefusedAsync<uint>("5000000000");
        await AssertRefusedAsync<ulong>("-1");
    }

    // The positive controls of the refusal test above: every type it refuses text for also commits a value it can hold, so a
    // field that refuses everything for one of those types does not pass.
    [Fact]
    public async Task EveryIntegerTypeTheRefusalTestCoversCommitsAValueItCanHold()
    {
        await AssertCommittedAsync<byte>("5", 5);
        await AssertCommittedAsync<sbyte>("-5", -5);
        await AssertCommittedAsync<ushort>("8080", 8080);
        await AssertCommittedAsync<ushort?>("8080", 8080);
        await AssertCommittedAsync<uint>("4000000000", 4000000000u);
        await AssertCommittedAsync<ulong>("5", 5UL);
    }

    private async Task AssertCommittedAsync<T>(string text, T expected)
    {
        var raised = new QuasarSyncList<T>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarNumberField<T>>(p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<T>(this, raised.Add)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = text });

        Assert.Equal(new[] { expected }, raised.Snapshot());
    }

    private async Task AssertRefusedAsync<T>(string text)
    {
        var raised = new QuasarSyncList<T>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarNumberField<T>>(p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<T>(this, raised.Add)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = text });

        Assert.Equal(0, raised.Count);

        // The refused text did not become the value: the field still holds its last value, which is the type's default here.
        Assert.Equal(default(T), cut.Instance.Value);
    }

    // A2-F1: a value the type can hold is committed, and a Max the type cannot read is ignored instead of throwing.
    [Fact]
    public async Task NumberFieldsOfTheSmallerIntegerTypesCommitTheirValues()
    {
        var port = new List<ushort>();
        var small = new List<byte>();
        await using var context = QuasarFieldClock.Context(out _);
        using var portField = context.Render<QuasarNumberField<ushort>>(p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<ushort>(this, port.Add)));
        using var smallField = context.Render<QuasarNumberField<byte>>(p => p
            .Add(x => x.Max, "abc")
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<byte>(this, small.Add)));

        await portField.Find("input").ChangeAsync(new ChangeEventArgs { Value = "8080" });
        await smallField.Find("input").ChangeAsync(new ChangeEventArgs { Value = "5" });

        Assert.Equal(new[] { (ushort)8080 }, port);
        Assert.Equal(new[] { (byte)5 }, small);
    }

    // A2-F2: the change event that ends an Immediate edit does not commit the same value again.
    [Fact]
    public async Task AnImmediateTextFieldDoesNotCommitTheSameValueTwice()
    {
        var values = new List<string>();
        var validations = 0;
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Immediate, true)
            .Add(x => x.Validation, (QuasarValidator<string>)((_, _) =>
            {
                validations++;
                return ValueTask.FromResult(QuasarValidationResult.Valid);
            }))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, values.Add)));
        validations = 0;

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "abc" });
        time.Advance(TimeSpan.FromMilliseconds(300));
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Equal("abc", Assert.Single(values));
        Assert.Equal(1, validations);

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "abc" });
        await cut.Find("input").BlurAsync(new FocusEventArgs());

        Assert.Equal("abc", Assert.Single(values));
        Assert.Equal(1, validations);
    }

    // A2-F2: the same for an Immediate slider.
    [Fact]
    public async Task AnImmediateSliderDoesNotCommitTheSameValueTwice()
    {
        var values = new List<double>();
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarSlider>(p => p
            .Add(x => x.Immediate, true)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<double>(this, values.Add)));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "40" });
        time.Advance(TimeSpan.FromMilliseconds(300));
        await QuasarFieldClock.SettleAsync(cut);

        // The Immediate commit happened on its own, before any change event.
        Assert.Equal(40d, Assert.Single(values));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "40" });
        await QuasarFieldClock.SettleAsync(cut);

        Assert.Equal(40d, Assert.Single(values));
    }

    // A2-F3: a rule's message about a switch that is off, or a rating of 0, is shown from the first render.
    [Fact]
    public async Task RuleMessagesAboutASwitchThatIsOffOrARatingOfZeroShowAtOnce()
    {
        await using var context = QuasarFieldClock.Context(out _);
        using var off = context.Render<QuasarSwitch>(p => p
            .Add(x => x.Label, "Auto-restart")
            .Add(x => x.Value, false)
            .Add(x => x.Validation, (QuasarValidator<bool>)((value, _) => ValueTask.FromResult(
                value ? QuasarValidationResult.Valid : QuasarValidationResult.Warning("Off: crashed servers stay down.")))));
        using var unrated = context.Render<QuasarRating>(p => p
            .Add(x => x.Value, 0)
            .Add(x => x.Validation, (QuasarValidator<int>)((value, _) => ValueTask.FromResult(
                value == 0 ? QuasarValidationResult.Info("Not rated yet.") : QuasarValidationResult.Valid))));

        await off.WaitForAssertionAsync(() => Assert.Contains("crashed servers stay down", off.Markup, StringComparison.Ordinal));
        Assert.Single(off.Instance.Messages);
        await unrated.WaitForAssertionAsync(() => Assert.Contains("Not rated yet.", unrated.Markup, StringComparison.Ordinal));
    }

    // A2-F3: the Required message of an untouched switch that is off still waits for the user.
    [Fact]
    public async Task TheRequiredMessageOfAnUntouchedSwitchStillWaits()
    {
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarSwitch>(p => p
            .Add(x => x.Label, "Accept")
            .Add(x => x.Required, true)
            .Add(x => x.Value, false));

        await QuasarFieldClock.SettleAsync(cut);

        Assert.Empty(cut.Instance.Messages);
        Assert.False(cut.Instance.IsValid);
        Assert.DoesNotContain("This field is required.", cut.Markup, StringComparison.Ordinal);
    }

    // A2-F4: a choice sent from a list drawn before the items changed names the value the user saw.
    [Fact]
    public async Task ASelectCommitsTheValueTheUserSawAfterTheItemsChanged()
    {
        var raised = new List<int>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarSelect<int>>(p => p
            .Add(x => x.Items, new[] { new QuasarOption<int>(1, "A"), new QuasarOption<int>(2, "B") })
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int>(this, raised.Add)));
        var seenB = cut.FindAll("option")[1].GetAttribute("value");
        var seenA = cut.FindAll("option")[0].GetAttribute("value");

        cut.Render(p => p.Add(x => x.Items, new[] { new QuasarOption<int>(3, "C"), new QuasarOption<int>(1, "A"), new QuasarOption<int>(2, "B") }));
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = seenB });
        Assert.Equal(2, Assert.Single(raised));

        // A value that is no longer listed is ignored.
        cut.Render(p => p.Add(x => x.Items, new[] { new QuasarOption<int>(3, "C") }));
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = seenA });
        Assert.Equal(2, Assert.Single(raised));
    }

    // A2-F5: a date below Min is not committed or redrawn while the user may still be typing; leaving the field raises it.
    [Fact]
    public async Task ADateBelowMinIsRaisedWhenTheEditEndsNotWhileTyping()
    {
        var values = new List<DateOnly?>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarDateField>(p => p
            .Add(x => x.Value, new DateOnly(2026, 1, 20))
            .Add(x => x.Min, new DateOnly(2026, 1, 10))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, values.Add)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "2026-01-01" });

        Assert.Empty(values);
        Assert.Equal("2026-01-01", cut.Find("input").GetAttribute("value"));

        await cut.Find("input").BlurAsync(new FocusEventArgs());

        Assert.Equal(new DateOnly?[] { new DateOnly(2026, 1, 10) }, values);
        Assert.Equal("2026-01-10", cut.Find("input").GetAttribute("value"));
    }

    // A2-F5: a submit ends the edit too, so a held date below Min is submitted raised, never as typed.
    [Fact]
    public async Task ASubmitRaisesAHeldDateBelowMin()
    {
        DateOnly? stored = new DateOnly(2026, 1, 20);
        DateOnly? submittedValue = null;
        await using var context = QuasarFieldClock.Context(out _);
        RenderFragment content = builder =>
        {
            builder.OpenComponent<QuasarDateField>(0);
            builder.AddComponentParameter(1, nameof(QuasarDateField.Value), stored);
            builder.AddComponentParameter(2, nameof(QuasarDateField.Min), (DateOnly?)new DateOnly(2026, 1, 10));
            builder.AddComponentParameter(3, nameof(QuasarDateField.ValueChanged),
                EventCallback.Factory.Create<DateOnly?>(this, value => stored = value));
            builder.CloseComponent();
        };
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(this, () => submittedValue = stored))
            .Add(x => x.ChildContent, content));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "2026-01-01" });
        await cut.Find("form").SubmitAsync();

        Assert.Equal(new DateOnly(2026, 1, 10), submittedValue);
    }

    // A2-F6: the multi-select filter pause runs on the app's clock.
    [Fact]
    public async Task TheMultiSelectFilterPauseRunsOnTheAppsClock()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Items, new[] { new QuasarOption<string>("a", "Alpha"), new QuasarOption<string>("b", "Beta"), new QuasarOption<string>("c", "Gamma") })
            .Add(x => x.Filterable, true)
            .Add(x => x.Value, (IReadOnlyList<string>)Array.Empty<string>()));
        Assert.Equal(3, cut.FindAll(".quasar-multiselect-options input").Count);

        var typing = cut.Find("input.quasar-multiselect-filter").InputAsync(new ChangeEventArgs { Value = "Beta" });
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Equal(3, cut.FindAll(".quasar-multiselect-options input").Count);

        time.Advance(TimeSpan.FromMilliseconds(150));
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Single(cut.FindAll(".quasar-multiselect-options input"));
        await typing;
    }

    // E1a-F9: with no search pause and a search that answers at once, the same count is announced again: the live region is
    // drawn empty between the two announcements.
    [Fact]
    public async Task TheSameCountIsAnnouncedAgainWhenTheSearchAnswersAtOnce()
    {
        string[] words = ["alpha", "alps", "beta"];
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.SearchAsync, (text, _) => Task.FromResult(words.Where(word => word.StartsWith(text, StringComparison.Ordinal)))));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "a" });
        Assert.Equal("Suggestions: 2", cut.Find("[role=status]").TextContent);

        var drawn = new List<string>();
        cut.OnMarkupUpdated += (_, _) => drawn.Add(cut.Find("[role=status]").TextContent);
        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "al" });
        await QuasarFieldClock.SettleAsync(cut);

        Assert.Contains(drawn, text => text.Length == 0);
        Assert.Equal("Suggestions: 2", drawn[^1]);
    }

    // E2a-F1 / SD-1: the icon button's own handler raises nothing while the button is disabled, as a stale handler id would
    // reach it after the button was disabled.
    [Fact]
    public async Task AnIconButtonsOwnHandlerRaisesNothingWhileDisabled()
    {
        var raised = 0;
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Restart")
            .Add(x => x.Icon, QuasarIcons.Star)
            .Add(x => x.Disabled, true)
            .Add(x => x.OnClick, EventCallback.Factory.Create(this, () => raised++)));

        await cut.InvokeAsync(() => cut.Instance.ClickWhenAllowedAsync());
        Assert.Equal(0, raised);

        cut.Render(p => p.Add(x => x.Disabled, false));
        await cut.InvokeAsync(() => cut.Instance.ClickWhenAllowedAsync());
        Assert.Equal(1, raised);
    }
}
