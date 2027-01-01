using Microsoft.AspNetCore.Authorization;
using Quasar.Client.Fleet;
using Quasar.Models;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Auth;
using static Quasar.Services.Plugins.QuasarCoreOperations;

namespace Quasar.Services.Plugins;

internal static class QuasarControlModeOperations
{
    private static readonly string[] Switch = [QuasarPolicyNames.CanEditServers, QuasarPolicyNames.CanEditConfigs];

    internal static void AddQuasarControlMode(this IServiceCollection services)
    {
        var change = new QuasarOperationMetadata { AgentAccess = QuasarAgentAccess.Denied, RequireDefaultPolicies = true };
        services.AddQuasarOperation<EmptyRequest, ControlModeView>(PluginId, "control-mode.read", [QuasarPolicyNames.CanView],
            (caller, _, _) => ReadAsync(caller),
            change with { Effect = QuasarOperationEffect.Read, Description = "Returns the dashboard mode and the server or cluster Simple mode manages." });
        services.AddQuasarOperation<ControlModeChange, ControlModeSaved>(PluginId, "control-mode.save", Switch, SaveAsync,
            change with { Description = "Switches every dashboard between Simple and Advanced mode. A standalone server that shares its configuration profile gets its own copy." });
    }

    internal static async Task<ControlModeView> ReadAsync(QuasarOperationContext caller)
    {
        var auth = caller.Services.GetRequiredService<IAuthorizationService>();
        async Task<bool> Allowed(string policy) => (await auth.AuthorizeAsync(caller.User, null, policy)).Succeeded;
        bool query = await Allowed(QuasarPolicyNames.ClusterQuery);
        bool canSwitch = await Allowed(Switch[0]) && await Allowed(Switch[1]);
        bool Visible(ControlModeTarget target) => !target.IsCluster || query && caller.User.CanQueryCluster(target.Id);

        var all = Targets(caller.Services);
        var visible = all.Where(Visible).Select(target => target with
        {
            // Never name a cluster the caller may not see.
            SharedWith = target.SharedWith.Select(key => all.First(other => Key(other) == key))
                .Select(other => Visible(other) ? other.Name : "another cluster").ToArray()
        }).ToArray();
        var settings = caller.Services.GetRequiredService<ControlModeService>().Settings;
        string mode = settings?.Mode ?? (all.Length == 0 ? ControlModes.Unset : ControlModes.Advanced);
        if (mode != ControlModes.Simple) return new(mode, null, null, visible, canSwitch,
            Offer: settings is null && canSwitch && all.Length == 1 && visible.Length == 1);

        var selected = Resolve(settings!, all);
        var target = selected is null ? null : visible.FirstOrDefault(t => t.Is(selected.Kind, selected.Id));
        string? problem = target is not null || all.Length == 0 ? null
            : selected is not null ? "You do not have access to the cluster this dashboard manages."
            : settings!.TargetId is null ? "Choose the server or cluster this dashboard manages."
            : "The server or cluster this dashboard managed no longer exists. Choose another one.";
        return new(mode, target, problem, visible, canSwitch);
    }

    private static async Task<ControlModeSaved> SaveAsync(QuasarOperationContext caller, ControlModeChange input, CancellationToken token)
    {
        var modes = caller.Services.GetRequiredService<ControlModeService>();
        if (input.Mode == ControlModes.Advanced)
        {
            // Keep the target, so switching back offers the same one.
            await modes.SaveAsync((modes.Settings ?? new(ControlModes.Advanced)) with { Mode = ControlModes.Advanced }, token);
            return new(false);
        }
        if (input.Mode != ControlModes.Simple) throw new QuasarOperationException(400, "Choose Simple or Advanced mode.");

        var view = await ReadAsync(caller);
        if (string.IsNullOrWhiteSpace(input.Id))
        {
            // Nothing exists yet: Simple mode picks up the first server or cluster that setup creates.
            if (Targets(caller.Services).Length > 0) throw new QuasarOperationException(400, "Choose the server or cluster to manage.");
            await modes.SaveAsync(new(ControlModes.Simple), token);
            return new(false);
        }
        var target = view.Choices.FirstOrDefault(choice => choice.Is(input.Kind, input.Id))
            ?? throw new QuasarOperationException(404, "That server or cluster no longer exists or you do not have access to it.");
        bool copied = false;
        if (target.SharedWith.Length > 0)
        {
            // A cluster only takes another profile through a staged deployment, so do not start one here.
            if (target.IsCluster)
                throw new QuasarOperationException(409, $"{target.Name} shares its configuration profile with {string.Join(", ", target.SharedWith)}. "
                    + "Stage a separate cluster profile in its cluster settings first.");
            await GiveOwnProfileAsync(caller.Services, target, token);
            copied = true;
        }
        await modes.SaveAsync(new(ControlModes.Simple, target.Kind, target.Id), token);
        return new(copied);
    }

