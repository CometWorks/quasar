using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Host;

/// <summary>Recoverable activation of attachment and Gateway specs. Caller holds Host's execution gate.</summary>
internal sealed class DeploymentActivation(string stateDirectory, string hostId,
    AttachmentStore attachments, GatewaySpecStore gateways, NodeActualizer nodes, GatewayActualizer gateway,
    GatewaySpecStore? relays = null, GatewayActualizer? relay = null,
    GatewaySpecStore? storages = null, GatewayActualizer? storage = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { Converters = { new JsonStringEnumConverter() } };
    private string DirectoryPath => Path.Combine(stateDirectory, "deployments");
    internal UnitConversion Units { get; init; } = new(stateDirectory);
    private sealed record Transaction(HostContract.HostDeploymentActivation Request, HostContract.HostActiveDeployment Deployment, bool Applied);

    /// <summary>SE-2648: the World Authority's mod Storage of a stopped cluster, packed into <paramref name="destination"/>;
    /// false when this Host does not hold the World Authority. Caller holds the execution gate.</summary>
    internal bool ExportModStorage(string clusterId, string destination)
    {
        var attachment = attachments.GetAll().SingleOrDefault(a => a.ClusterId == clusterId)
            ?? throw new KeyNotFoundException("The cluster is not attached here.");
        var manifest = ExecutionBundle.ReadManifest(attachment.BundleManifestPath!, attachment.BundleManifestSha256!);
        nodes.EnsureStopped(clusterId); // A running World Authority still writes its Storage.
        return ModStorageSeed.Export(manifest, nodes.ServingAuthority(clusterId, manifest), destination);
    }

    internal HostContract.HostRecoveryReadiness CheckRecovery(string clusterId, string expectedHash)
    {
        var attachment = attachments.GetAll().Single(a => a.ClusterId == clusterId);
        if (attachment.BundleManifestSha256 != expectedHash) throw new InvalidOperationException("Recovery deployment changed.");
        nodes.EnsureStopped(clusterId);
        return new(hostId, expectedHash);
    }

    internal void Recover()
    {
        if (!Directory.Exists(DirectoryPath)) return;
        foreach (string path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
        {
            string? clusterId = null;
            try
            {
                var transaction = Read(path)!;
                clusterId = transaction.Request.ClusterId;
                if (!transaction.Applied) Apply(transaction.Request);
            }
            // One cluster's unrecoverable activation must not take the Host and its other clusters down.
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException
                or UnauthorizedAccessException or JsonException or ArgumentException or System.Security.Cryptography.CryptographicException)
            {
                clusterId ??= attachments.GetAll().Select(a => a.ClusterId).FirstOrDefault(id =>
                    Path.GetFileName(path) == ExecutionBundle.Hash(Encoding.UTF8.GetBytes(id)) + ".json");
                if (clusterId is null) Console.Error.WriteLine($"Deployment transaction {path} is unreadable and was ignored: {exception.Message}");
                else PausedClusters.Pause(clusterId, $"interrupted activation {path} could not be recovered: {exception.Message}");
            }
        }
    }

    internal HostContract.HostActiveDeployment Apply(HostContract.HostDeploymentActivation request, bool preview = false, bool online = false)
    {
        string path = Path.Combine(DirectoryPath,
            ExecutionBundle.Hash(Encoding.UTF8.GetBytes(request.ClusterId)) + ".json");
        Transaction? previous = Read(path);
        if (!preview && previous?.Request == request && previous.Applied) return previous.Deployment;
        if (previous is { Applied: false } && previous.Request != request)
            throw new InvalidOperationException("An interrupted activation must be recovered before a different revision is activated.");
        string? currentHash = previous?.Deployment.BundleManifestSha256
            ?? attachments.GetAll().SingleOrDefault(item => item.ClusterId == request.ClusterId)?.BundleManifestSha256;
        if (previous?.Request != request && currentHash != request.ExpectedBundleManifestSha256)
            throw new InvalidOperationException("Active deployment changed; refresh before activation.");
        if (!preview || !online)
        {
            nodes.EnsureStopped(request.ClusterId);
            gateway.EnsureStopped(request.ClusterId);
            relay?.EnsureStopped(request.ClusterId);
            storage?.EnsureStopped(request.ClusterId);
        }
        var bundle = ExecutionBundle.Load(request.BundleManifestPath, request.BundleManifestSha256);
        ProfileContentMigration.Validate(bundle, request.BundleManifestPath);
        if (bundle.Manifest.ClusterId != request.ClusterId || bundle.Manifest.HostId != hostId
            || bundle.Manifest.RuntimeRoot is not { } runtime || !Path.IsPathFullyQualified(runtime))
            throw new InvalidDataException("Execution bundle belongs to a different cluster/host or lacks a runtime root.");
        // Only before the stop. A restore, a revert, a recovery and a deletion preview too, with everything down, and
        // must get out of a world that this refuses.
        if (preview && online) ProfileContentMigration.Preview(bundle.Manifest);
        ExecutionBundle.RequireCompatibleStorage(bundle.Manifest.StorageFormats, bundle.Manifest.StorageFormats);
        var installed = attachments.GetAll().SingleOrDefault(a => a.ClusterId == request.ClusterId);
        var installedManifest = installed?.BundleManifestPath is { } installedPath
            ? ExecutionBundle.ReadManifest(installedPath, installed.BundleManifestSha256!) : null;
        if (installedManifest is not null)
            ExecutionBundle.RequireCompatibleStorage(bundle.Manifest.StorageFormats, installedManifest.StorageFormats);
        var attachment = AttachmentStore.Validate(new(request.ClusterId, request.GatewayUrl,
            request.ExecutorTokenEnvironmentVariable, request.BundleManifestPath, request.BundleManifestSha256,
            Path.Combine(runtime, "nodes")));
        HostContract.GatewaySpec? gatewaySpec = bundle.Manifest.Gateway is { } spawn
            ? GatewaySpecStore.Validate(new(request.ClusterId, HostContract.GatewayGoal.Off,
                request.BundleManifestPath, request.BundleManifestSha256, bundle.Manifest.Revision,
                spawn.ReservedPorts ?? [], Path.Combine(runtime, "gateway"), StartGeneration: Guid.NewGuid())) : null;
        if (gatewaySpec is null && gateways.GetAll().Any(spec => spec.ClusterId == request.ClusterId))
            throw new InvalidOperationException("Gateway relocation requires explicit migration; activation cannot abandon an existing Gateway.");
        // SE-2198: a region host runs its region's relay. On the Gateway host of a multi-region cluster the main relay
        // can be a process of its own beside the Gateway, then the bundle has both. Like the Gateway a relay starts
        // Off, and Quasar turns it on once the Gateway runs.
        if (bundle.Manifest.Relay is not null && relays is null)
            throw new InvalidDataException("This bundle has a region relay; update the Host executor (Quasar.Host) to run it.");
        HostContract.GatewaySpec? relaySpec = bundle.Manifest.Relay is { } relaySpawn
            ? GatewaySpecStore.Validate(new(request.ClusterId, HostContract.GatewayGoal.Off,
                request.BundleManifestPath, request.BundleManifestSha256, bundle.Manifest.Revision,
                relaySpawn.ReservedPorts ?? [], Path.Combine(runtime, "relay"), StartGeneration: Guid.NewGuid())) : null;
        // SE-2296: the shared storage service of a deployment with several Hosts, beside the Gateway. It starts Off and
        // follows the Gateway's goal (StorageService).
        if (bundle.Manifest.Storage is not null && storages is null)
            throw new InvalidDataException("This bundle has a shared storage service; update the Host executor (Quasar.Host) to run it.");
        HostContract.GatewaySpec? storageSpec = bundle.Manifest.Storage is { } storageSpawn
            ? GatewaySpecStore.Validate(new(request.ClusterId, HostContract.GatewayGoal.Off,
                request.BundleManifestPath, request.BundleManifestSha256, bundle.Manifest.Revision,
                storageSpawn.ReservedPorts ?? [], Path.Combine(runtime, "storage"), StartGeneration: Guid.NewGuid())) : null;
        var active = previous?.Request == request ? previous.Deployment
            : new HostContract.HostActiveDeployment(request.ClusterId, bundle.Manifest.Revision,
                request.BundleManifestSha256, attachment, gatewaySpec, bundle.Manifest.RequiredHosts, relaySpec, storageSpec);
        if (preview)
        {
            if (!UnitConversion.Expected(bundle.Manifest, installedManifest)) return active;
            if (online) UnitConversion.Preflight(bundle.Manifest);
            return active with { UnitConversion = true };
        }
        // Refused before anything is written; converted below, before the other migrations.
        Action? convert = Units.CheckActivation(request.ClusterId, bundle, request.BundleManifestSha256, installedManifest);
        var transaction = new Transaction(request, active, false);
        Write(path, transaction); // Intent precedes both writes; restart replays it before any process can start.
        try { convert?.Invoke(); }
        catch
        {
            // The registry is as it was and nothing else has changed: without this the interrupted activation
            // would refuse the update's revert.
            if (previous is { Applied: true }) Write(path, previous); else File.Delete(path);
            throw;
        }
        long started = Stopwatch.GetTimestamp();
        ProfileContentMigration.Apply(bundle, request.BundleManifestPath);
        ExecutionBundle.LogStep(request.ClusterId, "activation: profile content", started);
        started = Stopwatch.GetTimestamp();
        WorldFilesMigration.Apply(bundle, request.BundleManifestPath, installedManifest);
        ExecutionBundle.LogStep(request.ClusterId, "activation: world files", started);
        attachments.Apply(active.Attachment);
        if (active.Gateway is not null) gateways.Apply(active.Gateway);
        if (active.Relay is not null) relays!.Apply(active.Relay);
        // A deployment that no longer has the service (back to one Host) drops the spec; the process is stopped above.
        if (active.Storage is not null) storages!.Apply(active.Storage);
        else storages?.Remove(request.ClusterId);
        bundle.CarryRestoreAuthorization();
        bundle.ConfirmRestoreActivation();
        Write(path, transaction with { Applied = true });
        PausedClusters.Resume(request.ClusterId);
        return active;
    }

    /// <summary>The read-only part of the world's conversion to units, for the activation <paramref name="request"/>
    /// names. Runs outside the execution gate: it takes minutes and changes nothing of the cluster.</summary>
    internal async Task<HostContract.HostUnitConversion> PrepareUnitConversionAsync(
        HostContract.HostDeploymentActivation request, CancellationToken token)
    {
        void RequireStopped()
        {
            if (gateways.GetAll().Any(spec => spec.ClusterId == request.ClusterId && spec.Goal != HostContract.GatewayGoal.Off))
                throw new InvalidOperationException("The Gateway goal must be Off before the world is converted.");
            nodes.EnsureStopped(request.ClusterId);
            gateway.EnsureStopped(request.ClusterId);
        }
        RequireStopped();
        var installed = attachments.GetAll().SingleOrDefault(a => a.ClusterId == request.ClusterId);
        if (installed?.BundleManifestSha256 != request.ExpectedBundleManifestSha256)
            throw new InvalidOperationException("Active deployment changed; refresh before converting the world.");
        var bundle = ExecutionBundle.Load(request.BundleManifestPath, request.BundleManifestSha256);
        if (bundle.Manifest.ClusterId != request.ClusterId || bundle.Manifest.HostId != hostId)
            throw new InvalidDataException("Execution bundle belongs to a different cluster/host.");
        var installedManifest = installed?.BundleManifestPath is { } path
            ? ExecutionBundle.ReadManifest(path, installed.BundleManifestSha256!) : null;
        var result = await Units.PrepareAsync(request.ClusterId, bundle, request.BundleManifestSha256, installedManifest,
            Path.GetDirectoryName(installed?.BundleManifestPath), token);
        RequireStopped();
        return result;
    }

    /// <summary>SE-2097: promotes the staged roll candidate to the active bundle, without stopping anything: a live
    /// process keeps the bundle it was launched from, a new one spawns from the bundle its plan names. The specs of the
    /// Gateway, the relay and the storage service stay as they are (a roll carries none of them; the Host keeps taking
    /// them until the process stops, and the next one starts on the promoted bundle). The activation record follows, so the next full-stop
    /// activation fences against the promoted bundle.</summary>
    internal async Task<HostContract.HostActiveDeployment> PromoteCandidateAsync(HostContract.HostRollPromotion request,
        SemaphoreSlim gate, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var attachment = attachments.GetAll().SingleOrDefault(a => a.ClusterId == request.ClusterId)
                ?? throw new InvalidOperationException("The cluster is not attached to this Host.");
            bool promoted = attachment.CandidateBundleManifestSha256 is null
                && string.Equals(attachment.BundleManifestSha256, request.CandidateBundleManifestSha256, StringComparison.OrdinalIgnoreCase);
            if (!promoted)
            {
                if (attachment.BundleManifestSha256 != request.ExpectedBundleManifestSha256)
                    throw new InvalidOperationException("Active deployment changed; refresh before promoting the roll candidate.");
                if (attachment.CandidateBundleManifestPath is null || !string.Equals(attachment.CandidateBundleManifestSha256,
                        request.CandidateBundleManifestSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("This roll candidate is not staged on this Host.");
                ExecutionBundle.ReadManifest(attachment.CandidateBundleManifestPath, attachment.CandidateBundleManifestSha256!);
                attachment = attachment with
                {
                    BundleManifestPath = attachment.CandidateBundleManifestPath,
                    BundleManifestSha256 = attachment.CandidateBundleManifestSha256,
                    CandidateBundleManifestPath = null,
                    CandidateBundleManifestSha256 = null,
                };
            }
            var manifest = ExecutionBundle.ReadManifest(attachment.BundleManifestPath!, attachment.BundleManifestSha256!);
            var active = new HostContract.HostActiveDeployment(request.ClusterId, manifest.Revision,
                attachment.BundleManifestSha256!, attachment,
                gateways.GetAll().SingleOrDefault(spec => spec.ClusterId == request.ClusterId), manifest.RequiredHosts,
                manifest.Relay is null ? null : relays?.GetAll().SingleOrDefault(spec => spec.ClusterId == request.ClusterId),
                manifest.Storage is null ? null : storages?.GetAll().SingleOrDefault(spec => spec.ClusterId == request.ClusterId));
            if (!promoted)
            {
                attachments.Apply(attachment);
                Console.WriteLine($"Cluster {request.ClusterId}: roll candidate {manifest.Revision} is the active bundle now");
            }
            // Also on a replay, in case the Host stopped between the two writes.
            string path = Path.Combine(DirectoryPath, ExecutionBundle.Hash(Encoding.UTF8.GetBytes(request.ClusterId)) + ".json");
            if (Read(path) is { Applied: true } previous && previous.Deployment.BundleManifestSha256 != active.BundleManifestSha256)
                Write(path, previous with { Deployment = active });
            return active;
        }
        finally { gate.Release(); }
    }

    /// <summary>SE-2095: stages a roll candidate next to the active bundle (or previews it, or clears it with null
    /// candidate fields). The candidate's files are verified and classified (<see cref="RollCandidates"/>); staging
    /// refuses a candidate a roll cannot carry. Clearing refuses while a node runs from the candidate.</summary>
    internal async Task<HostContract.HostRollCandidateStatus> StageCandidateAsync(HostContract.HostRollCandidate request,
        bool preview, SemaphoreSlim gate, CancellationToken token)
    {
        HostContract.HostAttachmentSpec Attachment()
        {
            var attachment = attachments.GetAll().SingleOrDefault(a => a.ClusterId == request.ClusterId)
                ?? throw new InvalidOperationException("The cluster is not attached to this Host.");
            if (attachment.BundleManifestPath is null || attachment.BundleManifestSha256 != request.ExpectedBundleManifestSha256)
                throw new InvalidOperationException("Active deployment changed; refresh before staging a roll candidate.");
            return attachment;
        }
        var attachment = Attachment();
        var active = ExecutionBundle.ReadManifest(attachment.BundleManifestPath!, attachment.BundleManifestSha256!);
        HostContract.HostRollCandidateStatus status = new(request.ClusterId, hostId, active.Revision, null, null, [], []);
        string? revision = null;
        if (request.CandidateBundleManifestPath is not null && request.CandidateBundleManifestSha256 is not null)
        {
            // Outside the execution gate: this hashes the whole candidate, and the executor keeps polling meanwhile.
            var candidate = ExecutionBundle.Load(request.CandidateBundleManifestPath, request.CandidateBundleManifestSha256);
            revision = candidate.Manifest.Revision;
            status = RollCandidates.Classify(hostId, request.ClusterId, active, attachment.BundleManifestPath!,
                candidate.Manifest, request.CandidateBundleManifestPath, request.CandidateBundleManifestSha256.ToLowerInvariant());
        }
        if (preview) return status;
        if (status.Refusals.Length != 0)
            throw new InvalidOperationException("A roll cannot carry this candidate: " + string.Join("; ", status.Refusals));
        await gate.WaitAsync(token);
        try
        {
            attachment = Attachment();
            if (attachment.CandidateBundleManifestSha256 is { } staged
                && !staged.Equals(request.CandidateBundleManifestSha256, StringComparison.OrdinalIgnoreCase)
                && nodes.RunsBundle(request.ClusterId, staged))
                throw new InvalidOperationException("A node still runs from the staged roll candidate; roll it back first.");
            attachments.Apply(attachment with
            {
                CandidateBundleManifestPath = request.CandidateBundleManifestPath,
                CandidateBundleManifestSha256 = request.CandidateBundleManifestSha256,
            });
        }
        finally { gate.Release(); }
        Console.WriteLine(revision is null ? $"Cluster {request.ClusterId}: roll candidate cleared"
            : $"Cluster {request.ClusterId}: roll candidate {revision} staged next to {active.Revision} ({string.Join(", ", status.Components)})");
        return status;
    }

    /// <summary>Stops supervising a deleted cluster: its attachment, Gateway spec and deployment record move
    /// to state/detached/. Fenced like activation: every process must be verifiably stopped. Runtime data,
    /// launch records and snapshots stay where they are. Repeating it after a crash finishes the move.</summary>
    internal HostContract.HostClusterDetach Detach(string clusterId, string expectedHash)
    {
        // The ID names a directory below.
        if (clusterId.Length == 0 || clusterId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Cluster ID must contain only letters, digits, underscores, and hyphens");
        var attachment = attachments.GetAll().SingleOrDefault(a => a.ClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase));
        var spec = gateways.GetAll().SingleOrDefault(g => g.ClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase));
        clusterId = attachment?.ClusterId ?? spec?.ClusterId ?? clusterId; // the deployment record is keyed on the exact ID
        string path = Path.Combine(DirectoryPath, ExecutionBundle.Hash(Encoding.UTF8.GetBytes(clusterId)) + ".json");
        Transaction? transaction = Read(path);
        if (transaction is { Applied: false })
            throw new InvalidOperationException("An interrupted activation must be recovered before the cluster is detached.");
        string? current = attachment?.BundleManifestSha256 ?? spec?.BundleManifestSha256 ?? transaction?.Deployment.BundleManifestSha256;
        if (!string.Equals(current ?? "", expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Active deployment changed; refresh before detaching the cluster.");
        if (spec is not null && spec.Goal != HostContract.GatewayGoal.Off)
            throw new InvalidOperationException("The Gateway goal must be Off before the cluster is detached.");
        var relaySpec = relays?.GetAll().SingleOrDefault(g => g.ClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase));
        if (relaySpec is not null && relaySpec.Goal != HostContract.GatewayGoal.Off)
            throw new InvalidOperationException("The region relay goal must be Off before the cluster is detached.");
        try
        {
            nodes.EnsureStopped(clusterId);
            gateway.EnsureStopped(clusterId);
            relay?.EnsureStopped(clusterId);
            storage?.EnsureStopped(clusterId);
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException("Every node, the Gateway, the region relay and the storage service must be verifiably stopped before the cluster is detached.");
        }
        if (attachment is null && spec is null && transaction is null)
            return new(clusterId, [], null);
        if (attachment is not null && attachments.IsConfigured(clusterId)) // the Host config would bring it back
            throw new InvalidOperationException("This attachment comes from the Host configuration file; remove it there.");
        string archive = Path.Combine(stateDirectory, "detached", $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{clusterId}");
        Directory.CreateDirectory(archive);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(archive,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var detached = new List<string>();
        if (attachments.Detach(clusterId, archive)) detached.Add("attachment");
        if (gateways.Detach(clusterId, archive)) detached.Add("gateway");
        if (relays?.Detach(clusterId, archive) == true) detached.Add("relay");
        if (storages?.Detach(clusterId, archive) == true) detached.Add("storage");
        if (transaction is not null)
        {
            File.Move(path, Path.Combine(archive, "deployment.json"));
            detached.Add("deployment");
        }
        Console.Error.WriteLine($"cluster={clusterId} detached {string.Join(", ", detached)} to {archive}");
        return new(clusterId, detached.ToArray(), archive);
    }

    /// <summary>Removes what the Host keeps of a deleted cluster once its retention has ended: the named
    /// preparation workspaces with their runtime, and its snapshots, detached and launch records. Refused while the
    /// Host still supervises the cluster or a workspace serves an attachment. Paths that are not preparation
    /// workspaces are an operator's directories and stay. Returns the workspaces removed.</summary>
    internal string[] ReleaseDeleted(string clusterId, string[] workspaces)
    {
        if (clusterId.Length == 0 || clusterId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Cluster ID must contain only letters, digits, underscores, and hyphens");
        if (attachments.GetAll().Any(a => a.ClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase))
            || gateways.GetAll().Any(g => g.ClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase))
            || relays?.GetAll().Any(g => g.ClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase)) == true
            || storages?.GetAll().Any(g => g.ClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase)) == true || IsManaged(clusterId))
            throw new InvalidOperationException("Detach the deleted cluster before releasing its data.");
        nodes.EnsureStopped(clusterId);
        gateway.EnsureStopped(clusterId);
        relay?.EnsureStopped(clusterId);
        storage?.EnsureStopped(clusterId);
        string conversions = Path.GetFullPath(Path.Combine(stateDirectory, "conversions"));
        var used = attachments.GetAll().Where(a => a.BundleManifestPath is not null).SelectMany(a =>
        {
            var manifest = ExecutionBundle.ReadManifest(a.BundleManifestPath!, a.BundleManifestSha256!);
            return new[] { a.BundleManifestPath!, manifest.ArtifactRoot, manifest.RuntimeRoot };
        }).OfType<string>().ToArray();
        var removed = new List<string>();
        foreach (string workspace in workspaces.Distinct())
        {
            if (!Path.IsPathFullyQualified(workspace) || Path.GetFullPath(workspace) != workspace || Path.GetDirectoryName(workspace) != conversions
                || !Guid.TryParseExact(Path.GetFileName(workspace), "N", out _) || !Directory.Exists(workspace)
                || (File.GetAttributes(workspace) & FileAttributes.ReparsePoint) != 0) continue;
            if (used.Any(p => p == workspace || p.StartsWith(workspace + "/", StringComparison.Ordinal)))
                throw new InvalidOperationException($"Workspace {workspace} serves an attached cluster.");
            Quasar.ClusterDeployment.ClusterStagingSweep.DeleteTree(workspace);
            removed.Add(workspace);
        }
        Units.Delete(clusterId);
        string snapshots = Path.Combine(stateDirectory, "snapshots", ExecutionBundle.Hash(Encoding.UTF8.GetBytes(clusterId)));
        if (Directory.Exists(snapshots)) Quasar.ClusterDeployment.ClusterStagingSweep.DeleteTree(snapshots);
        string detached = Path.Combine(stateDirectory, "detached");
        if (Directory.Exists(detached))
            foreach (string record in Directory.EnumerateDirectories(detached, "*-" + clusterId))
                if (Path.GetFileName(record).Split('-', 2)[1] == clusterId) Directory.Delete(record, true);
        // A failed launch record stays in the Host status, and a cluster that gets this ID again reads its slots' records.
        string launches = Path.Combine(stateDirectory, "launch-records");
        if (Directory.Exists(launches))
            foreach (string record in Directory.EnumerateFiles(launches, "*.json"))
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllBytes(record));
                    if (document.RootElement.TryGetProperty("clusterId", out var id) && id.GetString() == clusterId) File.Delete(record);
                }
                catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { }
        foreach (string kind in new[] { "gateway", "relay", "storage" })
        {
            string gatewayLaunch = Path.Combine(stateDirectory, kind + "-launch-records", ExecutionBundle.Hash(Encoding.UTF8.GetBytes(clusterId)) + ".json");
            if (File.Exists(gatewayLaunch)) File.Delete(gatewayLaunch);
        }
        Console.Error.WriteLine($"cluster={clusterId} released {removed.Count} workspaces of the deleted cluster");
        return removed.ToArray();
    }

    // Starting a process means nothing of this Host is in flight. Called before the command server starts.
    internal static void SweepStaging(string stateDirectory)
    {
        static void Report(string message) => Console.Error.WriteLine("storage: " + message);
        DateTime now = DateTime.UtcNow;
        try
        {
            string conversions = Path.Combine(stateDirectory, "conversions");
            string[] staging = [".stage-*", ".transfer-*", ".world-*"];
            foreach (string inputs in new[] { "installations", "mods", "worlds" })
                Quasar.ClusterDeployment.ClusterStagingSweep.Sweep(Path.Combine(conversions, inputs), now, Report, staging);
            if (Directory.Exists(conversions))
                foreach (string workspace in Directory.EnumerateDirectories(conversions).Where(p => Guid.TryParseExact(Path.GetFileName(p), "N", out _)))
                {
                    // Recover has already run: a resumed restore finished or paused, and staging starts over on a retry.
                    Quasar.ClusterDeployment.ClusterStagingSweep.Sweep(workspace, now, Report, ".restore-*");
                    if (!Directory.EnumerateFileSystemEntries(workspace).Any()) Directory.Delete(workspace);
                }
            string snapshots = Path.Combine(stateDirectory, "snapshots");
            if (Directory.Exists(snapshots))
                foreach (string cluster in Directory.EnumerateDirectories(snapshots))
                    Quasar.ClusterDeployment.ClusterStagingSweep.Sweep(cluster, now, Report, "*.upload-*", "*.tmp");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Report("sweep stopped: " + error.Message); }
    }

    internal bool IsManaged(string clusterId) => File.Exists(Path.Combine(DirectoryPath,
        ExecutionBundle.Hash(Encoding.UTF8.GetBytes(clusterId)) + ".json"));

    private static Transaction? Read(string path) => !File.Exists(path) ? null
        : JsonSerializer.Deserialize<Transaction>(File.ReadAllBytes(path), Json)
            ?? throw new InvalidDataException("Deployment transaction is empty.");

    private static void Write(string path, Transaction value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.GetDirectoryName(path)!,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        { stream.Write(JsonSerializer.SerializeToUtf8Bytes(value, Json)); stream.Flush(true); }
        File.Move(temporary, path, true);
    }
}
