using System.Text.RegularExpressions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quasar.Client.Ui.Dialogs;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Leftovers after the stage 1 review of round dr3 (fix agent S1-L).
public sealed class QuasarS1FixLeftTests
{
    private sealed class Row
    {
        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;
    }

    // ---- the reorder drag handler acts only on a drag that starts in a grip ----

    [Fact]
    public async Task TheReorderDragStartActsOnlyWhenTheDragStartsInAGrip()
    {
        var script = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

        Assert.Contains("const fromGrip = !!target && !!target.closest('.quasar-table-grip, .quasar-reorder-handle');", script, StringComparison.Ordinal);
        Assert.Contains("const item = fromGrip ? target.closest('[data-quasar-reorder-item]') : null;", script, StringComparison.Ordinal);
    }

    // ---- every browser call of the kit's controls carries a cancellation token ----

    [Fact]
    public void EveryBrowserCallInTheKitCarriesACancellationToken()
    {
        var root = QuasarSourceText.RepositoryPath("Quasar.Ui.Abstractions");
        var call = new Regex(@"\.Invoke(Void)?Async(<[^>]*>)?\(\s*""quasarUi[^""]*"",(?>\s*)(?!CancellationToken)", RegexOptions.None, TimeSpan.FromSeconds(10));
        var separator = Path.DirectorySeparatorChar;
        var missing = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(path => (path.EndsWith(".razor", StringComparison.Ordinal) || path.EndsWith(".cs", StringComparison.Ordinal))
                && !path.Contains(separator + "obj" + separator, StringComparison.Ordinal)
                && !path.Contains(separator + "bin" + separator, StringComparison.Ordinal)))
        {
            if (call.IsMatch(File.ReadAllText(file)))
                missing.Add(Path.GetRelativePath(root, file));
        }

