using System.Globalization;
using System.Text;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;
using Xunit.Abstractions;

namespace Quasar.Tests.Ui;

/// <summary>
/// Measures what a table costs to draw and redraw, so changes to it can be judged by numbers. The assertions are
/// limited to the drawn cell count and sane numbers; the timings are the point, so they are
/// written to the test output and, when QUASAR_PERF_OUT names a file, to that file.
/// </summary>
public sealed class QuasarTablePerformanceTests(ITestOutputHelper output)
{
    private const int Rows = 200;
    private const int Columns = 8;

    private sealed record Row(int Id, string A, string B, string C, string D, string E, string F, string G, string H);

    private static readonly Row[] Data = [.. Enumerable.Range(0, Rows).Select(index =>
    {
        var text = "v" + index.ToString(CultureInfo.InvariantCulture);
        return new Row(index, text + "a", text + "b", text + "c", text + "d", text + "e", text + "f", text + "g", text + "h");
    })];

    private static readonly (string Title, Func<Row, string?> Text)[] Fields =
    [
        ("A", row => row.A), ("B", row => row.B), ("C", row => row.C), ("D", row => row.D),
        ("E", row => row.E), ("F", row => row.F), ("G", row => row.G), ("H", row => row.H),
    ];

    private static void OwnedColumns(RenderTreeBuilder builder)
    {
        foreach (var (title, text) in Fields)
        {
            builder.OpenComponent<QuasarTableColumn<Row>>(0);
            builder.AddAttribute(1, "Title", title);
            builder.AddAttribute(2, "CellText", text);
            builder.AddAttribute(3, "SortBy", (Func<Row, object?>)(row => text(row)));
            builder.CloseComponent();
        }
    }

