using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Components.Shared;
using Xunit;

namespace Quasar.Tests;

public sealed class OperationLoaderTests
{
    [Fact]
    public void StagedProgressShowsCompletedWorkAndKeepsTheFailedStage()
    {
        using var context = new QuasarBunitContext();
        var loader = context.Render<StagedOperationProgress>(p => p
            .Add(c => c.Title, "Cluster maintenance").Add(c => c.Message, "Preparing hosts")
            .Add(c => c.Stage, 3).Add(c => c.StageCount, 5));
        Assert.Contains("Stage 3 of 5", loader.Find("[role=status]").TextContent);
        Assert.Equal("40", loader.Find("progress").GetAttribute("value"));
        loader.Render(p => p.Add(c => c.Finished, true).Add(c => c.Message, "Host unavailable"));
        Assert.Empty(loader.FindAll("[aria-busy]"));
        Assert.Equal("40", loader.Find("progress").GetAttribute("value"));
        loader.Render(p => p.Add(c => c.Stage, 5).Add(c => c.Complete, true));
        Assert.Equal("100", loader.Find("progress").GetAttribute("value"));
    }

    [Fact]
    public async Task LongOperationShowsItsActivityAndOnlyReportedPercentages()
    {
        using var context = new QuasarBunitContext();
        var time = new FakeTimeProvider();
        context.Services.AddSingleton<TimeProvider>(time);
        var loader = context.Render<QuasarOperationLoader>(p => p
            .Add(c => c.Title, "Preparing runtime")
            .Add(c => c.Message, "Downloading Dedicated Server"));

        Assert.Equal("true", loader.Find("[aria-busy]").GetAttribute("aria-busy"));
        // The status paragraph is the live region: it must not sit inside the busy subtree, or ATs may hold its updates.
        Assert.Empty(loader.FindAll("[aria-busy] [role=status]"));
        Assert.Equal("Preparing runtime", loader.Find("progress").GetAttribute("aria-label"));
        Assert.False(loader.Find("progress").HasAttribute("value"));
        Assert.Contains("Elapsed 00:00:", loader.Markup);
        Assert.Equal("Downloading Dedicated Server", loader.Find("[role=status]").TextContent);

        loader.Render(p => p.Add(c => c.Percent, 42));
        Assert.Equal("42", loader.Find("progress").GetAttribute("value"));
        Assert.Contains("42%", loader.Markup);

        loader.Render(p => p.Add(c => c.Percent, null).Add(c => c.Message, "Verifying downloaded files"));
        Assert.False(loader.Find("progress").HasAttribute("value"));
        Assert.DoesNotContain("42%", loader.Markup);
        Assert.Equal("Verifying downloaded files", loader.Find("[role=status]").TextContent);
        Assert.Contains("Elapsed 00:00:00", loader.Markup);
        time.Advance(TimeSpan.FromSeconds(31));
        await loader.WaitForAssertionAsync(() => Assert.Contains("Elapsed 00:00:31", loader.Markup));
        Assert.Contains("Still working.", loader.Markup);
    }
}
