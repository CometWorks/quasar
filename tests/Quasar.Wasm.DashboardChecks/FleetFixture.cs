using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Analytics;
using Quasar.Services.Auth;
using Quasar.Services.Backup;

internal static class FleetFixture
{
    private const string Operator = "76561198000000012";

    internal static void Register(IServiceCollection services)
    {
        services.AddDataProtection();
        services.AddSingleton<ClusterCredentialStore>();
        services.AddSingleton<SteamLoginTokenStore>();
        services.AddSingleton<ClusterHostCatalog>();
        services.AddSingleton<ClusterHostTunnels>();
        services.AddSingleton<ClusterHostInstaller>();
        services.AddSingleton<ClusterLocalHost>();
        services.AddSingleton<ClusterBetaNoticeCatalog>();
        services.AddSingleton<Quasar.Services.Backup.QuasarBackupSettingsService>();
        services.AddSingleton<SteamWorkshopCredentialsCatalog>();
        services.AddSingleton<GitHubUpdateCredentialsCatalog>();
        services.AddSingleton<QuasarDevFolderCatalog>();
        services.AddSingleton<QuasarPluginHubCatalog>();
        services.AddSingleton<QuasarPluginCatalogService>();
        services.AddSingleton<QuasarWorldTemplateCatalog>();
        services.AddSingleton<ExistingServerImportService>();
        services.AddSingleton<DataHandlingConsentCatalog>();
        services.AddSingleton<ServerRestoreCoordinator>();
        services.AddSingleton<ServerWorldImportService>();
        services.AddSingleton<FileBrowserService>();
        services.AddScoped<WorldTemplateImportLocationService>();
        services.AddSingleton(new ManagedRuntimeOptions());
        services.AddSingleton<Quasar.Services.PluginSdk.PluginConfigService>();
        services.AddSingleton<ClusterOperationStore>();
        // Only their stored state is read. No check reaches a Gateway or a host.
        services.AddSingleton(sp => new ClusterReleaseMonitor(sp.GetRequiredService<ClusterCatalog>(), null!, new(), sp.GetRequiredService<ILogger<ClusterReleaseMonitor>>()));
        services.AddSingleton(new ClusterGatewayClient(new HttpClient { Timeout = TimeSpan.FromSeconds(2) }));
        services.AddSingleton<Quasar.Services.PluginSdk.PluginLogStream>();
        services.AddSingleton<ClusterFleetService>();
        services.AddSingleton(sp => new ClusterReconciler(sp.GetRequiredService<ClusterCatalog>(), sp.GetRequiredService<ClusterGatewayClient>(),
            null!, sp.GetRequiredService<ClusterOperationStore>(), sp.GetRequiredService<ILogger<ClusterReconciler>>()));
        services.AddSingleton(sp => new ClusterSetupService(sp.GetRequiredService<ClusterCatalog>(), null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!, null!, null!));
        services.AddSingleton(sp => new ClusterBackupService(sp.GetRequiredService<ClusterCatalog>(), null!, null!, null!,
            sp.GetRequiredService<WebServiceOptions>(), null!, null!));
        // These services are snapshots only. The fixture never launches a server or installs a runtime.
        services.AddSingleton(sp => new ManagedDedicatedServerRuntimeResolver(sp.GetRequiredService<ILogger<ManagedDedicatedServerRuntimeResolver>>(),
            null!, new(), null!, sp.GetRequiredService<IHostApplicationLifetime>()));
        services.AddSingleton<ManagedRuntimeWarmupService>();
        services.AddSingleton<Quasar.Services.PluginSdk.PluginLogStream>();
        services.AddSingleton(sp => new DedicatedServerSupervisor(sp.GetRequiredService<DedicatedServerCatalog>(), sp.GetRequiredService<AgentRegistry>(),
            null!, sp.GetRequiredService<ManagedDedicatedServerRuntimeResolver>(), sp.GetRequiredService<ManagedRuntimeWarmupService>(),
            sp.GetRequiredService<WebServiceOptions>(), sp.GetRequiredService<ServerRestoreCoordinator>(), sp.GetRequiredService<ILogger<DedicatedServerSupervisor>>()));
        services.AddSingleton(sp => new ClusterPlayerService(sp.GetRequiredService<ClusterCatalog>(), null!, sp.GetRequiredService<KnownPlayerCatalog>(), sp.GetRequiredService<ILogger<ClusterPlayerService>>()));
        services.AddSingleton<AnalyticsStoreOptions>();
        services.AddSingleton<MetricsStoreService>();
        services.AddSingleton<ProfilerStoreService>();
        services.AddSingleton<PluginStatsStoreService>();
        services.AddSingleton<AnalyticsSeriesService>();
    }

    private static DedicatedServerDefinition Sample() => new()
    {
        UniqueName = "fleet-sample", DisplayName = "Europa fleet fixture", ConfigProfileId = "alpha",
        WorldSaveName = "Europa Station", ServerPort = 27991
    };

