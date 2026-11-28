using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Quasar.Client.Components;
using Xunit;

namespace Quasar.Tests;

public sealed class RazorEventDirectiveTests
{
    // Without `@using Microsoft.AspNetCore.Components.Web` in scope, Razor emits
    // `@onclick="..."` on an HTML element as a plain attribute string, so the
    // button renders but its handler never runs. Compiled directives leave no
    // such literal behind.
    [Fact]
    public void DashboardComponentsCompileEveryEventDirective()
    {
        using var stream = File.OpenRead(typeof(WorldLibrary).Assembly.Location);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var literals = new List<string>();
        for (var handle = MetadataTokens.UserStringHandle(1); !handle.IsNil; handle = metadata.GetNextHandle(handle))
        {
            var value = metadata.GetUserString(handle);
            if (value.StartsWith("@on", StringComparison.Ordinal) || value.StartsWith("@bind", StringComparison.Ordinal))
                literals.Add(value);
        }

        Assert.Empty(literals);
    }
}
