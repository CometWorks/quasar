using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests;

public sealed class OperationLoaderTests
{
    [Fact]
    public async Task LongOperationShowsItsActivityAndOnlyReportedPercentages()
    {
        await using var context = new QuasarBunitContext();
        var time = new FakeTimeProvider();
        context.Services.AddSingleton<TimeProvider>(time);
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var loader = context.Render<QuasarOperationLoader>(p => p
            .Add(c => c.Title, "Preparing runtime")
            .Add(c => c.Message, "Downloading Dedicated Server"));

        Assert.Empty(loader.FindAll("[aria-busy]"));
        Assert.Equal("Preparing runtime", loader.Find("progress").GetAttribute("aria-label"));
        Assert.False(loader.Find("progress").HasAttribute("value"));
        Assert.Contains("Elapsed 00:00:", loader.Markup, StringComparison.Ordinal);
        Assert.Equal("Downloading Dedicated Server", loader.Find("[role=status]").TextContent);

        loader.Render(p => p.Add(c => c.Percent, 42));
        Assert.Equal("42", loader.Find("progress").GetAttribute("value"));
        Assert.Contains("42%", loader.Markup, StringComparison.Ordinal);

        loader.Render(p => p.Add(c => c.Percent, null).Add(c => c.Message, "Verifying downloaded files"));
        Assert.False(loader.Find("progress").HasAttribute("value"));
        Assert.DoesNotContain("42%", loader.Markup, StringComparison.Ordinal);
        Assert.Equal("Verifying downloaded files", loader.Find("[role=status]").TextContent);
        Assert.Contains("Elapsed 00:00:00", loader.Markup, StringComparison.Ordinal);

        // The reassurance appears at 30 s, not before.
        time.Advance(TimeSpan.FromSeconds(29));
        await loader.WaitForAssertionAsync(() => Assert.Contains("Elapsed 00:00:29", loader.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("Still working.", loader.Markup, StringComparison.Ordinal);

        time.Advance(TimeSpan.FromSeconds(2));
        await loader.WaitForAssertionAsync(() => Assert.Contains("Elapsed 00:00:31", loader.Markup, StringComparison.Ordinal));
        Assert.Contains("Still working.", loader.Markup, StringComparison.Ordinal);
    }
}
