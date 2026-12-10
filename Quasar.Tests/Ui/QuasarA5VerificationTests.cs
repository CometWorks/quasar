using System.Linq.Expressions;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// A5 milestone gate: runtime checks for the A4 guards that only had a code-read proof.
public sealed class QuasarA5VerificationTests
{
    private sealed record Row(string Name, string State);

    private static readonly Row[] Rows =
    [
        new("Alpha", "up"),
        new("Bravo", "down"),
    ];

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static RenderFragment Columns => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "Property", (Expression<Func<Row, object?>>)(row => row.Name));
        builder.CloseComponent();

        builder.OpenComponent<QuasarTableColumn<Row>>(3);
        builder.AddAttribute(4, "Title", "State");
        builder.AddAttribute(5, "Property", (Expression<Func<Row, object?>>)(row => row.State));
        builder.CloseComponent();
    };

    [Fact(Timeout = 10000)]
    public async Task MovingAHiddenColumnByZeroCompletes()
    {
        var context = Context();
        try
        {
            var cut = context.Render<QuasarDataGrid<Row>>(p => p
                .Add(x => x.Items, Rows)
                .Add(x => x.ColumnChooser, true)
                .Add(x => x.HeaderContent, Columns));
            try
            {
                await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("thead th").Count));

                var grid = cut.Instance;
                grid._hidden.Add("State");
                grid.RefreshHiddenView();
                cut.Render();

                // Without the zero-delta guard the hidden-column loop never advances and this task never returns.
                var move = Task.Run(() => cut.InvokeAsync(() => grid.MoveColumnAsync("State", 0)), grid.LoadToken ?? CancellationToken.None);
                var finished = await Task.WhenAny(move, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None));
                Assert.Same(move, finished);
                await move;
            }
            finally
            {
                cut.Dispose();
            }
        }
        finally
        {
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task ASavedViewWithAnUnpairedSurrogateIsStillWritten()
    {
        var context = Context();
        try
        {
            var cut = context.Render<QuasarDataGrid<Row>>(p => p
                .Add(x => x.Items, Rows)
                .Add(x => x.StateKey, "a5-surrogate")
                .Add(x => x.ShowFilters, true)
                .Add(x => x.RememberFilters, true)
                .Add(x => x.HeaderContent, Columns));
            try
            {
                await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead th")));

                var grid = cut.Instance;
                grid._filters["Name"] = "bad \uD800 text";

                await cut.InvokeAsync(() => grid.SaveStateAsync());

                // The current .NET writer replaces a lone surrogate instead of throwing, so the catch in SaveStateAsync
                // cannot be reached with this input. The test proves the save path completes and keeps the filter text.
                var write = context.JSInterop.Invocations.Last(call => call.Identifier == "quasarUi.writeLocal");
                Assert.Equal("quasar-table:a5-surrogate", write.Arguments[0]);
                var json = (string)write.Arguments[1]!;
                Assert.DoesNotContain("\uD800", json, StringComparison.Ordinal);
                using var document = JsonDocument.Parse(json);
                Assert.Equal("bad \uFFFD text", document.RootElement.GetProperty("filters").GetProperty("Name").GetString());
            }
            finally
            {
                cut.Dispose();
            }
        }
        finally
        {
            await context.DisposeAsync();
        }
    }
}