    private static async Task GiveOwnProfileAsync(IServiceProvider services, ControlModeTarget target, CancellationToken token)
    {
        var servers = services.GetRequiredService<DedicatedServerCatalog>();
        var profiles = services.GetRequiredService<QuasarConfigProfileCatalog>();
        var server = servers.GetServer(target.Id) ?? throw new QuasarOperationException(404, "The server no longer exists.");
        var profile = profiles.GetProfile(server.ConfigProfileId)
            ?? throw new QuasarOperationException(409, "The server's configuration profile no longer exists. Choose one in the server editor first.");
        profile.ConfigProfileId = "simple-" + Guid.NewGuid().ToString("N");
        profile.Name = target.Name + " settings";
        profile.Description = $"Settings of server '{server.UniqueName}', separated from the profile '{server.ConfigProfileId}'.";
        profile.ClusterProfile = false;
        // Same settings, so a running server does not need a restart for them.
        await profiles.UpsertAsync(profile, token, keepUpdatedAt: true);
        bool assigned = false;
        try
        {
            var revision = server.UpdatedAtUtc;
            server.ConfigProfileId = profile.ConfigProfileId;
            await servers.SaveEditorAsync(server, server.UniqueName, revision, clone: false, _ => { }, () => { }, token);
            assigned = true;
        }
        catch (InvalidOperationException error) { throw new QuasarOperationException(409, error.Message); }
        finally { if (!assigned) await profiles.DeleteAsync(profile.ConfigProfileId, CancellationToken.None); }
    }

    private static ControlModeTarget? Resolve(ControlModeSettings settings, ControlModeTarget[] all) =>
        settings.TargetId is null ? all.Length == 1 ? all[0] : null
            : all.FirstOrDefault(target => target.Is(settings.TargetKind, settings.TargetId));

    private static string Key(ControlModeTarget target) => target.Kind + ":" + target.Id;

    // SharedWith holds keys here; ReadAsync turns them into names the caller may see.
    private static ControlModeTarget[] Targets(IServiceProvider services)
    {
        var running = services.GetRequiredService<DedicatedServerSupervisor>().GetSnapshots()
            .Where(snapshot => snapshot.State is DedicatedServerProcessState.Starting or DedicatedServerProcessState.Running
                or DedicatedServerProcessState.Restarting or DedicatedServerProcessState.Stopping)
            .ToDictionary(snapshot => snapshot.UniqueName, StringComparer.OrdinalIgnoreCase);
        var saved = services.GetRequiredService<QuasarConfigProfileCatalog>().GetProfiles()
            .ToDictionary(profile => profile.ConfigProfileId, profile => profile.UpdatedAtUtc, StringComparer.OrdinalIgnoreCase);
        bool Outdated(DedicatedServerDefinition server) =>
            running.GetValueOrDefault(server.UniqueName) is { State: DedicatedServerProcessState.Running, StartedAtUtc: { } started }
            && saved.TryGetValue(server.ConfigProfileId, out var changed) && changed > started;
        static string Name(string display, string id) => string.IsNullOrWhiteSpace(display) ? id : display;
        var found = services.GetRequiredService<DedicatedServerCatalog>().GetServers()
            .Select(s => (Target: new ControlModeTarget(ControlModes.Server, s.UniqueName, Name(s.DisplayName, s.UniqueName),
                s.ConfigProfileId, running.ContainsKey(s.UniqueName), [], Outdated(s)), Profiles: new[] { s.ConfigProfileId }))
            .Concat(services.GetRequiredService<ClusterCatalog>().GetClusters()
                .Select(c => (Target: new ControlModeTarget(ControlModes.Cluster, c.UniqueName, Name(c.DisplayName, c.UniqueName),
                    // A profile staged for the next update is the one the admin edits now.
                    c.PreparedProfile?.ProfileId ?? c.ConfigProfileId, c.GoalState == DedicatedServerGoalState.On, []),
                    Profiles: new[] { c.ConfigProfileId, c.PreparedProfile?.ProfileId ?? "" })))
            .ToArray();
        return found.Select(item => item.Target with
        {
            SharedWith = found.Where(other => Key(other.Target) != Key(item.Target) && other.Profiles.Any(id => id.Length > 0
                && id.Equals(item.Target.ProfileId, StringComparison.OrdinalIgnoreCase))).Select(other => Key(other.Target)).ToArray()
        }).ToArray();
    }
}
