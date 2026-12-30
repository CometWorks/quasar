extern alias Host;
using System.Text.Json;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// The Gateway Host's one-time conversion of a partition world into world units, with the packaged tools faked.
public sealed class HostUnitConversionTests : IDisposable
{
    private const string Bundle = "bundle-sha";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "host-units-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _calls = [];
    private readonly List<IReadOnlyDictionary<string, string>> _environments = [];

    // What the fake tools answer.
    private bool _converted;
    private string[] _planProblems = [];
    private string[] _worldProblems = [];
    private int _unnamed;
    private int _applyExit;
    private string _save;

    private string State => Path.Combine(_root, "state");
    private string Artifacts => Path.Combine(_root, "artifacts");
    private string Runtime => Path.Combine(_root, "runtime");
    private string Registry => Path.Combine(Runtime, "gateway/registry/registry.db");
    private string ConfigRoot => Path.Combine(_root, "config");

    public HostUnitConversionTests()
    {
        _save = Path.Combine(Runtime, "nodes/node-1/data/Saves/p1/SANDBOX_0_0_0_.sbs");
        Put(_save, "grid");
        Put(Registry, "partitions");
        Put(Path.Combine(Artifacts, "Package/cli/managed_deployment.py"), "run([registry, \"--convert-units\"])");
        Put(Path.Combine(Artifacts, "Package/registry/ClusterRegistry.dll"), "");
        Put(Path.Combine(Artifacts, "Package/tools/MagnetarWorld/MagnetarWorld.dll"), "");
        Put(Path.Combine(Artifacts, "Dependencies/payload/DedicatedServer/DedicatedServer64/Sandbox.Game.dll"), "");
        Put(Path.Combine(ConfigRoot, "seed/world-authority/Mods/1.sbm/metadata.mod"), "");
    }

    public void Dispose() => TestDirectory.Delete(_root);

    private static void Put(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private HostApp.BundleManifest Manifest(string? artifacts = null) => new(1, "rev-2", [], [],
        Gateway: new HostApp.GatewaySpawnSpec("gateway", "gateway", [], [], []), ArtifactRoot: artifacts ?? Artifacts,
        RuntimeRoot: Runtime, ClusterId: "cluster", HostId: "host");

    private HostApp.BundleManifest OldRelease()
    {
        string old = Path.Combine(_root, "old-artifacts");
        Put(Path.Combine(old, "Package/cli/managed_deployment.py"), "run([registry])");
        return Manifest(old);
    }

    private HostApp.ExecutionBundle Candidate() => Load(Manifest());

    private HostApp.ExecutionBundle Load(HostApp.BundleManifest manifest)
    {
        string path = Path.Combine(ConfigRoot, "bundle.json");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web);
        File.WriteAllBytes(path, bytes);
        return HostApp.ExecutionBundle.Load(path, HostApp.ExecutionBundle.Hash(bytes));
    }

    private HostApp.UnitConversion Conversion() => new(State)
    {
        RunTool = (run, _) =>
        {
            string verb = run.Arguments[0] == "to-units"
                ? run.Arguments.Contains("--dry-run") ? "dry-run" : "to-units" : run.Arguments[1];
            _calls.Add(verb);
            switch (verb)
            {
                case "plan":
                    Put(run.Arguments[3], JsonSerializer.Serialize(new
                    {
                        converted = _converted,
                        saves = new[] { new { id = "p1", locations = new[] { _save } } },
                        problems = _planProblems,
                    }));
                    return Task.FromResult((_planProblems.Length == 0 ? 0 : 1, "plan"));
                case "apply":
                    File.WriteAllText(Registry, _applyExit == 0 ? "units" : "half written");
                    return Task.FromResult((_applyExit, "apply failed here"));
                default:
                    _environments.Add(run.Environment);
                    Put(Path.Combine(run.Arguments[2], "result.json"), JsonSerializer.Serialize(new
                    {
                        problems = _worldProblems,
                        counts = new
                        {
                            units = 3,
                            grids = 4,
                            savesWithUnnamedSubtypes = _unnamed,
                            dropped = new Dictionary<string, int> { ["MyObjectBuilder_FloatingObject"] = 2 },
                        },
                    }));
                    return Task.FromResult((_worldProblems.Length == 0 ? 0 : 1, "to-units"));
            }
        },
    };

    private Task<Quasar.Host.Contract.V1.HostUnitConversion> Prepare(HostApp.UnitConversion units) =>
        units.PrepareAsync("cluster", Candidate(), Bundle, OldRelease(), null, CancellationToken.None);

