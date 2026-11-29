using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarFieldBaseTests
{
    // A field whose value is a list, as a multi-select would have. It keeps the default
    // equality, which is by reference.
    private class ListField : QuasarFieldBase<IReadOnlyList<string>>
    {
    }

    // The same field, comparing the items, as a collection control should.
    private sealed class ContentListField : ListField
    {
        protected override bool ValuesEqual(IReadOnlyList<string> left, IReadOnlyList<string> right) =>
            left.SequenceEqual(right, StringComparer.Ordinal);
    }

    [Fact]
    public void ANewListWithTheSameItemsIsValidatedAgainByDefault()
    {
        var runs = 0;
        QuasarValidator<IReadOnlyList<string>> validator = (_, _) =>
        {
            runs++;
            return ValueTask.FromResult(QuasarValidationResult.Valid);
        };

        using var context = new BunitContext();
        using var cut = context.Render<ListField>(parameters => parameters
            .Add(p => p.Value, ["a"])
            .Add(p => p.Validation, validator));
        cut.WaitForAssertion(() => Assert.Equal(1, runs));

        cut.Render(parameters => parameters
            .Add(p => p.Value, ["a"])
            .Add(p => p.Validation, validator));

        // A different instance counts as a different value for a type that compares by reference.
        cut.WaitForAssertion(() => Assert.Equal(2, runs));
    }

    [Fact]
    public async Task ANewListWithTheSameItemsIsNotValidatedAgainWhenTheControlComparesContent()
    {
        var runs = 0;
        QuasarValidator<IReadOnlyList<string>> validator = (_, _) =>
        {
            runs++;
            return ValueTask.FromResult(QuasarValidationResult.Valid);
        };

        await using var context = new BunitContext();
        using var cut = context.Render<ContentListField>(parameters => parameters
            .Add(p => p.Value, ["a"])
            .Add(p => p.Validation, validator));
        await cut.WaitForAssertionAsync(() => Assert.Equal(1, runs));
        cut.Instance.CaptureBaseline();

        cut.Render(parameters => parameters
            .Add(p => p.Value, ["a"])
            .Add(p => p.Validation, validator));
        await cut.InvokeAsync(() => Task.CompletedTask);

        Assert.Equal(1, runs);
        Assert.False(cut.Instance.IsDirty);

        cut.Render(parameters => parameters
            .Add(p => p.Value, ["a", "b"])
            .Add(p => p.Validation, validator));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, runs));
        Assert.True(cut.Instance.IsDirty);
    }

    [Fact]
    public async Task StaleValidationResultIsDiscarded()
    {
        var slow = new TaskCompletionSource<QuasarValidationResult>();
        QuasarValidator<string> validator = (value, _) =>
            value == "slow"
                ? new ValueTask<QuasarValidationResult>(slow.Task)
                : ValueTask.FromResult<QuasarValidationResult>("Fast error.");

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Validation, validator));

        cut.Find("input").Change("slow");
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsValidating));

        cut.Find("input").Change("fast");
        cut.WaitForAssertion(() => Assert.Contains("Fast error.", cut.Markup, StringComparison.Ordinal));

        // The first run finishes after it was superseded and must not replace
        // the newer result. Its continuation is queued on the renderer by SetResult, so the empty call after it runs only
        // once the stale result has been handled; the check below then sees what the field did with it.
        slow.SetResult("Slow error.");
        await cut.InvokeAsync(() => Task.CompletedTask);

        Assert.Contains("Fast error.", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Slow error.", cut.Markup, StringComparison.Ordinal);
        Assert.False(cut.Instance.IsValidating);
    }

    [Fact]
    public async Task NewerValidationCancelsThePreviousToken()
    {
        var tokens = new QuasarSyncList<CancellationToken>();
        QuasarValidator<string> validator = (_, token) =>
        {
            tokens.Add(token);
            return new ValueTask<QuasarValidationResult>(PendingUntilCancelledAsync(token));
        };

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Validation, validator));

        // The first run is the field validating its starting value when it appears. Each change reaches the field through
        // the renderer, which may take a moment when the first change is still being handled, so each run is waited for.
        await cut.WaitForAssertionAsync(() => Assert.Single(tokens.Snapshot()));
        // The change event is not finished until its validation is, and that one never finishes by itself, so each change is
        // started and the run it causes is what is waited for.
        var first = cut.Find("input").ChangeAsync("one");
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, tokens.Count));
        var second = cut.Find("input").ChangeAsync("two");
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, tokens.Count));

        Assert.True(tokens[0].IsCancellationRequested);
        Assert.True(tokens[1].IsCancellationRequested);
        Assert.False(tokens[2].IsCancellationRequested);

        // The newer change cancelled the first one's validation, so the first change has finished. Disposing the context
        // disposes the field, which cancels the last validation and so finishes the second change too.
        await first.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await context.DisposeAsync();
        await second.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        Assert.True(tokens[2].IsCancellationRequested);
    }

    [Fact]
    public async Task DisposingCancelsARunningValidation()
    {
        var tokens = new QuasarSyncList<CancellationToken>();
        QuasarValidator<string> validator = (_, token) =>
        {
            tokens.Add(token);
            return new ValueTask<QuasarValidationResult>(PendingUntilCancelledAsync(token));
        };

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Validation, validator));

        // The first run checks the starting value, and the change starts a second one. The change event lasts as long as its
        // validation, so its task is kept.
        await cut.WaitForAssertionAsync(() => Assert.Single(tokens.Snapshot()));
        var change = cut.Find("input").ChangeAsync("x");
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, tokens.Count));
        var running = tokens[1];
        Assert.False(running.IsCancellationRequested);

        // Only disposal can cancel the running validation now. The renderer may hand the disposal to its own thread, so
        // the test waits for the cancel itself, with the shared upper bound, instead of polling a clock.
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = running.Register(() => cancelled.TrySetResult());
        await context.DisposeAsync();
        await cancelled.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System, CancellationToken.None);

        Assert.True(running.IsCancellationRequested);
        await change.WaitAsync(QuasarTestWait.Gate, TimeProvider.System, CancellationToken.None);
    }

    [Fact]
    public void FailingValidatorShowsAGenericMessage()
    {
        QuasarValidator<string> validator = (_, _) =>
            throw new InvalidOperationException("secret detail");

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Validation, validator));

        cut.Find("input").Change("x");

        cut.WaitForAssertion(() =>
        {
            var message = cut.Find(".quasar-input-error").TextContent;
            Assert.Contains("Validation failed", message, StringComparison.Ordinal);
            Assert.DoesNotContain("InvalidOperation", message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret detail", message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ValidatorThatThrowsItsOwnCancellationIsNotValid()
    {
        // A timeout inside the validator, for example from an HttpClient, is not a
        // newer validation superseding this one.
        QuasarValidator<string> validator = (_, _) =>
            throw new TaskCanceledException("The request timed out.");

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Validation, validator));

        cut.Find("input").Change("x");

        cut.WaitForAssertion(() =>
        {
            Assert.False(cut.Instance.IsValid);
            Assert.Contains("Validation failed", cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void EmptyRequiredFieldIsInvalidButShowsNothingUntilTouched()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Required, true));

        // Invalid from the first render, so a form can keep Save disabled...
        cut.WaitForAssertion(() => Assert.False(cut.Instance.IsValid));

        // ...but a new, empty field does not open as a red box.
        Assert.Empty(cut.FindAll(".quasar-input-error"));
        Assert.Empty(cut.FindAll(".is-invalid"));
        Assert.Null(cut.Find("input").GetAttribute("aria-invalid"));

        cut.Find("input").TriggerEvent("onblur", new FocusEventArgs());

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("This field is required.", cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal);
            Assert.NotEmpty(cut.FindAll(".is-invalid"));
            Assert.Equal("true", cut.Find("input").GetAttribute("aria-invalid"));
        });
    }

    [Fact]
    public void LoadedValueThatFailsValidationIsShownAtOnce()
    {
        QuasarValidator<string> validator = (value, _) => ValueTask.FromResult<QuasarValidationResult>(
            value == "bad" ? "That value is not allowed." : QuasarValidationResult.Valid);

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Value, "bad")
            .Add(p => p.Validation, validator));

        // Nobody has touched the field: a loaded bad value is red, with its reason.
        cut.WaitForAssertion(() =>
        {
            Assert.False(cut.Instance.IsValid);
            Assert.Contains("That value is not allowed.", cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal);
            Assert.NotEmpty(cut.FindAll(".is-invalid"));
            Assert.Equal("true", cut.Find("input").GetAttribute("aria-invalid"));
        });
    }

    [Fact]
    public void ValueChangedFromOutsideIsValidatedWithoutBeingTouched()
    {
        QuasarValidator<string> validator = (value, _) => ValueTask.FromResult<QuasarValidationResult>(
            value == "bad" ? "That value is not allowed." : QuasarValidationResult.Valid);

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Value, "fine")
            .Add(p => p.Validation, validator));

        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsValid));

        // The page loads other data into the field, for example after an asynchronous read.
        cut.Render(parameters => parameters
            .Add(p => p.Value, "bad")
            .Add(p => p.Validation, validator));

        cut.WaitForAssertion(() =>
        {
            Assert.False(cut.Instance.IsValid);
            Assert.Contains("That value is not allowed.", cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal);
        });

        cut.Render(parameters => parameters
            .Add(p => p.Value, "fine")
            .Add(p => p.Validation, validator));

        cut.WaitForAssertion(() =>
        {
            Assert.True(cut.Instance.IsValid);
            Assert.Empty(cut.FindAll(".quasar-input-error"));
        });
    }

    [Fact]
    public void DisabledRequiredEmptyFieldIsValidBecauseTheUserCannotFixIt()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Required, true)
            .Add(p => p.Disabled, true));

        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsValid));
        Assert.Empty(cut.FindAll(".quasar-input-error"));
        Assert.Empty(cut.FindAll(".is-invalid"));
    }

    [Fact]
    public async Task ValidatingADisabledFieldDoesNotMarkItInvalid()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Required, true)
            .Add(p => p.Disabled, true));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        Assert.True(cut.Instance.IsValid);
        Assert.Empty(cut.FindAll(".quasar-input-error"));
    }

    [Fact]
    public void DisablingAndEnablingAFieldUpdatesItsValidity()
    {
        using var context = new BunitContext();
        using var resetCall = context.JSInterop.SetupVoid("quasarUi.resetInputValue", _ => true).SetVoidResult();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Required, true));

        cut.WaitForAssertion(() => Assert.False(cut.Instance.IsValid));

        // The page switches the field off, for example when the feature it belongs to is turned off.
        cut.Render(parameters => parameters
            .Add(p => p.Required, true)
            .Add(p => p.Disabled, true));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsValid));

        cut.Render(parameters => parameters
            .Add(p => p.Required, true)
            .Add(p => p.Disabled, false));
        cut.WaitForAssertion(() => Assert.False(cut.Instance.IsValid));
    }

    [Fact]
    public void ChangingRequiredUpdatesValidityWithoutAnEdit()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Required, true));

        cut.WaitForAssertion(() => Assert.False(cut.Instance.IsValid));

        cut.Render(parameters => parameters.Add(p => p.Required, false));
        cut.WaitForAssertion(() => Assert.True(cut.Instance.IsValid));

        cut.Render(parameters => parameters.Add(p => p.Required, true));
        cut.WaitForAssertion(() => Assert.False(cut.Instance.IsValid));
    }

    [Fact]
    public async Task ValidationOfTheOldValueIsDroppedWhenTheUserStartsTyping()
    {
        var tokens = new QuasarSyncList<CancellationToken>();
        var slowLoadCheck = new TaskCompletionSource<QuasarValidationResult>();
        QuasarValidator<string> validator = (_, token) =>
        {
            tokens.Add(token);
            return tokens.Count == 1
                ? new ValueTask<QuasarValidationResult>(slowLoadCheck.Task)
                : ValueTask.FromResult(QuasarValidationResult.Valid);
        };

        // The Immediate pause runs on a fake clock, so no timer is left running in real time after the test ends.
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Value, "loaded")
            .Add(p => p.Immediate, true)
            .Add(p => p.Validation, validator));

        // The check of the loaded value is still running when the user starts typing. The input event may last through the
        // pause, so its task is kept, the clock is moved past the pause, and only then is the task awaited.
        await cut.WaitForAssertionAsync(() => Assert.Single(tokens.Snapshot()));
        var typing = cut.Find("input").InputAsync("typing");
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMinutes(1));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        Assert.True(tokens[0].IsCancellationRequested);
        Assert.False(cut.Instance.IsValidating);

        // The slow check of the old value finishes late. It no longer applies.
        slowLoadCheck.SetResult("The loaded value is not allowed.");
        await cut.InvokeAsync(() => Task.CompletedTask);

        Assert.DoesNotContain("The loaded value is not allowed.", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void FirstBlurValidatesAnUntouchedRequiredField()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Required, true));

        cut.Find("input").TriggerEvent("onblur", new FocusEventArgs());

        cut.WaitForAssertion(() =>
            Assert.Contains("This field is required.", cut.Markup, StringComparison.Ordinal));
    }

    [Fact]
    public void ErrorsAndHintAreLinkedWithAriaDescribedBy()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Hint, "A hint.")
            .Add(p => p.Required, true));

        cut.Find("input").TriggerEvent("onblur", new FocusEventArgs());

        cut.WaitForAssertion(() =>
        {
            var input = cut.Find("input");
            var describedBy = input.GetAttribute("aria-describedby")!.Split(' ');
            Assert.Equal(2, describedBy.Length);
            Assert.Equal(cut.Find(".quasar-input-hint").Id, describedBy[0]);
            Assert.Equal(cut.Find(".quasar-input-error").Id, describedBy[1]);
            Assert.Equal("true", input.GetAttribute("aria-invalid"));
        });
    }

    /// <summary>A validation that never finishes by itself and ends when its token is cancelled. It uses no timer or clock.</summary>
    private static async Task<QuasarValidationResult> PendingUntilCancelledAsync(CancellationToken token)
    {
        var pending = new TaskCompletionSource<QuasarValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.Register(() => pending.TrySetCanceled(token));
        return await pending.Task;
    }
}