    internal static async Task SeedAsync(WebApplication app)
    {
        const string zipName = "selective-server.zip";
        using (var archive = ZipFile.Open(Path.Combine(Environment.GetEnvironmentVariable("QUASAR_INSTALL_DIR")!, zipName), ZipArchiveMode.Create))
        {
            void Entry(string path, byte[] bytes)
            {
                using var destination = archive.CreateEntry(path, CompressionLevel.NoCompression).Open();
                destination.Write(bytes);
            }
            Entry("SpaceEngineers-Dedicated.cfg", Encoding.UTF8.GetBytes("<MyConfigDedicated><ServerName>Selective ZIP fixture</ServerName></MyConfigDedicated>"));
            Entry("Saves/Primary/Sandbox.sbc", Encoding.UTF8.GetBytes("<MyObjectBuilder_Checkpoint />"));
            Entry("Saves/Primary/Planet.vx2", new byte[256 * 1024]);
            Entry("Saves/Primary/Backup/old/Planet.vx2", new byte[2 * 1024 * 1024]);
            Entry("DedicatedServer64/engine.dll", new byte[2 * 1024 * 1024]);
        }
        await app.Services.GetRequiredService<DataHandlingConsentCatalog>().SaveAsync(false);
        await app.Services.GetRequiredService<DedicatedServerCatalog>().UpsertAsync(Sample());
        var server = app.Services.GetRequiredService<DedicatedServerCatalog>().GetServer("fleet-sample")!;
        var paths = DedicatedServerPathResolver.Resolve(server);
        Directory.CreateDirectory(paths.DedicatedServerAppDataPath);
        // console.test.mjs searches these lines: one every ten seconds, and a needle in lines 1, 701 and 1401.
        var logStart = new DateTime(2027, 1, 1, 12, 0, 0);
        await File.WriteAllLinesAsync(Path.Combine(paths.DedicatedServerAppDataPath, "SpaceEngineersDedicated.log"),
            Enumerable.Range(0, 2000).Select(i => $"{logStart.AddSeconds(i * 10):yyyy-MM-dd HH:mm:ss.fff} - Thread:   1 ->  "
                + (i % 700 == 0 ? $"Exception: haystackNeedle{i}" : $"Initialized large grid {i}")).Append("Fixture server log entry"));
        Directory.CreateDirectory(paths.WorldSavePath);
        await File.WriteAllTextAsync(Path.Combine(paths.WorldSavePath, "Sandbox.sbc"), "<MyObjectBuilder_Checkpoint />");
        await app.Services.GetRequiredService<RbacConfigCatalog>().UpdateAsync(config =>
        {
            config.SubjectRoleMappings.Add(new() { Provider = QuasarAuthSchemes.Steam, Subject = Operator, Roles = [QuasarRoles.Admin] });
            return Task.CompletedTask;
        });
        app.MapGet("/fixture/fleet-login", (HttpContext http, QuasarRoleMapper mapper) =>
            http.SignInAsync("fixture", mapper.CreateSteamPrincipal(Operator)));
        // Simple mode depends on what exists, so its checks choose: nothing, one cluster with saved or prepared settings, or the seeded server.
        app.MapPost("/fixture/fleet/{content}", async (string content, DedicatedServerCatalog servers, ClusterCatalog clusters, QuasarConfigProfileCatalog profiles) =>
        {
            foreach (var existing in servers.GetServers()) await servers.DeleteAsync(existing.UniqueName);
            foreach (var existing in clusters.GetClusters()) await clusters.DeleteDefinitionAsync(existing, default, forget: true);
            if (content == "server") await servers.UpsertAsync(Sample());
            // The ID of a deleted cluster stays reserved.
            string cluster = "io-" + Guid.NewGuid().ToString("N")[..8];
            if (content.StartsWith("cluster"))
            {
                await clusters.RecordConversionProfileAsync(await clusters.CreateAsync(new(cluster, "Io cluster fixture", "http://127.0.0.1:1", ""), default), "io", default);
                // A deployment needs hosts. Set the state one leaves: settings saved since, and prepared for "cluster-ready".
                var stored = clusters.GetCluster(cluster)!;
                stored.ActiveDeployment = new("r1", [], DateTimeOffset.UtcNow) { ProfileSha256 = "earlier settings" };
                stored.Preparation = new("", "{}", "", []);
                if (content == "cluster-ready")
                {
                    stored.PreparedDeployment = new("r1", "r2", []);
                    stored.PreparedProfile = new("io", "r2", ClusterUpdatePreparationService.ProfileHash(profiles.GetProfile("io")!));
                }
                await (Task)typeof(ClusterCatalog).GetMethod("SaveAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(clusters, [stored, CancellationToken.None])!;
            }
            return Results.Text(content.StartsWith("cluster") ? cluster : paths.WorldSavePath);
        });
    }
}
