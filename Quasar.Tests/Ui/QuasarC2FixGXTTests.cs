using System.Text.RegularExpressions;
using Microsoft.Extensions.Time.Testing;
using Quasar.Client.Ui.Dialogs;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Review round C2, fix agent GXT: the dialog service's clock, the stable-rows comparison, the stylesheet rules and the
/// test helper project. The stylesheet fixes are pinned by their text (no browser runs here).
/// </summary>
public sealed partial class QuasarC2FixGXTTests
{
    private sealed class TestDialog : Microsoft.AspNetCore.Components.ComponentBase;

    private static Task<string> RepositoryTextAsync(params string[] parts) => QuasarSourceText.ReadStrippedAsync(parts);

    // The 48-bit millisecond stamp at the front of a version 7 id.
    private static long StampOf(Guid id) => Convert.ToInt64(id.ToString("N")[..12], 16);

    [Fact]
    public void ADialogIdIsStampedFromTheAppsClock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2031, 5, 6, 7, 8, 9, TimeSpan.Zero));
        using var service = new QuasarDialogService(clock);

        var reference = service.Show<TestDialog>("Clocked");

        Assert.Equal(clock.GetUtcNow().ToUnixTimeMilliseconds(), StampOf(reference.Id));
    }

    [Fact]
    public void ADialogIdFromAClockBefore1970IsStillMade()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(1960, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var service = new QuasarDialogService(clock);

        var reference = service.Show<TestDialog>("Old clock");

        Assert.Equal(0, StampOf(reference.Id));
    }

    internal sealed class ThrowingRow
    {
        public string Id { get; init; } = "";

        public string Boom => throw new InvalidCastException("a member that throws");
    }

    [Fact]
    public void ARowWhoseMemberThrowsIsTakenAsChangedNotAsAnError()
    {
        var rows = new QuasarStableRows<ThrowingRow>(row => row.Id);
        rows.Reuse([new() { Id = "a" }]);

        var fresh = new ThrowingRow { Id = "a" };
        var second = rows.Reuse([fresh]);

        Assert.Same(fresh, Assert.Single(second));
    }

    private static IEnumerable<string> RulesWith(string css, string selectorStart) =>
        css.Split('\n').Where(line => line.StartsWith(selectorStart, StringComparison.Ordinal));

    [Theory]
    [InlineData(".quasar-table-hover .quasar-table-row:hover td")]
    [InlineData(".quasar-calendar-day:hover")]
    [InlineData(".quasar-tab-close:hover {")]
    [InlineData(".quasar-submenu-trigger[aria-expanded=\"true\"]")]
    public async Task EveryHoverBackgroundIsDrawnWithItsMatchingText(string selector)
    {
        var css = await StylesheetAsync();

        var rule = Assert.Single(RulesWith(css, selector));
        Assert.Contains("background: var(--quasar-palette-hover-background)", rule, StringComparison.Ordinal);
        Assert.Contains("color: var(--quasar-palette-hover-contrast-text)", rule, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\{ \.quasar-table-p[23] \{ display: none; \} \}", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HidingInsideAMediaQuery { get; }

    // The stylesheet without its comments (the shared reader), so a rule named only in a comment does not satisfy a pin.
    private static Task<string> StylesheetAsync() => RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.css");

    [Fact]
    public async Task APriorityClassHidesItsCellsEvenInAStackedTable()
    {
        var css = await StylesheetAsync();

        // The stacked layout sets display on td with (0,1,1); the hiding rule must be stronger than that.
        Assert.Contains(".quasar-table :is(th, td).quasar-table-p3 { display: none; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-table :is(th, td).quasar-table-p2 { display: none; }", css, StringComparison.Ordinal);
        Assert.Contains("@media (max-width: 1000px) { .quasar-table :is(th, td).quasar-table-p3 { display: none; } }", css, StringComparison.Ordinal);
        Assert.Contains("@media (max-width: 700px) { .quasar-table :is(th, td).quasar-table-p2 { display: none; } }", css, StringComparison.Ordinal);
        Assert.DoesNotMatch(HidingInsideAMediaQuery, css);

        // The check can fail: the weak shape (a bare priority class inside a media query) is what the pattern finds.
        Assert.Matches(HidingInsideAMediaQuery, "@media (max-width: 1000px) { .quasar-table-p3 { display: none; } }");
    }

    [Fact]
    public async Task ASelectedRowIsTintedUnderItsPinnedCellsToo()
    {
        var css = await StylesheetAsync();

        var rule = Assert.Single(RulesWith(css, "table.quasar-table tr.is-selected > :is(.quasar-table-pin-start, .quasar-table-pin-end)"));
        Assert.Contains("color-mix(in srgb, var(--quasar-palette-primary) 10%, var(--quasar-palette-surface))", rule, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTestHelperProjectIsNotPackable()
    {
        var project = await RepositoryTextAsync("Quasar.Ui.Testing", "Quasar.Ui.Testing.csproj");

        Assert.Contains("<IsPackable>false</IsPackable>", project, StringComparison.Ordinal);
    }
}
