using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CometWorks.ClusterGateway.AdminContract.V1;
using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterGatewayClientTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public async Task HealthQueryAcceptsMatchingVersionedEnvelope()
    {
        var envelope = new AdminEnvelope<GatewayHealth>(AdminProtocol.Version, DateTimeOffset.UtcNow,
            new GatewayHealth("cluster-gateway", true, "direct-transport-v1"));
        var handler = new StubHandler(_ => Response(HttpStatusCode.OK, envelope));
        var client = new ClusterGatewayClient(new HttpClient(handler));

        AdminEnvelope<GatewayHealth> result = await client.GetHealthAsync(Definition(), CancellationToken.None);

        Assert.Equal("cluster-gateway", result.Data.Service);
        Assert.Equal("http://gateway.test/admin/v1/health", handler.RequestUri?.ToString());
    }

    [Fact]
    public async Task QueryRejectsMismatchedProtocolHeader()
    {
        var envelope = new AdminEnvelope<GatewayHealth>(AdminProtocol.Version, DateTimeOffset.UtcNow,
            new GatewayHealth("cluster-gateway", true, "direct-transport-v1"));
        HttpResponseMessage response = Response(HttpStatusCode.OK, envelope);
        response.Headers.Remove("X-Cluster-Gateway-Protocol");
        response.Headers.Add("X-Cluster-Gateway-Protocol", "2");
        var client = new ClusterGatewayClient(new HttpClient(new StubHandler(_ => response)));

        ClusterGatewayException exception = await Assert.ThrowsAsync<ClusterGatewayException>(() =>
            client.GetHealthAsync(Definition(), CancellationToken.None));

        Assert.Equal(HttpStatusCode.BadGateway, exception.StatusCode);
        Assert.Equal("protocol_mismatch", exception.Code);
    }

    [Fact]
    public async Task QueryPreservesGatewayErrorCode()
    {
        var envelope = new AdminErrorEnvelope(AdminProtocol.Version, DateTimeOffset.UtcNow,
            new AdminError("cluster_not_ready", "Cluster registry is not ready."));
        var client = new ClusterGatewayClient(new HttpClient(new StubHandler(_ =>
            Response(HttpStatusCode.ServiceUnavailable, envelope))));

        ClusterGatewayException exception = await Assert.ThrowsAsync<ClusterGatewayException>(() =>
            client.GetHealthAsync(Definition(), CancellationToken.None));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
        Assert.Equal("cluster_not_ready", exception.Code);
    }

    [Fact]
    public async Task RecoveryQueryPreservesAuthoritativeCoverage()
    {
        var readiness = new RecoveryReadiness(
            RecoveryReadinessState.AtRisk,
            new RecoveryPoint("online-1", RecoveryConsistency.CutConsistent, 42),
            10,
            12,
            5,
            new ArtifactCoverage(2, 2, 1, 1),
            new ArtifactCoverage(1, 1, 2, 2),
            new ArtifactCoverage(1, 1, 1, 1),
            new RegistryDurability(true, DateTimeOffset.UtcNow, 3, 4096),
            [],
            ["partitionSingleCopy"]);
        var envelope = new AdminEnvelope<RecoveryReadiness>(AdminProtocol.Version, DateTimeOffset.UtcNow, readiness);
        var handler = new StubHandler(_ => Response(HttpStatusCode.OK, envelope));
        var client = new ClusterGatewayClient(new HttpClient(handler));

        AdminEnvelope<RecoveryReadiness> result = await client.GetRecoveryReadinessAsync(
            Definition(), CancellationToken.None);

        Assert.Equal(RecoveryReadinessState.AtRisk, result.Data.State);
        Assert.Equal(2, result.Data.PartitionSaves.Covered);
        Assert.Equal("http://gateway.test/admin/v1/recovery-readiness", handler.RequestUri?.ToString());
    }

    [Theory]
    [InlineData("config", "PUT")]
    [InlineData("shutdown", "POST")]
    [InlineData("gateway/restart", "POST")]
    public async Task MutationsSendStableKeyAndReadRunningOperation(string route, string method)
    {
        const string json = """{"protocolVersion":1,"capturedAt":"2026-09-01T00:00:00Z","data":{"operationId":"op-1","kind":"test","state":"Running","actor":"test","idempotencyKey":"request-1","createdAt":"2026-09-01T00:00:00Z","updatedAt":"2026-09-01T00:00:00Z","target":null,"result":null,"error":null}}""";
        var handler = new StubHandler(request =>
        {
            Assert.Equal("request-1", request.Headers.GetValues("Idempotency-Key").Single());
            var response = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent(json) };
            response.Headers.Add("X-Cluster-Gateway-Protocol", "1");
            return response;
        });
        var client = new ClusterGatewayClient(new HttpClient(handler));
        var result = route switch
        {
            "config" => await client.SetPolicyAsync(Definition(), new AdminConfigUpdate(2, []), "request-1", CancellationToken.None),
            "shutdown" => await client.ShutdownAsync(Definition(), new ShutdownRequest(GraceSeconds: 0), "request-1", CancellationToken.None),
            _ => await client.RestartGatewayAsync(Definition(), "request-1", CancellationToken.None),
        };
        Assert.Equal(AdminOperationState.Running, result.Data.State);
        Assert.Equal(method, handler.Method?.Method);
        Assert.Equal("http://gateway.test/admin/v1/" + route, handler.RequestUri?.ToString());
        if (route == "config") Assert.Contains("\"expectedRevision\":2", handler.RequestBody);
    }

    [Fact]
    public async Task CurrentStatusPreservesHealthIndependentOfLifecyclePhase()
    {
        const string json = """{"protocolVersion":1,"capturedAt":"2026-09-01T00:00:00Z","data":{"clusterId":"demo","worldId":"world","phase":"Serving","startup":"Warm","shutdownStarted":null,"lastCleanShutdown":null,"executorSilent":true,"globalSpawnHalted":false,"degradedReasons":[],"counts":{"connectedClients":3,"nodes":2,"partitions":4,"saves":4,"handovers":0,"incompleteHandovers":0,"snapshots":1,"voxelBases":0,"voxelJournals":0,"pendingDeletes":0,"walRecords":3,"walBytes":123},"worldAuthority":{"node":"wa-1","epoch":300,"generation":2,"leaseExpires":"2026-09-01T00:01:00Z"},"nodes":[],"executors":[],"acceptingPlayers":false,"health":"Warning","reasonCodes":["executorSilence"],"observedAt":"2026-09-01T00:00:00Z"}}""";
        var client = WireClient(json);
        var result = await client.GetStatusAsync(Definition(), CancellationToken.None);
        Assert.Equal(ClusterPhase.Serving, result.Data.Phase);
        Assert.Equal(AdminHealth.Warning, result.Data.Health);
        Assert.False(result.Data.AcceptingPlayers);
        Assert.Equal(["executorSilence"], result.Data.ReasonCodes);
        Assert.Equal(300, result.Data.WorldAuthority.Epoch);
    }

    [Fact]
    public async Task UnitCountsAndCarrierUnitsAreNullFromAGatewayBeforeUnits()
    {
        const string old = """{"protocolVersion":1,"capturedAt":"2026-09-01T00:00:00Z","data":{"clusterId":"demo","worldId":"world","phase":"Serving","startup":"Warm","shutdownStarted":null,"lastCleanShutdown":null,"executorSilent":false,"globalSpawnHalted":false,"degradedReasons":[],"counts":{"connectedClients":1,"nodes":2,"partitions":4,"saves":4,"handovers":0,"incompleteHandovers":0,"snapshots":1,"voxelBases":0,"voxelJournals":0,"pendingDeletes":0,"walRecords":3,"walBytes":123},"worldAuthority":{"node":"wa-1","epoch":300,"generation":2,"leaseExpires":"2026-09-01T00:01:00Z"},"nodes":[],"executors":[],"acceptingPlayers":true,"health":"Healthy","reasonCodes":[],"observedAt":"2026-09-01T00:00:00Z"}}""";
        Assert.Null((await WireClient(old).GetStatusAsync(Definition(), default)).Data.Counts.Units);
        string current = old.Replace("\"walBytes\":123", "\"walBytes\":123,\"units\":{\"total\":5,\"online\":3,\"flipping\":1,\"unloading\":0,\"offline\":1,\"pinned\":2}");
        Assert.Equal(new UnitCounts(5, 3, 1, 0, 1, 2), (await WireClient(current).GetStatusAsync(Definition(), default)).Data.Counts.Units);

        const string client = """{"clientId":7,"playerName":"P","identityId":70,"admissionState":"Admitted","isAdmin":false,"node":"node-1","partition":1,"connectedAt":"2026-09-01T00:00:00Z","lastClientActivity":"2026-09-01T00:00:00Z"}""";
        var clients = (await WireClient("{\"protocolVersion\":1,\"capturedAt\":\"2026-09-01T00:00:00Z\",\"data\":[" + client + ","
            + client.Replace("}", ",\"character\":9001,\"carrierUnit\":1001}") + "]}").GetClientsAsync(Definition(), default)).Data;
        Assert.Equal((null, null), (clients[0].Character, clients[0].CarrierUnit));
        Assert.Equal((9001L, 1001L), (clients[1].Character!.Value, clients[1].CarrierUnit!.Value));
    }

    [Fact]
    public async Task UnitListParsesTheWireShapeAndRejectsAMissingPlayersArray()
    {
        const string unit = """{"unit":1001,"state":"Flipping","owner":"node-1","epoch":5,"grantTarget":"node-2","grantEpoch":6,"place":{"x":1,"y":2,"z":3,"radius":40},"loadUs":850.5,"speed":3.5,"fast":false,"aboard":true,"players":[76561198000000001],"save":{"stamp":41,"writtenAt":"2026-09-01T00:00:00Z","node":"node-1","epoch":5,"entities":7,"parked":false},"pin":null,"lobby":true}""";
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/capabilities")
            ? Response(HttpStatusCode.OK, new AdminEnvelope<AdminCapabilities>(1, DateTimeOffset.UtcNow, new("registry", AdminScope.Query, [], new Dictionary<string, string> { ["units"] = "v1" })))
            : Raw("{\"protocolVersion\":1,\"capturedAt\":\"2026-09-01T00:00:00Z\",\"data\":[" + unit + "]}"));
        var client = new ClusterGatewayClient(new HttpClient(handler));
        var row = Assert.Single((await client.GetUnitsAsync(Definition(), "node 1", UnitState.Flipping, default)).Data);
        Assert.Equal("http://gateway.test/admin/v1/units?node=node%201&state=Flipping", handler.RequestUri?.AbsoluteUri);
        Assert.Equal((UnitState.Flipping, "node-2", 6L, true, 7), (row.State, row.GrantTarget, row.GrantEpoch!.Value, row.Lobby, row.Save!.Entities));

        var broken = new ClusterGatewayClient(new HttpClient(new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/capabilities")
            ? Response(HttpStatusCode.OK, new AdminEnvelope<AdminCapabilities>(1, DateTimeOffset.UtcNow, new("registry", AdminScope.Query, [], new Dictionary<string, string> { ["units"] = "v1" })))
            : Raw("{\"protocolVersion\":1,\"capturedAt\":\"2026-09-01T00:00:00Z\",\"data\":[" + unit.Replace("\"players\":[76561198000000001],", "") + "]}"))));
        Assert.Equal("protocol_mismatch", (await Assert.ThrowsAsync<ClusterGatewayException>(() => broken.GetUnitsAsync(Definition(), null, null, default))).Code);
    }

    private static HttpResponseMessage Raw(string json)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        response.Headers.Add("X-Cluster-Gateway-Protocol", "1");
        return response;
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task MissingRequiredCurrentFieldsAreRejected(string data)
    {
        var client = WireClient("{\"protocolVersion\":1,\"capturedAt\":\"2026-09-01T00:00:00Z\",\"data\":" + data + "}");
        var error = await Assert.ThrowsAsync<ClusterGatewayException>(() => client.GetStatusAsync(Definition(), CancellationToken.None));
        Assert.Equal("protocol_mismatch", error.Code);
    }

    private static ClusterGatewayClient WireClient(string json) => new(new HttpClient(new StubHandler(_ =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        response.Headers.Add("X-Cluster-Gateway-Protocol", "1");
        return response;
    })));

    [Fact]
    public async Task StatusRejectsAnotherClustersIdentityBeforeAnyConsumerUsesIt()
    {
        var now = DateTimeOffset.UtcNow;
        var status = new ClusterStatus("other", "world", ClusterPhase.Serving, StartupKind.Warm,
            null, null, false, false, [], new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
            new(null, 0, 0, now), [], [], true, AdminHealth.Healthy, [], now);
        var client = new ClusterGatewayClient(new HttpClient(new StubHandler(_ => Response(HttpStatusCode.OK,
            new AdminEnvelope<ClusterStatus>(AdminProtocol.Version, now, status)))));
        var error = await Assert.ThrowsAsync<ClusterGatewayException>(() => client.GetStatusAsync(Definition(), default));
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.Equal("cluster_identity_mismatch", error.Code);
    }

    private static ClusterDefinition Definition() => new()
    {
        UniqueName = "demo",
        GatewayUrl = "http://gateway.test",
    };

    private static HttpResponseMessage Response<T>(HttpStatusCode statusCode, T body)
    {
        var response = new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json"),
        };
        response.Headers.Add("X-Cluster-Gateway-Protocol", AdminProtocol.Version.ToString());
        return response;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            Method = request.Method;
            RequestBody = request.Content == null
                ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }
}
