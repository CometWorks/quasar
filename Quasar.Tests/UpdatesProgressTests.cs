using System.Reflection;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Quasar.Client;
using Quasar.Client.Administration;
using Quasar.Ui;
using Xunit;

namespace Quasar.Tests;

// SE-3165: an update started on Updates shows its progress from the request until the new release serves,
// survives the restart without raw transport errors and says when the new version is up.
public sealed class UpdatesProgressTests
{
    private const string Running = "1.7.1.31", Target = "1.7.1.32";
    private static readonly Guid OperationId = Guid.NewGuid();

    [Fact]
    public async Task UpdateShowsProgressThroughTheRestartAndAnnouncesTheNewVersion()
    {
        await using var context = Context(out var js);

        // The old release reports download, verification and the updater handover.
        js.Next = () => Snapshot(Running, "Queued");
        var page = context.Render<UpdatesPage>();
        Assert.Equal("Download package", ActiveStep(page));
        Assert.Equal("0", page.Find("progress[aria-label='Quasar update']").GetAttribute("value"));
        Assert.True(UpdateButton(page).HasAttribute("disabled"));
        var armed = Assert.Single(js.Calls, call => call.Identifier == "quasarConfigs.armUpdateCutover");
        Assert.Equal($"Updating Quasar to {Target}", Option(armed, "title"));

        foreach (var (stage, step) in new[] { ("Downloading", "Download package"), ("Verified", "Verify package"), ("Ready", "Hand over to the updater") })
        {
            js.Next = () => Snapshot(Running, stage);
            await RefreshAsync(page);
            Assert.Equal(step, ActiveStep(page));
            Assert.True(UpdateButton(page).HasAttribute("disabled"));
            Assert.DoesNotContain(page.FindAll("button"), button => button.TextContent.Trim() == "Retry update");
        }
        Assert.Single(js.Calls, call => call.Identifier == "quasarConfigs.armUpdateCutover");

        // Quasar stops between two polls. The failed poll is no page error; quasar-sdk.js opens the armed popup.
        js.Next = () => throw new JSException("NetworkError when attempting to fetch resource.");
        await RefreshAsync(page);
        Assert.DoesNotContain("NetworkError", page.Markup);

        // The popup reloads Updates once Quasar answers: the page now runs the target release.
        await using var reloaded = Context(out var after);
        after.Next = () => Snapshot(Target, "Restarting");
        var next = reloaded.Render<UpdatesPage>();
        Assert.Contains($"Quasar {Target} is up. The updater is confirming its health checks", next.Markup);
        Assert.Equal("Confirm health", ActiveStep(next));
        Assert.Equal("6", next.Find("progress[aria-label='Quasar update']").GetAttribute("value"));
        Assert.DoesNotContain(after.Calls, call => call.Identifier.StartsWith("quasarConfigs.", StringComparison.Ordinal));

        after.Next = () => Snapshot(Target, "Healthy");
        await RefreshAsync(next);
        Assert.Empty(next.FindAll(".quasar-update-steps"));
        Assert.Equal("100", next.Find("progress[aria-label='Quasar update']").GetAttribute("value"));
        Assert.Contains(reloaded.Services.GetRequiredService<IQuasarToastService>().Snapshot,
            toast => toast.Message == $"Quasar {Target} is up and passed its health checks." && toast.Severity == QuasarSeverity.Success);
    }

    [Fact]
    public async Task PageThatMissedTheRestartReloadsIntoTheNewVersion()
    {
        await using var context = Context(out var js);
        js.Next = () => Snapshot(Running, "Ready");
        var page = context.Render<UpdatesPage>();

        js.Next = () => Snapshot(Target, "Restarting");
        await RefreshAsync(page);
        var reload = Assert.Single(js.Calls, call => call.Identifier == "quasarConfigs.reloadWhenHealthy");
        Assert.Equal($"Quasar {Target} is up", Option(reload, "title"));
    }

    [Fact]
    public async Task ReadyWithoutAVerifiedUpdaterStaysAStagedRelease()
    {
        await using var context = Context(out var js);
        js.Next = () => Snapshot(Running, "Ready", canRestart: false);
        var page = context.Render<UpdatesPage>();
        Assert.Empty(page.FindAll(".quasar-update-steps"));
        Assert.Contains(page.FindAll("button"), button => button.TextContent.Trim() == "Retry update");
        Assert.DoesNotContain(js.Calls, call => call.Identifier == "quasarConfigs.armUpdateCutover");
    }