    private static Action<ComponentParameterCollectionBuilder<QuasarTable<Row>>> Parameters(bool selectable = false) => p =>
    {
        p.Add(x => x.Items, Data)
         .Add(x => x.RowsPerPage, Rows)
         .Add(x => x.RowKey, (Func<Row, string>)(row => row.Id.ToString(CultureInfo.InvariantCulture)))
         .Add(x => x.HeaderContent, OwnedColumns);
        if (selectable)
            p.Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple);
    };

    private sealed record Measure(string Name, double Milliseconds, double KiloBytes);

    // A test host of its own and the table drawn in it, disposed together after a run.
    private sealed class FreshHost : IAsyncDisposable
    {
        public FreshHost() => Context.JSInterop.Mode = JSRuntimeMode.Loose;

        public BunitContext Context { get; } = new();

        public IRenderedComponent<QuasarTable<Row>>? Table { get; set; }

        // The rendered table belongs to the context and is disposed with it.
        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    // Runs an action several times after a warm-up and keeps the median, so one slow run does not decide.
    private static Task<Measure> MeasureAsync(string name, Func<Task> action, int runs = 7) =>
        MeasureAsync<object?>(name, () => Task.FromResult<object?>(null), _ => action(), _ => ValueTask.CompletedTask, runs);

    // The same, with a set-up before and a clean-up after each run that are not measured.
    //
    // The time is real elapsed time, read from TimeProvider.System: the cost of the work is the point, so a fake clock
    // would be wrong. The bytes are those the whole process allocated: an awaited action can resume on another thread, so
    // a per-thread counter read before and after could come from two different threads. Tests running at the same time
    // add to the number, which the median of several runs damps.
    private static async Task<Measure> MeasureAsync<TState>(
        string name,
        Func<Task<TState>> setUp,
        Func<TState, Task> action,
        Func<TState, ValueTask> cleanUp,
        int runs = 7)
    {
        var clock = TimeProvider.System;
        var warmUp = await setUp();
        try
        {
            await action(warmUp);
        }
        finally
        {
            await cleanUp(warmUp);
        }

        var times = new List<double>();
        var bytes = new List<double>();
        for (var run = 0; run < runs; run++)
        {
            var state = await setUp();
            try
            {
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var started = clock.GetTimestamp();
                await action(state);
                times.Add(clock.GetElapsedTime(started).TotalMilliseconds);
                bytes.Add((GC.GetTotalAllocatedBytes(precise: true) - before) / 1024.0);
            }
            finally
            {
                // Cleaned up even when the action throws, so a failed run leaves no host behind.
                await cleanUp(state);
            }
        }

        times.Sort();
        bytes.Sort();
        return new Measure(name, times[times.Count / 2], bytes[bytes.Count / 2]);
    }

    private async Task ReportAsync(string title, IEnumerable<Measure> measures, IEnumerable<string> facts)
    {
        var text = new StringBuilder();
        text.Append("== ").AppendLine(title);
        foreach (var fact in facts)
            text.Append("   ").AppendLine(fact);
        foreach (var measure in measures)
        {
            text.Append("   ")
                .Append(measure.Name.PadRight(34, ' '))
                .Append(measure.Milliseconds.ToString("0.0", CultureInfo.InvariantCulture).PadLeft(9, ' ')).Append(" ms")
                .Append(measure.KiloBytes.ToString("0", CultureInfo.InvariantCulture).PadLeft(10, ' ')).AppendLine(" KB allocated");
        }

        output.WriteLine(text.ToString());
        if (Environment.GetEnvironmentVariable("QUASAR_PERF_OUT") is { Length: > 0 } path)
            await File.AppendAllTextAsync(path, text.ToString());
    }

    // The measurement renders 200 x 8 tables many times and asserts no timing, so it runs only on request: set QUASAR_PERF
    // (or QUASAR_PERF_OUT, which also names a file for the numbers). The suite's default run skips it and says so.
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class PerformanceFactAttribute : FactAttribute
    {
        public override string? Skip
        {
            get => string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QUASAR_PERF"))
                && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QUASAR_PERF_OUT"))
                    ? "A measurement, not a check: set QUASAR_PERF (or QUASAR_PERF_OUT) to run it."
                    : base.Skip;
            set => base.Skip = value;
        }
    }

    [PerformanceFact]
    public async Task TableCostOfDrawingAndRedrawing()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var measures = new List<Measure>();

        // A new test host for every run, made and disposed outside the measured part, so only the draw is counted.
        measures.Add(await MeasureAsync(
            "first draw (200 rows x 8 columns)",
            () => Task.FromResult(new FreshHost()),
            async fresh =>
            {
                using var table = fresh.Table = fresh.Context.Render<QuasarTable<Row>>(Parameters());
                await table.WaitForAssertionAsync(() => Assert.Equal(Rows, table.FindAll("tbody tr").Count));
            },
            fresh => fresh.DisposeAsync(),
            runs: 5));

        using var cut = context.Render<QuasarTable<Row>>(Parameters(selectable: true));
        await cut.WaitForAssertionAsync(() => Assert.Equal(Rows, cut.FindAll("tbody tr").Count));

        var cells = cut.FindAll("tbody td:not(.quasar-table-select)").Count;
        var nodes = cut.FindAll("*").Count;
        var toggle = false;

        measures.Add(await MeasureAsync("parent redraw, nothing changed", () =>
        {
            toggle = !toggle;
            cut.Render(p => p.Add(x => x.Class, toggle ? "one" : "two"));
            return Task.CompletedTask;
        }));

        // What the test itself spends finding an element, so it can be taken off the two numbers below.
        measures.Add(await MeasureAsync("(test overhead: find one checkbox)", () =>
        {
            _ = cut.FindAll("tbody input[type=checkbox]")[0];
            return Task.CompletedTask;
        }));

        var boxes = cut.FindAll("tbody input[type=checkbox]");
        var next = 0;
        measures.Add(await MeasureAsync("select one row", async () =>
        {
            await cut.FindAll("tbody input[type=checkbox]")[next++ % Rows].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = true });
        }));

        measures.Add(await MeasureAsync("sort by a column", async () =>
        {
            await cut.FindAll("thead button")[0].ClickAsync();
        }, runs: 5));

        await ReportAsync(
            "QuasarTable, columns that own their cells",
            measures,
            [
                $"rows {Rows.ToString(CultureInfo.InvariantCulture)}, columns {Columns.ToString(CultureInfo.InvariantCulture)}",
                "select and sort include the test host's own event and markup refresh time; use them to compare changes, not as render cost",
                "KB allocated is counted for the whole process, so tests running at the same time can add to it",
                $"cells {cells.ToString(CultureInfo.InvariantCulture)}, DOM elements {nodes.ToString(CultureInfo.InvariantCulture)}, row checkboxes {boxes.Count.ToString(CultureInfo.InvariantCulture)}",
            ]);

        // One cell per row and column. The timings are reported above and not asserted: a wall-clock limit would fail
        // under load on a busy machine, and a number for people to compare is the point of this test.
        Assert.Equal(Rows * Columns, cells);
        Assert.All(measures, measure => Assert.True(measure.Milliseconds >= 0 && measure.KiloBytes >= 0, measure.Name));
    }
}
