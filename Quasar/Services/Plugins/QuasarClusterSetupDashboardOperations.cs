using Microsoft.AspNetCore.Authorization;
using Quasar.Client.Fleet;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Auth;
using static Quasar.Services.Plugins.QuasarCoreOperations;

namespace Quasar.Services.Plugins;

public static class QuasarClusterSetupDashboardOperations
{
    private static readonly QuasarOperationMetadata Read = new()
    { Effect = QuasarOperationEffect.Read, AgentAccess = QuasarAgentAccess.Denied, RequireDefaultPolicies = true };
    private static readonly string[] Manage = [QuasarPolicyNames.ClusterManage];
    private static readonly string[] Deploy = [QuasarPolicyNames.ClusterManage, QuasarPolicyNames.CanEditConfigs];

    public static void AddQuasarClusterSetupDashboardOperations(this IServiceCollection services)
    {
        services.AddSingleton<DashboardSetupJobs>();
        services.AddSingleton<ClusterSetupDraftStore>();
        services.AddQuasarOperation<SetupLookup, SetupSnapshot>(PluginId, "cluster.setup.page", Manage, async (caller, input, _) =>
        {
            var services = caller.Services;
            var local = services.GetRequiredService<ClusterLocalHost>();
            local.Request();
            var tunnels = services.GetRequiredService<ClusterHostTunnels>();
            var machines = services.GetRequiredService<ClusterHostCatalog>().GetAll().Select(host =>
                new SetupMachine(new(host.Id, host.Name, host.Address), tunnels.IsConnected(host.Id))).ToArray();
            var worlds = services.GetRequiredService<QuasarWorldTemplateCatalog>().GetTemplates()
                .Select(w => new ConversionDestination(w.WorldTemplateId, w.Name)).ToArray();
            var bound = string.IsNullOrWhiteSpace(input.Id) ? null : services.GetRequiredService<ClusterSetupService>().GetStatus(input.Id)?.Request.ConfigProfileId;
            var profiles = services.GetRequiredService<QuasarConfigProfileCatalog>().GetProfiles()
                .Where(p => p.ClusterProfile || p.ConfigProfileId == bound)
                .Select(p => new SetupProfile(p.ConfigProfileId, p.Name, QuasarDefaultPlugins.Pending(p).Select(plugin => plugin.DisplayName).ToArray())).ToArray();
            ClusterSetupStatus? status = null;
            ClusterOperation? operation = null;
            DashboardSetupJobs.Job? active = null;
            var registered = false;
            if (!string.IsNullOrWhiteSpace(input.Id))
            {
                CheckCluster(caller, input.Id);
                if (!await Allowed(caller, QuasarPolicyNames.CanEditConfigs))
                    throw new QuasarOperationException(403, "Configuration permission is required to resume setup.");
                status = services.GetRequiredService<ClusterSetupService>().GetStatus(input.Id);
                active = services.GetRequiredService<DashboardSetupJobs>().Get(input.Id);
                registered = services.GetRequiredService<ClusterCatalog>().GetCluster(input.Id) is not null;
                if (input.Attempt is { } attempt)
                    operation = services.GetRequiredService<ClusterOperationStore>().Find(input.Id, "cluster.setup", attempt.ToString("N"));
            }
            // Setups started earlier (in another tab, by another admin, or before a restart) stay
            // visible here, so a running or failed setup is not hidden behind a missing resume link.
            SetupAttempt[] unfinished = [];
            SetupDraft? draft = null;
            if (await Allowed(caller, QuasarPolicyNames.CanEditConfigs))
            {
                draft = services.GetRequiredService<ClusterSetupDraftStore>().Get();
                if (draft is not null && draft.Id.Length > 0 && !caller.User.CanQueryCluster(draft.Id)) draft = null;
                var jobs = services.GetRequiredService<DashboardSetupJobs>();
                var statuses = services.GetRequiredService<ClusterSetupService>().GetUnfinished()
                    .Where(item => caller.User.CanQueryCluster(item.Request.UniqueName)).ToList();
                unfinished = statuses.Select(item => (Status: item, Job: jobs.Get(item.Request.UniqueName)))
                    .Select(item => new SetupAttempt(item.Status.Request.UniqueName, item.Status.Request.DisplayName, item.Status.Phase,
                        item.Job is null ? item.Status.Error : null, item.Job is null ? item.Status.FailedPhase : null, item.Status.UpdatedAt,
                        item.Job is not null, item.Status.Phase == ClusterSetupService.RuntimeProvisioningPhase ? item.Job?.Progress?.Message : null))
                    .Concat(jobs.All().Where(job => caller.User.CanQueryCluster(job.Request.UniqueName)
                            && !statuses.Any(item => string.Equals(item.Request.UniqueName, job.Request.UniqueName, StringComparison.OrdinalIgnoreCase)))
                        .Select(job => new SetupAttempt(job.Request.UniqueName, job.Request.DisplayName, "Starting", null, null,
                            DateTimeOffset.UtcNow, true, job.Progress?.Message)))
                    .ToArray();
            }
            var runtimeProgress = status?.Phase == ClusterSetupService.RuntimeProvisioningPhase ? active?.Progress : null;
            return new(machines, worlds, profiles, local.Error, await Allowed(caller, QuasarPolicyNames.CanManageSecurity),
                status, active?.Request, registered, runtimeProgress?.Message, runtimeProgress?.Percent, operation?.Error?.Message, unfinished, draft);
        }, Read with { Description = "Reads the guided setup choices, machine connectivity and progress of the permitted cluster." });
        services.AddQuasarOperation<SetupSubmission, bool>(PluginId, "cluster.setup.deploy", Deploy, async (caller, input, token) =>
        {
            if (input.Attempt == Guid.Empty || input.Request is null) throw new QuasarOperationException(400, "Setup request and attempt ID are required.");
            var request = input.Request;
            CheckCluster(caller, request.UniqueName);
            var setup = caller.Services.GetRequiredService<ClusterSetupService>();
            var store = caller.Services.GetRequiredService<ClusterOperationStore>();
            var actor = caller.User.Identity?.Name ?? "ui";
            var stop = caller.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            var jobs = caller.Services.GetRequiredService<DashboardSetupJobs>();
            var key = input.Attempt.ToString("N");
            // One setup at a time: a new cluster ID waits until every unfinished setup is finished or discarded.
            bool resuming = setup.GetStatus(request.UniqueName) is { } own && own.Phase is not ("Ready to start" or ClusterSetupService.DiscardedPhase);
            if (!resuming && setup.GetUnfinished().FirstOrDefault(s => !s.Request.UniqueName.Equals(request.UniqueName, StringComparison.OrdinalIgnoreCase)) is { } other)
                throw new QuasarOperationException(409, Unfinished(caller, other.Request.UniqueName, other.Request.DisplayName));
            var job = jobs.Start(request, progress => setup.RunAsync(request, key, actor, stop, progress),
                running => Unfinished(caller, running.UniqueName, running.DisplayName));
            while (!job.IsCompleted && store.Find(request.UniqueName, "cluster.setup", key) is null) await Task.Delay(50, token);
            if (job.IsCompleted)
            {
                try { if ((await job).Error is { } error) throw new QuasarOperationException(409, error.Message); }
                catch (ClusterOperationConflictException error) { throw new QuasarOperationException(409, error.Message); }
            }
            // The deployment now holds these settings; the next setup starts from a fresh draft.
            caller.Services.GetRequiredService<ClusterSetupDraftStore>().Clear();
            return true;
        }, Read with { Effect = QuasarOperationEffect.Change, Description = "Creates or resumes a managed cluster using a verified world, profile and connected host placements." });
        services.AddQuasarOperation<ClusterSetupRequest, ClusterRegionCheck>(PluginId, "cluster.setup.regions.check", Deploy, async (caller, input, token) =>
        {
            if (input is null) throw new QuasarOperationException(400, "Setup request is required.");
            if (!string.IsNullOrWhiteSpace(input.UniqueName)) CheckCluster(caller, input.UniqueName);
            try
            {
                var (warnings, firewall) = await caller.Services.GetRequiredService<ClusterSetupService>().CheckRegionsAsync(input, token);
                return new ClusterRegionCheck(warnings, firewall);
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException)
            { throw new QuasarOperationException(400, error.Message); }
        }, Read with { Description = "Checks the regions of a multi-region cluster setup: the region rules, the SE-2088 Steam port check and the firewall rules to add." });
        services.AddQuasarOperation<SetupDraftSave, SetupDraftResult>(PluginId, "cluster.setup.draft.save", Deploy, (caller, input, _) =>
        {
            if (input.Draft is null) throw new QuasarOperationException(400, "Setup draft is required.");
            var drafts = caller.Services.GetRequiredService<ClusterSetupDraftStore>();
            if (input.Draft.Id.Length > 0) CheckCluster(caller, input.Draft.Id);
            if (drafts.Get() is { Id.Length: > 0 } current && !caller.User.CanQueryCluster(current.Id))
                throw new QuasarOperationException(403, "Another admin is preparing a cluster setup that your credentials cannot manage.");
            try { return Task.FromResult(drafts.Save(input.Draft, input.BaseRevision, Actor(caller))); }
            catch (ArgumentException error) { throw new QuasarOperationException(400, error.Message); }
        }, Read with { Effect = QuasarOperationEffect.Change, Description = "Saves the shared settings of the cluster setup being prepared." });
        services.AddQuasarOperation<SetupLookup, bool>(PluginId, "cluster.setup.discard", Deploy, async (caller, input, token) =>
        {
            var drafts = caller.Services.GetRequiredService<ClusterSetupDraftStore>();
            if (string.IsNullOrWhiteSpace(input.Id))
            {
                if (drafts.Get() is { Id.Length: > 0 } current) CheckCluster(caller, current.Id);
                drafts.Clear();
                return false;
            }
            CheckCluster(caller, input.Id);
            if (caller.Services.GetRequiredService<DashboardSetupJobs>().Get(input.Id) is not null)
                throw new QuasarOperationException(409, "Setup is still running for this cluster. Wait for it to stop before discarding it.");
            try { return await caller.Services.GetRequiredService<ClusterSetupService>().DiscardAsync(input.Id, token); }
            catch (InvalidOperationException error) { throw new QuasarOperationException(409, error.Message); }
        }, Read with { Effect = QuasarOperationEffect.Change, Description = "Discards the shared setup draft, or an unfinished cluster setup so another one can start." });
        services.AddQuasarOperation<SetupRegistration, bool>(PluginId, "cluster.setup.register", Manage, async (caller, input, token) =>
        {
            CheckCluster(caller, input.Id);
            try { await caller.Services.GetRequiredService<ClusterCatalog>().CreateAsync(new(input.Id, input.Name, input.Url, input.CredentialReference), token); }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException)
            { throw new QuasarOperationException(400, error.Message); }
            return true;
        }, Read with { Effect = QuasarOperationEffect.Change, Description = "Registers an existing cluster using its configured registry address and credential reference." });
    }

    private static async Task<bool> Allowed(QuasarOperationContext caller, string policy) =>
        (await caller.Services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(caller.User, null, policy)).Succeeded;

    private static string Actor(QuasarOperationContext caller) => caller.User.GetQuasarDisplayName() ?? caller.User.Identity?.Name ?? "an admin";

    private static string Unfinished(QuasarOperationContext caller, string id, string name) => caller.User.CanQueryCluster(id)
        ? $"Cluster setup '{name}' ({id}) has not finished. Resume or discard it before starting another."
        : "Another cluster setup has not finished. An admin who can manage it must resume or discard it first.";

    private static void CheckCluster(QuasarOperationContext caller, string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !caller.User.CanQueryCluster(id)) throw new QuasarOperationException(403, "Your credentials cannot manage this cluster ID.");
    }
}

