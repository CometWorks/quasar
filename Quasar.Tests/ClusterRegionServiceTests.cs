using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Host.Contract.V1;
using Quasar.Models;
using Quasar.Services;
using Xunit;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Tests;

// SE-2198: Quasar drives the region relays on their hosts. A fake Host per machine (eu1 runs the Gateway, us1 the
// relay) and a fake Registry answer the calls.
[Collection("Cluster storage")]
public sealed class ClusterRegionServiceTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        $"quasar-regions-{Guid.NewGuid():N}"
    );
    private readonly string _tokenVariable = "QUASAR_REGION_TEST_" + Guid.NewGuid().ToString("N");
    private readonly Guid _generation = Guid.NewGuid();

    // What the fake Hosts report and what Quasar asked of them.
    private GatewayStatus _gateway;
    private GatewayStatus? _relay;
    private readonly List<GatewaySpec> _relayApplies = [];
    private readonly List<string> _order = [];
    private int _clients = 3;
    private string _linkState = "up";
    private double? _p99 = 230;
    private bool _steam = true;
    private string? _regionsJson;
    private Admin.ClusterPhase _phase = Admin.ClusterPhase.Serving;
    private bool _usCut; // the region host does not answer
    private volatile bool _registryDown;

    public ClusterRegionServiceTests()
    {
        Directory.CreateDirectory(_directory);
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        _gateway = Status(
            GatewayGoal.On,
            GatewayObservedState.Running,
            "/runs/eu1/gateway",
            _generation
        );
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, null);
        if (Directory.Exists(_directory))
            TestDirectory.Delete(_directory);
    }

    private static GatewaySpec RelaySpec(Guid generation) =>
        new(
            "demo",
            GatewayGoal.Off,
            "/bundle/us1/bundle.json",
            new string('b', 64),
            "r1",
            [27016],
            "/runs/us1/relay",
            StartGeneration: generation
        );

    private static GatewayStatus Status(
        GatewayGoal goal,
        GatewayObservedState observed,
        string runRoot,
        Guid? generation
    ) =>
        new(
            "demo",
            goal,
            observed,
            runRoot.Contains("us1") ? new string('b', 64) : new string('a', 64),
            "r1",
            runRoot.Contains("us1") ? [27016] : [28000, 28016],
            runRoot,
            observed == GatewayObservedState.Running ? 4242 : null,
            observed == GatewayObservedState.Running ? DateTimeOffset.UnixEpoch : null,
            null,
            StartGeneration: generation
        );

    private ClusterDefinition Cluster(
        DedicatedServerGoalState goal,
        bool steam = true,
        int? usPort = 27016
    )
    {
        var plan = new ClusterRegionPlan(
            [new("eu1", "eu"), new("us1", "us", new(usPort, "198.51.100.7"))],
            new() { ["eu"] = new(2), ["us"] = new(2) },
            new(100, 0, 30)
        );
        var spec = new System.Text.Json.Nodes.JsonObject
        {
            ["serverName"] = "Demo",
            ["memberLimit"] = 8,
            ["gatewayHost"] = "eu1",
            ["gatewayControl"] = "10.8.0.1:28016",
            ["hosts"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["id"] = "eu1" },
                new System.Text.Json.Nodes.JsonObject { ["id"] = "us1" }
            ),
            ["nodes"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject
                {
                    ["host"] = "eu1",
                    ["backend"] = "10.8.0.1:29100",
                    ["control"] = "10.8.0.1:29200",
                },
                new System.Text.Json.Nodes.JsonObject
                {
                    ["host"] = "us1",
                    ["backend"] = "10.8.0.2:29100",
                    ["control"] = "10.8.0.2:29200",
                }
            ),
        };
        if (steam)
            spec["steamListen"] = "0.0.0.0:28000";
        ClusterRegions.Apply(spec, plan);
        var gatewaySpec = new GatewaySpec(
            "demo",
            GatewayGoal.On,
            "/bundle/eu1/bundle.json",
            new string('a', 64),
            "r1",
            [28000, 28016],
            "/runs/eu1/gateway",
            StartGeneration: _generation
        );
        var attachment = new HostAttachmentSpec(
            "demo",
            "http://gateway.test",
            "token",
            "/bundle/manifest.json",
            new string('a', 64),
            "/runs/demo"
        );
        return new ClusterDefinition
        {
            UniqueName = "demo",
            DisplayName = "Demo",
            GatewayUrl = "http://gateway.test",
            GoalState = goal,
            HostCommandUrl = "http://eu1.test",
            HostCommandTokenEnvironmentVariable = _tokenVariable,
            Gateway = gatewaySpec,
            UpdatedAtUtc = DateTimeOffset.UnixEpoch,
            Preparation = new ClusterPreparationRequest(
                new string('c', 64),
                spec.ToJsonString(),
                "http://gateway.test",
                []
            ),
            ActiveDeployment = new(
                "r1",
                [
                    new(
                        "eu1",
                        "http://eu1.test",
                        _tokenVariable,
                        new HostActiveDeployment(
                            "demo",
                            "r1",
                            new string('a', 64),
                            attachment,
                            gatewaySpec,
                            ["eu1", "us1"]
                        )
                    ),
                    new(
                        "us1",
                        "http://us1.test",
                        _tokenVariable,
                        new HostActiveDeployment(
                            "demo",
                            "r1",
                            new string('b', 64),
                            attachment,
                            null,
                            ["eu1", "us1"],
                            RelaySpec(_generation)
                        )
                    ),
                ],
                DateTimeOffset.UnixEpoch
            ),
        };
    }

    private HttpResponseMessage Host(HttpRequestMessage request)
    {
        bool us = request.RequestUri!.Host == "us1.test";
        if (us && _usCut)
            throw new HttpRequestException("region link cut");
        if (
            request.Method == HttpMethod.Put
            && request.RequestUri.AbsolutePath.StartsWith("/host/v1/relays/")
        )
        {
            var spec = JsonSerializer.Deserialize<GatewaySpec>(
                request.Content!.ReadAsStringAsync().Result,
                JsonOptions
            )!;
            _relayApplies.Add(spec);
            _order.Add("relay " + spec.Goal);
            if (
                spec.Goal == GatewayGoal.Off
                && _relay?.Observed == GatewayObservedState.Running
                && spec.StopFence != new GatewayStopFence(4242, DateTimeOffset.UnixEpoch)
            )
                throw new InvalidOperationException(
                    "the Host refuses an Off without the live process in its fence"
                );
            _relay = Status(
                spec.Goal,
                spec.Goal == GatewayGoal.On
                    ? GatewayObservedState.Running
                    : GatewayObservedState.Missing,
                "/runs/us1/relay",
                spec.StartGeneration
            );
            return Envelope(_relay, HostProtocol.HeaderName, HostProtocol.Version);
        }
        if (
            request.Method == HttpMethod.Put
            && request.RequestUri.AbsolutePath.StartsWith("/host/v1/gateways/")
        )
        {
            var spec = JsonSerializer.Deserialize<GatewaySpec>(
                request.Content!.ReadAsStringAsync().Result,
                JsonOptions
            )!;
            _order.Add("gateway " + spec.Goal);
            _gateway = Status(
                spec.Goal,
                spec.Goal == GatewayGoal.On
                    ? GatewayObservedState.Running
                    : GatewayObservedState.Missing,
                "/runs/eu1/gateway",
                spec.StartGeneration
            ) with
            {
                CompletedStopFence = spec.StopFence,
            };
            return Envelope(_gateway, HostProtocol.HeaderName, HostProtocol.Version);
        }
        var status = us
            ? new HostStatus(
                "executor-us1",
                "us1",
                [],
                [],
                GatewayStopFencing: true,
                Relays: _relay is null ? [] : [_relay]
            )
            : new HostStatus(
                "executor-eu1",
                "eu1",
                [],
                [_gateway],
                GatewayStopFencing: true,
                Relays: []
            );
        return Envelope(status, HostProtocol.HeaderName, HostProtocol.Version);
    }

    private HttpResponseMessage Registry(HttpRequestMessage request)
    {
        string path = request.RequestUri!.AbsolutePath;
        if (_registryDown)
            throw new HttpRequestException("The Gateway does not answer.");
        if (path.EndsWith("/regions") && _regionsJson is not null)
            return Envelope(
                JsonDocument.Parse(_regionsJson).RootElement,
                "X-Cluster-Gateway-Protocol",
                Admin.AdminProtocol.Version
            );
        if (path.EndsWith("/regions"))
            return Envelope(
                new ClusterRegionReport(
                    "eu",
                    [
                        new(
                            "eu",
                            5,
                            0,
                            0,
                            2,
                            new("eu1", true, "up", null, _steam, "90071992547409920", 5)
                        ),
                        new(
                            "us",
                            _clients,
                            1,
                            0.5,
                            2,
                            new(
                                "us1",
                                false,
                                _linkState == "up" ? "up" : "held",
                                _linkState == "up" ? null : 20,
                                _steam,
                                "90071992547409921",
                                _clients
                            )
                        ),
                    ],
                    [new("eu1", "us1", 210, _p99, _linkState, _linkState == "hold" ? 20 : null)]
                ),
                "X-Cluster-Gateway-Protocol",
                Admin.AdminProtocol.Version
            );
        if (path.EndsWith("/snapshots"))
            return Envelope(
                new[]
                {
                    new Admin.SnapshotSummary(
                        "shutdown-0",
                        Admin.AdminSnapshotKind.CleanShutdown,
                        DateTimeOffset.UnixEpoch.UtcTicks,
                        2,
                        true,
                        0,
                        []
                    ),
                },
                "X-Cluster-Gateway-Protocol",
                Admin.AdminProtocol.Version
            );
        return Envelope(
            new Admin.ClusterStatus(
                "demo",
                "world",
                _phase,
                Admin.StartupKind.Recovery,
                null,
                _phase == Admin.ClusterPhase.Down ? DateTimeOffset.UnixEpoch : null,
                false,
                false,
                [],
                new Admin.ClusterCounts(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                new Admin.WorldAuthorityStatus(null, 0, 0, DateTimeOffset.UnixEpoch),
                [],
                [],
                false,
                Admin.AdminHealth.Healthy,
                [],
                DateTimeOffset.UtcNow
            ),
            "X-Cluster-Gateway-Protocol",
            Admin.AdminProtocol.Version
        );
    }

    private static HttpResponseMessage Envelope<T>(T value, string header, int version)
    {
        object body =
            header == HostProtocol.HeaderName
                ? new HostEnvelope<T>(HostProtocol.Version, DateTimeOffset.UtcNow, value)
                : new Admin.AdminEnvelope<T>(
                    Admin.AdminProtocol.Version,
                    DateTimeOffset.UtcNow,
                    value
                );
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body, JsonOptions),
                Encoding.UTF8,
                "application/json"
            ),
        };
        response.Headers.Add(header, version.ToString());
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token
        ) => Task.FromResult(respond(request));
    }

    private ClusterRegionService Service() =>
        new(
            new ClusterHostClient(new HttpClient(new Handler(Host))),
            new ClusterGatewayClient(new HttpClient(new Handler(Registry))),
            NullLogger<ClusterRegionService>.Instance,
            _directory
        )
        {
            RttAlertAfter = TimeSpan.Zero,
        };

    [Fact]
    public async Task RelaysStartOnceAndStopWithTheirLiveProcessInTheFence()
    {
        var service = Service();
        var cluster = Cluster(DedicatedServerGoalState.On);

        Assert.Empty(await service.EnsureRelaysAsync(cluster, true, CancellationToken.None));
        Assert.Empty(await service.EnsureRelaysAsync(cluster, true, CancellationToken.None));
        var on = Assert.Single(_relayApplies);
        Assert.Equal(GatewayGoal.On, on.Goal);
        Assert.Equal(_generation, on.StartGeneration);
        Assert.Null(on.PlayerAccess);

        Assert.Empty(await service.EnsureRelaysAsync(cluster, false, CancellationToken.None));
        Assert.Equal(GatewayGoal.Off, _relayApplies[^1].Goal);
        Assert.Equal(
            new GatewayStopFence(4242, DateTimeOffset.UnixEpoch),
            _relayApplies[^1].StopFence
        );
        Assert.Equal(GatewayObservedState.Missing, _relay!.Observed);
        Assert.Empty(await service.EnsureRelaysAsync(cluster, false, CancellationToken.None));
        Assert.Equal(2, _relayApplies.Count);
    }

    [Fact]
    public async Task AnOperatorStopNeedsTheConfirmedPlayerCountAndHoldsUntilStarted()
    {
        var service = Service();
        var cluster = Cluster(DedicatedServerGoalState.On);
        await service.EnsureRelaysAsync(cluster, true, CancellationToken.None);

        var ask = await Assert.ThrowsAsync<ClusterRelayConfirmationException>(() =>
            service.RunActionAsync(cluster, new("us1", "stop", 0), CancellationToken.None)
        );
        Assert.Equal(3, ask.Clients);
        Assert.Equal(GatewayObservedState.Running, _relay!.Observed);

        await service.RunActionAsync(cluster, new("us1", "stop", 3), CancellationToken.None);
        Assert.Equal(GatewayObservedState.Missing, _relay!.Observed);
        // The reconciler's next passes leave the stopped relay alone, and its alerts don't call it down.
        await service.EnsureRelaysAsync(cluster, true, CancellationToken.None);
        Assert.Equal(GatewayObservedState.Missing, _relay!.Observed);
        Assert.DoesNotContain(
            (await service.GetViewAsync(cluster, CancellationToken.None)).Alerts,
            a => a.Code == "relay_down"
        );

        await service.RunActionAsync(cluster, new("us1", "start"), CancellationToken.None);
        Assert.Equal(GatewayObservedState.Running, _relay!.Observed);
    }

    [Fact]
    public async Task ARestartStartsANewGeneration()
    {
        var service = Service();
        var cluster = Cluster(DedicatedServerGoalState.On);
        await service.EnsureRelaysAsync(cluster, true, CancellationToken.None);
        _clients = 0;

        await service.RunActionAsync(cluster, new("us1", "restart", 0), CancellationToken.None);

        Assert.Equal(["relay On", "relay Off", "relay On"], _order);
        Assert.NotEqual(_generation, _relay!.StartGeneration);
        Assert.Equal(GatewayObservedState.Running, _relay.Observed);
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.RunActionAsync(cluster, new("eu1", "restart", 0), CancellationToken.None)
        );
    }

    [Fact]
    public async Task TheViewJoinsRelayProcessesWithTheRegistryReportAndRaisesAlerts()
    {
        var service = Service();
        var cluster = Cluster(DedicatedServerGoalState.On);

        var view = await service.GetViewAsync(cluster, CancellationToken.None);
        Assert.Equal(["eu1", "us1"], view.Relays.Select(r => r.HostId));
        Assert.True(view.Relays[0].Main);
        Assert.Equal("Running", view.Relays[0].Process);
        Assert.Equal("Missing", view.Relays[1].Process);
        Assert.Contains(
            view.Alerts,
            a => a.Code == "relay_down" && a.Message.Contains("US relay on us1")
        );
        Assert.NotNull(view.Registry);
        Assert.Contains(view.FirewallRules!, r => r.StartsWith("us1: allow UDP 27016"));

        await service.EnsureRelaysAsync(cluster, true, CancellationToken.None);
        _linkState = "hold";
        _p99 = 450;
        _steam = false;
        view = await service.GetViewAsync(cluster, CancellationToken.None);
        Assert.DoesNotContain(view.Alerts, a => a.Code == "relay_down");
        Assert.Contains(view.Alerts, a => a.Code == "link_loss" && a.Message.Contains("20 s more"));
        Assert.Contains(view.Alerts, a => a.Code == "rtt_high" && a.Message.Contains("450 ms"));
        Assert.Contains(view.Alerts, a => a.Code == "relay_steam" && a.Message.Contains("us1"));
        Assert.Contains(view.Alerts, a => a.Code == "relay_held");

        _linkState = "lost";
        view = await service.GetViewAsync(cluster, CancellationToken.None);
        Assert.Contains(view.Alerts, a => a.Code == "link_loss_expired" && a.Severity == "error");
    }

    [Fact]
    public async Task TheRttAlertWaitsForItsWindow()
    {
        var service = new ClusterRegionService(
            new ClusterHostClient(new HttpClient(new Handler(Host))),
            new ClusterGatewayClient(new HttpClient(new Handler(Registry))),
            null,
            _directory
        )
        {
            RttAlertAfter = TimeSpan.FromMinutes(5),
        };
        var cluster = Cluster(DedicatedServerGoalState.On);
        _p99 = 450;
        Assert.DoesNotContain(
            (await service.GetViewAsync(cluster, CancellationToken.None)).Alerts,
            a => a.Code == "rtt_high"
        );
    }

    /// <summary>SE-2273: a link configured at 100 ms, the round trip between Europe and the US.</summary>
    [Fact]
    public async Task TheRttAlertFiresOverTwiceTheConfiguredRttAndClearsAgain()
    {
        var service = new ClusterRegionService(
            new ClusterHostClient(new HttpClient(new Handler(Host))),
            new ClusterGatewayClient(new HttpClient(new Handler(Registry))),
            null,
            _directory
        )
        {
            RttAlertAfter = TimeSpan.FromMilliseconds(200),
        };
        var cluster = Cluster(DedicatedServerGoalState.On);
        async Task<bool> High(double? p99)
        {
            _p99 = p99;
            var view = await service.GetViewAsync(cluster, CancellationToken.None);
            Assert.Equal(p99, view.Registry!.Links.Single().RttP99Ms);
            return view.Alerts.Any(a => a.Code == "rtt_high");
        }
        // Healthy, and at the threshold, for longer than the window.
        foreach (double p99 in new[] { 100.0, 130, 200 })
        {
            Assert.False(await High(p99));
            await Task.Delay(250);
            Assert.False(await High(p99));
        }

        Assert.False(await High(201));
        await Task.Delay(250);
        Assert.True(await High(201));

        // Back to normal clears it, and the next excess waits for the whole window again.
        Assert.False(await High(110));
        Assert.False(await High(450));
        await Task.Delay(250);
        Assert.True(await High(450));

        // So does a link without samples: a Gateway that restarted, or a relay that is down.
        Assert.False(await High(null));
        Assert.False(await High(450));
    }

    /// <summary>SE-3300: with no view open, the monitor alone raises and clears the alert, and an open view adds no
    /// second one.</summary>
    [Fact]
    public async Task TheMonitorRaisesAndClearsTheRttAlertWithNoViewOpen()
    {
        var log = new AlertLog();
        var service = new ClusterRegionService(
            new ClusterHostClient(new HttpClient(new Handler(Host))),
            new ClusterGatewayClient(new HttpClient(new Handler(Registry))),
            log,
            _directory
        )
        {
            RttAlertAfter = TimeSpan.FromMilliseconds(200),
        };
        var cluster = Cluster(DedicatedServerGoalState.On);
        await service.EnsureRelaysAsync(cluster, true, CancellationToken.None);
        using var catalog = Catalog(cluster);
        var notifications = new Quasar.Services.Updates.InstanceNotificationMonitor();
        var options = new Quasar.Services.Updates.NotificationPreferences { Recoveries = true };
        var viewer = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
                [
                    new(
                        System.Security.Claims.ClaimTypes.Role,
                        Quasar.Services.Auth.QuasarRoles.Admin
                    ),
                ],
                "test"
            )
        );
        string[] Notices(int seconds)
        {
            var at = DateTimeOffset.UtcNow.AddSeconds(seconds);
            notifications.Observe(
                "Steam",
                "admin",
                options,
                [],
                [],
                [cluster],
                at,
                service.Incidents()
            );
            return notifications
                .GetNotices("Steam", "admin", viewer, at)
                .Select(n => n.Title)
                .ToArray();
        }
        async Task Until(Func<bool> done)
        {
            for (int i = 0; i < 200 && !done(); i++)
                await Task.Delay(25);
            Assert.True(done());
        }
        bool High() => service.Incidents().Any(i => i.Alert.Code == "rtt_high");

        _p99 = 110;
        using var monitor = new ClusterRegionMonitor(
            catalog,
            service,
            NullLogger<ClusterRegionMonitor>.Instance
        )
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        await monitor.StartAsync(CancellationToken.None);
        await Task.Delay(400);
        Assert.Empty(service.Incidents());

        _p99 = 450;
        await Until(High);
        Assert.Empty(Notices(0)); // stands for less than the alert duration
        Assert.Equal("demo: Region alert", Assert.Single(Notices(31)));

        // Another value, an open view and a Gateway that does not answer leave it the same alert.
        _p99 = 470;
        await service.GetViewAsync(cluster, CancellationToken.None);
        await Until(() =>
            service
                .Incidents()
                .Single(i => i.Alert.Code == "rtt_high")
                .Alert.Message.Contains("470")
        );
        _registryDown = true;
        await Task.Delay(200);
        Assert.True(High());
        _registryDown = false;
        Assert.Single(Notices(32));
        Assert.Single(log.Lines, l => l.Contains("rtt_high"));

        _p99 = 110;
        await Until(() => !High());
        Assert.Equal(["demo: Region alert is over", "demo: Region alert"], Notices(33));

        // Back within the cooldown: logged, but not sent again.
        _p99 = 450;
        await Until(High);
        Assert.Equal(2, Notices(70).Length);
        Assert.Equal(2, log.Lines.Count(l => l.Contains("rtt_high")));
        await monitor.StopAsync(CancellationToken.None);

        // A stopped and a deleted cluster have no alerts.
        await service.ObserveAsync([Cluster(DedicatedServerGoalState.Off)], CancellationToken.None);
        Assert.Empty(service.Incidents());
    }

    [Fact]
    public async Task AGapInTheObservationsRestartsTheRttClock()
    {
        var service = new ClusterRegionService(
            new ClusterHostClient(new HttpClient(new Handler(Host))),
            new ClusterGatewayClient(new HttpClient(new Handler(Registry))),
            null,
            _directory
        )
        {
            RttAlertAfter = TimeSpan.FromMilliseconds(200),
            RttObservationGap = TimeSpan.FromMilliseconds(100),
        };
        var cluster = Cluster(DedicatedServerGoalState.On);
        _p99 = 450;
        for (int i = 0; i < 2; i++)
        {
            var view = await service.GetViewAsync(cluster, CancellationToken.None);
            Assert.DoesNotContain(view.Alerts, a => a.Code == "rtt_high");
            await Task.Delay(300);
        }
    }

    private sealed class AlertLog : Microsoft.Extensions.Logging.ILogger<ClusterRegionService>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel level,
            Microsoft.Extensions.Logging.EventId id,
            TState state,
            Exception? error,
            Func<TState, Exception?, string> format
        ) => Lines.Enqueue(format(state, error));
    }

    [Fact]
    public async Task TheReconcilerStartsRelaysAfterTheGatewayAndStopsThemBeforeIt()
    {
        var cluster = Cluster(DedicatedServerGoalState.On);
        string catalogDirectory = Path.Combine(_directory, "catalog");
        Directory.CreateDirectory(Path.Combine(catalogDirectory, "demo"));
        File.WriteAllText(
            Path.Combine(catalogDirectory, "demo", "cluster.json"),
            JsonSerializer.Serialize(cluster, JsonOptions)
        );
        using var catalog = new ClusterCatalog(
            NullLogger<ClusterCatalog>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Quasar:ClusterCatalogPath"] = catalogDirectory,
                    }
                )
                .Build()
        );
        var hosts = new ClusterHostClient(new HttpClient(new Handler(Host)));
        var gateway = new ClusterGatewayClient(new HttpClient(new Handler(Registry)));
        var regions = new ClusterRegionService(hosts, gateway, null, _directory);
        var reconciler = new ClusterReconciler(
            catalog,
            gateway,
            hosts,
            new ClusterOperationStore(Path.Combine(_directory, "operations")),
            NullLogger<ClusterReconciler>.Instance,
            regions
        );

        await reconciler.ReconcileAllAsync(CancellationToken.None);
        var status = reconciler.GetStatus("demo");
        Assert.True(
            status.State == ClusterReconcileState.Converged,
            $"{status.State}: {status.ErrorCode} {status.Message}"
        );
        Assert.Equal(["relay On"], _order);

        // Off: the Registry is Down after its graceful shutdown; the relay goes, then the Gateway.
        await catalog.SetGoalStateAsync(
            "demo",
            DedicatedServerGoalState.Off,
            CancellationToken.None
        );
        _phase = Admin.ClusterPhase.Down;
        await reconciler.ReconcileAllAsync(CancellationToken.None);
        Assert.Equal(["relay On", "relay Off", "gateway Off"], _order);
        Assert.Equal(GatewayObservedState.Missing, _relay!.Observed);
    }

    private ClusterCatalog Catalog(ClusterDefinition cluster)
    {
        string catalogDirectory = Path.Combine(_directory, "catalog");
        Directory.CreateDirectory(Path.Combine(catalogDirectory, "demo"));
        File.WriteAllText(
            Path.Combine(catalogDirectory, "demo", "cluster.json"),
            JsonSerializer.Serialize(cluster, JsonOptions)
        );
        return new ClusterCatalog(
            NullLogger<ClusterCatalog>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Quasar:ClusterCatalogPath"] = catalogDirectory,
                    }
                )
                .Build()
        );
    }

    // SE-2369: a relay whose Host does not answer keeps running there. The stop is not clean until that Host confirmed
    // the relay's Off: no evidence, no fenced Gateway stop. Once the Host answers again, the stop completes.
    [Fact]
    public async Task AStopIsNotCleanWhileARegionRelayHasNotConfirmedItsStop()
    {
        using var catalog = Catalog(Cluster(DedicatedServerGoalState.On));
        var hosts = new ClusterHostClient(new HttpClient(new Handler(Host)));
        var gateway = new ClusterGatewayClient(new HttpClient(new Handler(Registry)));
        var operations = new ClusterOperationStore(Path.Combine(_directory, "operations"));
        var regions = new ClusterRegionService(hosts, gateway, null, _directory);
        var reconciler = new ClusterReconciler(
            catalog,
            gateway,
            hosts,
            operations,
            NullLogger<ClusterReconciler>.Instance,
            regions
        );
        await reconciler.ReconcileAllAsync(CancellationToken.None);
        Assert.Equal(["relay On"], _order);

        await catalog.SetGoalStateAsync(
            "demo",
            DedicatedServerGoalState.Off,
            CancellationToken.None
        );
        _phase = Admin.ClusterPhase.Down;
        _usCut = true;
        await reconciler.ReconcileAllAsync(CancellationToken.None);

        var status = reconciler.GetStatus("demo");
        Assert.Equal(ClusterReconcileState.Converging, status.State);
        Assert.Equal("region_relay_stop_pending", status.ErrorCode);
        Assert.Equal(["relay On"], _order);
        Assert.Equal(GatewayObservedState.Running, _relay!.Observed);
        Assert.False(catalog.GetCluster("demo")!.IsProvenStopped());

        _usCut = false;
        await reconciler.ReconcileAllAsync(CancellationToken.None);
        status = reconciler.GetStatus("demo");
        Assert.True(
            status.State == ClusterReconcileState.Converged,
            $"{status.State}: {status.ErrorCode} {status.Message}"
        );
        Assert.Equal(["relay On", "relay Off", "gateway Off"], _order);
        Assert.True(catalog.GetCluster("demo")!.IsProvenStopped());
    }

    // SE-2369: an operator's relay start or restart checked the goal on a snapshot and took no lifecycle gate, so it
    // could land after a Stop and leave a relay with goal On under a cluster with goal Off.
    [Theory]
    [InlineData("start")]
    [InlineData("restart")]
    public async Task AnOperatorRelayStartDoesNotLandAfterAStop(string verb)
    {
        using var catalog = Catalog(Cluster(DedicatedServerGoalState.On));
        var regions = new ClusterRegionService(
            new ClusterHostClient(new HttpClient(new Handler(Host))),
            new ClusterGatewayClient(new HttpClient(new Handler(Registry))),
            null,
            _directory,
            catalog,
            new ClusterOperationStore(Path.Combine(_directory, "operations"))
        );
        _clients = 0;
        var snapshot = catalog.GetCluster("demo")!; // what the API read before the Stop

        await catalog.SetGoalStateAsync(
            "demo",
            DedicatedServerGoalState.Off,
            CancellationToken.None
        );
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            regions.RunActionAsync(snapshot, new("us1", verb, 0), CancellationToken.None)
        );

        Assert.Contains("Start the cluster first", refused.Message);
        Assert.Empty(_relayApplies);
    }

    [Fact]
    public async Task AClusterWithoutSteamRaisesNoSteamAlert()
    {
        // SE-2210: a test cluster without steamListen runs every relay off Steam, the main one too.
        var service = Service();
        var cluster = Cluster(DedicatedServerGoalState.On, steam: false);
        await service.EnsureRelaysAsync(cluster, true, CancellationToken.None);
        _steam = false;

        var view = await service.GetViewAsync(cluster, CancellationToken.None);
        Assert.NotNull(view.Registry);
        Assert.DoesNotContain(view.Alerts, a => a.Code == "relay_steam");
        Assert.All(view.Relays, r => Assert.False(r.SteamEntry));
    }

    [Fact]
    public async Task ARelayWithoutASteamPortHasNoSteamEntry()
    {
        var service = Service();
        var cluster = Cluster(DedicatedServerGoalState.On, usPort: null);
        await service.EnsureRelaysAsync(cluster, true, CancellationToken.None);
        _steam = false;

        var view = await service.GetViewAsync(cluster, CancellationToken.None);
        Assert.Equal([true, false], view.Relays.Select(r => r.SteamEntry));
        var steam = Assert.Single(view.Alerts, a => a.Code == "relay_steam");
        Assert.Contains("EU relay on eu1", steam.Message);
    }

    [Fact]
    public async Task TheViewCarriesTheRegistryLinkLossWindowsAndTheBalancingPause()
    {
        // The shape of ClusterRegistry's GET /admin/v1/regions (DirectGateway.Regions.cs RegionsStatus) while the link
        // to us1 is cut: the window held with 17 s left, the balancer paused.
        _regionsJson = """
            {
              "homeRegion": "eu",
              "regions": [
                {"name": "eu", "playersOnline": 1, "crossRegionPlayers": 0, "regionMovesPerHour": 0, "reserve": 0,
                 "relay": {"host": "eu1", "main": true, "ipc": "up", "holdSecondsLeft": null, "steamLoggedOn": false,
                           "steamServerId": null, "clients": 1}},
                {"name": "us", "playersOnline": 1, "crossRegionPlayers": 0, "regionMovesPerHour": 0, "reserve": 1,
                 "relay": {"host": "us1", "main": false, "ipc": "held", "holdSecondsLeft": 17, "steamLoggedOn": false,
                           "steamServerId": null, "clients": 1}}
              ],
              "links": [{"hostA": "eu1", "hostB": "us1", "rttP50Ms": null, "rttP99Ms": null, "state": "hold",
                         "holdSecondsLeft": 17}],
              "linkLoss": [{"host": "us1", "state": "held", "holdSeconds": 30.0, "holdSecondsLeft": 17,
                            "openedAt": "2026-12-04T06:00:13.5+00:00", "resumedAt": null}],
              "balancingPaused": "link-loss us1",
              "regionMoves": 0,
              "regionMovesWithPlayers": 0,
              "crossRegionPairs": null,
              "regionNotices": {"sent": 0, "held": 0}
            }
            """;
        var service = Service();
        var cluster = Cluster(DedicatedServerGoalState.On);
        await service.EnsureRelaysAsync(cluster, true, CancellationToken.None);

        var view = await service.GetViewAsync(cluster, CancellationToken.None);
        Assert.Equal("link-loss us1", view.Registry!.BalancingPaused);
        var window = Assert.Single(view.Registry.LinkLoss!);
        Assert.Equal(
            new ClusterRegionLinkLoss(
                "us1",
                "held",
                30,
                17,
                new DateTimeOffset(2026, 12, 4, 6, 0, 13, 500, TimeSpan.Zero),
                null
            ),
            window
        );
        Assert.Contains(view.Alerts, a => a.Code == "link_loss" && a.Message.Contains("17 s more"));
    }

    [Fact]
    public async Task AHostBehindACutLinkDoesNotHoldUpTheView()
    {
        // During a link loss the region host's Host does not answer; the view still shows the Registry's report.
        var service = new ClusterRegionService(
            new ClusterHostClient(
                new HttpClient(
                    new SilentHost(request =>
                        request.RequestUri!.Host == "us1.test" ? null : Host(request)
                    )
                )
            ),
            new ClusterGatewayClient(new HttpClient(new Handler(Registry))),
            null,
            _directory
        )
        {
            ViewStatusTimeout = TimeSpan.FromMilliseconds(300),
        };
        var cluster = Cluster(DedicatedServerGoalState.On);
        _linkState = "hold";

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var view = await service.GetViewAsync(cluster, CancellationToken.None);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.Equal("Running", view.Relays[0].Process);
        Assert.Equal("Unknown", view.Relays[1].Process);
        Assert.Contains("did not answer", view.Relays[1].Failure);
        Assert.Contains(
            view.Alerts,
            a => a.Code == "relay_down" && a.Message.Contains("within 0 s):")
        );
        Assert.NotNull(view.Registry);
        Assert.Contains(view.Alerts, a => a.Code == "link_loss");
    }

    // A Host that never answers when respond gives null, like one behind a cut link.
    private sealed class SilentHost(Func<HttpRequestMessage, HttpResponseMessage?> respond)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token
        )
        {
            if (respond(request) is { } response)
                return response;
            await Task.Delay(Timeout.Infinite, token);
            throw new OperationCanceledException(token);
        }
    }
}
