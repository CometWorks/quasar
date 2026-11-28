using Microsoft.Extensions.Time.Testing;
using Quasar.Client.Ui.Toasts;
using Quasar.Ui;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarToastServiceTests
{
    [Fact]
    public void AddRemoveAndClearUpdateSnapshot()
    {
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        var id = service.Add("Hello", QuasarSeverity.Success);

        var toast = Assert.Single(service.Snapshot);
        Assert.Equal(id, toast.Id);
        Assert.Equal("Hello", toast.Message);
        Assert.Equal(QuasarSeverity.Success, toast.Severity);

        Assert.True(service.Remove(id));
        Assert.Empty(service.Snapshot);
        Assert.False(service.Remove(id));
    }

    [Fact]
    public void ClearRemovesEveryToast()
    {
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        service.Add("One");
        service.Add("Two");

        service.Clear();

        Assert.Empty(service.Snapshot);
    }

    [Fact]
    public void VisibleToastsAreCappedToTheOldestRemoved()
    {
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions { MaxVisibleToasts = 2 });
        service.Add("One");
        service.Add("Two");
        service.Add("Three");

        Assert.Equal(["Two", "Three"], service.Snapshot.Select(toast => toast.Message), StringComparer.Ordinal);
    }

    [Fact]
    public void RepeatedToastIsShownOnceWhenDuplicatesArePrevented()
    {
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions { PreventDuplicates = true });
        var first = service.Add("Saved", QuasarSeverity.Success);
        var again = service.Add("Saved", QuasarSeverity.Success);
        service.Add("Saved", QuasarSeverity.Error);

        Assert.Equal(first, again);
        Assert.Equal(2, service.Snapshot.Count);
    }

    [Fact]
    public void RepeatedToastsStackByDefaultAndActionToastsAreNeverMerged()
    {
        using var plain = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        plain.Add("Saved");
        plain.Add("Saved");
        Assert.Equal(2, plain.Snapshot.Count);

        using var merging = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions { PreventDuplicates = true });
        merging.Add("Undo?", configure: options => options.OnAction = () => Task.CompletedTask);
        merging.Add("Undo?", configure: options => options.OnAction = () => Task.CompletedTask);
        Assert.Equal(2, merging.Snapshot.Count);
    }

    [Fact]
    public async Task ARepeatedToastStartsItsTimeAgain()
    {
        var time = new FakeTimeProvider();
        using var service = new QuasarToastService(time, new QuasarToastHostOptions { PreventDuplicates = true });
        var id = service.Add("Saved", configure: options => options.Duration = TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromSeconds(4));
        service.Add("Saved", configure: options => options.Duration = TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromSeconds(4));

        // Pausing reads the toast's timer at once, with no continuation to wait for: a timer that was not started again at
        // 4 s is past due at 8 s, and Pause removes the toast straight away. A timer started again has 1 s left.
        service.Pause(id);
        Assert.Single(service.Snapshot);

        // The timer started again at 4 s ends at 9 s, and the toast goes then.
        service.Resume(id);
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => service.Snapshot.Count == 0);
        Assert.Empty(service.Snapshot);
    }

    [Fact]
    public async Task TimerRemovesToastUnlessInteractionIsRequired()
    {
        var time = new FakeTimeProvider();
        using var service = new QuasarToastService(time, new QuasarToastHostOptions());
        service.Add("Timed", QuasarSeverity.Info, options => options.Duration = TimeSpan.FromSeconds(5));
        service.Add("Sticky", QuasarSeverity.Warning, options => options.RequireInteraction = true);

        time.Advance(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !service.Snapshot.Any(toast => toast.Message == "Timed"));

        Assert.DoesNotContain(service.Snapshot, toast => toast.Message == "Timed");
        Assert.Contains(service.Snapshot, toast => toast.Message == "Sticky");
    }

    [Fact]
    public async Task PauseAndResumeKeepTheRemainingTime()
    {
        var time = new FakeTimeProvider();
        using var service = new QuasarToastService(time, new QuasarToastHostOptions());
        var id = service.Add("Paused", QuasarSeverity.Normal, options => options.Duration = TimeSpan.FromSeconds(10));

        // Paused after 4 of its 10 seconds, so 6 are left. A timer that started again from the full time would need 10.
        time.Advance(TimeSpan.FromSeconds(4));
        service.Pause(id);
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Single(service.Snapshot);

        // Fake time: no timer can end before its due time, so the toast is certainly still there 5 s after the resume.
        service.Resume(id);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Single(service.Snapshot);

        // It goes at 6 s, which only a timer that kept the remaining time does.
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => service.Snapshot.Count == 0);
        Assert.Empty(service.Snapshot);
    }

    [Fact]
    public async Task RepeatedResumeThenPauseKeepsToastVisible()
    {
        var time = new FakeTimeProvider();
        using var service = new QuasarToastService(time, new QuasarToastHostOptions());
        var id = service.Add("Paused", QuasarSeverity.Normal, options => options.Duration = TimeSpan.FromSeconds(10));

        service.Pause(id);
        service.Resume(id);
        service.Resume(id);
        service.Pause(id);

        // A second timer left running by the repeated resume would end at 10 s. Instead of a real-time wait to see whether
        // it removes the toast, the toast is used afterwards: it must still be there, keep its whole 10 s when resumed,
        // and go only when those have passed (fake time: nothing ends before its due time).
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Single(service.Snapshot);

        service.Resume(id);
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.Single(service.Snapshot);

        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => service.Snapshot.Count == 0);
    }

    [Fact]
    public void CapturedOptionsCannotChangeAnOpenToast()
    {
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        QuasarToastOptions? captured = null;
        service.Add("Snapshot", QuasarSeverity.Normal, options =>
        {
            captured = options;
            options.Class = "before";
            options.Duration = TimeSpan.FromMinutes(1);
        });

        captured!.Class = "after";
        captured.Duration = TimeSpan.Zero;

        var toast = Assert.Single(service.Snapshot);
        Assert.Equal("before", toast.Options.Class);
        Assert.Equal(TimeSpan.FromMinutes(1), toast.Options.Duration);
    }

    [Fact]
    public void LongMessageIsTruncated()
    {
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());

        service.Add(new string('x', QuasarToastService.MaxMessageLength + 100));

        var toast = Assert.Single(service.Snapshot);
        Assert.Equal(QuasarToastService.MaxMessageLength, toast.Message.Length);
        Assert.EndsWith("…", toast.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DurationIsClamped()
    {
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());

        service.Add("Long", QuasarSeverity.Normal, options => options.Duration = TimeSpan.FromDays(100));

        var toast = Assert.Single(service.Snapshot);
        Assert.Equal(QuasarToastService.MaxTimerDuration, toast.Options.Duration);
    }

    [Fact]
    public void MissingMessageIsRejected()
    {
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());

        Assert.Throws<ArgumentException>(() => service.Add(" "));
    }

    // The removal after a fake-time advance runs as a continuation, so it is polled for, with the suite's usual wait.
    private static Task WaitUntilAsync(Func<bool> condition) =>
        Eventually.UntilAsync(condition, "the toast to be removed");
}
