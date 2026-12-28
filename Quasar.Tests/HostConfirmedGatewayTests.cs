extern alias Host;
using Quasar.Host.Contract.V1;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2097: a confirmed roll promotes the active bundle from under a live Gateway. The Host still takes that Gateway's
// spec (its On and its Off with a stop fence), or the cluster could never stop again.
public sealed class HostConfirmedGatewayTests
{
    private static readonly HostAttachmentSpec Promoted =
        new("cluster", "http://gateway.test", "TOKEN", "/new/bundle.json", new string('b', 64), "/runs");

    private static GatewaySpec Spec(char hash) => new("cluster", GatewayGoal.Off, $"/{hash}/bundle.json",
        new string(hash, 64), "revision", [29416], "/runs/gateway", new(42, DateTimeOffset.UtcNow), Guid.NewGuid());

    [Fact]
    public void TheLiveGatewaysOwnBundleStaysAdmissible()
    {
        GatewaySpec running = Spec('a') with { Goal = GatewayGoal.On, StopFence = null };
        Assert.True(HostApp.HostCommandServer.ManagedGatewaySpec(Promoted, running, Spec('a')));
        Assert.True(HostApp.HostCommandServer.ManagedGatewaySpec(Promoted, running, Spec('b')));
        Assert.True(HostApp.HostCommandServer.ManagedGatewaySpec(Promoted with { CandidateBundleManifestSha256 = new string('c', 64) },
            running, Spec('c')));
        Assert.False(HostApp.HostCommandServer.ManagedGatewaySpec(Promoted, running, Spec('d')));
        Assert.False(HostApp.HostCommandServer.ManagedGatewaySpec(Promoted, null, Spec('a')));
        Assert.False(HostApp.HostCommandServer.ManagedGatewaySpec(Promoted, running, Spec('a') with { StartGeneration = null }));
        Assert.False(HostApp.HostCommandServer.ManagedGatewaySpec(Promoted, running, Spec('b') with { StartGeneration = Guid.Empty }));
    }

    // SE-3036: the relay too, but no swap ever puts it on a candidate.
    [Fact]
    public void TheLiveRelaysOwnBundleStaysAdmissible()
    {
        GatewaySpec running = Spec('a') with { Goal = GatewayGoal.On, StopFence = null };
        Assert.True(HostApp.HostCommandServer.ManagedRelaySpec(Promoted, running, Spec('a')));
        Assert.True(HostApp.HostCommandServer.ManagedRelaySpec(Promoted, running, Spec('b')));
        Assert.False(HostApp.HostCommandServer.ManagedRelaySpec(Promoted with { CandidateBundleManifestSha256 = new string('c', 64) },
            running, Spec('c')));
        Assert.False(HostApp.HostCommandServer.ManagedRelaySpec(Promoted, running, Spec('b') with { StartGeneration = null }));
    }
}