public sealed class DashboardSetupJobs(ILogger<DashboardSetupJobs> logger)
{
    public sealed class Job(ClusterSetupRequest request) : IProgress<ManagedRuntimeInstallProgress>
    {
        public ClusterSetupRequest Request => request;
        public volatile ManagedRuntimeInstallProgress? Progress;
        public void Report(ManagedRuntimeInstallProgress value) => Progress = value;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Job> _active = new(StringComparer.OrdinalIgnoreCase);

    public Job? Get(string id) { lock (_gate) return _active.GetValueOrDefault(id); }

    public Job[] All() { lock (_gate) return [.. _active.Values]; }

    public Task<ClusterOperation> Start(ClusterSetupRequest request, Func<Job, Task<ClusterOperation>> run,
        Func<ClusterSetupRequest, string>? otherRunning = null)
    {
        lock (_gate)
        {
            if (_active.ContainsKey(request.UniqueName)) throw new QuasarOperationException(409, "Setup is already running for this cluster. Open its resume page to follow progress.");
            if (otherRunning is not null && _active.Values.FirstOrDefault() is { } other)
                throw new QuasarOperationException(409, otherRunning(other.Request));
            var job = new Job(request);
            var work = run(job);
            _active.Add(request.UniqueName, job);
            _ = ObserveAsync(job, work);
            return work;
        }
    }

    private async Task ObserveAsync(Job job, Task<ClusterOperation> work)
    {
        try { await work; }
        catch (Exception error) { logger.LogWarning(error, "Setup for cluster {ClusterId} stopped", job.Request.UniqueName); }
        finally { lock (_gate) _active.Remove(job.Request.UniqueName); }
    }
}