        Assert.Empty(missing);
    }

    // ---- the dialog service has no entry without a mounted host ----

    [Fact]
    public async Task ACancelledTokenRecordsACancelAndTheHostFinishesIt()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        using var source = new CancellationTokenSource();
        var reference = await service.ShowAsync<QuasarMessageBoxDialog>("T", cancellationToken: source.Token);

        await source.CancelAsync();
        Assert.False(reference.Result.IsCompleted);
        var entry = Assert.Single(service.Entries);
        Assert.True(entry.CloseRequested);
        service.FinishClose(entry.Id);

        Assert.True((await reference.Result.WaitAsync(QuasarUiTestDefaults.WaitTimeout)).Canceled);
        Assert.Empty(service.Entries);
    }

    [Fact]
    public async Task ARecordedChoiceWinsOverALaterCancelledToken()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        using var source = new CancellationTokenSource();
        var reference = await service.ShowAsync<QuasarMessageBoxDialog>("T", cancellationToken: source.Token);
        var entry = Assert.Single(service.Entries);

        service.RequestClose(entry, QuasarDialogResult.Ok(true));
        await source.CancelAsync();
        service.FinishClose(entry.Id);

        var result = await reference.Result.WaitAsync(QuasarUiTestDefaults.WaitTimeout);
        Assert.False(result.Canceled);
    }

    [Fact]
    public async Task TheLastHostLeavingCompletesTheOpenDialogAsCancelled()
    {
        using var service = new QuasarDialogService();
        service.HostMounted();
        var reference = await service.ShowAsync<QuasarMessageBoxDialog>("T");

        service.HostUnmounted();

        Assert.True((await reference.Result.WaitAsync(QuasarUiTestDefaults.WaitTimeout)).Canceled);
        Assert.Empty(service.Entries);
    }

    // ---- a refused link address is written to the log ----

    private static (BunitContext Context, QuasarLogCapture Log) Logged()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var capture = new QuasarLogCapture();
        context.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);
        return (context, capture);
    }

    private static int RefusalLines(QuasarLogCapture log) =>
        log.Entries.Count(line => line.Level == LogLevel.Warning && line.Message.Contains("is not an address the kit", StringComparison.Ordinal));

    [Fact]
    public void AButtonWithARefusedAddressWritesOneWarningAndNoAddress()
    {
        var (context, log) = Logged();
        using var _ = context;

        var cut = context.Render<QuasarButton>(p => p.Add(x => x.Href, "javascript:alert(secret-1)"));
        cut.Render(p => p.Add(x => x.Disabled, true));

        Assert.Equal(1, RefusalLines(log));
        Assert.DoesNotContain(log.Entries, line => line.Message.Contains("secret-1", StringComparison.Ordinal));
        Assert.Null(cut.Find("a").GetAttribute("href"));
    }

    [Fact]
    public void ASafeAddressWritesNoWarning()
    {
        var (context, log) = Logged();
        using var _ = context;

        context.Render<QuasarButton>(p => p.Add(x => x.Href, "/servers"));
        context.Render<QuasarIconButton>(p => p.Add(x => x.Href, "https://example.org").Add(x => x.Label, "Go").Add(x => x.Icon, QuasarIcons.Close));
        context.Render<QuasarListItem>(p => p.Add(x => x.Href, "mailto:a@b.c"));
        context.Render<QuasarBreadcrumbs>(p => p.Add(x => x.Trail, new[] { new QuasarBreadcrumbItem("A", "/a"), new QuasarBreadcrumbItem("B") }));
        context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ann").Add(x => x.ImageUrl, "/a.png"));

        Assert.Equal(0, log.Entries.Count(line => line.Level == LogLevel.Warning));
    }

    [Fact]
    public void EachInstanceWithARefusedAddressWritesItsOwnWarningOnce()
    {
        var (context, log) = Logged();
        using var _ = context;

        var first = context.Render<QuasarButton>(p => p.Add(x => x.Href, "javascript:one"));
        context.Render<QuasarButton>(p => p.Add(x => x.Href, "javascript:one"));
        first.Render(p => p.Add(x => x.Href, "javascript:one").Add(x => x.Disabled, true));
        context.Render<QuasarListItem>(p => p.Add(x => x.Href, "javascript:one"));
        context.Render<QuasarListItem>(p => p.Add(x => x.Href, "javascript:one"));
        context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ann").Add(x => x.ImageUrl, "javascript:one"));
        context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Bob").Add(x => x.ImageUrl, "javascript:one"));

        Assert.Equal(2, log.Entries.Count(line => line.Category == "QuasarButton" && line.Message.Contains("Href is not an address", StringComparison.Ordinal)));
        Assert.Equal(2, log.Entries.Count(line => line.Category == "QuasarListItem" && line.Message.Contains("Href is not an address", StringComparison.Ordinal)));
        Assert.Equal(2, log.Entries.Count(line => line.Category == "QuasarAvatar" && line.Message.Contains("ImageUrl is not an address", StringComparison.Ordinal)));
    }

    [Fact]
    public void AnIconButtonAListItemABreadcrumbTrailAndAnAvatarWriteAWarningForARefusedAddress()
    {
        var (context, log) = Logged();
        using var _ = context;

        context.Render<QuasarIconButton>(p => p.Add(x => x.Href, "javascript:x").Add(x => x.Label, "Go").Add(x => x.Icon, QuasarIcons.Close));
        context.Render<QuasarListItem>(p => p.Add(x => x.Href, "javascript:x"));
        var trail = context.Render<QuasarBreadcrumbs>(p => p.Add(x => x.Trail, new[] { new QuasarBreadcrumbItem("A", "javascript:x"), new QuasarBreadcrumbItem("B") }));
        context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ann").Add(x => x.ImageUrl, "javascript:x"));

        Assert.Equal(1, log.Entries.Count(line => line.Category == "QuasarIconButton" && line.Message.Contains("Href is not an address", StringComparison.Ordinal)));
        Assert.Equal(1, log.Entries.Count(line => line.Category == "QuasarListItem" && line.Message.Contains("Href is not an address", StringComparison.Ordinal)));
        Assert.Equal(1, log.Entries.Count(line => line.Category == "QuasarBreadcrumbs" && line.Message.Contains("Href is not an address", StringComparison.Ordinal)));
        Assert.Equal(1, log.Entries.Count(line => line.Category == "QuasarAvatar" && line.Message.Contains("ImageUrl is not an address", StringComparison.Ordinal)));
        Assert.Empty(trail.FindAll("a"));
    }

    // ---- QuasarStableRows.Reuse given the same row objects again ----

    [Fact]
    public void TheSameRowObjectsGivenAgainGiveBackTheInstancesTheCallerHolds()
    {
        var rows = new QuasarStableRows<Row>(row => row.Id);
        var given = new[] { new Row { Id = "a", Name = "A" }, new Row { Id = "b", Name = "B" } };
        var first = rows.Reuse(given);

        // The caller edits a row it holds (a result instance) and reads the same list again: the same instance, edit visible.
        first[0].Name = "edited";
        var again = rows.Reuse(given);

        Assert.Same(first[0], again[0]);
        Assert.Same(first[1], again[1]);
        Assert.Equal("edited", again[0].Name);
    }

    [Fact]
    public void ANewListOfFreshCopiesStillReplacesAnEditedInstance()
    {
        var rows = new QuasarStableRows<Row>(row => row.Id);
        var first = rows.Reuse([new() { Id = "a", Name = "A" }]);
        first[0].Name = "edited";

        var second = rows.Reuse([new() { Id = "a", Name = "A" }]);

        Assert.Equal("A", second[0].Name);
    }
}
