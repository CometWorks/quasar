using System.Text.Json;
using System.Text.Json.Nodes;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Host;

internal static class DeploymentSelfTest
{
    internal static void Run()
    {
        CredentialInstallation();
        LocalWorldModsRequired();
        ProfileContentUpdate();
        WorldFilesUpdate();
        WorldUnitConversion();
        ModStorageSeeding();
        RegionHostModStorage();
        StandbyWorldAuthority();
        ConfigurationReferenceRetention();
        SteamClientLibraryInstallation();
        OnlineSnapshot();
        ModLinksAndLeanSnapshots();
        ClusterDetach();
        DeletedClusterRelease();
        StagingSweepAndOrphanArchives();
        Assert(
            HostShutdown.ParseSystemdSeconds("2min") == 120
                && HostShutdown.ParseSystemdSeconds("1min 30s") == 90
                && HostShutdown.ParseSystemdSeconds("500ms\n") == 0.5
                && HostShutdown.ParseSystemdSeconds("infinity") is null
                && HostShutdown.ParseSystemdSeconds("5s junk") is null,
            "systemd time span parsing"
        );
        string root = Path.Combine(Path.GetTempPath(), "host-deployment-" + Guid.NewGuid());
        try
        {
            string config = Path.Combine(root, "config");
            string runtime = Path.Combine(root, "runtime");
            string state = Path.Combine(root, "state");
            Directory.CreateDirectory(Path.Combine(config, "seed"));
            File.WriteAllText(Path.Combine(config, "seed/world.dat"), "original world");
            var manifest = new BundleManifest(
                1,
                "revision-1",
                [],
                [],
                RuntimeRoot: runtime,
                ConfigFiles:
                [
                    new(
                        "seed/world.dat",
                        ExecutionBundle.Hash(
                            File.ReadAllBytes(Path.Combine(config, "seed/world.dat"))
                        )
                    ),
                ],
                InitialDirectories: new() { ["world"] = "seed" },
                ClusterId: "cluster",
                HostId: "host",
                StorageFormats: new()
                {
                    ["world"] = "test-v1",
                    ["registry"] = "test-v1",
                    ["plugins"] = "test-v1",
                }
            );
            AssertThrows(() =>
                ExecutionBundle.RequireCompatibleStorage(null, manifest.StorageFormats)
            );
            AssertThrows(() =>
                ExecutionBundle.RequireCompatibleStorage(
                    new() { ["world"] = "test-v2" },
                    manifest.StorageFormats
                )
            );
            string path = Path.Combine(config, "bundle.json");
            File.WriteAllBytes(
                path,
                JsonSerializer.SerializeToUtf8Bytes(
                    manifest,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                )
            );
            string hash = ExecutionBundle.Hash(File.ReadAllBytes(path));
            // Invalid state files are ignored with a message; they must not abort the Host.
            Directory.CreateDirectory(Path.Combine(state, "attachments"));
            Directory.CreateDirectory(Path.Combine(state, "gateways"));
            File.WriteAllText(
                Path.Combine(state, "attachments/invalid.json"),
                "{\"clusterId\":\"\",\"gatewayUrl\":\"nowhere\"}"
            );
            File.WriteAllBytes(Path.Combine(state, "gateways/torn.json"), []);
            var attachments = new AttachmentStore(state, []);
            var gateways = new GatewaySpecStore(state);
            Assert(
                attachments.GetAll().Length == 0 && gateways.GetAll().Length == 0,
                "invalid state file was loaded"
            );
            File.Delete(Path.Combine(state, "attachments/invalid.json"));
            File.Delete(Path.Combine(state, "gateways/torn.json"));
            var activation = new DeploymentActivation(
                state,
                "host",
                attachments,
                gateways,
                new NodeActualizer(state, "host"),
                new GatewayActualizer(state, "host")
            );
            var request = new HostContract.HostDeploymentActivation(
                "cluster",
                null,
                path,
                hash,
                "http://127.0.0.1:29416",
                "EXECUTOR_TOKEN"
            );
            var active = activation.Apply(request);
            Assert(
                activation.CheckRecovery("cluster", hash).HostId == "host",
                "wrong recovery Host"
            );
            AssertThrows(() => activation.CheckRecovery("cluster", "wrong"));
            string pendingLaunch = Path.Combine(state, "launch-records/pending.json");
            Directory.CreateDirectory(Path.GetDirectoryName(pendingLaunch)!);
            var pending = new LaunchRecord(
                1,
                "cluster",
                "slot",
                "attempt",
                null,
                null,
                null,
                "revision-1",
                hash,
                "unused",
                "unused",
                runtime,
                null,
                null,
                DateTimeOffset.UtcNow,
                LaunchStatus.Launching,
                null
            );
            File.WriteAllBytes(
                pendingLaunch,
                JsonSerializer.SerializeToUtf8Bytes(
                    pending,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                )
            );
            AssertThrows(() => activation.CheckRecovery("cluster", hash));
            // A final-state record whose PID now belongs to an unrelated live process (this one) proves nothing is running.
            void WriteLaunch(LaunchRecord record) =>
                File.WriteAllBytes(
                    pendingLaunch,
                    JsonSerializer.SerializeToUtf8Bytes(
                        record,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    )
                );
            var reused = pending with
            {
                ProcessId = Environment.ProcessId,
                ProcessStartedAt = DateTimeOffset.UtcNow.AddDays(-1),
            };
            foreach (var final in new[] { LaunchStatus.Gone, LaunchStatus.Failed })
            {
                WriteLaunch(reused with { Status = final });
                Assert(
                    activation.CheckRecovery("cluster", hash).HostId == "host",
                    "reused PID of a final launch record blocked recovery"
                );
            }
            if (OperatingSystem.IsLinux())
            {
                string identity =
                    ProcessIdentity.Capture(Environment.ProcessId)
                    ?? throw new InvalidOperationException("process identity unavailable");
                Assert(
                    ProcessIdentity.Matches(identity, Environment.ProcessId) == true,
                    "own process identity did not match"
                );
                // Same PID, another boot or start tick: the recorded process is gone, not an unmanaged conflict.
                WriteLaunch(
                    reused with
                    {
                        Status = LaunchStatus.Running,
                        ProcessIdentity = "00000000-0000-0000-0000-000000000000/1",
                    }
                );
                Assert(
                    activation.CheckRecovery("cluster", hash).HostId == "host",
                    "reused PID after reboot blocked recovery"
                );
                WriteLaunch(
                    reused with
                    {
                        Status = LaunchStatus.Running,
                        ProcessIdentity = identity[..(identity.IndexOf('/') + 1)] + "1",
                    }
                );
                Assert(
                    activation.CheckRecovery("cluster", hash).HostId == "host",
                    "reused PID within one boot blocked recovery"
                );
                // A matching identity is a live process even when the wall clock moved; recovery stays blocked.
                WriteLaunch(
                    reused with
                    {
                        Status = LaunchStatus.Running,
                        ProcessIdentity = identity,
                    }
                );
                AssertThrows(() => activation.CheckRecovery("cluster", hash));
            }
            File.Delete(pendingLaunch);
            Assert(active == activation.Apply(request), "activation replay changed identity");
            Assert(!Directory.Exists(runtime), "activation initialized mutable data prematurely");
            AssertThrows(() =>
                activation.Apply(request with { ExpectedBundleManifestSha256 = "wrong" })
            );
            var bundle = ExecutionBundle.Load(path, hash);
            bundle.InitializeData("cluster");
            string world = Path.Combine(runtime, "world/world.dat");
            File.WriteAllText(world, "saved world");
            bundle.InitializeData("cluster");
            Assert(
                File.ReadAllText(world) == "saved world",
                "warm seed replay overwrote saved data"
            );
            // SE-3067: a restore left only the save files of a slot that comes back; also after a crash between the
            // rename and the seed.
            string restoreMarker = Path.Combine(runtime, ".quasar-restore.json");
            File.WriteAllText(restoreMarker, "{\"activated\":true}");
            foreach (string left in new[] { "world", "world.restored" })
            {
                Directory.Delete(Path.Combine(runtime, "world"), true);
                Directory.CreateDirectory(Path.Combine(runtime, left, "cluster/saves"));
                File.WriteAllText(Path.Combine(runtime, left, "cluster/saves/unit.mps"), "unit");
                File.WriteAllText(Path.Combine(runtime, left, "ImageGen.cfg"), "kept");
                bundle.InitializeData("cluster");
                Assert(
                    File.Exists(world)
                        && File.ReadAllText(world) != "saved world"
                        && File.ReadAllText(Path.Combine(runtime, "world/cluster/saves/unit.mps")) == "unit"
                        && File.ReadAllText(Path.Combine(runtime, "world/ImageGen.cfg")) == "kept"
                        && !Directory.Exists(Path.Combine(runtime, "world.restored")),
                    "a slot with restored save files was not seeded, or lost them"
                );
            }
            File.Delete(Path.Combine(runtime, "world/.quasar-seed.json"));
            Directory.CreateDirectory(Path.Combine(runtime, "world/Saves"));
            AssertThrows(() => bundle.InitializeData("cluster")); // a world without provenance stays refused
            Directory.Delete(Path.Combine(runtime, "world"), true);
            File.Delete(restoreMarker);
            bundle.InitializeData("cluster");
            // Emulate a crash after intent/attachment write, before the completed marker.
            string transaction = Directory
                .GetFiles(Path.Combine(state, "deployments"), "*.json")
                .Single();
            var json = JsonNode.Parse(File.ReadAllText(transaction))!;
            json["applied"] = false;
            File.WriteAllText(transaction, json.ToJsonString());
            activation.Recover();
            Assert(
                JsonNode.Parse(File.ReadAllText(transaction))!["applied"]!.GetValue<bool>(),
                "pending activation was not recovered"
            );
            string slot = Path.Combine(runtime, "slot");
            Directory.CreateDirectory(slot);
            Directory.CreateDirectory(Path.Combine(config, "plugin-config"));
            File.WriteAllText(Path.Combine(config, "plugin-config/loader.json"), "first");
            var node = new NodeSpawnSpec(
                "regular",
                CometWorks.ClusterGateway.AdminContract.V1.NodeRole.Regular,
                "node",
                "unused",
                "unused",
                [],
                [],
                [],
                ConfigurationSeed: "plugin-config"
            );
            var configManifest = manifest with
            {
                ConfigFiles =
                [
                    new("plugin-config/loader.json", ExecutionBundle.Hash("first"u8.ToArray())),
                ],
            };
            ExecutionBundle.PrepareNodeConfiguration(path, configManifest, node, slot, "cluster");
            string privateFile = Path.Combine(slot, "config/plugin-state.db");
            File.WriteAllText(privateFile, "durable plugin state");
            Directory.CreateDirectory(Path.Combine(slot, "config/empty-private"));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(privateFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllText(Path.Combine(config, "plugin-config/loader.json"), "second");
            configManifest = configManifest with
            {
                ConfigFiles =
                [
                    new("plugin-config/loader.json", ExecutionBundle.Hash("second"u8.ToArray())),
                ],
            };
            ExecutionBundle.PrepareNodeConfiguration(path, configManifest, node, slot, "cluster");
            Assert(
                File.ReadAllText(privateFile) == "durable plugin state",
                "deployment discarded private plugin state"
            );
            Assert(
                File.ReadAllText(Path.Combine(slot, "config/loader.json")) == "second",
                "deployment did not update loader config"
            );
            // Crash between the two directory renames must retain plugin-owned state.
            Directory.Move(Path.Combine(slot, "config"), Path.Combine(slot, "config.previous"));
            ExecutionBundle.PrepareNodeConfiguration(path, configManifest, node, slot, "cluster");
            Assert(
                File.ReadAllText(privateFile) == "durable plugin state",
                "configuration recovery discarded private state"
            );
            Environment.SetEnvironmentVariable("EXECUTOR_TOKEN", "old-fixture-token");
            Environment.SetEnvironmentVariable("RESTORED_EXECUTOR_TOKEN", "new-fixture-token");
            try
            {
                var snapshots = new DeploymentSnapshots(
                    state,
                    "host",
                    attachments,
                    new NodeActualizer(state, "host"),
                    new GatewayActualizer(state, "host")
                );
                var saved = snapshots.Capture(
                    new("cluster", Guid.NewGuid(), hash, new string('f', 64))
                );
                Assert(
                    saved
                        == snapshots.Capture(
                            new("cluster", saved.SnapshotId, hash, new string('f', 64))
                        ),
                    "snapshot replay changed archive identity"
                );
                AssertThrows(() =>
                    snapshots.Capture(new("cluster", saved.SnapshotId, hash, new string('e', 64)))
                );
                File.WriteAllText(privateFile, "new state after backup");
                string candidatePath = Path.Combine(config, "candidate.json");
                File.WriteAllBytes(
                    candidatePath,
                    JsonSerializer.SerializeToUtf8Bytes(
                        manifest with
                        {
                            Revision = "restored",
                        },
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    )
                );
                string candidateHash = ExecutionBundle.Hash(File.ReadAllBytes(candidatePath));
                var restore = new HostContract.HostSnapshotRestore(
                    "cluster",
                    Guid.NewGuid(),
                    saved.SnapshotId,
                    saved.ArchiveSha256,
                    candidatePath,
                    candidateHash,
                    "RESTORED_EXECUTOR_TOKEN"
                );
                AssertThrows(() =>
                    snapshots.Restore(
                        restore with
                        {
                            CandidateExecutorTokenEnvironmentVariable = "EXECUTOR_TOKEN",
                        }
                    )
                );
                AssertThrows(() =>
                    snapshots.Restore(
                        restore with
                        {
                            CandidateManifestPath = path,
                            CandidateManifestSha256 = hash,
                        }
                    )
                );
                Assert(
                    File.ReadAllText(privateFile) == "new state after backup",
                    "rejected restore mutated runtime data"
                );
                snapshots.Restore(restore, preview: true);
                Assert(
                    File.ReadAllText(privateFile) == "new state after backup",
                    "restore preview mutated runtime data"
                );
                // SE-2027: the preview keeps its verified staging for the restore; a marker that doesn't match is not trusted.
                string staging = Path.Combine(
                    Path.GetDirectoryName(runtime)!,
                    ".restore-" + restore.RestoreId.ToString("N")
                );
                Assert(
                    File.Exists(staging + ".preview.json"),
                    "restore preview did not keep its verified staging"
                );
                File.WriteAllText(Path.Combine(staging, "sentinel"), "stale");
                File.WriteAllText(staging + ".preview.json", "{}");
                snapshots.Restore(restore, preview: true);
                Assert(
                    !File.Exists(Path.Combine(staging, "sentinel")),
                    "restore preview reused a staging it did not verify"
                );
                File.WriteAllText(Path.Combine(staging, "sentinel"), "reused");
                string older = runtime + ".before-restore-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(Path.Combine(older, "locked"));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(
                        Path.Combine(older, "locked"),
                        UnixFileMode.UserRead | UnixFileMode.UserExecute
                    );
                snapshots.Restore(restore);
                Assert(
                    File.Exists(Path.Combine(runtime, "sentinel")),
                    "restore extracted the snapshot again after its preview"
                );
                File.Delete(Path.Combine(runtime, "sentinel"));
                Assert(
                    !File.Exists(staging + ".preview.json"),
                    "restore left its preview marker behind"
                );
                Assert(!Directory.Exists(older), "restore kept an older previous runtime");
                Assert(
                    File.ReadAllText(privateFile) == "durable plugin state",
                    "restore lost private plugin state"
                );
                Assert(
                    Directory.Exists(Path.Combine(slot, "config/empty-private")),
                    "restore lost empty plugin directory"
                );
                if (!OperatingSystem.IsWindows())
                    Assert(
                        File.GetUnixFileMode(privateFile)
                            == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                        "restore changed private file permissions"
                    );
                AssertThrows(() => bundle.InitializeData("cluster"));
                var restored = activation.Apply(
                    request with
                    {
                        ExpectedBundleManifestSha256 = hash,
                        BundleManifestPath = candidatePath,
                        BundleManifestSha256 = candidateHash,
                        ExecutorTokenEnvironmentVariable = "RESTORED_EXECUTOR_TOKEN",
                    }
                );
                snapshots.Restore(restore); // Response-loss replay, even after activation.
                ExecutionBundle.Load(candidatePath, candidateHash).InitializeData("cluster");
                Assert(
                    Directory.Exists(
                        runtime + ".before-restore-" + restore.RestoreId.ToString("N")
                    ),
                    "restore discarded previous runtime"
                );
            }
            finally
            {
                Environment.SetEnvironmentVariable("EXECUTOR_TOKEN", null);
                Environment.SetEnvironmentVariable("RESTORED_EXECUTOR_TOKEN", null);
            }
            File.WriteAllText(Path.Combine(config, "seed/world.dat"), "tampered seed");
            AssertThrows(() => ExecutionBundle.Load(path, hash));
            VerifiedHashCache(root);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    // #1397: a node's mods are hard links to the read-only seed (a store object in production); a snapshot leaves
    // them out with the handover-diff dumps, and activating the restored deployment writes them again.
    private static void ModLinksAndLeanSnapshots()
    {
        if (!OperatingSystem.IsLinux())
            return;
        string root = Path.Combine(
            Path.GetTempPath(),
            "host-mod-links-" + Guid.NewGuid().ToString("N")
        );
        string runtime = Path.Combine(root, "runtime"),
            state = Path.Combine(root, "state"),
            slot = "node-1";
        string data = Path.Combine(
            runtime,
            "nodes",
            ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(slot))[..24],
            "data"
        );
        string variable = "QUASAR_TEST_MOD_LINKS_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable + "_OLD", "old-fixture-token");
        Environment.SetEnvironmentVariable(variable + "_NEW", "new-fixture-token");
        const string Settings =
            "<MyObjectBuilder_Checkpoint><Settings><SyncDistance>3000</SyncDistance></Settings>"
            + "<Mods><ModItem><Name>111.sbm</Name><PublishedFileId>111</PublishedFileId></ModItem></Mods></MyObjectBuilder_Checkpoint>";
        try
        {
            (string Path, string Hash) Bundle(string revision, bool pinsMods = true)
            {
                string config = Path.Combine(root, revision);
                var files = new Dictionary<string, string>
                {
                    ["seed/world/Sandbox.sbc"] = Settings,
                    [$"seed/{slot}/ClusterNode.cfg"] = "node settings",
                    [$"seed/{slot}/Mods/111.sbm/Data.sbc"] = "mod payload",
                    ["seed/world/Mods/111.sbm/Data.sbc"] = "mod payload",
                    [$"config/{slot}/config.xml"] = "<config />",
                    [$"config/{slot}/Local/plugin/plugin.dll"] = "plugin",
                };
                foreach (var (relative, text) in files)
                {
                    string file = Path.Combine(config, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, text);
                }
                // Production seeds reference read-only store objects (ClusterContentStore.AdoptAsync).
                foreach (
                    string seeded in new[]
                    {
                        $"seed/{slot}/Mods/111.sbm/Data.sbc",
                        "seed/world/Mods/111.sbm/Data.sbc",
                    }
                )
                    File.SetUnixFileMode(
                        Path.Combine(config, seeded),
                        UnixFileMode.UserRead | UnixFileMode.GroupRead
                    );
                var node = new NodeSpawnSpec(
                    slot,
                    Admin.NodeRole.Regular,
                    slot,
                    "unused",
                    "",
                    [],
                    new() { ["CLUSTER_WORLD_ID"] = "world-1" },
                    [],
                    ConfigurationSeed: $"config/{slot}"
                );
                var manifest = new BundleManifest(
                    1,
                    revision,
                    [],
                    [node],
                    RuntimeRoot: runtime,
                    ConfigFiles: files
                        .Keys.Select(relative => new BundleFile(
                            relative,
                            ExecutionBundle.Hash(File.ReadAllBytes(Path.Combine(config, relative)))
                        ))
                        .ToArray(),
                    InitialDirectories: new()
                    {
                        [Path.GetRelativePath(runtime, data)] = $"seed/{slot}",
                        ["world"] = "seed/world",
                    },
                    ClusterId: "cluster",
                    HostId: "host",
                    StorageFormats: new()
                    {
                        ["world"] = "test-v1",
                        ["registry"] = "test-v1",
                        ["plugins"] = "test-v1",
                    },
                    ProfileContent: pinsMods
                        ? new(
                            "seed/world/Sandbox.sbc",
                            ["111"],
                            new() { [slot] = $"seed/{slot}/Mods" }
                        )
                        : null
                );
                string path = Path.Combine(config, "bundle.json");
                File.WriteAllBytes(
                    path,
                    JsonSerializer.SerializeToUtf8Bytes(
                        manifest,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    )
                );
                return (path, ExecutionBundle.Hash(File.ReadAllBytes(path)));
            }
            var first = Bundle("first");
            var attachments = new AttachmentStore(state, []);
            var activation = new DeploymentActivation(
                state,
                "host",
                attachments,
                new GatewaySpecStore(state),
                new NodeActualizer(state, "host"),
                new GatewayActualizer(state, "host")
            );
            var request = new HostContract.HostDeploymentActivation(
                "cluster",
                null,
                first.Path,
                first.Hash,
                "http://127.0.0.1:29416",
                variable + "_OLD"
            );
            activation.Apply(request);
            ExecutionBundle.Load(first.Path, first.Hash).InitializeData("cluster");
            string mod = Path.Combine(data, "Mods/111.sbm/Data.sbc");
            Assert(
                File.ReadAllText(mod) == "mod payload"
                    && Quasar.ClusterDeployment.ClusterContentStore.ReferenceCount(mod) == 2,
                "the first seed copied a read-only mod file instead of linking it"
            );
            Assert(
                Quasar.ClusterDeployment.ClusterContentStore.ReferenceCount(
                    Path.Combine(data, "ClusterNode.cfg")
                ) == 1,
                "the first seed linked a writable node file"
            );
            Directory.CreateDirectory(Path.Combine(data, "cluster/handover-diff"));
            File.WriteAllText(
                Path.Combine(data, "cluster/handover-diff/7-a-source.xml.gz"),
                "diagnostic dump"
            );
            File.WriteAllText(Path.Combine(data, "Mods/111.sbm/Data.sbcB5"), "cache the DS wrote");
            // SE-1348: what the restore or the next start writes again stays out too, plugin-owned files do not.
            string node = Path.GetDirectoryName(data)!;
            var firstBundle = ExecutionBundle.Load(first.Path, first.Hash);
            ExecutionBundle.PrepareNodeConfiguration(
                first.Path,
                firstBundle.Manifest,
                firstBundle.Manifest.Nodes[0],
                node,
                "cluster"
            );
            foreach (
                string relative in new[]
                {
                    "config/Local/plugin/state.json",
                    "config/Preloader/Sandbox.Game.dll",
                    "config/info.log",
                    "data/NativeWrapperCache/libHavok.so",
                    "data/Performance/Cache/code.bin",
                    "data/Performance/settings.xml",
                    "data/SpaceEngineersDedicated_1.log",
                    "data/cluster/saves/P-1/g1-s1.mps",
                }
            )
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(node, relative))!);
                File.WriteAllText(Path.Combine(node, relative), relative);
            }
            Directory.CreateDirectory(Path.Combine(runtime, "gateway"));
            File.WriteAllText(Path.Combine(runtime, "gateway/gateway.log"), "gateway log");
            string worldMod = Path.Combine(runtime, "world/Mods/111.sbm/Data.sbc");
            Assert(
                Quasar.ClusterDeployment.ClusterContentStore.ReferenceCount(worldMod) == 2,
                "the world seed did not link its mod"
            );

