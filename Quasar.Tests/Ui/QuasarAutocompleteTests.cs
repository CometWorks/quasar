using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarAutocompleteTests
{
    private static readonly string[] StringsSaveSayhello = ["/save", "/say hello"];

    private static readonly string[] Commands = ["/save", "/say hello", "/stop", "/status"];

    private static Task<IEnumerable<string>> Search(string text, CancellationToken token) =>
        Task.FromResult(Commands.Where(c => c.StartsWith(text, StringComparison.Ordinal)));

    // The field's commit pause and the searching row wait on a fake clock that these tests never move, so typed text is
    // committed only by a pick or a blur, never by the real clock racing an assertion.
    private static IRenderedComponent<QuasarAutocomplete> Render(
        BunitContext context,
        Action<ComponentParameterCollectionBuilder<QuasarAutocomplete>>? extra = null)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        return context.Render<QuasarAutocomplete>(parameters =>
        {
            parameters
                .Add(p => p.Id, "chat")
                .Add(p => p.Label, "Command")
                .Add(p => p.SearchAsync, Search)
                .Add(p => p.DebounceMilliseconds, 0);
            extra?.Invoke(parameters);
        });
    }

    [Fact]
    public void InputIsAComboboxLinkedToItsListbox()
    {
        using var context = new BunitContext();
        using var cut = Render(context);

        var input = cut.Find("input");
        Assert.Equal("combobox", input.GetAttribute("role"));
        Assert.Equal("list", input.GetAttribute("aria-autocomplete"));
        Assert.Equal("false", input.GetAttribute("aria-expanded"));
        var list = cut.Find("ul[role=listbox]");
        Assert.Equal(list.Id, input.GetAttribute("aria-controls"));
        Assert.Equal("manual", list.GetAttribute("popover"));
        Assert.Equal("chat", cut.Find("label").GetAttribute("for"));
    }

    [Fact]
    public void TypingShowsMatchingSuggestionsAndOpensTheList()
    {
        using var context = new BunitContext();
        using var cut = Render(context);

        cut.Find("input").Input("/sa");

        cut.WaitForAssertion(() =>
        {
            var options = cut.FindAll("li[role=option]");
            Assert.Equal(StringsSaveSayhello, options.Select(o => o.TextContent).ToArray(), StringComparer.Ordinal);
            Assert.Equal("true", cut.Find("input").GetAttribute("aria-expanded"));
        });
        Assert.Contains(context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.syncListbox" && Equals(call.Arguments[1], true));
    }

    [Fact]
    public async Task NothingIsSuggestedBelowTheMinimumLength()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.MinCharacters, 3));

        await cut.Find("input").InputAsync("/s");
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Empty(cut.FindAll("li[role=option]"));
        Assert.Equal("false", cut.Find("input").GetAttribute("aria-expanded"));

        // The control: the same field, with the same drain, does search once the text reaches the minimum length.
        await cut.Find("input").InputAsync("/sa");
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));
    }

    [Fact]
    public void MaxItemsLimitsTheList()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.MaxItems, 2));

        cut.Find("input").Input("/s");

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));
    }

    [Fact]
    public void ArrowKeysMoveTheActiveOptionAndSkipDisabledRows()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.ItemDisabled, item => item == "/say hello"));

        cut.Find("input").Input("/sa");
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));

        cut.Find("input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });
        var input = cut.Find("input");
        var first = cut.FindAll("li[role=option]")[0];
        Assert.Equal("true", first.GetAttribute("aria-selected"));
        Assert.Equal(first.Id, input.GetAttribute("aria-activedescendant"));

        // The next row is disabled, so the arrow wraps back to the first.
        cut.Find("input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal("true", cut.FindAll("li[role=option]")[0].GetAttribute("aria-selected"));
        Assert.Equal("true", cut.FindAll("li[role=option]")[1].GetAttribute("aria-disabled"));
    }

    [Fact]
    public void EnterSelectsTheActiveOption()
    {
        string? committed = null;
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        cut.Find("input").Input("/st");
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));
        cut.Find("input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });
        cut.Find("input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });
        cut.Find("input").KeyDown(new KeyboardEventArgs { Key = "Enter" });

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("/status", committed);
            Assert.Equal("false", cut.Find("input").GetAttribute("aria-expanded"));
        });
    }

    [Fact]
    public void ClickingAnOptionSelectsIt()
    {
        string? committed = null;
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        cut.Find("input").Input("/sa");
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));
        cut.FindAll("li[role=option]")[1].Click();

        cut.WaitForAssertion(() => Assert.Equal("/say hello", committed));
    }

    [Fact]
    public async Task ClickingADisabledOptionDoesNothing()
    {
        string? committed = null;
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.ItemDisabled, item => item == "/save")
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        await cut.Find("input").InputAsync("/sa");
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));
        await cut.FindAll("li[role=option]")[0].ClickAsync();
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Null(committed);

        // The control: the other row of the same list is committed by the same click.
        await cut.FindAll("li[role=option]")[1].ClickAsync();
        await cut.WaitForAssertionAsync(() => Assert.Equal("/say hello", committed));
    }

    [Fact]
    public void EscapeClosesTheListWithoutChangingTheText()
    {
        using var context = new BunitContext();
        using var cut = Render(context);

        cut.Find("input").Input("/sa");
        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("input").GetAttribute("aria-expanded")));
        cut.Find("input").KeyDown(new KeyboardEventArgs { Key = "Escape" });

        Assert.Equal("false", cut.Find("input").GetAttribute("aria-expanded"));
        Assert.Equal("/sa", cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public void FreeTextIsKeptWhenNothingIsPicked()
    {
        string? committed = null;
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, value => committed = value)));

        cut.Find("input").Input("/custom");
        cut.Find("input").TriggerEvent("onblur", new FocusEventArgs());

        cut.WaitForAssertion(() => Assert.Equal("/custom", committed));
    }

    [Fact]
    public void MultilineRendersATextareaCombobox()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.Multiline, true)
            .Add(x => x.Lines, 2));

        var area = cut.Find("textarea");
        // A textarea may not take the combobox role; the script finds it by attribute.
        Assert.Null(area.GetAttribute("role"));
        Assert.True(area.HasAttribute("data-quasar-combobox"));
        Assert.Equal("2", area.GetAttribute("rows"));
        Assert.Empty(cut.FindAll("input"));
    }

    [Fact]
    public async Task ASearchThatFinishesAfterFocusLeftDoesNotReopenTheList()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IEnumerable<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var context = QuasarFieldClock.Context(out _);

        // No search pause, so the search is running when focus leaves, and the search ignores its token, so its result
        // really arrives after the blur: the component itself must drop it.
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.SearchAsync, async (text, token) =>
            {
                started.TrySetResult();
                return await release.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System, CancellationToken.None);
            }));

        // Typing returns only when the search does, so the task is kept and the search is released from here.
        var typing = cut.Find("input").InputAsync("/s");
        await started.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await cut.Find("input").TriggerEventAsync("onblur", new FocusEventArgs());
        release.SetResult(Commands);
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        Assert.Equal("false", cut.Find("input").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll("li[role=option]"));
    }

    [Fact]
    public async Task AFailingSearchShowsNoSuggestionsAndDoesNotThrow()
    {
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.SearchAsync, (text, token) => throw new InvalidOperationException("backend down")));

        // No search pause on the fake clock, so the failed search has finished when the input event returns.
        await cut.Find("input").InputAsync("/s");

        // The failure is shown as a status row, not as a suggestion; the typed text stays.
        Assert.NotEmpty(cut.FindAll("li.is-failed"));
        Assert.Empty(cut.FindAll("li[role=option]"));
        Assert.Equal("/s", cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public async Task ANullSearchResultShowsNothing()
    {
        await using var context = QuasarFieldClock.Context(out _);

        // No search pause, so the search has finished when the input event returns.
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.SearchAsync, (text, token) => Task.FromResult<IEnumerable<string>>(null!)));

        await cut.Find("input").InputAsync("/s");

        // A finished search with nothing to show: the no-results row, and no option.
        Assert.Empty(cut.FindAll("li[role=option]"));
        Assert.NotEmpty(cut.FindAll("li.is-empty"));
    }

    [Fact]
    public void SuggestionsForTextThatIsGoneDoNotComeBackWithTheArrowKeys()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.MinCharacters, 2));

        cut.Find("input").Input("/s");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("li[role=option]")));
        cut.Find("input").Input("/");

        cut.Find("input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });

        Assert.Equal("false", cut.Find("input").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll("li[role=option]"));
    }

    [Fact]
    public void AFieldThatBecameReadOnlyDoesNotSelectWithTheKeyboard()
    {
        string? committed = null;
        var callback = EventCallback.Factory.Create<string>(this, value => committed = value);

        // On a fake clock the typed text is never committed by the pause, so only a pick could commit.
        using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.SearchAsync, Search).Add(x => x.ValueChanged, callback));
        cut.Find("input").Input("/s");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("li[role=option]")));
        cut.Find("input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });

        cut.Render(p => p
            .Add(x => x.SearchAsync, Search).Add(x => x.ValueChanged, callback).Add(x => x.ReadOnly, true));
        cut.Find("input").KeyDown(new KeyboardEventArgs { Key = "Enter" });

        Assert.Null(committed);
    }

    [Fact]
    public async Task ReadOnlyFieldNeverSearches()
    {
        var searches = 0;
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarAutocomplete>(parameters => parameters
            .Add(p => p.ReadOnly, true)
            .Add(p => p.SearchAsync, async (text, token) => { Interlocked.Increment(ref searches); return await Search(text, token); }));

        // If the read-only guard ever failed, the handler would wait out the default 150 ms search pause on the fake clock, so
        // the task is kept, the clock is moved past the pause (and any searching row), and only then is the task awaited.
        var typing = cut.Find("input").InputAsync("/sa");
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromSeconds(10));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await QuasarFieldClock.SettleAsync(cut);

        Assert.Equal(0, Volatile.Read(ref searches));
        Assert.Empty(cut.FindAll("li[role=option]"));
    }
}
