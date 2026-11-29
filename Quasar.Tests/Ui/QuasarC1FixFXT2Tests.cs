using Microsoft.AspNetCore.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Checks of the test helpers fixed in review round C1 (agent FXT2): the shell checks that read markup and script text, and
/// the public API snapshot's lines for a parameter that takes unmatched attributes and for a struct's default value. Each
/// check feeds the helper a sample with the fault it exists to catch.
/// </summary>
public sealed class QuasarC1FixFXT2Tests
{
    [Theory]
    [InlineData("<div class=\"quasar-shell\"><a href=\"#main\">Skip</a><QuasarDrawer Id=\"n\"></QuasarDrawer></div>", 0)]
    [InlineData("<div class=\"quasar-shell\" data-x=\"a>b\">\n  <img src=\"x\" alt=\"\">\n  <br/>\n  <QuasarDrawer Id=\"n\" />\n</div>", 0)]
    [InlineData("<div class=\"quasar-shell\"><div class=\"wrap\"><QuasarDrawer Id=\"n\"></QuasarDrawer></div></div>", 1)]
    [InlineData("<div class=\"quasar-shell\"><main><p>Text</p><QuasarDrawer Id=\"n\"></QuasarDrawer></main></div>", 1)]
    public void TheShellDepthCheckSeesAWrapperAroundTheDrawer(string markup, int expected)
    {
        Assert.Equal(expected, QuasarShellDrawerWiringTests.ElementDepth(markup, 0, markup.IndexOf("<QuasarDrawer", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheShellDepthCheckSeesADrawerAfterTheShellClosed()
    {
        const string Markup = "<div class=\"quasar-shell\"></div><QuasarDrawer Id=\"n\"></QuasarDrawer>";

        Assert.Null(QuasarShellDrawerWiringTests.ElementDepth(Markup, 0, Markup.IndexOf("<QuasarDrawer", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("try { a(); } catch (error) { undo(); throw error; }", true)]
    [InlineData("try { a(); } catch (error) { if (x) { undo(); throw error; } }", true)]
    [InlineData("try { a(); } catch (error) { list.forEach(item => { throw error; }); }", true)]
    [InlineData("try { a(); } catch (e) { undo(); throw error; }", false)]
    // The rethrow moved out of its catch while another catch (error) stays close by: the old 600-character look-back passed this.
    [InlineData("try { a(); } catch (error) { undo(); }\nthrow error;", false)]
    [InlineData("function f() { try { a(); } catch (error) { undo(); } if (x) { throw error; } }", false)]
    // Braces and the words in strings and comments are not code.
    [InlineData("try { a('}'); } catch (error) { b(\"{\"); c(`}`); /* } */ // }\n throw error; }", true)]
    [InlineData("const text = 'catch (error) {'; if (x) { throw error; }", false)]
    public void TheRethrowCheckFollowsTheBlocks(string script, bool insideCatch)
    {
        Assert.Equal([insideCatch], QuasarShellDrawerWiringTests.RethrowsInsideTheirCatch(script));
    }

    [Fact]
    public void TheRethrowCheckRefusesAScriptItCannotRead()
    {
        // An unclosed string swallows the rest, so the braces do not balance and the answer cannot be trusted.
        Assert.Throws<InvalidOperationException>(() => QuasarShellDrawerWiringTests.RethrowsInsideTheirCatch("if (x) { a('); } throw error;"));
    }

    // A component and a service as a plugin-facing type could declare them.
    private sealed class SampleComponent : ComponentBase
    {
        [Parameter(CaptureUnmatchedValues = true)]
        public IReadOnlyDictionary<string, object>? AdditionalAttributes { get; set; }

        [Parameter]
        public string? Label { get; set; }
    }

    private interface ISampleService
    {
        Task RunAsync(string? name = null, CancellationToken cancellationToken = default, int? count = null);
    }

    [Fact]
    public void TheSnapshotRecordsAParameterThatTakesUnmatchedAttributes()
    {
        var lines = QuasarPublicApiTests.DescribeType(typeof(SampleComponent)).ReplaceLineEndings("\n").Split('\n');

        Assert.Contains("  [Parameter CaptureUnmatchedValues] System.Collections.Generic.IReadOnlyDictionary<System.String, System.Object> AdditionalAttributes { get; set; }", lines, StringComparer.Ordinal);
        Assert.Contains("  [Parameter] System.String Label { get; set; }", lines, StringComparer.Ordinal);
    }

    [Fact]
    public void TheSnapshotWritesAStructsDefaultAsDefault()
    {
        var lines = QuasarPublicApiTests.DescribeType(typeof(ISampleService)).ReplaceLineEndings("\n").Split('\n');

        Assert.Contains("  abstract System.Threading.Tasks.Task RunAsync(System.String name = null, System.Threading.CancellationToken cancellationToken = default, System.Nullable<System.Int32> count = null)", lines, StringComparer.Ordinal);
    }
}