            var snapshots = new DeploymentSnapshots(
                state,
                "host",
                attachments,
                new NodeActualizer(state, "host"),
                new GatewayActualizer(state, "host")
            );
            var saved = snapshots.Capture(
                new("cluster", Guid.NewGuid(), first.Hash, new string('f', 64))
            );
            var names = new List<string>();
            using (
                var reader = new System.Formats.Tar.TarReader(
                    File.OpenRead(snapshots.ArchivePath("cluster", saved.SnapshotId))
                )
            )
                while (reader.GetNextEntry() is { } entry)
                    names.Add(entry.Name);
            Assert(
                names.Any(name => name.EndsWith("/data/ClusterNode.cfg", StringComparison.Ordinal))
                    && names.Any(name =>
                        name.StartsWith("runtime/world/", StringComparison.Ordinal)
                    )
                    && !names.Any(name =>
                        name.Contains("/data/Mods") || name.Contains("handover-diff")
                    ),
                "snapshot entries: " + string.Join(", ", names)
            );
            string[] kept =
            [
                "config/.quasar-config.json",
                "config/Local/plugin/",
                "config/Local/plugin/state.json",
                "data/Performance/settings.xml",
                "data/cluster/saves/P-1/g1-s1.mps",
            ];
            string[] dropped =
            [
                "config/config.xml",
                "config/Local/plugin/plugin.dll",
                "config/Preloader",
                "config/info.log",
                "data/NativeWrapperCache",
                "data/Performance/Cache",
                "data/SpaceEngineersDedicated_1.log",
            ];
            string nodeEntry = "runtime/" + Path.GetRelativePath(runtime, node) + "/";
            Assert(
                kept.All(name => names.Contains(nodeEntry + name))
                    && !names.Any(name =>
                        name.StartsWith("runtime/world/Mods", StringComparison.Ordinal)
                        || name == "runtime/gateway/gateway.log"
                        || dropped.Any(left =>
                            name.StartsWith(nodeEntry + left, StringComparison.Ordinal)
                        )
                    ),
                "lean snapshot entries: " + string.Join(", ", names)
            );
            using (
                var reader = new System.Formats.Tar.TarReader(
                    File.OpenRead(snapshots.ArchivePath("cluster", saved.SnapshotId))
                )
            )
                while (reader.GetNextEntry() is { } entry)
                    if (entry.Name == "snapshot.json")
                    {
                        var recorded = JsonNode.Parse(entry.DataStream!)!;
                        Assert(
                            recorded["schemaVersion"]!.GetValue<int>() == 4
                                && recorded["reseededMods"]!
                                    .AsArray()
                                    .Select(x => x!.GetValue<string>())
                                    .SequenceEqual(["world/Mods"])
                                && recorded["pinnedConfig"]!.AsArray().Single()!.GetValue<string>()
                                    + "/"
                                    == Path.GetRelativePath(runtime, node) + "/config/"
                                && recorded["regenerated"]!.AsArray().Count > 0,
                            "snapshot.json does not say what it left out: "
                                + recorded.ToJsonString()
                        );
                    }