    // SE-3438: a package set by QUASAR_CLUSTER_ARCHIVE_URL is not the latest release, neither in the heading nor in a row.
    [LinuxFact]
    public async Task APackageFromAnArchiveIsNotCalledTheLatestRelease()
    {
        foreach (bool archive in new[] { true, false })
        {
            await using var context = Context(out var js);
            js.Next = () => Snapshot(Running, "Queued") with { Clusters = new("1.0.3", DateTimeOffset.UtcNow, null,
                [new("one", "One", "1.0.3", false), new("two", "Two", "1.0.2", true)], archive) };
            var page = context.Render<UpdatesPage>();
            Assert.Equal(!archive, page.Markup.Contains("Latest release"));
            Assert.Contains(archive ? "Set package selected" : "Latest release selected", page.Markup);
            Assert.Contains(archive ? "Set package differs" : "Latest release differs", page.Markup);
            Assert.Equal(archive, page.Markup.Contains("Package set by QUASAR_CLUSTER_ARCHIVE_URL"));
        }
    }

    private static QuasarBunitContext Context(out UpdatesJsRuntime js)
    {
        var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        js = new UpdatesJsRuntime(context.JSInterop.JSRuntime);
        context.Services.AddSingleton<IJSRuntime>(js);
        context.Services.AddScoped<DashboardSdk>();
        return context;
    }

    private static Task RefreshAsync(IRenderedComponent<UpdatesPage> page) => page.InvokeAsync(async () =>
    {
        await (Task)typeof(UpdatesPage).GetMethod("RefreshAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Instance, null)!;
        page.Render();
    });

    private static string ActiveStep(IRenderedComponent<UpdatesPage> page) =>
        page.Find(".quasar-update-steps .quasar-restart-feedback-step-active").TextContent.Trim();

    private static AngleSharp.Dom.IElement UpdateButton(IRenderedComponent<UpdatesPage> page) =>
        page.FindAll("button").Single(button => button.TextContent.Trim() == "Update Quasar");

    private static object? Option((string Identifier, object?[] Args) call, string name) =>
        call.Args[^1]!.GetType().GetProperty(name)!.GetValue(call.Args[^1]);

    private static UpdatesDashboard Snapshot(string current, string stage, bool canRestart = true) => new(
        "Idle", true, current, "", "", DateTimeOffset.UtcNow, Target,
        new UpdateRelease(Target, "Quasar-linux-x64.tar.gz", current == Target, current != Target, false, false),
        [new UpdateRelease(Target, "Quasar-linux-x64.tar.gz", current == Target, current != Target, false, false)], null,
        new UpdateProgress(OperationId, Target, stage, "Server message for " + stage + ".", DateTimeOffset.UtcNow, ""),
        new RestartStatus(canRestart, "systemd", canRestart ? "Native services verified." : "No verified native services.", "Install the services."),
        "", false, "", false, false, false, false, "", null, false, true,
        new UpdateOptionsView("CometWorks", "quasar", TimeSpan.FromHours(1), false, "Quasar-linux-x64.tar.gz", "", null, false, null, "github.json", 60),
        Quasar.Services.DedicatedServerLaunchUpdateMode.Update, Quasar.Services.ManagedRuntimeWarmupSnapshot.CreateInitial(), new ClusterReleasesView(null, null, null, []));

    // Answers updates.dashboard from the test and records the page's popup calls; everything else goes to bUnit.
    internal sealed class UpdatesJsRuntime(IJSRuntime inner) : IJSRuntime
    {
        public Func<UpdatesDashboard> Next { get; set; } = () => throw new InvalidOperationException("No snapshot.");
        public List<(string Identifier, object?[] Args)> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "quasarSdk.request" && args is [_, "updates.dashboard", ..])
                return ValueTask.FromResult((TValue)(object)Next());
            if (identifier.StartsWith("quasarConfigs.", StringComparison.Ordinal))
            {
                Calls.Add((identifier, args ?? []));
                return ValueTask.FromResult(default(TValue)!);
            }
            return inner.InvokeAsync<TValue>(identifier, cancellationToken, args);
        }
    }
}
