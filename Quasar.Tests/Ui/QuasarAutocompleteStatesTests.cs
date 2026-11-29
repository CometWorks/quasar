using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarAutocompleteStatesTests
{
    private static readonly string[] Commands = ["/save", "/say hello", "/stop", "/status"];

    private static Task<IEnumerable<string>> Search(string text, CancellationToken token) =>
        Task.FromResult(Commands.Where(c => c.StartsWith(text, StringComparison.Ordinal)));

    private static IRenderedComponent<QuasarAutocomplete> Render(
        BunitContext context,
        Action<ComponentParameterCollectionBuilder<QuasarAutocomplete>>? extra = null,
        Func<string, CancellationToken, Task<IEnumerable<string>>>? search = null,
        int debounce = 0)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context.Render<QuasarAutocomplete>(parameters =>
        {
            parameters
                .Add(p => p.Id, "chat")
                .Add(p => p.Label, "Command")
                .Add(p => p.DebounceMilliseconds, debounce)
                .Add(p => p.SearchAsync, search ?? Search);
            extra?.Invoke(parameters);
        });
    }

    [Fact]
    public async Task AFinishedSearchWithNothingShowsTheNoResultsRowAndOpensTheList()
    {
        await using var context = new BunitContext();
        using var cut = Render(context);

        await cut.Find("input").InputAsync("/zzz");

        await cut.WaitForAssertionAsync(() =>
        {
            var row = cut.Find("li.quasar-autocomplete-status.is-empty");
            Assert.Equal("No results", row.TextContent.Trim());
            Assert.Equal("presentation", row.GetAttribute("role"));
            Assert.Equal("true", cut.Find("input").GetAttribute("aria-expanded"));
        });
        Assert.Empty(cut.FindAll("li[role=option]"));
        Assert.Equal("No results", cut.Find("div[role=status]").TextContent.Trim());
    }

    [Fact]
    public async Task EmptyTextCanBeTranslatedOrLeftOutToHideTheRow()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.EmptyText, "Keine Treffer"));

        await cut.Find("input").InputAsync("/zzz");
        await cut.WaitForAssertionAsync(() => Assert.Equal("Keine Treffer", cut.Find("li.is-empty").TextContent.Trim()));

        // The search has to have run and finished before "no row" and "closed" mean anything.
        var searches = 0;
        using var quiet = Render(context, p => p.Add(x => x.EmptyText, string.Empty), async (text, token) =>
        {
            Interlocked.Increment(ref searches);
            return await Search(text, token);
        });
        // With no search pause the input event returns once the search has finished and its result is applied.
        await quiet.Find("input").InputAsync("/zzz");
        Assert.Equal(1, Volatile.Read(ref searches));

        Assert.Empty(quiet.FindAll("li.is-empty"));
        Assert.Equal("false", quiet.Find("input").GetAttribute("aria-expanded"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStatusRowAloneDoesNotClaimTheArrowKeysOrEscapeFromTheScript(bool multiline)
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.Multiline, multiline));
        var field = multiline ? "textarea" : "input";

        await cut.Find(field).InputAsync("/zzz");

        // The "No results" row is shown, but it is not a list to move through: the script must leave the caret keys alone.
        // The popup is open though, so Escape closes it first and does not reach the dialog around the field.
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("li.is-empty")));
        Assert.Equal("false", cut.Find(field).GetAttribute("data-quasar-expanded"));
        Assert.Equal("true", cut.Find(field).GetAttribute("data-quasar-open"));

        await cut.Find(field).InputAsync("/sa");
        await cut.WaitForAssertionAsync(() => Assert.Equal("true", cut.Find(field).GetAttribute("data-quasar-expanded")));
        Assert.Equal("true", cut.Find(field).GetAttribute("data-quasar-open"));

        await cut.Find(field).KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.Equal("false", cut.Find(field).GetAttribute("data-quasar-open"));
    }

    [Fact]
    public async Task EmptyContentReplacesTheEmptyText()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.EmptyContent, (RenderFragment)(b => b.AddMarkupContent(0, "<b>Nothing here</b>"))));

        await cut.Find("input").InputAsync("/zzz");

        await cut.WaitForAssertionAsync(() => Assert.Equal("Nothing here", cut.Find("li.is-empty b").TextContent));
        Assert.DoesNotContain("No results", cut.Find("li.is-empty").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASearchWithMoreThanMaxItemsShowsTheMoreRowAndKeepsMaxItemsOptions()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.MaxItems, 2));

        await cut.Find("input").InputAsync("/s");

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(2, cut.FindAll("li[role=option]").Count);
            Assert.Equal("More results, keep typing", cut.Find("li.is-more").TextContent.Trim());
        });
    }

    [Fact]
    public async Task NoMoreRowAppearsWhenTheResultsFit()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.MaxItems, 4));

        await cut.Find("input").InputAsync("/s");

        await cut.WaitForAssertionAsync(() => Assert.Equal(4, cut.FindAll("li[role=option]").Count));
        Assert.Empty(cut.FindAll("li.is-more"));
    }

    [Fact]
    public async Task ASearchThatTimesOutInsideItselfEndsAsFailedAndNotStuckSearching()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, search: (_, _) => throw new TaskCanceledException("The request timed out."));

        await cut.Find("input").InputAsync("/sa");

        await cut.WaitForAssertionAsync(() => Assert.Equal("The search failed", cut.Find("li.is-failed").TextContent.Trim()));
        Assert.Empty(cut.FindAll("li.is-searching"));
        Assert.Null(cut.Find("ul[role=listbox]").GetAttribute("aria-busy"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task AMaxItemsBelowOneCountsAsOneAndNeverShowsNoResultsWithMoreResults(int maxItems)
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.MaxItems, maxItems));

        await cut.Find("input").InputAsync("/sa");

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("li[role=option]")));
        Assert.Empty(cut.FindAll("li.is-empty"));
        Assert.Single(cut.FindAll("li.is-more"));
    }

    [Fact]
    public async Task TheSameCountIsAnnouncedAgainAfterTheListWasDismissed()
    {
        await using var context = new BunitContext();
        using var cut = Render(context);

        await cut.Find("input").InputAsync("/sa");
        await cut.WaitForAssertionAsync(() => Assert.Equal("Suggestions: 2", cut.Find("div[role=status]").TextContent.Trim()));

        // Dismissing clears the live region, so a second search with the same count is a change a screen reader speaks.
        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.Equal(string.Empty, cut.Find("div[role=status]").TextContent.Trim());

        await cut.Find("input").InputAsync("/sa");
        await cut.WaitForAssertionAsync(() => Assert.Equal("Suggestions: 2", cut.Find("div[role=status]").TextContent.Trim()));
    }

    [Fact]
    public async Task AnEmptyResultWithOnlyEmptyContentIsStillAnnounced()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.EmptyText, string.Empty)
            .Add(x => x.EmptyContent, (RenderFragment)(b => b.AddContent(0, "Nothing here"))));

        await cut.Find("input").InputAsync("/zzz");

        await cut.WaitForAssertionAsync(() => Assert.Equal("Suggestions: 0", cut.Find("div[role=status]").TextContent.Trim()));
    }

    [Fact]
    public void TheListIsNamedByTheLabelOrByTheTranslatedFallback()
    {
        using var context = new BunitContext();
        using var named = Render(context);
        Assert.Equal("Command", named.Find("ul[role=listbox]").GetAttribute("aria-label"));

        using var unnamed = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.Label, " ")
            .Add(x => x.SuggestionsLabel, "Vorschlaege")
            .Add(x => x.SearchAsync, Search));
        Assert.Equal("Vorschlaege", unnamed.Find("ul[role=listbox]").GetAttribute("aria-label"));

        using var fallback = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.Label, string.Empty)
            .Add(x => x.SearchAsync, Search));
        Assert.Equal("Suggestions", fallback.Find("ul[role=listbox]").GetAttribute("aria-label"));
    }

    [Fact]
    public async Task TheSuggestionsAreAnnouncedWithTheirCount()
    {
        await using var context = new BunitContext();
        using var cut = Render(context);

        await cut.Find("input").InputAsync("/sa");

        await cut.WaitForAssertionAsync(() => Assert.Equal("Suggestions: 2", cut.Find("div[role=status]").TextContent.Trim()));
    }

    [Fact]
    public async Task ASlowSearchShowsTheSearchingRowAndMarksTheListBusy()
    {
        var release = new TaskCompletionSource<IEnumerable<string>>();
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.SearchingDelay, 0), (text, token) => release.Task.WaitAsync(token));

        // The handler runs as long as the search does, so the test goes on without waiting for it.
        var typing = cut.Find("input").InputAsync("/s");

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal("Searching...", cut.Find("li.is-searching").TextContent.Trim());
            Assert.Equal("true", cut.Find("ul[role=listbox]").GetAttribute("aria-busy"));
        });

        release.SetResult(Commands);
        await typing;
        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Empty(cut.FindAll("li.is-searching"));
            Assert.Equal(4, cut.FindAll("li[role=option]").Count);
            Assert.Null(cut.Find("ul[role=listbox]").GetAttribute("aria-busy"));
        });
    }

    [Fact]
    public async Task ASearchThatFinishesAfterTheFieldWasRemovedDoesNothingAndDoesNotThrow()
    {
        var release = new TaskCompletionSource<IEnumerable<string>>();
        var started = new TaskCompletionSource();
        var reads = 0;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.SearchingDelay, -1), async (text, token) =>
        {
            started.TrySetResult();
            var found = await release.Task.WaitAsync(QuasarTestWait.Gate, CancellationToken.None);

            // The field reads the suggestions only when it uses them, so a read means the late result was applied.
            return CountedRead(found, () => Interlocked.Increment(ref reads));
        });

        var typing = cut.Find("input").InputAsync("/s");
        await started.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        await context.Renderer.DisposeComponents();
        release.SetResult(Commands);

        // The handler ends without an exception, and the result that arrived for the removed field is never read.
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        Assert.True(typing.IsCompletedSuccessfully);
        Assert.Equal(0, Volatile.Read(ref reads));
    }

    // The positive control of the test above: the same search on a field that stays mounted does read the suggestions, so the
    // zero in that test means the late result was dropped and not that the counter never counts.
    [Fact]
    public async Task ASearchThatFinishesOnAMountedFieldReadsItsResult()
    {
        var release = new TaskCompletionSource<IEnumerable<string>>();
        var started = new TaskCompletionSource();
        var reads = 0;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.SearchingDelay, -1), async (text, token) =>
        {
            started.TrySetResult();
            var found = await release.Task.WaitAsync(QuasarTestWait.Gate, CancellationToken.None);
            return CountedRead(found, () => Interlocked.Increment(ref reads));
        });

        var typing = cut.Find("input").InputAsync("/s");
        await started.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        release.SetResult(Commands);
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        Assert.True(Volatile.Read(ref reads) > 0);
    }

    // Runs onRead when the caller starts to read the items, not when the sequence is handed over.
    private static IEnumerable<string> CountedRead(IEnumerable<string> items, Action onRead)
    {
        onRead();
        foreach (var item in items)
            yield return item;
    }

    [Fact]
    public async Task AFastSearchNeverShowsTheSearchingRow()
    {
        // The searching row's delay runs on a fake clock, moved past it once the fast search has finished.
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = Render(context, p => p.Add(x => x.SearchingDelay, 400));

        await cut.Find("input").InputAsync("/sa");
        Assert.Equal(2, cut.FindAll("li[role=option]").Count);
        time.Advance(TimeSpan.FromMilliseconds(500));
        await QuasarFieldClock.SettleAsync(cut);

        Assert.Empty(cut.FindAll("li.is-searching"));
    }

    [Fact]
    public async Task ANegativeSearchingDelayNeverShowsTheSearchingRow()
    {
        var release = new TaskCompletionSource<IEnumerable<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = Render(context, p => p.Add(x => x.SearchingDelay, -1), (text, token) => release.Task.WaitAsync(token));

        // The search is still running while far more than any delay passes on the fake clock.
        var typing = cut.Find("input").InputAsync("/s");
        time.Advance(TimeSpan.FromSeconds(10));
        await QuasarFieldClock.SettleAsync(cut);

        Assert.Empty(cut.FindAll("li.is-searching"));
        release.SetResult(Commands);
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
    }

    [Fact]
    public async Task AFailingSearchShowsTheFailedRowAndDoesNotThrow()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, search: (text, token) => throw new InvalidOperationException("backend down"));

        await cut.Find("input").InputAsync("/s");

        await cut.WaitForAssertionAsync(() => Assert.Equal("The search failed", cut.Find("li.is-failed").TextContent.Trim()));
        Assert.Equal("/s", cut.Find("input").GetAttribute("value"));
        Assert.Empty(cut.FindAll("li[role=option]"));
    }

    [Fact]
    public async Task OpenOnFocusSearchesWithTheCurrentTextWhenTheFieldGetsFocus()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.OpenOnFocus, true)
            .Add(x => x.MinCharacters, 0)
            .Add(x => x.Value, "/st"));

        Assert.Empty(cut.FindAll("li[role=option]"));
        await cut.Find("input").TriggerEventAsync("onfocus", new FocusEventArgs());

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(2, cut.FindAll("li[role=option]").Count);
            Assert.Equal("true", cut.Find("input").GetAttribute("aria-expanded"));
        });
    }

    [Fact]
    public async Task WithoutOpenOnFocusFocusDoesNotSearch()
    {
        var searches = 0;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.MinCharacters, 0), async (text, token) => { Interlocked.Increment(ref searches); return await Search(text, token); });

        await cut.Find("input").TriggerEventAsync("onfocus", new FocusEventArgs());
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(0, Volatile.Read(ref searches));

        // The control: typing in the same field does search, so the search function is wired.
        await cut.Find("input").InputAsync("/s");
        await cut.WaitForAssertionAsync(() => Assert.True(Volatile.Read(ref searches) > 0));
    }

    [Fact]
    public async Task ABurstOfKeystrokesMakesOneSearch()
    {
        var searches = 0;
        string? searchedFor = null;

        // The pause runs on a fake clock, so the three keystrokes fall inside one pause however slow the machine is.
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = Render(context, search: async (text, token) =>
        {
            Interlocked.Increment(ref searches);
            searchedFor = text;
            return await Search(text, token);
        }, debounce: 750);

        // Each handler lasts through the pause, so the three keystrokes are sent before any of them is awaited.
        var burst = Task.WhenAll(
            cut.Find("input").InputAsync("/"),
            cut.Find("input").InputAsync("/s"),
            cut.Find("input").InputAsync("/sa"));
        await QuasarFieldClock.SettleAsync(cut);

        // Just short of the pause after the last keystroke: nothing has searched yet.
        time.Advance(TimeSpan.FromMilliseconds(749));
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Equal(0, Volatile.Read(ref searches));

        time.Advance(TimeSpan.FromMilliseconds(1));
        await burst.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        Assert.Equal(2, cut.FindAll("li[role=option]").Count);
        Assert.Equal(1, Volatile.Read(ref searches));
        Assert.Equal("/sa", searchedFor);
    }

    [Fact]
    public async Task ASlowOlderSearchNeverOverwritesANewerOne()
    {
        var slow = new TaskCompletionSource<IEnumerable<string>>();
        await using var context = new BunitContext();
        using var cut = Render(context, search: (text, token) => text == "/s" ? slow.Task : Search(text, token));

        var older = cut.Find("input").InputAsync("/s");
        await cut.Find("input").InputAsync("/sa");
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));

        // The older input event returns only after its stale result has been dropped.
        slow.SetResult(Commands);
        await older.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        Assert.Equal(2, cut.FindAll("li[role=option]").Count);
    }

    [Fact]
    public async Task AnInterruptedSearchDoesNotLeaveTheSearchingRowToComeBack()
    {
        var release = new TaskCompletionSource<IEnumerable<string>>();
        var calls = 0;
        await using var context = new BunitContext();
        using var cut = Render(
            context,
            p => p.Add(x => x.SearchingDelay, 0),
            (text, token) => Interlocked.Increment(ref calls) == 1 ? Search(text, token) : release.Task.WaitAsync(token));

        await cut.Find("input").InputAsync("/sa");
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));
        var typing = cut.Find("input").InputAsync("/sav");
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("li.is-searching")));

        // Focus leaves while the second search runs, and the suggestions that are still held are asked for again.
        await cut.Find("input").TriggerEventAsync("onblur", new FocusEventArgs());
        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        Assert.Equal("true", cut.Find("input").GetAttribute("aria-expanded"));
        Assert.Equal(2, cut.FindAll("li[role=option]").Count);
        Assert.Empty(cut.FindAll("li.is-searching"));
        Assert.Null(cut.Find("ul[role=listbox]").GetAttribute("aria-busy"));
        release.SetResult(Commands);
        await typing;
    }

    [Theory]
    [InlineData("Escape")]
    [InlineData("Tab")]
    public async Task DismissingWhileASearchRunsKeepsTheListClosedWhenItFinishes(string key)
    {
        var release = new TaskCompletionSource<IEnumerable<string>>();
        await using var context = new BunitContext();

        // This search ignores its token, so only the component can stop its answer from opening the list.
        using var cut = Render(context, p => p.Add(x => x.SearchingDelay, 0), async (text, token) => await release.Task.WaitAsync(QuasarTestWait.Gate, CancellationToken.None));

        var typing = cut.Find("input").InputAsync("/s");
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("li.is-searching")));

        // The input event returns only after the answer that arrived late has been dropped.
        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = key });
        release.SetResult(Commands);
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        Assert.Equal("false", cut.Find("input").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll("li[role=option]"));
        Assert.Empty(cut.FindAll("li.is-searching"));
    }

    [Fact]
    public async Task AFailedSearchLeavesNoActiveRowForTheScreenReaderToPointAt()
    {
        var calls = 0;
        await using var context = new BunitContext();
        using var cut = Render(
            context,
            search: (text, token) => Interlocked.Increment(ref calls) == 1
                ? Search(text, token)
                : throw new InvalidOperationException("backend down"));

        await cut.Find("input").InputAsync("/sa");
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));
        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.NotNull(cut.Find("input").GetAttribute("aria-activedescendant"));

        await cut.Find("input").InputAsync("/sax");

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("li.is-failed")));
        Assert.Empty(cut.FindAll("li[role=option]"));
        Assert.Null(cut.Find("input").GetAttribute("aria-activedescendant"));
        Assert.Null(cut.Find("input").GetAttribute("data-quasar-active"));
    }

    [Fact]
    public async Task ItemDisabledIsAskedOncePerResultSetNotOnEveryRender()
    {
        var asked = 0;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.ItemDisabled, item => { Interlocked.Increment(ref asked); return item == "/save"; }));

        await cut.Find("input").InputAsync("/sa");
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));
        var afterResults = asked;

        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        Assert.Equal(2, afterResults);
        Assert.Equal(afterResults, asked);
        Assert.Equal("true", cut.FindAll("li[role=option]")[0].GetAttribute("aria-disabled"));
    }

    [Fact]
    public async Task HeaderAndFooterContentShowAsNonSelectableRowsWhileTheListIsOpen()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.HeaderContent, (RenderFragment)(b => b.AddContent(0, "Recent")))
            .Add(x => x.FooterContent, (RenderFragment)(b => b.AddContent(0, "Press Enter"))));

        Assert.Empty(cut.FindAll("li.quasar-autocomplete-header"));
        await cut.Find("input").InputAsync("/sa");

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal("Recent", cut.Find("li.quasar-autocomplete-header").TextContent.Trim());
            Assert.Equal("Press Enter", cut.Find("li.quasar-autocomplete-footer").TextContent.Trim());
            Assert.Equal(2, cut.FindAll("li[role=option]").Count);
        });
    }

    [Fact]
    public async Task ABadResultsFormatDoesNotThrow()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.ResultsText, "{0 broken"));

        await cut.Find("input").InputAsync("/sa");

        await cut.WaitForAssertionAsync(() => Assert.Equal("{0 broken", cut.Find("div[role=status]").TextContent.Trim()));
    }
}