            var bare = Bundle("bare", pinsMods: false);
            try
            {
                snapshots.Restore(
                    new(
                        "cluster",
                        Guid.NewGuid(),
                        saved.SnapshotId,
                        saved.ArchiveSha256,
                        bare.Path,
                        bare.Hash,
                        variable + "_NEW"
                    ),
                    preview: true
                );
                Assert(
                    false,
                    "a deployment that does not pin the mods restored a snapshot without them"
                );
            }
            catch (InvalidDataException error) when (error.Message.Contains("does not pin")) { }
            var restored = Bundle("restored");
            snapshots.Restore(
                new(
                    "cluster",
                    Guid.NewGuid(),
                    saved.SnapshotId,
                    saved.ArchiveSha256,
                    restored.Path,
                    restored.Hash,
                    variable + "_NEW"
                )
            );
            Assert(
                !Directory.Exists(Path.Combine(data, "Mods"))
                    && File.ReadAllText(Path.Combine(data, "ClusterNode.cfg")) == "node settings",
                "restore did not take the node data without its mods"
            );
            Assert(
                File.ReadAllText(worldMod) == "mod payload"
                    && Quasar.ClusterDeployment.ClusterContentStore.ReferenceCount(worldMod) == 2,
                "restore did not link the world's mods again from the candidate seed"
            );
            Assert(
                !File.Exists(Path.Combine(node, "config/Local/plugin/plugin.dll"))
                    && File.ReadAllText(Path.Combine(node, "config/Local/plugin/state.json")) != "",
                "restore did not take the node configuration without its pinned plugins"
            );
            var restoredBundle = ExecutionBundle.Load(restored.Path, restored.Hash);
            ExecutionBundle.PrepareNodeConfiguration(
                restored.Path,
                restoredBundle.Manifest,
                restoredBundle.Manifest.Nodes[0],
                node,
                "cluster"
            );
            Assert(
                File.ReadAllText(Path.Combine(node, "config/Local/plugin/plugin.dll")) == "plugin"
                    && File.ReadAllText(Path.Combine(node, "config/config.xml")) == "<config />"
                    && File.Exists(Path.Combine(node, "config/Local/plugin/state.json")),
                "the start after a restore did not write the node's pinned configuration again"
            );
            activation.Apply(
                request with
                {
                    ExpectedBundleManifestSha256 = first.Hash,
                    BundleManifestPath = restored.Path,
                    BundleManifestSha256 = restored.Hash,
                    ExecutorTokenEnvironmentVariable = variable + "_NEW",
                }
            );
            Assert(
                File.ReadAllText(mod) == "mod payload"
                    && Quasar.ClusterDeployment.ClusterContentStore.ReferenceCount(mod) == 2,
                "activating the restored deployment did not link the node's mods again"
            );

            // SE-2097: a confirmed roll candidate becomes the active bundle without a stop, and the activation record
            // follows it, so the next full-stop activation fences against the promoted bundle.
            var promoted = Bundle("promoted");
            attachments.Apply(
                attachments.GetAll().Single() with
                {
                    CandidateBundleManifestPath = promoted.Path,
                    CandidateBundleManifestSha256 = promoted.Hash,
                }
            );
            var gate = new SemaphoreSlim(1, 1);
            var promotion = new HostContract.HostRollPromotion(
                "cluster",
                restored.Hash,
                promoted.Hash
            );
            AssertThrows(() =>
                activation
                    .PromoteCandidateAsync(
                        promotion with
                        {
                            ExpectedBundleManifestSha256 = first.Hash,
                        },
                        gate,
                        default
                    )
                    .GetAwaiter()
                    .GetResult()
            );
            var active = activation
                .PromoteCandidateAsync(promotion, gate, default)
                .GetAwaiter()
                .GetResult();
            var attached = attachments.GetAll().Single();
            Assert(
                active.Revision == "promoted"
                    && active.BundleManifestSha256 == promoted.Hash
                    && attached.BundleManifestSha256 == promoted.Hash
                    && attached.BundleManifestPath == promoted.Path
                    && attached.CandidateBundleManifestSha256 is null,
                "the promotion did not make the candidate the active bundle"
            );
            Assert(
                activation
                    .PromoteCandidateAsync(promotion, gate, default)
                    .GetAwaiter()
                    .GetResult()
                    .BundleManifestSha256 == promoted.Hash,
                "a replayed promotion did not answer the promoted bundle"
            );
            Assert(
                activation
                    .Apply(
                        request with
                        {
                            ExpectedBundleManifestSha256 = promoted.Hash,
                            BundleManifestPath = first.Path,
                            BundleManifestSha256 = first.Hash,
                        },
                        preview: true
                    )
                    .Revision == "first",
                "the next activation did not fence against the promoted bundle"
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable + "_OLD", null);
            Environment.SetEnvironmentVariable(variable + "_NEW", null);
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    // An online snapshot of a running Gateway Host: the registry copy replaces the live database, temporary
    // names, sockets and the export area stay out, and the one-pass archive ends with its manifest.
    private static void OnlineSnapshot()
    {
        string root = Path.Combine(Path.GetTempPath(), "host-online-snapshot-" + Guid.NewGuid());
        string variable = "QUASAR_TEST_ONLINE_EXECUTOR_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "fixture-token");
        try
        {
            string runtime = Path.Combine(root, "runtime"),
                state = Path.Combine(root, "state");
            void Write(string relative, string text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(runtime, relative))!);
                File.WriteAllText(Path.Combine(runtime, relative), text);
            }
            Write("gateway/registry/registry.db", "live");
            Write("gateway/registry/registry.db-wal", "wal");
            Write("gateway/registry/events.jsonl", "events");
            Write("gateway/exports/registry-op1/registry.db", "copy");
            Write("gateway/exports/artifacts.json", "{}");
            Write("gateway/gateway-relay.sock", "socket");
            Write("nodes/one/data/cluster/saves/P-1/g1-s1.mps", "save");
            Write("nodes/one/data/cluster/saves/P-1/.g1-s2.mps.node-1.0123.tmp", "in flight");
            Write("nodes/one/data/cluster/saves/P-1/g1-s3.mps.node-1.part", "partial");
            Write("nodes/one/data/node.log", "log");
            Write("nodes/one/data/cluster/handover-diff/7-a-source.xml.gz", "diagnostic dump");
            Directory.CreateDirectory(Path.Combine(root, "config"));
            string path = Path.Combine(root, "config/bundle.json");
            var manifest = new BundleManifest(
                1,
                "revision-1",
                [],
                [],
                new GatewaySpawnSpec("gateway", "{runRoot}", [], []),
                RuntimeRoot: runtime,
                ClusterId: "cluster",
                HostId: "host"
            );
            File.WriteAllBytes(
                path,
                JsonSerializer.SerializeToUtf8Bytes(
                    manifest,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                )
            );
            string hash = ExecutionBundle.Hash(File.ReadAllBytes(path));
            var attachments = new AttachmentStore(
                state,
                [new("cluster", "http://127.0.0.1:29416", variable, path, hash, runtime)]
            );
            var snapshots = new DeploymentSnapshots(
                state,
                "host",
                attachments,
                new NodeActualizer(state, "host"),
                new GatewayActualizer(state, "host")
            );
            var request = new HostContract.HostSnapshotRequest(
                "cluster",
                Guid.NewGuid(),
                hash,
                new string('f', 64),
                Online: true,
                RegistryArtifactId: "registry-op1",
                RegistrySha256: ExecutionBundle.Hash("copy"u8.ToArray()),
                BytesPerSecond: 1 << 30
            );
            AssertThrows(() =>
                snapshots.Capture(request with { RegistryArtifactId = null, RegistrySha256 = null })
            );
            AssertThrows(() =>
                snapshots.Capture(request with { RegistrySha256 = new string('0', 64) })
            );
            AssertThrows(() => snapshots.Capture(request with { BytesPerSecond = 0 }));
            var saved = snapshots.Capture(request);
            string archive = snapshots.ArchivePath("cluster", saved.SnapshotId);
            var entries = new List<(string Name, byte[] Data)>();
            using (var reader = new System.Formats.Tar.TarReader(File.OpenRead(archive)))
                while (reader.GetNextEntry() is { } entry)
                {
                    using var data = new MemoryStream();
                    entry.DataStream?.CopyTo(data);
                    entries.Add((entry.Name, data.ToArray()));
                }
            var names = entries.Select(e => e.Name).ToHashSet();
            Assert(entries[^1].Name == "snapshot.json", "online snapshot manifest is not last");
            Assert(
                System.Text.Encoding.UTF8.GetString(
                    entries.Single(e => e.Name == "runtime/gateway/registry/registry.db").Data
                ) == "copy",
                "online snapshot did not take the registry copy"
            );
            Assert(
                names.SetEquals([
                    "snapshot.json",
                    "runtime/gateway/",
                    "runtime/gateway/registry/",
                    "runtime/gateway/exports/",
                    "runtime/nodes/",
                    "runtime/nodes/one/",
                    "runtime/nodes/one/data/",
                    "runtime/nodes/one/data/cluster/",
                    "runtime/nodes/one/data/cluster/saves/",
                    "runtime/nodes/one/data/cluster/saves/P-1/",
                    "runtime/gateway/registry/registry.db",
                    "runtime/gateway/registry/events.jsonl",
                    "runtime/nodes/one/data/cluster/saves/P-1/g1-s1.mps",
                ]),
                "online snapshot entries: " + string.Join(", ", names.Order())
            );
            Assert(
                saved == snapshots.Capture(request),
                "online snapshot replay changed archive identity"
            );

            // Archives of earlier Hosts start with a schema 2 manifest; they must stay readable.
            var legacy = JsonNode.Parse(entries[^1].Data)!;
            legacy["schemaVersion"] = 2;
            string old = Path.Combine(root, "legacy.tar");
            using (var output = File.Create(old))
            using (var writer = new System.Formats.Tar.TarWriter(output))
            {
                writer.WriteEntry(
                    new System.Formats.Tar.PaxTarEntry(
                        System.Formats.Tar.TarEntryType.RegularFile,
                        "snapshot.json"
                    )
                    {
                        DataStream = new MemoryStream(
                            System.Text.Encoding.UTF8.GetBytes(legacy.ToJsonString())
                        ),
                    }
                );
                using var reader = new System.Formats.Tar.TarReader(File.OpenRead(archive));
                while (reader.GetNextEntry() is { } entry)
                    if (entry.Name != "snapshot.json")
                        writer.WriteEntry(entry);
            }
            Assert(
                snapshots.Describe(old, "cluster", saved.SnapshotId).SnapshotId == saved.SnapshotId,
                "schema 2 snapshot is unreadable"
            );

            // Tiny files spend most of the archive on tar headers, padding and the manifest.
            for (int i = 0; i < 128; i++)
                Write($"nodes/one/data/tiny-{i}", "x");
            var limited = request with { SnapshotId = Guid.NewGuid(), BytesPerSecond = 1 << 20 };
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var smallFiles = snapshots.Capture(limited);
            Assert(
                elapsed.Elapsed.TotalSeconds
                    >= (double)smallFiles.ArchiveBytes / limited.BytesPerSecond - 0.025,
                "an online snapshot exceeded its byte rate on small files"
            );

            // QSR-26: a 273,000 file runtime wrote a 67 MB manifest, which the old 64 MiB cap refused to read back.
            string large = Path.Combine(root, "large.tar");
            using (var output = File.Create(large))
            using (var writer = new System.Formats.Tar.TarWriter(output))
            {
                using (var reader = new System.Formats.Tar.TarReader(File.OpenRead(archive)))
                    while (reader.GetNextEntry() is { } entry)
                        if (entry.Name != "snapshot.json")
                            writer.WriteEntry(entry);
                byte[] padded =
                [
                    .. entries[^1].Data,
                    .. Enumerable.Repeat((byte)' ', 65 * 1024 * 1024),
                ];
                writer.WriteEntry(
                    new System.Formats.Tar.PaxTarEntry(
                        System.Formats.Tar.TarEntryType.RegularFile,
                        "snapshot.json"
                    )
                    {
                        DataStream = new MemoryStream(padded),
                    }
                );
            }
            Assert(
                snapshots.Describe(large, "cluster", saved.SnapshotId).SnapshotId
                    == saved.SnapshotId,
                "a manifest over 64 MiB is unreadable"
            );

            // SE-2035: a runtime over the file cap is refused before any archive is written.
            int cap = DeploymentSnapshots.MaxManifestFiles;
            DeploymentSnapshots.MaxManifestFiles = 3;
            try
            {
                var over = request with { SnapshotId = Guid.NewGuid() };
                string refused = "";
                try
                {
                    snapshots.Capture(over);
                }
                catch (InvalidDataException error)
                {
                    refused = error.Message;
                }
                Assert(
                    refused.Contains("too many files")
                        && refused.Contains("at most 3")
                        && refused.Contains("producing too many files"),
                    "an over-cap runtime was not refused up front: " + refused
                );
                string overPath = snapshots.ArchivePath("cluster", over.SnapshotId);
                Assert(
                    !File.Exists(overPath)
                        && !File.Exists(overPath + ".tmp")
                        && !File.Exists(overPath + ".tmp.manifest"),
                    "an over-cap capture left an archive behind"
                );
                // A snapshot taken under a higher cap is refused with the setting to change.
                refused = "";
                try
                {
                    snapshots.Describe(
                        snapshots.ArchivePath("cluster", smallFiles.SnapshotId),
                        "cluster",
                        smallFiles.SnapshotId
                    );
                }
                catch (InvalidDataException error)
                {
                    refused = error.Message;
                }
                Assert(
                    refused.Contains("this Host allows") && refused.Contains("maxSnapshotFiles"),
                    "an over-cap snapshot was not refused by name: " + refused
                );
            }
            finally
            {
                DeploymentSnapshots.MaxManifestFiles = cap;
            }
            Assert(
                DeploymentSnapshots.MaxManifestFiles == 1_000_000
                    && DeploymentSnapshots.MaxManifestBytes == 1_000_000 * 1024L,
                "the default snapshot caps are not 1,000,000 files and 1,024,000,000 bytes"
            );