    [Fact]
    public async Task PreparesWithoutTouchingTheRegistryThenActivationAppliesWithACopy()
    {
        var units = Conversion();
        var result = await Prepare(units);

        Assert.True(result.Required);
        Assert.Equal("World converted to units: 3 units, 4 grids; dropped by design: 2 FloatingObject.", result.Summary);
        Assert.Equal(["plan", "dry-run", "to-units"], _calls);
        Assert.Equal("partitions", File.ReadAllText(Registry));
        Assert.EndsWith(Path.Combine("seed", "world-authority", "Mods"), _environments[0]["MAGNETAR_WORLD_MODS"]);

        // A Host that restarted between the two steps reads the same record.
        var apply = Conversion().CheckActivation("cluster", Candidate(), Bundle, OldRelease());
        Assert.NotNull(apply);
        apply();

        Assert.Equal("units", File.ReadAllText(Registry));
        string copy = Assert.Single(Directory.GetFiles(State, "registry.db", SearchOption.AllDirectories));
        Assert.Equal("partitions", File.ReadAllText(copy));

        // The replayed activation finds a converted registry.
        _converted = true;
        Assert.Null(Conversion().CheckActivation("cluster", Candidate(), Bundle, OldRelease()));
        Assert.False((await Prepare(Conversion())).Required);
    }

    [Fact]
    public async Task AFailedApplyRestoresTheRegistryAndCanBeRetried()
    {
        var units = Conversion();
        await Prepare(units);
        _applyExit = 1;

        var apply = units.CheckActivation("cluster", Candidate(), Bundle, OldRelease())!;
        var error = Assert.Throws<HostApp.UnitConversionRefusedException>(apply);

        Assert.Contains("apply failed here", error.Message);
        Assert.Equal("partitions", File.ReadAllText(Registry));
        Assert.NotNull(units.CheckActivation("cluster", Candidate(), Bundle, OldRelease()));
    }

    [Theory]
    [InlineData("unnamed", "mods")]
    [InlineData("world", "without loss")]
    [InlineData("plan", "refused the registry")]
    [InlineData("missing", "not on the Gateway host")]
    [InlineData("tool", "is missing on this host")]
    public async Task RefusesRatherThanLosingData(string fault, string expected)
    {
        if (fault == "unnamed") _unnamed = 16;
        if (fault == "world") _worldProblems = ["grid 1 has no owner"];
        if (fault == "plan") _planProblems = ["refused: no clean shutdown"];
        if (fault == "missing") File.Delete(_save);
        if (fault == "tool") File.Delete(Path.Combine(Artifacts, "Package/tools/MagnetarWorld/MagnetarWorld.dll"));

        var error = await Assert.ThrowsAsync<HostApp.UnitConversionRefusedException>(() => Prepare(Conversion()));

        Assert.Contains(expected, error.Message);
        Assert.Equal("partitions", File.ReadAllText(Registry));
        Assert.DoesNotContain("apply", _calls);
    }

    [Fact]
    public void ActivationWithoutAPreparedConversionIsRefused()
    {
        var error = Assert.Throws<HostApp.UnitConversionRefusedException>(
            () => Conversion().CheckActivation("cluster", Candidate(), Bundle, OldRelease()));
        Assert.Contains("managed update", error.Message);
    }

    [Fact]
    public async Task APreparedConversionOfAnOlderWorldIsNotApplied()
    {
        await Prepare(Conversion());
        File.WriteAllText(Registry, "partitions, ran again");

        Assert.Throws<HostApp.UnitConversionRefusedException>(
            () => Conversion().CheckActivation("cluster", Candidate(), Bundle, OldRelease()));
    }

    [Fact]
    public void ReleasesWithoutUnitsOrWithoutARegistryAreLeftAlone()
    {
        var old = OldRelease();
        Assert.False(HostApp.UnitConversion.UnitsBundle(old));
        Assert.Null(Conversion().CheckActivation("cluster", Load(old), Bundle, old));
        File.Delete(Registry);
        Assert.Null(Conversion().CheckActivation("cluster", Candidate(), Bundle, old));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task AnUncleanStopOfAUnitsReleaseIsLeftToTheGateway()
    {
        _planProblems = ["refused: no clean shutdown"];
        var units = Conversion();

        var result = await units.PrepareAsync("cluster", Candidate(), Bundle, Manifest(), null, CancellationToken.None);

        Assert.False(result.Required);
        Assert.Null(units.CheckActivation("cluster", Candidate(), Bundle, Manifest()));
    }
}
