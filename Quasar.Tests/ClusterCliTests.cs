extern alias Bootstrap;

using System.Net;
using System.Text;
using Bootstrap::Quasar.Bootstrap;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterCliTests
{
    [Fact]
    public void LauncherReadsCamelCaseWorkerManifest()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"workerId":"worker","processId":123,"baseUrl":"http://127.0.0.1:8080"}""");
            var manifest = Bootstrap::Quasar.Bootstrap.Program.ReadManifest(path);
            Assert.NotNull(manifest);
            Assert.Equal("http://127.0.0.1:8080", manifest.BaseUrl);
            Assert.Equal(123, manifest.ProcessId);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LauncherOnlyRetiresTheWorkerNamedByDiscovery()
    {
        var expected = new Magnetar.Protocol.Discovery.WebServiceDiscoveryManifest
            { ProcessId = 123, WorkerId = "original" };
        Assert.True(Bootstrap::Quasar.Bootstrap.Program.IsSameWorker(expected,
            new() { ProcessId = 123, WorkerId = "original" }));
        Assert.False(Bootstrap::Quasar.Bootstrap.Program.IsSameWorker(expected,
            new() { ProcessId = 123, WorkerId = "replacement" }));
        Assert.False(Bootstrap::Quasar.Bootstrap.Program.IsSameWorker(expected,
            new() { ProcessId = 456, WorkerId = "original" }));
    }

    [Fact]
    public async Task LobbyMoveFlagUsesTheRevisionAndExactStationId()
    {
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("/api/v1/clusters/demo/lobby", request.RequestUri!.AbsolutePath);
            using var json = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var body = json.RootElement;
            Assert.Equal(2, body.GetProperty("expectedRevision").GetInt64());
            Assert.Equal(7UL, body.GetProperty("partition").GetUInt64());
            Assert.Equal(9007199254740993L, body.GetProperty("gridId").GetInt64());
            Assert.Equal(-100.5, body.GetProperty("position").GetProperty("z").GetDouble());
            return Response(HttpStatusCode.OK, """{"protocolVersion":1,"data":{"state":"Succeeded"}}""");
        });
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "lobby-set", "demo", "--move", "2", "7",
            "9007199254740993", "10000000", "0", "-100.5", "--url", "http://quasar.test", "--idempotency-key", "move"],
            handler, new StringWriter(), new StringWriter()));
    }

    [Theory]
    [InlineData(new[] { "2", "9007199254740993" }, false)]
    [InlineData(new[] { "2", "9007199254740993", "10000000", "0", "-100.5" }, true)]
    [InlineData(new[] { "2", "9007199254740993", "GPS:Lobby site:10000000:0:-100.5:#FF75C9F1:" }, true)]
    public async Task LobbyGridFlagSendsOnlyTheGridAndAnOptionalSite(string[] values, bool site)
    {
        var handler = new Handler((request, _) =>
        {
            using var json = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var body = json.RootElement;
            Assert.Equal(9007199254740993L, body.GetProperty("gridId").GetInt64());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("partition").ValueKind);
            Assert.Equal(site, body.GetProperty("position").ValueKind == System.Text.Json.JsonValueKind.Object);
            if (site) Assert.Equal(-100.5, body.GetProperty("position").GetProperty("z").GetDouble());
            return Response(HttpStatusCode.OK, """{"protocolVersion":1,"data":{"state":"Succeeded"}}""");
        });
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "lobby-set", "demo", "--grid", .. values,
            "--url", "http://quasar.test", "--idempotency-key", "grid"], handler, new StringWriter(), new StringWriter()));
        Assert.Equal(2, await ClusterCli.RunAsync(["cluster", "lobby-set", "demo", "--grid", "2", "9007199254740993", "GPS:Lobby:1:2:",
            "--url", "http://quasar.test"], handler, new StringWriter(), new StringWriter()));
        Assert.Equal(2, await ClusterCli.RunAsync(["cluster", "lobby-set", "demo", "--grid", "--move", .. values,
            "--url", "http://quasar.test"], handler, new StringWriter(), new StringWriter()));
    }

    [Theory]
    [InlineData("help")]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("serve", "--help")]
    [InlineData("--quiet", "-h")]
    public void LauncherTreatsHelpAsHelp(params string[] args)
    {
        string command = args.FirstOrDefault(arg => !arg.StartsWith('-')) ?? "ensure-running";
        Assert.True(Bootstrap::Quasar.Bootstrap.Program.IsHelpRequest(command, args));
    }

    [Theory]
    [InlineData("--version", "--version")]
    [InlineData("serve --quiet --bogus", "--bogus")]
    [InlineData("serve extra", "extra")]
    [InlineData("ensure-running --force --open-browser", null)]
    [InlineData("serve --quiet --service --headless", null)]
    [InlineData("--console", null)]
    public void LauncherRejectsUnknownArguments(string commandLine, string? expected) =>
        Assert.Equal(expected, Bootstrap::Quasar.Bootstrap.Program.FindInvalidLauncherArgument(
            commandLine.Split(' ')));

    [Fact]
    public async Task ClusterHelpPrintsUsage()
    {
        var stdout = new StringWriter();
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "--help"], null, stdout, new StringWriter()));
        Assert.StartsWith("Usage: Quasar cluster", stdout.ToString());
    }

    [Theory]
    [InlineData("conversion-plugins", "/api/v1/clusters/demo/convert/plugins")]
    [InlineData("fleet", "/api/v1/clusters/demo/fleet")]
    [InlineData("rotation", "/api/v1/clusters/demo/rotation")]
    [InlineData("package-release", "/api/v1/clusters/demo/package-release")]
    [InlineData("package-selection", "/api/v1/clusters/demo/package-selection")]
    [InlineData("dependency-candidate", "/api/v1/clusters/demo/dependency-candidate")]
    [InlineData("dependencies", "/api/v1/clusters/demo/dependencies")]
    [InlineData("deployment-inputs", "/api/v1/clusters/demo/deployment-inputs")]
    [InlineData("deployment", "/api/v1/clusters/demo/deployment")]
    [InlineData("events", "/api/v1/clusters/demo/events?cursor=42&limit=10")]
    [InlineData("chat-history", "/api/v1/clusters/demo/chat/history?cursor=42&limit=10")]
    public async Task ExpandedQueriesPreserveCursor(string command, string expected)
    {
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(expected, request.RequestUri!.PathAndQuery);
            return Response(HttpStatusCode.OK, """{"protocolVersion":1,"data":[]}""");
        });
        int result = await ClusterCli.RunAsync(["cluster", command, "demo", "--url", "http://quasar.test",
            "--cursor", "42", "--limit", "10"], handler, new StringWriter(), new StringWriter());
        Assert.Equal(0, result);
    }

    [Theory]
    [InlineData(new[] { "units" }, "/api/v1/clusters/demo/units")]
    [InlineData(new[] { "unit", "1001" }, "/api/v1/clusters/demo/units/1001")]
    [InlineData(new[] { "unit-at", "1500", "-20.5", "3e5" }, "/api/v1/clusters/demo/units/at?x=1500&y=-20.5&z=3e5")]
    public async Task UnitQueriesReachTheUnitRoutes(string[] command, string expected)
    {
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(expected, request.RequestUri!.PathAndQuery);
            return Response(HttpStatusCode.OK, """{"protocolVersion":1,"data":[]}""");
        });
        string[] args = ["cluster", command[0], "demo", .. command[1..], "--url", "http://quasar.test"];
        Assert.Equal(0, await ClusterCli.RunAsync(args, handler, new StringWriter(), new StringWriter()));
        Assert.Equal(2, await ClusterCli.RunAsync(["cluster", "unit", "demo", "x", "--url", "http://quasar.test"], handler, new StringWriter(), new StringWriter()));
        Assert.Equal(2, await ClusterCli.RunAsync(["cluster", "unit-at", "demo", "1", "2", "--url", "http://quasar.test"], handler, new StringWriter(), new StringWriter()));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 8)]
    public async Task UpdateWaitRequiresMatchingWorkflow(bool matches, int expected)
    {
        var id = Guid.NewGuid();
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(new { id, rollback = true }));
            var handler = new Handler((_, call) => call == 1
                ? Response(HttpStatusCode.OK, """{"protocolVersion":1,"data":{"operationId":"op","state":"Succeeded"}}""")
                : Response(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new { protocolVersion = 1,
                    data = new { id = matches ? id : Guid.NewGuid(), phase = "Complete" } })));
            int code = await ClusterCli.RunAsync(["cluster", "update", "dev", path, "--url", "http://quasar.test", "--wait", "--idempotency-key", "update-test"],
                handler, new StringWriter(), new StringWriter());
            Assert.Equal(expected, code);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task PackageSelectionCarriesRevisionAndIdempotencyKey()
    {
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("/api/v1/clusters/demo/package-selection", request.RequestUri!.AbsolutePath);
            Assert.Equal("select-1", request.Headers.GetValues("Idempotency-Key").Single());
            using var json = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal("1.0.3", json.RootElement.GetProperty("version").GetString());
            Assert.Equal(new string('a', 64), json.RootElement.GetProperty("sha256").GetString());
            Assert.Equal(7, json.RootElement.GetProperty("expectedRevision").GetInt64());
            return Response(HttpStatusCode.OK, """{"protocolVersion":1,"data":{"state":"Succeeded"}}""");
        });
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "package-select", "demo", "1.0.3", new string('a', 64),
            "7", "--url", "http://quasar.test", "--idempotency-key", "select-1"], handler, new StringWriter(), new StringWriter()));
    }

    // SE-1988: a backup's snapshot ID prepares and restores it in one background operation; --wait follows it
    // with a wait long enough for a whole world, and --dependencies picks the freeze.
    [Theory]
    [InlineData(null, "current")]
    [InlineData("backup", "backup")]
    public async Task RestoreBySnapshotIdRunsInTheBackgroundAndFollowsIt(string? dependencies, string expected)
    {
        var snapshot = Guid.NewGuid();
        var handler = new Handler((request, call) =>
        {
            if (call == 1)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("/api/v1/clusters/demo/restore/run", request.RequestUri!.AbsolutePath);
                Assert.Equal("restore-1", request.Headers.GetValues("Idempotency-Key").Single());
                using var json = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Assert.Equal(snapshot, json.RootElement.GetProperty("snapshotId").GetGuid());
                Assert.Equal(expected, json.RootElement.GetProperty("dependencies").GetString());
                return Response(HttpStatusCode.Accepted, """{"protocolVersion":1,"data":{"operationId":"op","state":"Running"}}""");
            }
            Assert.Equal("/api/v1/clusters/demo/operations/op", request.RequestUri!.AbsolutePath);
            return Response(HttpStatusCode.OK, call < 3
                ? """{"protocolVersion":1,"data":{"operationId":"op","state":"Running"}}"""
                : """{"protocolVersion":1,"data":{"operationId":"op","state":"Succeeded"}}""");
        });
        string[] args = ["cluster", "restore", "demo", snapshot.ToString(), "--url", "http://quasar.test",
            "--idempotency-key", "restore-1", "--wait"];
        if (dependencies is not null) args = [.. args, "--dependencies", dependencies];
        Assert.Equal(0, await ClusterCli.RunAsync(args, handler, new StringWriter(), new StringWriter()));
        Assert.Equal(3, handler.Calls);

        var unsent = new Handler((_, _) => throw new InvalidOperationException("must not send"));
        Assert.Equal(2, await ClusterCli.RunAsync(["cluster", "backups", "demo", "--url", "http://quasar.test",
            "--dependencies", "backup"], unsent, new StringWriter(), new StringWriter()));
        Assert.Equal(2, await ClusterCli.RunAsync(["cluster", "restore", "demo", snapshot.ToString(), "--url", "http://quasar.test",
            "--idempotency-key", "restore-2", "--dependencies", "latest"], unsent, new StringWriter(), new StringWriter()));
    }

    // SE-968: no idempotency key, it ends the operation history that would replay one.
    [Fact]
    public async Task PurgeDeletesRetainedDataWithTheIdAsConfirmation()
    {
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Delete, request.Method);
            Assert.Equal("/api/v1/clusters/demo/retained-data?confirmation=demo", request.RequestUri!.PathAndQuery);
            Assert.False(request.Headers.Contains("Idempotency-Key"));
            return Response(HttpStatusCode.OK, """{"protocolVersion":1,"data":{"clusterId":"demo"}}""");
        });
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "purge", "demo", "--url", "http://quasar.test"],
            handler, new StringWriter(), new StringWriter()));
    }

    [Fact]
    public async Task UpdateAbandonPostsWithIdempotencyKey()
    {
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v1/clusters/demo/update/abandon", request.RequestUri!.AbsolutePath);
            Assert.Equal("abandon-1", request.Headers.GetValues("Idempotency-Key").Single());
            return Response(HttpStatusCode.Accepted, """{"protocolVersion":1,"data":{"operationId":"op","state":"Succeeded"}}""");
        });
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "update-abandon", "demo", "--url", "http://quasar.test",
            "--idempotency-key", "abandon-1"], handler, new StringWriter(), new StringWriter()));
        Assert.Equal(1, handler.Calls);

        var unsent = new Handler((_, _) => throw new InvalidOperationException("must not send"));
        Assert.Equal(2, await ClusterCli.RunAsync(["cluster", "update-abandon", "demo", "--url", "http://quasar.test"],
            unsent, new StringWriter(), new StringWriter()));
    }

    [Fact]
    public async Task RollVerbsPostToTheRollRoutes()
    {
        Guid id = Guid.NewGuid();
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            string body = request.Content!.ReadAsStringAsync().Result;
            if (request.RequestUri!.AbsolutePath == "/api/v1/clusters/demo/roll")
                Assert.Contains(id.ToString(), body);
            else if (request.RequestUri.AbsolutePath == "/api/v1/clusters/demo/roll/confirm")
                Assert.Equal("{}", body);
            else
            {
                Assert.Contains(request.RequestUri.AbsolutePath,
                    new[] { "/api/v1/clusters/demo/roll/abort", "/api/v1/clusters/demo/roll/rollback" });
                Assert.Contains("\"reason\":\"too slow\"", body);
            }
            return Response(HttpStatusCode.Accepted, """{"protocolVersion":1,"data":{"operationId":"op","state":"Succeeded"}}""");
        });
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "roll-start", "demo", "--url", "http://quasar.test",
            "--idempotency-key", id.ToString()], handler, new StringWriter(), new StringWriter()));
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "roll-abort", "demo", "too slow", "--url", "http://quasar.test",
            "--idempotency-key", "abort-1"], handler, new StringWriter(), new StringWriter()));
        // SE-2097
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "roll-rollback", "demo", "too slow", "--url", "http://quasar.test",
            "--idempotency-key", "rollback-1"], handler, new StringWriter(), new StringWriter()));
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "roll-confirm", "demo", "--url", "http://quasar.test",
            "--idempotency-key", "confirm-1"], handler, new StringWriter(), new StringWriter()));
        Assert.Equal(4, handler.Calls);
    }

    [Fact]
    public async Task ReleaseUpdatePreparePostsWithIdempotencyKey()
    {
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v1/clusters/demo/release-update-preparation", request.RequestUri!.AbsolutePath);
            Assert.Equal("release-1", request.Headers.GetValues("Idempotency-Key").Single());
            return Response(HttpStatusCode.Accepted, """{"protocolVersion":1,"data":{"operationId":"op","state":"Succeeded"}}""");
        });
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "release-update-prepare", "demo", "--url", "http://quasar.test",
            "--idempotency-key", "release-1"], handler, new StringWriter(), new StringWriter()));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task WorldFilesPreparePostsAFolderAsStorageFiles()
    {
        string folder = Path.Combine(Path.GetTempPath(), "world-files-cli-" + Guid.NewGuid().ToString("N"));
        string mod = Path.Combine(folder, "1521905890.sbm_ModularEncountersSystems");
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "Config-General.xml"), "<MaxNpcGrids>40</MaxNpcGrids>");
        try
        {
            var handler = new Handler((request, _) =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("/api/v1/clusters/demo/world-files-preparation", request.RequestUri!.AbsolutePath);
                Assert.Equal("world-1", request.Headers.GetValues("Idempotency-Key").Single());
                var body = System.Text.Json.JsonSerializer.Deserialize<Quasar.Services.ClusterWorldFilesSelection>(
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
                var file = Assert.Single(body.Files);
                Assert.Equal("Storage/1521905890.sbm_ModularEncountersSystems/Config-General.xml", file.Path);
                Assert.Equal("<MaxNpcGrids>40</MaxNpcGrids>", System.Text.Encoding.UTF8.GetString(file.Content));
                return Response(HttpStatusCode.Accepted, """{"protocolVersion":1,"data":{"operationId":"op","state":"Succeeded"}}""");
            });
            Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "world-files-prepare", "demo", folder, "--url", "http://quasar.test",
                "--idempotency-key", "world-1"], handler, new StringWriter(), new StringWriter()));
            Assert.Equal(1, handler.Calls);
            var unsent = new Handler((_, _) => throw new InvalidOperationException("must not send"));
            Assert.Equal(2, await ClusterCli.RunAsync(["cluster", "world-files-prepare", "demo", folder + "-missing", "--url", "http://quasar.test",
                "--idempotency-key", "world-2"], unsent, new StringWriter(), new StringWriter()));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task RegularNodesPrepareSendsTheCountAndTheOptionalHost()
    {
        string? body = null;
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v1/clusters/demo/regular-nodes-preparation", request.RequestUri!.AbsolutePath);
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Response(HttpStatusCode.Accepted, """{"protocolVersion":1,"data":{"operationId":"op","state":"Succeeded"}}""");
        });
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "regular-nodes-prepare", "demo", "6", "--url", "http://quasar.test",
            "--idempotency-key", "nodes-1"], handler, new StringWriter(), new StringWriter()));
        Assert.Equal("""{"regularNodes":6,"hostId":null}""", body);
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "regular-nodes-prepare", "demo", "3", "second", "--url", "http://quasar.test",
            "--idempotency-key", "nodes-2"], handler, new StringWriter(), new StringWriter()));
        Assert.Equal("""{"regularNodes":3,"hostId":"second"}""", body);
        var unsent = new Handler((_, _) => throw new InvalidOperationException("must not send"));
        foreach (string count in new[] { "0", "-1", "six" })
            Assert.Equal(2, await ClusterCli.RunAsync(["cluster", "regular-nodes-prepare", "demo", count, "--url", "http://quasar.test",
                "--idempotency-key", "nodes-3"], unsent, new StringWriter(), new StringWriter()));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("9223372036854775807")]
    [InlineData("abc")]
    public async Task InvalidPackageRevisionDoesNotSendRequest(string revision)
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("must not send"));
        Assert.Equal(2, await ClusterCli.RunAsync(["cluster", "package-select", "demo", "1.0.3", new string('a', 64),
            revision, "--url", "http://quasar.test", "--idempotency-key", "select-1"], handler, new StringWriter(), new StringWriter()));
    }

    [Fact]
    public async Task PackageStagePinsVersionAndChecksum()
    {
        string checksum = new('a', 64);
        var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("/api/v1/clusters/demo/package", request.RequestUri!.AbsolutePath);
            Assert.Equal("stage-1", request.Headers.GetValues("Idempotency-Key").Single());
            var json = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal("1.0.3", json.RootElement.GetProperty("version").GetString());
            Assert.Equal(checksum, json.RootElement.GetProperty("sha256").GetString());
            return Response(HttpStatusCode.OK, """{"protocolVersion":1,"data":{"state":"Succeeded"}}""");
        });
        Assert.Equal(0, await ClusterCli.RunAsync(["cluster", "package-stage", "demo", "1.0.3", checksum,
            "--url", "http://quasar.test", "--idempotency-key", "stage-1"], handler, new StringWriter(), new StringWriter()));
    }

    [Theory]
    [InlineData("command", "commands", "POST")]
    [InlineData("recover", "recover", "POST")]
    [InlineData("dependencies-stage", "dependencies", "PUT")]
    [InlineData("convert-to-cluster", "convert/from-server", "POST")]
    [InlineData("convert-to-server", "convert/to-server", "POST")]
    public async Task JsonCommandUsesSharedMutationRoute(string command, string route, string method)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"action":"save-all"}""");
            var handler = new Handler((request, _) =>
            {
                Assert.Equal(new HttpMethod(method), request.Method);
                Assert.Equal("/api/v1/clusters/demo/" + route, request.RequestUri!.AbsolutePath);
                Assert.Equal("save-42", request.Headers.GetValues("Idempotency-Key").Single());
                Assert.Contains("save-all", request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return Response(HttpStatusCode.Accepted, """{"protocolVersion":1,"data":{"operationId":"op-a","state":"Running"}}""");
            });
            Assert.Equal(0, await ClusterCli.RunAsync(["cluster", command, "demo", path, "--url", "http://quasar.test",
                "--idempotency-key", "save-42"], handler, new StringWriter(), new StringWriter()));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task QueryUsesServicePrincipalTokenAndWritesJsonOnly()
    {
        string variable = "QUASAR_CLI_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "test-bearer");
        try
        {
            var handler = new Handler((request, _) =>
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal("test-bearer", request.Headers.Authorization?.Parameter);
                Assert.Equal("/api/v1/clusters", request.RequestUri?.AbsolutePath);
                return Response(HttpStatusCode.OK, """{"protocolVersion":1,"capturedAt":"2026-01-01T00:00:00Z","data":[]}""");
            });
            var output = new StringWriter();
            var error = new StringWriter();

            int exitCode = await ClusterCli.RunAsync(
                ["cluster", "list", "--url", "http://quasar.test", "--token-env", variable],
                handler, output, error);

            Assert.Equal(0, exitCode);
            Assert.Equal("", error.ToString());
            Assert.Equal("{\"protocolVersion\":1,\"capturedAt\":\"2026-01-01T00:00:00Z\",\"data\":[]}" + Environment.NewLine,
                output.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task GoalWaitPollsDurableOperation()
    {
        var handler = new Handler((request, call) =>
        {
            if (call == 1)
            {
                Assert.Equal(HttpMethod.Put, request.Method);
                Assert.Equal("factory-42", request.Headers.GetValues("Idempotency-Key").Single());
                Assert.Contains("\"goal\":\"On\"", request.Content!.ReadAsStringAsync().Result);
                var accepted = Response(HttpStatusCode.Accepted,
                    """{"protocolVersion":1,"capturedAt":"2026-01-01T00:00:00Z","data":{"operationId":"op-1","state":"Running"}}""");
                accepted.Headers.Location = new Uri("/api/v1/clusters/dev/operations/op-1", UriKind.Relative);
                return accepted;
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/v1/clusters/dev/operations/op-1", request.RequestUri?.AbsolutePath);
            return Response(HttpStatusCode.OK,
                """{"protocolVersion":1,"capturedAt":"2026-01-01T00:00:01Z","data":{"operationId":"op-1","state":"Succeeded"}}""");
        });
        var output = new StringWriter();

        int exitCode = await ClusterCli.RunAsync(
            ["cluster", "goal", "dev", "on", "--url", "http://quasar.test",
                "--idempotency-key", "factory-42", "--wait", "--wait-timeout", "5"],
            handler, output, new StringWriter());

        Assert.Equal(0, exitCode);
        Assert.Equal(2, handler.Calls);
        Assert.Contains("\"state\":\"Succeeded\"", output.ToString());
        Assert.DoesNotContain("\"state\":\"Running\"", output.ToString());
    }

    [Fact]
    public async Task FailedOperationHasStableExitCode()
    {
        var handler = new Handler((_, _) => Response(HttpStatusCode.Accepted,
            """{"protocolVersion":1,"capturedAt":"2026-01-01T00:00:00Z","data":{"operationId":"op-1","state":"Failed","error":{"code":"nope","message":"No."}}}"""));

        int exitCode = await ClusterCli.RunAsync(
            ["cluster", "goal", "dev", "off", "--url", "http://quasar.test",
                "--idempotency-key", "factory-43"], handler, new StringWriter(), new StringWriter());

        Assert.Equal(7, exitCode);
    }

    [Fact]
    public async Task ExistingOperationCanBeWaitedAfterCallerRestart()
    {
        var handler = new Handler((request, call) =>
        {
            Assert.Equal("/api/v1/clusters/dev/operations/op-1", request.RequestUri?.AbsolutePath);
            string state = call == 1 ? "Running" : "Succeeded";
            return Response(HttpStatusCode.OK,
                "{\"protocolVersion\":1,\"capturedAt\":\"2026-01-01T00:00:00Z\","
                + "\"data\":{\"operationId\":\"op-1\",\"state\":\"" + state + "\"}}");
        });

        int exitCode = await ClusterCli.RunAsync(
            ["cluster", "operation", "dev", "op-1", "--url", "http://quasar.test",
                "--wait", "--wait-timeout", "5"], handler, new StringWriter(), new StringWriter());

        Assert.Equal(0, exitCode);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task AuthorizationFailureHasStableExitCode()
    {
        var handler = new Handler((_, _) => Response(HttpStatusCode.Forbidden,
            """{"protocolVersion":1,"capturedAt":"2026-01-01T00:00:00Z","error":{"code":"scope_forbidden","message":"Denied."}}"""));

        int exitCode = await ClusterCli.RunAsync(
            ["cluster", "status", "dev", "--url", "http://quasar.test"],
            handler, new StringWriter(), new StringWriter());

        Assert.Equal(5, exitCode);
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string json)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        response.Headers.TryAddWithoutValidation("X-Cluster-Gateway-Protocol", "1");
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(respond(request, ++Calls));
    }
}