            // An archive this Host cannot read is taken again, not refused on every retry of its capture.
            var broken = request with
            {
                SnapshotId = Guid.NewGuid(),
            };
            File.WriteAllText(snapshots.ArchivePath("cluster", broken.SnapshotId), "not a tar");
            Assert(
                snapshots.Capture(broken).SnapshotId == broken.SnapshotId,
                "an unreadable archive was not captured again"
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static void LocalWorldModsRequired()
    {
        string variable = "QUASAR_TEST_MOD_LOADING_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "0");
        try
        {
            var attachment = new HostContract.HostAttachmentSpec(
                "cluster",
                "http://gateway",
                "TOKEN",
                "/bundle.json",
                new('a', 64),
                Path.GetTempPath()
            );
            foreach (var role in new[] { Admin.NodeRole.Regular, Admin.NodeRole.WorldAuthority })
            {
                var plan = new Admin.NodePlan(
                    "slot",
                    "host",
                    role,
                    Admin.NodeGoal.Wanted,
                    Admin.NodeObservation.Missing,
                    null,
                    Admin.IncumbentAction.None,
                    null,
                    0,
                    null,
                    null,
                    null,
                    null,
                    0,
                    false,
                    true
                );
                var spec = new NodeSpawnSpec(
                    "slot",
                    role,
                    "node",
                    "runtime",
                    "",
                    [],
                    new() { ["CLUSTER_LOCAL_WORLD_MODS"] = "0" },
                    [],
                    SecretEnvironment: new() { ["CLUSTER_LOCAL_WORLD_MODS"] = variable }
                );
                var start = NodeActualizer.CreateStartInfo(
                    attachment,
                    plan,
                    spec,
                    Path.GetTempPath(),
                    Path.GetTempPath(),
                    "ready",
                    "attempt",
                    "runtime",
                    "revision"
                );
                Assert(
                    start.Environment["CLUSTER_LOCAL_WORLD_MODS"] == "1",
                    "managed node can enable Workshop downloads on recycle"
                );
                var defaultStart = NodeActualizer.CreateStartInfo(
                    attachment,
                    plan,
                    spec with
                    {
                        Environment = [],
                        SecretEnvironment = null,
                    },
                    Path.GetTempPath(),
                    Path.GetTempPath(),
                    "ready",
                    "attempt",
                    "runtime",
                    "revision"
                );
                Assert(
                    defaultStart.Environment["CLUSTER_LOCAL_WORLD_MODS"] == "1",
                    "managed node can download Workshop mods by omitting the setting"
                );
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    private static void ConfigurationReferenceRetention()
    {
        string state = Path.Combine(
            Path.GetTempPath(),
            "configuration-retention-" + Guid.NewGuid().ToString("N")
        );
        string first = Path.Combine(state, "conversions/first/configuration"),
            next = Path.Combine(state, "conversions/next/configuration");
        string runtime = Path.Combine(state, "conversions/runtime");
        try
        {
            Directory.CreateDirectory(runtime);
            File.WriteAllText(Path.Combine(runtime, "world"), "live world");
            foreach (string directory in new[] { first, next })
            {
                Directory.CreateDirectory(directory);
                File.WriteAllBytes(
                    Path.Combine(directory, "bundle.json"),
                    JsonSerializer.SerializeToUtf8Bytes(
                        new BundleManifest(
                            1,
                            "revision",
                            [],
                            [],
                            RuntimeRoot: runtime,
                            ClusterId: "demo"
                        ),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    )
                );
                DeploymentConfigurationReferences.Track(state, "demo", directory);
            }
            DeploymentConfigurationReferences.Retain(state, "demo", [next], [first]);
            Assert(
                Directory.Exists(first) && Directory.Exists(next),
                "active configuration was not retained"
            );
            DeploymentConfigurationReferences.Retain(state, "demo", [next], []);
            Assert(
                !Directory.Exists(first) && Directory.Exists(next),
                "unused configuration was not pruned"
            );
            DeploymentConfigurationReferences.Retain(state, "demo", [], []);
            Assert(
                !Directory.Exists(next)
                    && File.ReadAllText(Path.Combine(runtime, "world")) == "live world",
                "runtime was affected by configuration pruning"
            );
        }
        finally
        {
            if (Directory.Exists(state))
                Directory.Delete(state, true);
        }
    }

    // #1313: a staged world seed revision updates the preserved worlds' Storage files at activation, and only those.
    // The activation of a units release converts a partition registry with the packaged tools (faked here).
    private static void WorldUnitConversion()
    {
        string root = Path.Combine(Path.GetTempPath(), "host-units-" + Guid.NewGuid().ToString("N"));
        try
        {
            string state = Path.Combine(root, "state"), runtime = Path.Combine(root, "runtime");
            string registry = Path.Combine(runtime, "gateway/registry/registry.db");
            string save = Path.Combine(runtime, "nodes/a/data/1.mps");
            void Put(string file, string content)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, content);
            }
            (string Path, string Hash) Bundle(string revision, bool units)
            {
                string artifacts = Path.Combine(root, "artifacts", revision);
                Put(Path.Combine(artifacts, "Package/cli/managed_deployment.py"), units ? "\"--convert-units\"" : "");
                Put(Path.Combine(artifacts, "Package/registry/ClusterRegistry.dll"), "");
                Put(Path.Combine(artifacts, "Package/tools/MagnetarWorld/MagnetarWorld.dll"), "");
                Directory.CreateDirectory(Path.Combine(artifacts, "Dependencies/payload/DedicatedServer/DedicatedServer64"));
                var manifest = new BundleManifest(1, revision, [], [],
                    new GatewaySpawnSpec("gateway", "{runRoot}", [], [], ReservedPorts: [29416]), artifacts,
                    RuntimeRoot: runtime, ClusterId: "cluster", HostId: "host",
                    StorageFormats: new() { ["world"] = "test-v1", ["registry"] = "test-v1", ["plugins"] = "test-v1" });
                string path = Path.Combine(root, "configurations", revision, "bundle.json");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web));
                return (path, ExecutionBundle.Hash(File.ReadAllBytes(path)));
            }
            string applyResult = "fails";
            int applies = 0;
            DeploymentActivation Host() => new(state, "host", new AttachmentStore(state, []), new GatewaySpecStore(state),
                new NodeActualizer(state, "host"), new GatewayActualizer(state, "host"))
            {
                Units = new(state)
                {
                    RunTool = (run, _) =>
                    {
                        if (run.Arguments[0] == "to-units")
                            Put(Path.Combine(run.Arguments[2], "result.json"), "{\"problems\":[],\"counts\":{\"units\":1,\"grids\":1}}");
                        else if (run.Arguments[1] == "plan")
                            Put(run.Arguments[3], JsonSerializer.Serialize(new { converted = File.ReadAllText(registry) == "units",
                                saves = new[] { new { id = "1", locations = new[] { save } } }, problems = Array.Empty<string>() }));
                        else
                        {
                            applies++;
                            File.WriteAllText(registry, applyResult == "works" ? "units" : "torn");
                            if (applyResult == "fails") return Task.FromResult((1, "no"));
                        }
                        return Task.FromResult((0, ""));
                    },
                },
            };
            HostContract.HostDeploymentActivation Request(string? expected, (string Path, string Hash) bundle) =>
                new("cluster", expected, bundle.Path, bundle.Hash, "http://127.0.0.1:29416", "EXECUTOR_TOKEN");
            void Refused(Action action)
            {
                try { action(); }
                catch (UnitConversionRefusedException) { return; }
                throw new InvalidOperationException("an activation that cannot convert the world was not refused");
            }

            var old = Bundle("old", false);
            var units = Bundle("units", true);
            var revert = Bundle("revert", false);
            Host().Apply(Request(null, old));
            Put(registry, "partitions");
            Put(save, "grid");
            Assert(Host().Apply(Request(old.Hash, units), preview: true, online: true).UnitConversion, "the dry run hides the conversion");
            Refused(() => Host().Apply(Request(old.Hash, units))); // not prepared

            Assert(Host().PrepareUnitConversionAsync(Request(old.Hash, units), default).GetAwaiter().GetResult().Required,
                "a partition world needs no conversion");
            Refused(() => Host().Apply(Request(old.Hash, units)));
            Assert(File.ReadAllText(registry) == "partitions", "a failed conversion left its registry behind");
            Host().Apply(Request(old.Hash, revert)); // The update's revert is not held up by the failed activation.

            // The Host dies inside the conversion: the record of the intent and a torn registry are left.
            Host().PrepareUnitConversionAsync(Request(revert.Hash, units), default).GetAwaiter().GetResult();
            string transaction = Directory.GetFiles(Path.Combine(state, "deployments"), "*.json").Single();
            string conversions = Directory.GetDirectories(Path.Combine(state, "unit-conversions")).Single();
            Put(Path.Combine(conversions, "registry-before/registry.db"), "partitions");
            Put(Path.Combine(conversions, "applying"), "\"" + units.Hash + "\"");
            File.Delete(registry); // Even while it was putting the copy back.
            applyResult = "works";
            applies = 0;
            var active = Host().Apply(Request(revert.Hash, units));
            Assert(applies == 1 && File.ReadAllText(registry) == "units", "an interrupted conversion was not started over");
            Assert(File.ReadAllText(Path.Combine(conversions, "registry-before/registry.db")) == "partitions"
                && !File.Exists(Path.Combine(conversions, "applying")), "the conversion kept no copy of the registry");

            // The Host dies after the conversion, before the activation is done: the replay does not convert again.
            var unfinished = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(transaction))!;
            unfinished["applied"] = false;
            File.WriteAllText(transaction, unfinished.ToJsonString());
            Host().Recover();
            Assert(applies == 1 && System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(transaction))!["applied"]!.GetValue<bool>(),
                "a converted world held up the replayed activation");
            Assert(active.Revision == "units", "wrong active revision");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void WorldFilesUpdate()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "host-world-files-" + Guid.NewGuid().ToString("N")
        );
        string runtime = Path.Combine(root, "runtime");
        const string mes = "Storage/1521905890.sbm_ModularEncountersSystems/Config-General.xml";
        const string other = "Storage/111.sbm_Other/state.dat";
        string[] slots = ["wa", "node-1", "spare-1", "unseeded"];
        string Data(string slot) =>
            Path.Combine(
                runtime,
                "nodes",
                ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(slot))[..24],
                "data"
            );
        var worlds = new List<string> { Path.Combine(runtime, "world") };
        foreach (string slot in slots.SkipLast(1))
            worlds.AddRange([
                Path.Combine(Data(slot), "premade-world"),
                Path.Combine(Data(slot), "Saves/world-1"),
            ]);
        try
        {
            foreach (string world in worlds)
            {
                Directory.CreateDirectory(Path.Combine(world, Path.GetDirectoryName(mes)!));
                Directory.CreateDirectory(Path.Combine(world, Path.GetDirectoryName(other)!));
                File.WriteAllText(Path.Combine(world, "Sandbox.sbc"), "<checkpoint/>");
                File.WriteAllText(
                    Path.Combine(world, mes),
                    "<MaxNpcGrids>100</MaxNpcGrids> rewritten by MES"
                );
                File.WriteAllText(Path.Combine(world, other), "runtime state");
            }
            (BundleManifest Manifest, string Path, string Hash) Bundle(
                string revision,
                string mesConfig
            )
            {
                string config = Path.Combine(root, revision);
                var files = new Dictionary<string, string>
                {
                    ["seed/world/Sandbox.sbc"] = "<checkpoint/>",
                    ["seed/world/" + mes] = mesConfig,
                    ["seed/world/" + other] = "imported state",
                };
                foreach (var (name, text) in files)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(config, name))!);
                    File.WriteAllText(Path.Combine(config, name), text);
                }
                var nodes = slots
                    .Select(slot => new NodeSpawnSpec(
                        slot,
                        slot == "wa" ? Admin.NodeRole.WorldAuthority : Admin.NodeRole.Regular,
                        slot,
                        "unused",
                        "",
                        [],
                        new() { ["CLUSTER_WORLD_ID"] = "world-1" },
                        []
                    ))
                    .ToArray();
                var manifest = new BundleManifest(
                    1,
                    revision,
                    [],
                    nodes,
                    RuntimeRoot: runtime,
                    InitialDirectories: new() { ["world"] = "seed/world" },
                    ConfigFiles: files
                        .Keys.Select(f => new BundleFile(
                            f,
                            ExecutionBundle.Hash(File.ReadAllBytes(Path.Combine(config, f)))
                        ))
                        .ToArray()
                );
                string path = Path.Combine(config, "bundle.json");
                File.WriteAllBytes(
                    path,
                    JsonSerializer.SerializeToUtf8Bytes(
                        manifest,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    )
                );
                return (manifest, path, ExecutionBundle.Hash(File.ReadAllBytes(path)));
            }
            bool All(string name, string text) =>
                worlds.All(w => File.ReadAllText(Path.Combine(w, name)) == text);
            var old = Bundle("old", "<MaxNpcGrids>100</MaxNpcGrids>");
            var staged = Bundle("staged", "<MaxNpcGrids>40</MaxNpcGrids>");
            var later = Bundle("later", "<MaxNpcGrids>40</MaxNpcGrids>");
            Assert(
                WorldFilesMigration.Changed(staged.Manifest, null).Length == 0,
                "a first deployment copied world files"
            );
            Assert(
                WorldFilesMigration.Changed(staged.Manifest, old.Manifest).SequenceEqual([mes]),
                "world file diff is wrong"
            );
            var candidate = ExecutionBundle.Load(staged.Path, staged.Hash);
            WorldFilesMigration.Apply(candidate, staged.Path, old.Manifest);
            WorldFilesMigration.Apply(candidate, staged.Path, old.Manifest); // Replayed activation.
            Assert(
                All(mes, "<MaxNpcGrids>40</MaxNpcGrids>"),
                "a node or the Gateway world missed the staged world file"
            );
            Assert(
                All(other, "runtime state"),
                "an unchanged Storage file was overwritten from the seed"
            );
            Assert(
                !Directory.Exists(Data("unseeded")),
                "world files created an unseeded node's data"
            );
            foreach (string world in worlds)
                File.WriteAllText(
                    Path.Combine(world, mes),
                    "<MaxNpcGrids>40</MaxNpcGrids> rewritten by MES"
                );
            WorldFilesMigration.Apply(
                ExecutionBundle.Load(later.Path, later.Hash),
                later.Path,
                staged.Manifest
            );
            Assert(
                All(mes, "<MaxNpcGrids>40</MaxNpcGrids> rewritten by MES"),
                "a later update with the same seed touched world files"
            );
            File.WriteAllText(Path.Combine(root, "staged", "seed/world", mes), "tampered");
            AssertThrows(() => WorldFilesMigration.Apply(candidate, staged.Path, old.Manifest));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    // #1281: before each node start, the node's mod Storage folders become the World Authority's copy.
    /// <summary>
    /// SE-2155: the warm standby World Authority. Its parked receipt (epoch 0) matches its launch, so the Host keeps it
    /// past its ready deadline; once promoted, the deadline counts from the promotion. With two World Authority slots
    /// the serving one's mod Storage is canonical, and the standby gets all three tiers of it.
    /// </summary>
    private static void StandbyWorldAuthority()
    {
        var spec = new NodeSpawnSpec(
            "wa-2",
            Admin.NodeRole.WorldAuthority,
            "wa-2",
            "unused",
            "",
            [],
            new() { ["CLUSTER_WORLD_ID"] = "world-1" },
            []
        );
        var launched = new LaunchRecord(
            1,
            "cluster",
            "wa-2",
            "attempt",
            "wa-2",
            null,
            null,
            "revision",
            "sha",
            "exe",
            "exe-sha",
            "run",
            42,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(-2),
            LaunchStatus.Running,
            null,
            LaunchedAtUptimeMs: Environment.TickCount64 - 7_200_000
        );
        var parked = new ReadyReceipt(
            1,
            "cluster",
            "wa-2",
            "attempt",
            "wa-2",
            0,
            "127.0.0.1:28701",
            42,
            "revision",
            Ready: false,
            Standby: true
        );
        Assert(
            NodeActualizer.ReceiptMatches(parked, "cluster", launched, spec),
            "a parked standby's receipt is refused"
        );
        Assert(
            !NodeActualizer.ReceiptMatches(
                parked with
                {
                    Standby = false,
                },
                "cluster",
                launched,
                spec
            ),
            "a receipt without an incarnation matched"
        );
        Assert(
            !NodeActualizer.ReceiptMatches(parked with { Epoch = 3 }, "cluster", launched, spec),
            "a standby receipt with an incarnation matched"
        );
        var standby = launched with { Standby = true };
        Assert(
            NodeActualizer.SinceStartup(standby) >= TimeSpan.FromHours(2),
            "the parked time is not the launch time"
        );
        var promoted = NodeActualizer.Admitted(standby, parked with { Standby = false, Epoch = 3 });
        Assert(
            !promoted.Standby
                && promoted.Epoch == 3
                && promoted.ReadyAt is null
                && NodeActualizer.SinceStartup(promoted) < TimeSpan.FromMinutes(1),
            "a promoted standby's ready deadline does not count from its promotion"
        );
        var ready = NodeActualizer.Admitted(
            promoted,
            parked with
            {
                Standby = false,
                Epoch = 3,
                Ready = true,
            }
        );
        Assert(
            ready.ReadyAt is not null && ready.UnparkedAtUptimeMs == promoted.UnparkedAtUptimeMs,
            "readiness is not recorded once"
        );

        string root = Path.Combine(Path.GetTempPath(), "host-standby-wa-" + Guid.NewGuid());
        string runtime = Path.Combine(root, "runtime");
        string Data(string slot) =>
            Path.Combine(
                runtime,
                "nodes",
                ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(slot))[..24],
                "data"
            );
        void Write(string slot, string path, string text)
        {
            string file = Path.Combine(Data(slot), path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        string Read(string slot, string path) =>
            File.Exists(Path.Combine(Data(slot), path))
                ? File.ReadAllText(Path.Combine(Data(slot), path))
                : "";
        try
        {
            NodeSpawnSpec[] nodes =
            [
                spec with
                {
                    SlotKey = "wa-1",
                    NodeId = "wa-1",
                },
                spec,
                spec with
                {
                    SlotKey = "node-1",
                    NodeId = "node-1",
                    Role = Admin.NodeRole.Regular,
                },
            ];
            var manifest = new BundleManifest(
                1,
                "revision",
                [],
                nodes,
                RuntimeRoot: runtime,
                ProfileContent: new ProfileContentManifest("seed/world/Sandbox.sbc", [], [])
            );
            foreach (string slot in new[] { "wa-1", "wa-2" })
            {
                Write(slot, "Saves/world-1/Storage/mod/config.xml", "written by " + slot);
                Write(slot, "Storage/global.dat", slot + " global");
            }
            Write("node-1", "premade-world/Sandbox.sbc", "<checkpoint/>");
            ModStorageSeed.Apply(manifest, nodes[2], "wa-2");
            ModStorageSeed.Apply(manifest, nodes[0], "wa-2");
            Assert(
                Read("node-1", "Saves/world-1/Storage/mod/config.xml") == "written by wa-2"
                    && Read("node-1", "Storage/global.dat") == "wa-2 global",
                "a node did not get the serving World Authority's Storage"
            );
            Assert(
                Read("wa-1", "Saves/world-1/Storage/mod/config.xml") == "written by wa-2"
                    && Read("wa-1", "premade-world/Storage/mod/config.xml") == "written by wa-2"
                    && Read("wa-1", "Storage/global.dat") == "wa-2 global",
                "the standby did not get the serving World Authority's Storage"
            );
            ModStorageSeed.Apply(manifest, nodes[1], "wa-2");
            Assert(
                Read("wa-2", "Storage/global.dat") == "wa-2 global",
                "the serving World Authority's Storage changed"
            );
            Write("wa-1", "Storage/global.dat", "wa-1 global again");
            ModStorageSeed.Apply(manifest, nodes[2]);
            Assert(
                Read("node-1", "Storage/global.dat") == "wa-1 global again",
                "without a serving World Authority the first slot is not canonical"
            );
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// SE-2648: a region host has no World Authority, so its nodes used to start with the seed's premade Storage only
    /// and an empty session Storage, and the mods there ran on defaults. The World Authority's Host exports its copy, the
    /// region host keeps it, and its nodes take it at start; a later export (a staged mod config) replaces it.
    /// </summary>
    private static void RegionHostModStorage()
    {
        string root = Path.Combine(Path.GetTempPath(), "host-region-mod-storage-" + Guid.NewGuid().ToString("N"));
        const string mes = "1521905890.sbm_ModularEncountersSystems";
        string Data(string runtime, string slot) =>
            Path.Combine(runtime, "nodes", ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(slot))[..24], "data");
        void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        string Read(string path) => File.Exists(path) ? File.ReadAllText(path) : "";
        try
        {
            var nodes = new[] { "wa", "main-node-0", "us-node-0" }
                .Select(slot => new NodeSpawnSpec(slot, slot == "wa" ? Admin.NodeRole.WorldAuthority : Admin.NodeRole.Regular,
                    slot, "unused", "", [], new() { ["CLUSTER_WORLD_ID"] = "world-1" }, []))
                .ToArray();
            string mainRuntime = Path.Combine(root, "main/runtime"), usRuntime = Path.Combine(root, "us/runtime");
            string usState = Path.Combine(root, "us/state");
            // As the packaged preparation writes them: each Host's bundle lists only the nodes that Host runs, so the
            // region host's has no World Authority.
            BundleManifest Manifest(string runtime) => new(1, "revision", [], runtime == usRuntime ? [nodes[2]] : nodes[..2],
                RuntimeRoot: runtime, ProfileContent: new ProfileContentManifest("seed/world/Sandbox.sbc", [], []));
            string wa = Data(mainRuntime, "wa"), us = Data(usRuntime, "us-node-0");
            Write(Path.Combine(wa, "premade-world/Storage/Octahedron/station-deployment.txt"), "staged");
            Write(Path.Combine(wa, "Saves/world-1/Storage/3816175430.sbm_TradeLanes/LaneRegistry.xml"), "lanes the WA wrote");
            Write(Path.Combine(wa, "Saves/world-1/Storage", mes, "Config-General.xml"), "WA config");
            Write(Path.Combine(wa, "Storage/global.dat"), "WA global");
            // The region node as the world seed prepares it: the template's premade Storage, nothing in its session.
            Write(Path.Combine(us, "premade-world/Sandbox.sbc"), "<checkpoint/>");
            Write(Path.Combine(us, "premade-world/Storage/Octahedron/station-deployment.txt"), "staged");
            Write(Path.Combine(us, "Saves/world-1/Storage", mes, "Config-General.xml"), "MES default");

            string Transfer()
            {
                string export = Path.Combine(root, "export-" + Guid.NewGuid().ToString("N"));
                Assert(ModStorageSeed.Export(Manifest(mainRuntime), null, export), "the World Authority's Host did not export its Storage");
                Assert(!ModStorageSeed.Export(Manifest(usRuntime), null, Path.Combine(root, "none")),
                    "a Host without the World Authority exported Storage");
                string archive = export + ".tar";
                string hash = Quasar.ClusterDeployment.ClusterWorldFiles.PackAsync(export, archive, default, requireCheckpoint: false)
                    .GetAwaiter().GetResult();
                string copies = ModStorageSeed.HostCopyRoot(usState, "cluster");
                using (var input = File.OpenRead(archive))
                    Quasar.ClusterDeployment.ClusterWorldFiles.UnpackAsync(input, hash, copies, default, requireCheckpoint: false)
                        .GetAwaiter().GetResult();
                ModStorageSeed.SetHostCopy(usState, "cluster", hash);
                return hash;
            }

            Transfer();
            ModStorageSeed.Apply(Manifest(usRuntime), nodes[2], null, ModStorageSeed.HostCopy(usState, "cluster"));
            string session = Path.Combine(us, "Saves/world-1/Storage");
            Assert(Read(Path.Combine(session, "Octahedron/station-deployment.txt")) == "staged"
                    && Read(Path.Combine(session, "3816175430.sbm_TradeLanes/LaneRegistry.xml")) == "lanes the WA wrote"
                    && Read(Path.Combine(session, mes, "Config-General.xml")) == "WA config"
                    && Read(Path.Combine(us, "premade-world/Storage", mes, "Config-General.xml")) == "WA config"
                    && Read(Path.Combine(us, "Storage/global.dat")) == "WA global",
                "a region node did not start with the World Authority's Storage");

            // A staged mod config, applied by the next update, reaches the region node through the next copy, at its
            // next start with the world it already has; what the node wrote meanwhile stays its own until then.
            Write(Path.Combine(session, mes, "Config-General.xml"), "first write on this node");
            Write(Path.Combine(wa, "Saves/world-1/Storage", mes, "Config-General.xml"), "WA config 2");
            string first = ModStorageSeed.HostCopy(usState, "cluster")!;
            Transfer();
            ModStorageSeed.Apply(Manifest(usRuntime), nodes[2], null, ModStorageSeed.HostCopy(usState, "cluster"));
            Assert(Read(Path.Combine(session, mes, "Config-General.xml")) == "WA config 2" && !Directory.Exists(first),
                "the next copy did not replace the region host's");
            Assert(new FileInfo(Path.Combine(session, mes, "Config-General.xml")).UnixFileMode.HasFlag(UnixFileMode.UserWrite),
                "the region node's mod Storage is read-only");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void ModStorageSeeding()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "host-mod-storage-" + Guid.NewGuid().ToString("N")
        );
        string runtime = Path.Combine(root, "runtime");
        const string mes = "1521905890.sbm_ModularEncountersSystems";
        string Data(string slot) =>
            Path.Combine(
                runtime,
                "nodes",
                ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(slot))[..24],
                "data"
            );
        void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        Dictionary<string, string> Hashes(string directory) =>
            !Directory.Exists(directory)
                ? []
                : Directory
                    .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                    .ToDictionary(
                        file => Path.GetRelativePath(directory, file),
                        file => ExecutionBundle.Hash(File.ReadAllBytes(file))
                    );
        bool Same(Dictionary<string, string> left, Dictionary<string, string> right) =>
            left.Count == right.Count
            && left.All(pair => right.TryGetValue(pair.Key, out var hash) && hash == pair.Value);
        try
        {
            var nodes = new[] { "wa", "node-1", "node-2" }
                .Select(slot => new NodeSpawnSpec(
                    slot,
                    slot == "wa" ? Admin.NodeRole.WorldAuthority : Admin.NodeRole.Regular,
                    slot,
                    "unused",
                    "",
                    [],
                    new() { ["CLUSTER_WORLD_ID"] = "world-1" },
                    []
                ))
                .ToArray();
            var manifest = new BundleManifest(
                1,
                "revision",
                [],
                nodes,
                RuntimeRoot: runtime,
                ProfileContent: new ProfileContentManifest("seed/world/Sandbox.sbc", [], [])
            );
            string wa = Data("wa"),
                node = Data("node-1"),
                fresh = Data("node-2");
            Write(Path.Combine(wa, "premade-world/Storage", mes, "Config-General.xml"), "seed");
            Write(Path.Combine(wa, "premade-world/Storage", mes, "Config-Grids.xml"), "seed grids");
            Write(
                Path.Combine(wa, "Saves/world-1/Storage", mes, "Config-General.xml"),
                "written by the WA"
            );
            Write(Path.Combine(wa, "Storage/111_Local/local.dat"), "WA local");
            Write(Path.Combine(wa, "Storage/global.dat"), "WA global");
            Write(Path.Combine(node, "premade-world/Storage", mes, "Config-General.xml"), "seed");
            Write(
                Path.Combine(node, "Saves/world-1/Storage", mes, "Config-General.xml"),
                "written by node-1"
            );
            Write(
                Path.Combine(node, "Saves/world-1/Storage/222_Node/only-here.dat"),
                "written by node-1"
            );
            Write(Path.Combine(node, "Storage/global.dat"), "node-1 global");
            Write(Path.Combine(fresh, "premade-world/Sandbox.sbc"), "<checkpoint/>");
            Directory.CreateDirectory(Path.Combine(node, "Saves/world-1/Storage.quasar-previous")); // An interrupted seed.

            ModStorageSeed.Apply(manifest with { ProfileContent = null }, nodes[1]);
            Assert(
                File.ReadAllText(Path.Combine(node, "Storage/global.dat")) == "node-1 global",
                "an unmanaged bundle seeded mod Storage"
            );

            foreach (var spec in nodes.Reverse())
                ModStorageSeed.Apply(manifest, spec);
            var canonical = new Dictionary<string, string>
            {
                [Path.Combine(mes, "Config-General.xml")] = ExecutionBundle.Hash(
                    "written by the WA"u8.ToArray()
                ),
                [Path.Combine(mes, "Config-Grids.xml")] = ExecutionBundle.Hash(
                    "seed grids"u8.ToArray()
                ),
            };
            foreach (
                string world in new[]
                {
                    Path.Combine(wa, "premade-world"),
                    Path.Combine(wa, "Saves/world-1"),
                    Path.Combine(node, "premade-world"),
                    Path.Combine(node, "Saves/world-1"),
                    Path.Combine(fresh, "premade-world"),
                }
            )
                Assert(
                    Same(Hashes(Path.Combine(world, "Storage")), canonical),
                    "world Storage differs from the WA's: " + world
                );
            Assert(
                Same(Hashes(Path.Combine(node, "Storage")), Hashes(Path.Combine(wa, "Storage")))
                    && Same(
                        Hashes(Path.Combine(fresh, "Storage")),
                        Hashes(Path.Combine(wa, "Storage"))
                    ),
                "local and global Storage differ from the WA's"
            );
            Assert(
                Hashes(Path.Combine(wa, "Storage")).Count == 2,
                "the WA's local and global Storage changed"
            );
            // #1349: a node's mods read world Storage in Saves/<world> already in its first LoadData.
            Assert(
                Same(Hashes(Path.Combine(fresh, "Saves/world-1/Storage")), canonical)
                    && Directory
                        .EnumerateFileSystemEntries(Path.Combine(fresh, "Saves/world-1"))
                        .Count() == 1,
                "a node's first start misses the WA's world Storage in its saved world"
            );
            Assert(
                !Directory
                    .EnumerateFileSystemEntries(node, "*.quasar-*", SearchOption.AllDirectories)
                    .Any()
                    && !Directory
                        .EnumerateFileSystemEntries(wa, "*.quasar-*", SearchOption.AllDirectories)
                        .Any(),
                "seeding left work folders"
            );

            // A node's own write stays in its process: its next start gets the WA's copy again.
            Write(
                Path.Combine(node, "Saves/world-1/Storage", mes, "Config-General.xml"),
                "written by node-1 again"
            );
            Write(Path.Combine(node, "Storage/global.dat"), "node-1 global again");
            ModStorageSeed.Apply(manifest, nodes[1]);
            Assert(
                Same(Hashes(Path.Combine(node, "Saves/world-1/Storage")), canonical)
                    && Same(
                        Hashes(Path.Combine(node, "Storage")),
                        Hashes(Path.Combine(wa, "Storage"))
                    ),
                "a node's write leaked into its next start"
            );

            // A WA without mod Storage leaves none on the node.
            Directory.Delete(Path.Combine(wa, "Storage"), true);
            Directory.Delete(Path.Combine(wa, "premade-world/Storage"), true);
            Directory.Delete(Path.Combine(wa, "Saves/world-1/Storage"), true);
            ModStorageSeed.Apply(manifest, nodes[1]);
            Assert(
                !Directory.Exists(Path.Combine(node, "Storage"))
                    && !Directory.Exists(Path.Combine(node, "premade-world/Storage"))
                    && !Directory.Exists(Path.Combine(node, "Saves/world-1/Storage")),
                "Storage the WA does not have stayed on a node"
            );
            Directory.Delete(Path.Combine(fresh, "Saves"), true);
            ModStorageSeed.Apply(manifest, nodes[2]);
            Assert(
                !Directory.Exists(Path.Combine(fresh, "Saves/world-1")),
                "seeding no Storage created a node's saved world"
            );

            if (!OperatingSystem.IsWindows())
            {
                Write(Path.Combine(wa, "Storage/global.dat"), "WA global");
                Directory.CreateDirectory(Path.Combine(node, "Storage"));
                Directory.CreateSymbolicLink(Path.Combine(node, "Storage/link"), root);
                AssertThrows(() => ModStorageSeed.Apply(manifest, nodes[1]));
                Assert(Directory.Exists(root), "seeding followed a link");
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static void ProfileContentUpdate()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "host-profile-content-" + Guid.NewGuid().ToString("N")
        );
        string runtime = Path.Combine(root, "runtime"),
            slot = "node-1";
        string data = Path.Combine(
            runtime,
            "nodes",
            ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(slot))[..24],
            "data"
        );
        static string Checkpoint(string id, string speed) =>
            $"<MyObjectBuilder_Checkpoint><Settings><SyncDistance>{speed}</SyncDistance><Unmodeled>keep</Unmodeled></Settings>"
            + $"<Mods><ModItem><Name>{id}.sbm</Name><PublishedFileId>{id}</PublishedFileId></ModItem></Mods>"
            + "<Entities>preserved</Entities></MyObjectBuilder_Checkpoint>";
        try
        {
            foreach (
                string directory in new[]
                {
                    Path.Combine(runtime, "world"),
                    Path.Combine(data, "premade-world"),
                    Path.Combine(data, "Saves/world-1"),
                }
            )
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(
                    Path.Combine(directory, "Sandbox.sbc"),
                    Checkpoint("111", "3000")
                );
            }
            File.WriteAllText(Path.Combine(data, ".quasar-seed.json"), "managed");
            Directory.CreateDirectory(Path.Combine(data, "Mods/111.sbm"));
            File.WriteAllText(Path.Combine(data, "Mods/.quasar-profile-mods"), "old");
            File.WriteAllText(Path.Combine(data, "Mods/111.sbm/Data.sbc"), "old mod");
            (string Path, string Hash) Bundle(
                string revision,
                string id,
                string speed,
                bool legacy = false
            )
            {
                string config = Path.Combine(root, revision);
                string settings = Path.Combine(config, "seed/world/Sandbox.sbc");
                string mod = Path.Combine(config, $"seed/{slot}/Mods/{id}.sbm/Data.sbc");
                Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
                Directory.CreateDirectory(Path.GetDirectoryName(mod)!);
                File.WriteAllText(settings, Checkpoint(id, speed));
                File.WriteAllText(mod, revision + " mod");
                var node = new NodeSpawnSpec(
                    slot,
                    Admin.NodeRole.Regular,
                    slot,
                    "unused",
                    "",
                    [],
                    new() { ["CLUSTER_WORLD_ID"] = "world-1" },
                    []
                );
                var manifest = new BundleManifest(
                    1,
                    revision,
                    [],
                    [node],
                    RuntimeRoot: runtime,
                    ClusterId: "cluster",
                    HostId: "host",
                    StorageFormats: new() { ["world"] = "test-v1", ["registry"] = "test-v1", ["plugins"] = "test-v1" },
                    ConfigFiles:
                    [
                        new(
                            "seed/world/Sandbox.sbc",
                            ExecutionBundle.Hash(File.ReadAllBytes(settings))
                        ),
                        new(
                            $"seed/{slot}/Mods/{id}.sbm/Data.sbc",
                            ExecutionBundle.Hash(File.ReadAllBytes(mod))
                        ),
                    ],
                    ProfileContent: legacy
                        ? null
                        : new(
                            "seed/world/Sandbox.sbc",
                            [id],
                            new() { [slot] = $"seed/{slot}/Mods" }
                        )
                );
                string path = Path.Combine(config, "bundle.json");
                File.WriteAllBytes(
                    path,
                    JsonSerializer.SerializeToUtf8Bytes(
                        manifest,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    )
                );
                return (path, ExecutionBundle.Hash(File.ReadAllBytes(path)));
            }
            var old = Bundle("old", "111", "3000");
            var next = Bundle("next", "222", "5000");
            var legacy = Bundle("legacy", "111", "3000", legacy: true);
            var candidate = ExecutionBundle.Load(next.Path, next.Hash);
            ProfileContentMigration.Apply(candidate, next.Path);
            ProfileContentMigration.Apply(candidate, next.Path);
            Assert(
                File.Exists(Path.Combine(data, "Mods/222.sbm/Data.sbc"))
                    && !Directory.Exists(Path.Combine(data, "Mods/111.sbm")),
                "profile mod payload was not replaced"
            );
            foreach (
                string directory in new[]
                {
                    Path.Combine(runtime, "world"),
                    Path.Combine(data, "premade-world"),
                    Path.Combine(data, "Saves/world-1"),
                }
            )
            {
                string updated = File.ReadAllText(Path.Combine(directory, "Sandbox.sbc"));
                Assert(
                    updated.Contains("<SyncDistance>5000</SyncDistance>")
                        && updated.Contains("222.sbm")
                        && updated.Contains("<Entities>preserved</Entities>")
                        && updated.Contains("<Unmodeled>keep</Unmodeled>"),
                    "profile update lost world state or missed settings"
                );
            }
            // A World Authority's checkpoint with more than 64 MiB of script data takes the new settings too.
            string large = Path.Combine(data, "Saves/world-1/Sandbox.sbc");
            File.WriteAllText(large, Checkpoint("111", "3000").Replace("preserved", new string('x', 65 * 1024 * 1024)));
            ProfileContentMigration.Apply(candidate, next.Path);
            Assert(
                new FileInfo(large).Length > 65 * 1024 * 1024
                    && File.ReadAllText(large).Contains("<SyncDistance>5000</SyncDistance>"),
                "profile update refused or cut a large checkpoint"
            );
            // SE-3323: what Apply would refuse, the dry run refuses while the cluster still runs.
            string state = Path.Combine(root, "state");
            var activation = new DeploymentActivation(state, "host", new AttachmentStore(state, []), new GatewaySpecStore(state),
                new NodeActualizer(state, "host"), new GatewayActualizer(state, "host"));
            void DryRun(bool online) => activation.Apply(
                new("cluster", null, next.Path, next.Hash, "http://127.0.0.1:29416", "EXECUTOR_TOKEN"), preview: true, online: online);
            void Refused(string what, Action breakIt, Action repair)
            {
                breakIt();
                string? message = null;
                try { DryRun(online: true); }
                catch (Exception error) when (error is InvalidDataException) { message = error.Message; }
                Assert(message is not null, "the dry run accepted " + what);
                // After the stop a restore, a recovery and a deletion ask the same way. They must not be held up.
                DryRun(online: false);
                bool applied = false;
                try { ProfileContentMigration.Apply(candidate, next.Path); applied = true; }
                catch (Exception error) when (error is InvalidDataException or System.Xml.XmlException) { }
                Assert(!applied, "the activation accepted " + what);
                repair();
                DryRun(online: true);
            }
            string good = Checkpoint("222", "5000");
            Refused("a checkpoint over 1 GiB",
                () => { using var file = new FileStream(large, FileMode.Open); file.SetLength((1L << 30) + 1); },
                () => File.WriteAllText(large, good));
            Refused("a cut checkpoint", () => File.WriteAllText(large, good[..^9]), () => File.WriteAllText(large, good));
            string other = Path.Combine(Path.GetDirectoryName(large)!, "SANDBOX_0_0_0_.sbs");
            Refused("a world without a checkpoint",
                () => File.Move(large, other), () => File.Move(other, large));
            string mark = Path.Combine(data, "Mods/.quasar-profile-mods");
            string marked = File.ReadAllText(mark);
            Refused("mods of unknown origin", () => File.Delete(mark), () => File.WriteAllText(mark, marked));
            if (!OperatingSystem.IsWindows())
                Refused("a link", () => File.CreateSymbolicLink(other, large), () => File.Delete(other));
            // A node that saves replaces its checkpoint at any time.
            using (var stop = new CancellationTokenSource())
            {
                var saving = Task.Run(() =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        File.Move(large, large + ".old");
                        File.WriteAllText(large + ".new", good);
                        File.Move(large + ".new", large);
                        File.Delete(large + ".old");
                        Thread.Sleep(5);
                    }
                });
                // A file that is gone when the scan looks at it is no link.
                var passing = Task.Run(() =>
                {
                    string temporary = Path.Combine(data, "passing.tmp");
                    while (!stop.IsCancellationRequested)
                    {
                        File.WriteAllText(temporary, "");
                        File.Delete(temporary);
                    }
                });
                try { for (int i = 0; i < 100; i++) ProfileContentMigration.Preview(candidate.Manifest); }
                finally { stop.Cancel(); Task.WaitAll(saving, passing); }
            }
            var legacyBundle = ExecutionBundle.Load(legacy.Path, legacy.Hash);
            AssertThrows(() => ProfileContentMigration.Validate(legacyBundle, legacy.Path));
            AssertThrows(() => ProfileContentMigration.Apply(legacyBundle, legacy.Path));
            ProfileContentMigration.Apply(ExecutionBundle.Load(old.Path, old.Hash), old.Path);
            Assert(
                File.Exists(Path.Combine(data, "Mods/111.sbm/Data.sbc"))
                    && File.ReadAllText(Path.Combine(runtime, "world/Sandbox.sbc"))
                        .Contains("<SyncDistance>3000</SyncDistance>"),
                "profile rollback did not restore the previous selection"
            );

            // #1349: a node that stopped before its first save has only the seeded mod Storage in Saves/<world>.
            string saved = Path.Combine(data, "Saves/world-1");
            Directory.Delete(saved, true);
            Directory.CreateDirectory(Path.Combine(saved, "Storage/111.sbm"));
            File.WriteAllText(Path.Combine(saved, "Storage/111.sbm/Config.xml"), "seeded");
            ProfileContentMigration.Apply(candidate, next.Path);
            Assert(
                Directory.EnumerateFileSystemEntries(saved).Count() == 1
                    && File.ReadAllText(Path.Combine(saved, "Storage/111.sbm/Config.xml"))
                        == "seeded",
                "profile update changed an unsaved world"
            );
            File.WriteAllText(Path.Combine(saved, "SANDBOX_0_0_0_.sbs"), "sectors");
            AssertThrows(() => ProfileContentMigration.Apply(candidate, next.Path));

            // SE-3067: only the save files a restore brought back for a slot that was gone: a new slot, not a refusal.
            // A world without provenance is refused by Validate, which runs before the cluster stops.
            Directory.Delete(data, true);
            Directory.CreateDirectory(Path.Combine(data, "cluster/saves"));
            AssertThrows(() => ProfileContentMigration.Validate(candidate, next.Path));
            File.WriteAllText(Path.Combine(runtime, ".quasar-restore.json"), "{\"activated\":true}");
            ProfileContentMigration.Apply(candidate, next.Path);
            Assert(Directory.EnumerateFileSystemEntries(data).Count() == 1, "activation changed restored save files");
            Directory.CreateDirectory(Path.Combine(data, "Saves/world-1"));
            AssertThrows(() => ProfileContentMigration.Validate(candidate, next.Path));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static void SteamClientLibraryInstallation()
    {
        string state = Path.Combine(
            Path.GetTempPath(),
            "host-steam-client-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            byte[] library = "steamclient"u8.ToArray();
            string hash = ExecutionBundle.Hash(library);
            var first = SteamClientLibrary
                .InstallAsync(state, hash, new MemoryStream(library), default)
                .GetAwaiter()
                .GetResult();
            Assert(
                first.Installed
                    && first.Path == Path.Combine(state, "steamclient/steamclient.so")
                    && File.ReadAllBytes(first.Path).SequenceEqual(library),
                "steamclient.so was not staged in the Host state folder"
            );
            var replay = SteamClientLibrary
                .InstallAsync(state, hash, new MemoryStream(library), default)
                .GetAwaiter()
                .GetResult();
            Assert(!replay.Installed, "identical steamclient.so was written again");
            AssertThrows(() =>
                SteamClientLibrary
                    .InstallAsync(
                        state,
                        ExecutionBundle.Hash("other"u8.ToArray()),
                        new MemoryStream(library),
                        default
                    )
                    .GetAwaiter()
                    .GetResult()
            );
            Assert(
                File.ReadAllBytes(first.Path).SequenceEqual(library)
                    && Directory.GetFiles(Path.GetDirectoryName(first.Path)!).Length == 1,
                "a rejected upload changed steamclient.so or left a staging file"
            );
        }
        finally
        {
            if (Directory.Exists(state))
                Directory.Delete(state, true);
        }
    }

    private static void CredentialInstallation()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "host-credentials-" + Guid.NewGuid().ToString("N")
        );
        string cluster = "test-" + Guid.NewGuid().ToString("N");
        string generation = Guid.NewGuid().ToString("N");
        string Ref(string purpose) =>
            HostContract.ManagedCredentialReference.Cluster(cluster, purpose);
        try
        {
            Directory.CreateDirectory(directory);
            var request = new HostContract.HostManagedCredentials(
                cluster,
                new('a', 64),
                new('b', 64),
                new() { ["one"] = new('c', 64), ["two"] = new('d', 64) }
            );
            HostCredentials.Install(directory, request);
            byte[] original = File.ReadAllBytes(Path.Combine(directory, "credentials.json"));
            string tokenFile = Path.Combine(directory, "credentials", cluster, "tokens.json");
            string[] Names() =>
                System
                    .Text.Json.JsonDocument.Parse(File.ReadAllText(tokenFile))
                    .RootElement.GetProperty("tokens")
                    .EnumerateArray()
                    .Select(t => t.GetProperty("name").GetString()!)
                    .ToArray();
            Assert(
                Names().SequenceEqual(["one", "two"]),
                "executor token name differs from Host ID"
            );
            File.WriteAllText(
                tokenFile,
                File.ReadAllText(tokenFile).Replace("\"name\":\"", "\"name\":\"host-")
            );
            HostCredentials.Install(directory, request);
            Assert(
                Names().SequenceEqual(["one", "two"]),
                "legacy prefixed executor roster was not migrated"
            );
            HostCredentials.Install(directory, request);
            Assert(
                original.SequenceEqual(
                    File.ReadAllBytes(Path.Combine(directory, "credentials.json"))
                ),
                "credential replay changed file"
            );
            AssertThrows(() =>
                HostCredentials.Install(
                    directory,
                    request with
                    {
                        ExecutorTokens = new() { ["one"] = new('c', 64) },
                    }
                )
            );
            AssertThrows(() =>
                HostCredentials.Install(directory, request with { AdminToken = new('f', 64) })
            );
            var rotated = request with
            {
                Generation = generation,
                AdminToken = new('e', 64),
                JoinToken = new('f', 64),
                ExecutorTokens = new() { ["one"] = new('1', 64), ["two"] = new('2', 64) },
            };
            HostCredentials.Install(directory, rotated);
            HostCredentials.Install(directory, rotated);
            Assert(
                File.Exists(
                    Path.Combine(directory, "credentials", cluster, generation, "tokens.json")
                ),
                "restore credential roster was not isolated from active tokens"
            );
            Assert(
                Environment.GetEnvironmentVariable(Ref("restore:" + generation + ":join"))
                    == rotated.JoinToken,
                "restore credential reference was not installed"
            );
            AssertThrows(() =>
                HostCredentials.Install(directory, rotated with { JoinToken = new('9', 64) })
            );
            var start = new System.Diagnostics.ProcessStartInfo();
            ExecutionBundle.ApplySecrets(start, new() { ["CLUSTER_JOIN_TOKEN"] = Ref("join") });
            Assert(
                start.Environment["CLUSTER_JOIN_TOKEN"] == request.JoinToken,
                "required child credential missing"
            );
            Assert(
                !start.Environment.Keys.Any(name =>
                    name.StartsWith("QSR_MANAGED_", StringComparison.Ordinal)
                ),
                "Host credential inherited by child"
            );
        }
        finally
        {
            foreach (
                string purpose in new[]
                {
                    "admin",
                    "join",
                    "executor:one",
                    "executor:two",
                    "token-file",
                }
            )
                Environment.SetEnvironmentVariable(Ref(purpose), null);
            foreach (
                string purpose in new[]
                {
                    "admin",
                    "join",
                    "executor:one",
                    "executor:two",
                    "token-file",
                }
            )
                Environment.SetEnvironmentVariable(
                    Ref("restore:" + generation + ":" + purpose),
                    null
                );
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    // A verified file is not hashed again until its size or modification time changes.
    private static void VerifiedHashCache(string root)
    {
        string file = Path.Combine(root, "cached.bin");
        File.WriteAllText(file, "first");
        DateTime written = File.GetLastWriteTimeUtc(file);
        string pin = ExecutionBundle.Hash("first"u8.ToArray());
        Assert(
            ExecutionBundle.VerifiedHash(file, pin.ToUpperInvariant()) == pin,
            "verified hash mismatch"
        );
        // Same size and time: served from the cache, so this content change is not seen.
        File.WriteAllText(file, "other");
        File.SetLastWriteTimeUtc(file, written);
        Assert(ExecutionBundle.VerifiedHash(file, pin) == pin, "verified hash was not cached");
        File.SetLastWriteTimeUtc(file, written.AddSeconds(1));
        Assert(
            ExecutionBundle.VerifiedHash(file, pin) is null,
            "changed modification time did not invalidate the cache"
        );
        Assert(ExecutionBundle.VerifiedHash(file, pin) is null, "failed verification was cached");
        File.WriteAllText(file, "first");
        File.SetLastWriteTimeUtc(file, written);
        Assert(ExecutionBundle.VerifiedHash(file, pin) == pin, "restored file did not verify");
        File.WriteAllText(file, "first!");
        File.SetLastWriteTimeUtc(file, written);
        Assert(
            ExecutionBundle.VerifiedHash(file, pin) is null,
            "changed size did not invalidate the cache"
        );
        if (!OperatingSystem.IsLinux())
            return;
        // A hard link is the same file: verifying one path covers the others.
        File.WriteAllText(file, "first");
        Assert(
            ExecutionBundle.VerifiedHash(file, pin) == pin,
            "verified hash mismatch before linking"
        );
        written = File.GetLastWriteTimeUtc(file);
        string linked = Path.Combine(root, "cached-link.bin");
        Assert(
            Quasar.ClusterDeployment.ClusterContentStore.Link(file, linked) == 0,
            "hard link failed"
        );
        File.WriteAllText(file, "other");
        File.SetLastWriteTimeUtc(file, written);
        Assert(ExecutionBundle.VerifiedHash(linked, pin) == pin, "hard link was hashed again");
        File.Delete(linked);
    }

    // A deleted cluster leaves the Host's supervision loop only through the fenced detach (DF-1451).
    private static void DeletedClusterRelease()
    {
        string root = Path.Combine(Path.GetTempPath(), "host-release-" + Guid.NewGuid());
        try
        {
            string state = Path.Combine(root, "state"),
                conversions = Path.Combine(state, "conversions");
            string Workspace() => Path.Combine(conversions, Guid.NewGuid().ToString("N"));
            string deleted = Workspace(),
                attached = Workspace(),
                foreign = Path.Combine(root, "operator-directory");
            string locked = Path.Combine(deleted, "runtime/nodes/one");
            Directory.CreateDirectory(locked);
            File.WriteAllText(Path.Combine(locked, "world.dat"), "world");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Directory.CreateDirectory(foreign);
            Directory.CreateDirectory(Path.Combine(attached, "runtime"));
            Directory.CreateDirectory(Path.Combine(root, "config"));
            string path = Path.Combine(root, "config/bundle.json");
            File.WriteAllBytes(
                path,
                JsonSerializer.SerializeToUtf8Bytes(
                    new BundleManifest(
                        1,
                        "revision-1",
                        [],
                        [],
                        RuntimeRoot: Path.Combine(attached, "runtime"),
                        ClusterId: "live",
                        HostId: "host",
                        StorageFormats: new()
                        {
                            ["world"] = "test-v1",
                            ["registry"] = "test-v1",
                            ["plugins"] = "test-v1",
                        }
                    ),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                )
            );
            string hash = ExecutionBundle.Hash(File.ReadAllBytes(path));
            var attachments = new AttachmentStore(state, []);
            var activation = new DeploymentActivation(
                state,
                "host",
                attachments,
                new GatewaySpecStore(state),
                new NodeActualizer(state, "host"),
                new GatewayActualizer(state, "host")
            );
            activation.Apply(
                new("live", null, path, hash, "http://127.0.0.1:29416", "EXECUTOR_TOKEN")
            );

            AssertThrows(() => activation.ReleaseDeleted("LIVE", [])); // Still supervised.
            AssertThrows(() => activation.ReleaseDeleted("gone", [attached])); // Serves another cluster.
            Assert(
                Directory.Exists(Path.Combine(attached, "runtime")),
                "refused release touched the attached runtime"
            );
            try
            {
                activation.ReleaseDeleted("../gone", []);
                throw new InvalidOperationException("release accepted a path as cluster ID");
            }
            catch (ArgumentException) { }

            string snapshots = Path.Combine(
                state,
                "snapshots",
                ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes("gone"))
            );
            Directory.CreateDirectory(snapshots);
            string record = Path.Combine(state, "detached/20261031000000000-gone"),
                other = Path.Combine(state, "detached/20261031000000000-not-gone");
            Directory.CreateDirectory(record);
            Directory.CreateDirectory(other);
            Directory.CreateDirectory(Path.Combine(state, "launch-records"));
            string launch = Path.Combine(state, "launch-records/a.json"),
                liveLaunch = Path.Combine(state, "launch-records/b.json");
            byte[] Launch(string cluster) =>
                JsonSerializer.SerializeToUtf8Bytes(
                    new LaunchRecord(
                        1,
                        cluster,
                        "node-1",
                        "a",
                        null,
                        null,
                        null,
                        "r",
                        "s",
                        "/x",
                        "s",
                        "/run",
                        null,
                        null,
                        DateTimeOffset.UtcNow,
                        LaunchStatus.Failed,
                        "exited"
                    ),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                );
            File.WriteAllBytes(launch, Launch("gone"));
            File.WriteAllBytes(liveLaunch, Launch("live"));
            Directory.CreateDirectory(Path.Combine(state, "gateway-launch-records"));
            string gatewayLaunch = Path.Combine(
                state,
                "gateway-launch-records",
                ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes("gone")) + ".json"
            );
            File.WriteAllBytes(
                gatewayLaunch,
                JsonSerializer.SerializeToUtf8Bytes(
                    new GatewayLaunchRecord(
                        1,
                        "gone",
                        "r",
                        "s",
                        "c",
                        "/x",
                        "s",
                        "/run",
                        [],
                        null,
                        null,
                        DateTimeOffset.UtcNow,
                        GatewayLaunchStatus.Stopped,
                        null
                    ),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                )
            );
            string[] removed = activation.ReleaseDeleted(
                "gone",
                [deleted, foreign, Path.Combine(deleted, "runtime"), conversions]
            );
            Assert(
                !File.Exists(launch) && !File.Exists(gatewayLaunch) && File.Exists(liveLaunch),
                "release removed the wrong launch records"
            );
            Assert(
                removed.SequenceEqual([deleted]) && !Directory.Exists(deleted),
                "release did not remove the workspace, read-only directories included"
            );
            Assert(
                Directory.Exists(foreign) && Directory.Exists(conversions),
                "release touched a directory that is no workspace"
            );
            Assert(
                !Directory.Exists(snapshots)
                    && !Directory.Exists(record)
                    && Directory.Exists(other),
                "release removed the wrong records"
            );
            Assert(
                activation.ReleaseDeleted("gone", [deleted]).Length == 0,
                "repeated release was not a no-op"
            );
        }
        finally
        {
            if (Directory.Exists(root))
                ClusterDeployment.ClusterStagingSweep.DeleteTree(root);
        }
    }

    private static void StagingSweepAndOrphanArchives()
    {
        string root = Path.Combine(Path.GetTempPath(), "host-sweep-" + Guid.NewGuid());
        try
        {
            string state = Path.Combine(root, "state"),
                conversions = Path.Combine(state, "conversions");
            string workspace = Path.Combine(conversions, Guid.NewGuid().ToString("N")),
                empty = Path.Combine(conversions, Guid.NewGuid().ToString("N"));
            string[] leftovers =
            [
                Path.Combine(conversions, "installations/.transfer-a"),
                Path.Combine(conversions, "installations/.stage-b"),
                Path.Combine(conversions, "mods/.world-c"),
                Path.Combine(conversions, "worlds/.world-d"),
                Path.Combine(workspace, ".restore-e"),
            ];
            foreach (string leftover in leftovers.Append(empty))
                Directory.CreateDirectory(leftover);
            string keep = Path.Combine(conversions, "worlds", new string('a', 64)),
                runtime = Path.Combine(workspace, "runtime");
            Directory.CreateDirectory(keep);
            Directory.CreateDirectory(runtime);
            string snapshots = Path.Combine(state, "snapshots/cluster");
            Directory.CreateDirectory(snapshots);
            Guid young = Guid.NewGuid(),
                old = Guid.NewGuid(),
                journaled = Guid.NewGuid();
            foreach (string file in new[] { young + ".tar.upload-x", old + ".tar.tmp" })
                File.WriteAllText(Path.Combine(snapshots, file), "");
            foreach (Guid id in new[] { young, old, journaled })
                File.WriteAllText(Path.Combine(snapshots, id.ToString("N") + ".tar"), "");
            foreach (Guid id in new[] { old, journaled })
                File.SetLastWriteTimeUtc(
                    Path.Combine(snapshots, id.ToString("N") + ".tar"),
                    DateTime.UtcNow.AddDays(-2)
                );
            string restores = Path.Combine(state, "restores");
            Directory.CreateDirectory(restores);
            File.WriteAllBytes(
                Path.Combine(restores, Guid.NewGuid().ToString("N") + ".json"),
                JsonSerializer.SerializeToUtf8Bytes(
                    new HostContract.HostSnapshotRestore(
                        "cluster",
                        Guid.NewGuid(),
                        journaled,
                        "",
                        "",
                        "",
                        ""
                    ),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                )
            );
            System.Threading.Thread.Sleep(20); // The sweep compares against its own start.

            DeploymentActivation.SweepStaging(state);
            Assert(
                leftovers.All(p => !Directory.Exists(p)) && !Directory.Exists(empty),
                "startup left staging behind"
            );
            Assert(
                Directory.Exists(keep) && Directory.Exists(runtime),
                "startup removed published data"
            );
            Assert(
                Directory.GetFiles(snapshots).Length == 3,
                "startup left unfinished snapshot files behind"
            );

            var attachments = new AttachmentStore(state, []);
            new DeploymentSnapshots(
                state,
                "host",
                attachments,
                new NodeActualizer(state, "host"),
                new GatewayActualizer(state, "host")
            ).CollectArchives(TimeSpan.FromHours(24));
            Assert(
                File.Exists(Path.Combine(snapshots, young.ToString("N") + ".tar")),
                "collection removed a young archive"
            );
            Assert(
                !File.Exists(Path.Combine(snapshots, old.ToString("N") + ".tar")),
                "collection kept an orphaned archive"
            );
            Assert(
                File.Exists(Path.Combine(snapshots, journaled.ToString("N") + ".tar")),
                "collection removed the archive of an interrupted restore"
            );
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static void ClusterDetach()
    {
        string root = Path.Combine(Path.GetTempPath(), "host-detach-" + Guid.NewGuid());
        try
        {
            string state = Path.Combine(root, "state"),
                runtime = Path.Combine(root, "runtime");
            Directory.CreateDirectory(Path.Combine(root, "config"));
            string path = Path.Combine(root, "config/bundle.json");
            var manifest = new BundleManifest(
                1,
                "revision-1",
                [],
                [],
                new GatewaySpawnSpec("gateway", "{runRoot}", [], [], ReservedPorts: [29416]),
                RuntimeRoot: runtime,
                ClusterId: "cluster",
                HostId: "host",
                StorageFormats: new()
                {
                    ["world"] = "test-v1",
                    ["registry"] = "test-v1",
                    ["plugins"] = "test-v1",
                }
            );
            File.WriteAllBytes(
                path,
                JsonSerializer.SerializeToUtf8Bytes(
                    manifest,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                )
            );
            string hash = ExecutionBundle.Hash(File.ReadAllBytes(path));
            var attachments = new AttachmentStore(
                state,
                [new("configured", "http://127.0.0.1:29417", "EXECUTOR_TOKEN")]
            );
            var gateways = new GatewaySpecStore(state);
            var activation = new DeploymentActivation(
                state,
                "host",
                attachments,
                gateways,
                new NodeActualizer(state, "host"),
                new GatewayActualizer(state, "host")
            );
            activation.Apply(
                new("cluster", null, path, hash, "http://127.0.0.1:29416", "EXECUTOR_TOKEN")
            );
            string world = Path.Combine(runtime, "nodes/one/data/world.dat");
            Directory.CreateDirectory(Path.GetDirectoryName(world)!);
            File.WriteAllText(world, "world");

            AssertThrows(() => activation.Detach("cluster", new string('0', 64)));
            AssertThrows(() => activation.Detach("cluster", ""));
            AssertThrows(() => activation.Detach("configured", ""));
            var spec = gateways.GetAll().Single();
            gateways.Apply(spec with { Goal = HostContract.GatewayGoal.On });
            AssertThrows(() => activation.Detach("cluster", hash));
            gateways.Apply(spec);
            string launch = Path.Combine(state, "launch-records/launching.json");
            Directory.CreateDirectory(Path.GetDirectoryName(launch)!);
            File.WriteAllBytes(
                launch,
                JsonSerializer.SerializeToUtf8Bytes(
                    new LaunchRecord(
                        1,
                        "cluster",
                        "slot",
                        "attempt",
                        null,
                        null,
                        null,
                        "revision-1",
                        hash,
                        "unused",
                        "unused",
                        runtime,
                        null,
                        null,
                        DateTimeOffset.UtcNow,
                        LaunchStatus.Launching,
                        null
                    ),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                )
            );
            AssertThrows(() => activation.Detach("cluster", hash));
            File.Delete(launch);
            string transaction = Directory
                .GetFiles(Path.Combine(state, "deployments"), "*.json")
                .Single();
            string applied = File.ReadAllText(transaction);
            var json = JsonNode.Parse(applied)!;
            json["applied"] = false;
            File.WriteAllText(transaction, json.ToJsonString());
            AssertThrows(() => activation.Detach("cluster", hash));
            File.WriteAllText(transaction, applied);
            string journal = Path.Combine(
                state,
                "restores",
                Guid.NewGuid().ToString("N") + ".json"
            );
            Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
            File.WriteAllBytes(
                journal,
                JsonSerializer.SerializeToUtf8Bytes(
                    new HostContract.HostSnapshotRestore(
                        "cluster",
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        hash,
                        path,
                        hash,
                        "EXECUTOR_TOKEN"
                    ),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                )
            );
            var snapshots = new DeploymentSnapshots(
                state,
                "host",
                attachments,
                new NodeActualizer(state, "host"),
                new GatewayActualizer(state, "host")
            );
            AssertThrows(() => snapshots.RefuseDuringRestore("CLUSTER"));
            File.Delete(journal);
            snapshots.RefuseDuringRestore("cluster");

            var detached = activation.Detach("CLUSTER", hash.ToUpperInvariant());
            Assert(
                detached.Detached.SequenceEqual(["attachment", "gateway", "deployment"]),
                "detach moved " + string.Join(",", detached.Detached)
            );
            Assert(
                attachments.GetAll().Select(a => a.ClusterId).SequenceEqual(["configured"])
                    && gateways.GetAll().Length == 0
                    && gateways.GetStatuses().Length == 0
                    && !activation.IsManaged("cluster"),
                "detached cluster is still supervised"
            );
            Assert(
                File.Exists(Path.Combine(detached.ArchiveDirectory!, "attachment.json"))
                    && File.Exists(Path.Combine(detached.ArchiveDirectory!, "gateway.json"))
                    && File.Exists(Path.Combine(detached.ArchiveDirectory!, "deployment.json")),
                "detach did not keep the state files"
            );
            Assert(File.ReadAllText(world) == "world", "detach touched runtime data");
            // A restart neither reloads nor replays the detached cluster.
            var reloaded = new AttachmentStore(state, []);
            var reloadedGateways = new GatewaySpecStore(state);
            new DeploymentActivation(
                state,
                "host",
                reloaded,
                reloadedGateways,
                new NodeActualizer(state, "host"),
                new GatewayActualizer(state, "host")
            ).Recover();
            Assert(
                reloaded.GetAll().Length == 0 && reloadedGateways.GetAll().Length == 0,
                "restart brought the detached cluster back"
            );
            var repeated = activation.Detach("cluster", "");
            Assert(
                repeated.Detached.Length == 0
                    && repeated.ArchiveDirectory is null
                    && Directory.GetDirectories(Path.Combine(state, "detached")).Length == 1,
                "repeated detach was not a no-op"
            );
            try
            {
                activation.Detach("../cluster", "");
                throw new InvalidOperationException("detach accepted a path as cluster ID");
            }
            catch (ArgumentException) { }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void AssertThrows(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
            when (error
                    is InvalidOperationException
                        or InvalidDataException
                        or System.Security.Cryptography.CryptographicException
            )
        {
            return;
        }
        throw new InvalidOperationException("Expected deployment rejection.");
    }
}
