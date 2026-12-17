using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Auth;
using Xunit;

namespace Quasar.Tests;

// DIS-0139 / #509: a dependency the operator removed stays out of the profile.
public sealed class ModDependencyExclusionTests
{
    // Parent declares Original and Library; Original declares Nested. Patch replaces Original.
    private const long Parent = 1001, Original = 1002, Library = 1003, Nested = 1004, Patch = 1005;

    [Fact]
    public async Task ExcludedDependencyIsNeitherAddedNorReported()
    {
        var requested = new List<long>();
        var resolver = await ResolverAsync(requested);

        var result = await resolver.ResolveDependenciesAsync(
            [Mod(Parent), Mod(Patch)], sortLoadOrder: true, excludedDependencyIds: new HashSet<long> { Original });

        Assert.Equal(new[] { Parent, Library, Patch }, result.Mods.Select(mod => mod.WorkshopId).Order());
        Assert.Equal(1, result.AddedDependencyCount);
        Assert.Empty(Unresolved(result));
        // The excluded mod, and what only it depends on, are not even looked up.
        Assert.DoesNotContain(Original, requested);
        Assert.DoesNotContain(Nested, requested);
        Assert.DoesNotContain(result.DependencyTreeRows, row => row.WorkshopId is Original or Nested);
    }

    [Fact]
    public async Task WithoutExclusionTheDependencyIsAdded()
    {
        var resolver = await ResolverAsync([]);

        var result = await resolver.ResolveDependenciesAsync([Mod(Parent)], sortLoadOrder: true);

        Assert.Equal(new[] { Parent, Original, Library, Nested }, result.Mods.Select(mod => mod.WorkshopId).Order());
        Assert.Empty(Unresolved(result));
    }

    [Fact]
    public async Task ExcludedModThatReachedTheListIsDroppedOnEveryPath()
    {
        var profile = new QuasarConfigProfile
        {
            Mods = [Mod(Parent), Mod(Original, dependency: true), Mod(Patch)],
            ExcludedDependencies = [Mod(Original)],
        };

        var sorted = await (await ResolverAsync([])).ResolveDependenciesAsync(profile, sortLoadOrder: true);
        Assert.DoesNotContain(sorted.Mods, mod => mod.WorkshopId is Original or Nested);
        Assert.Empty(Unresolved(sorted));

        // Without a Web API key nothing is resolved, but the excluded mod still stays out.
        var keyless = await (await ResolverAsync([], webApiKey: "")).ResolveDependenciesAsync(profile);
        Assert.Equal(new[] { Parent, Patch }, keyless.Mods.Select(mod => mod.WorkshopId));
    }

    [Fact]
    public void RemovingADependencyRowExcludesIt()
    {
        var profile = new QuasarConfigProfile { Mods = [Mod(Parent), Mod(Original, dependency: true)] };

        Assert.True(QuasarModDependencyExclusions.Remove(profile, Original));
        Assert.Equal(new[] { Parent }, profile.Mods.Select(mod => mod.WorkshopId));
        Assert.True(QuasarModDependencyExclusions.IsExcluded(profile, Original));

        // A mod the operator picked is removed, not excluded.
        Assert.False(QuasarModDependencyExclusions.Remove(profile, Parent));
        Assert.False(QuasarModDependencyExclusions.IsExcluded(profile, Parent));

        Assert.True(QuasarModDependencyExclusions.Include(profile, Original));
        Assert.Null(profile.ExcludedDependencies);
    }

    [Fact]
    public void ClusterCompanionModCannotBeExcluded()
    {
        var profile = new QuasarConfigProfile { ClusterProfile = true };
        QuasarClusterProfileRules.EnsureRequiredMod(profile);

        Assert.False(QuasarModDependencyExclusions.Exclude(profile, QuasarClusterProfileRules.MagnetarModId, "MagnetarMod"));
        Assert.Null(profile.ExcludedDependencies);
        Assert.Contains(profile.Mods, mod => mod.WorkshopId == QuasarClusterProfileRules.MagnetarModId);
    }

    [Fact]
    public void StoredProfileKeepsExclusionsAndDropsExcludedRows()
    {
        var profile = new QuasarConfigProfile
        {
            Name = "Test",
            Mods = [Mod(Parent), Mod(Original, dependency: true)],
            ExcludedDependencies = [Mod(Original), new QuasarModSelection { WorkshopId = Original }, new QuasarModSelection { WorkshopId = 0 }],
        };

        QuasarConfigProfileCatalog.Normalize(profile, new Dictionary<string, string>());

        Assert.Equal(new[] { Parent }, profile.Mods.Select(mod => mod.WorkshopId));
        var excluded = Assert.Single(profile.ExcludedDependencies!);
        Assert.Equal(Original, excluded.WorkshopId);
        Assert.True(excluded.IsDependency);
    }

    [Fact]
    public void ProfilesWithoutExclusionsKeepTheirJson()
    {
        var json = JsonSerializer.Serialize(QuasarConfigProfileCatalog.Normalize(
            new QuasarConfigProfile { Name = "Test", Mods = [Mod(Parent)] }, new Dictionary<string, string>()));

        Assert.DoesNotContain(nameof(QuasarConfigProfile.ExcludedDependencies), json);
    }

    // What would turn AutodetectDependencies on or stop cluster staging; reorder notices do neither.
    private static IEnumerable<string> Unresolved(QuasarModDependencyResolutionResult result) =>
        result.Warnings.Where(warning => !warning.StartsWith("Reordered dependency ", StringComparison.Ordinal));

    private static QuasarModSelection Mod(long id, bool dependency = false) =>
        new() { WorkshopId = id, DisplayName = $"Mod {id}", IsDependency = dependency };

    private static string Item(long id, params long[] children)
    {
        var childJson = string.Join(",", children.Select((child, index) => $"{{\"publishedfileid\":\"{child}\",\"sortorder\":{index}}}"));
        return $$"""
            {"result":1,"publishedfileid":"{{id}}","consumer_appid":244850,"title":"Mod {{id}}","file_type":0,
            "tags":[{"tag":"Mod"}],"children":[{{childJson}}]}
            """;
    }

    private static readonly Dictionary<long, string> Items = new()
    {
        [Parent] = Item(Parent, Original, Library),
        [Original] = Item(Original, Nested),
        [Library] = Item(Library),
        [Nested] = Item(Nested),
        [Patch] = Item(Patch),
    };

    private static async Task<QuasarWorkshopModResolver> ResolverAsync(List<long> requested, string webApiKey = "test-web-api-key")
    {
        var credentials = new SteamWorkshopCredentialsCatalog(NullLogger<SteamWorkshopCredentialsCatalog>.Instance,
            new EphemeralDataProtectionProvider());
        await credentials.SaveAsync(new() { WebApiKey = webApiKey });
        return new(new QuasarAuthOptions(), credentials, new Factory(new Handler(request =>
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            var ids = Items.Keys.Where(id => query.Contains($"={id}", StringComparison.Ordinal)).ToList();
            requested.AddRange(ids);
            var body = """{"response":{"publishedfiledetails":[""" + string.Join(",", ids.Select(id => Items[id])) + "]}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        })), NullLogger<QuasarWorkshopModResolver>.Instance);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(send(request));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
