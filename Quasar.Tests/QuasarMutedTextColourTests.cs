using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using Bunit.TestDoubles;
using Magnetar.Protocol.Runtime;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

// The muted text colour (class quasar-muted) is its own palette value, not a pointer to the secondary text colour.
public sealed class QuasarMutedTextColourTests
{
    // branding.json is written and read with the web defaults (camelCase), as BrandingService does.
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void TheDefaultMutedTextIsTodaysSecondaryGrey()
    {
        var settings = BrandingSettings.Normalize(null);

        Assert.Equal("#616773", settings.LightPalette.TextMuted);
        Assert.Equal("#adb1b8", settings.DarkPalette.TextMuted);
        Assert.Equal(settings.LightPalette.TextSecondary, settings.LightPalette.TextMuted);
        Assert.Equal(settings.DarkPalette.TextSecondary, settings.DarkPalette.TextMuted);
    }

    [Fact]
    public void EveryPresetStartsMutedTextAtItsOwnSecondaryText()
    {
        foreach (var preset in BrandingPresets.All)
        {
            foreach (var palette in new[] { BrandingPresets.GetLightPalette(preset.Id), BrandingPresets.GetDarkPalette(preset.Id) })
            {
                Assert.False(string.IsNullOrWhiteSpace(palette.TextMuted), preset.Id);
                Assert.Equal(palette.TextSecondary, palette.TextMuted);
            }
        }

        Assert.Equal("#3b5278", BrandingPresets.GetLightPalette(BrandingPresets.MidnightId).TextMuted);
        Assert.Equal("#cbd5e1", BrandingPresets.GetDarkPalette(BrandingPresets.SlateId).TextMuted);
        Assert.Equal("#1a1a1a", BrandingPresets.GetLightPalette(BrandingPresets.HighContrastId).TextMuted);
        Assert.Equal("#ffff00", BrandingPresets.GetDarkPalette(BrandingPresets.HighContrastId).TextMuted);
    }

    [Fact]
    public void TheMutedColourIsItsOwnCssVariable()
    {
        var palette = ThemePalette.QuasarLight();
        palette.TextSecondary = "#654321";
        palette.TextMuted = "#13579b";

        var css = QuasarTheme.BuildCss(palette, false);
        Assert.Contains("--quasar-palette-text-secondary:#654321ff;", css, StringComparison.Ordinal);
        Assert.Contains("--quasar-palette-text-muted:#13579bff;", css, StringComparison.Ordinal);

        // A value that is not a colour never reaches the declaration.
        palette.TextMuted = "red;position:fixed;inset:0";
        css = QuasarTheme.BuildCss(palette, false);
        Assert.DoesNotContain("position", css, StringComparison.Ordinal);
        Assert.Contains("--quasar-palette-text-muted:#616773ff;", css, StringComparison.Ordinal);

        // A palette that was never normalized shows its own secondary text, as Normalize would.
        palette.TextMuted = "";
        css = QuasarTheme.BuildCss(palette, false);
        Assert.Contains("--quasar-palette-text-muted:#654321ff;", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheMutedClassReadsTheMutedVariable()
    {
        var css = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.css");

        Assert.Matches(@"(?m)^\.quasar-muted\s*\{\s*color:\s*var\(--quasar-palette-text-muted\)\s*;?\s*\}", css);
        Assert.Matches(@"(?m)^\.quasar-text-secondary\s*\{\s*color:\s*var\(--quasar-palette-text-secondary\)\s*;?\s*\}", css);
        Assert.DoesNotMatch(@"\.quasar-muted[^{]*\{[^}]*text-secondary", css);
    }

    [Fact]
    public void BrandingSavedBeforeTheFieldExistedKeepsWhatItShowed()
    {
        // A custom palette keeps its own secondary text as the muted colour, in each mode.
        var custom = BrandingSettings.Normalize(null);
        custom.PresetId = null;
        custom.LightPalette.TextSecondary = "#13579b";
        custom.DarkPalette.TextSecondary = "#2468ac";
        var loaded = LoadWithoutMutedText(custom);
        Assert.Equal("#13579b", loaded.LightPalette.TextMuted);
        Assert.Equal("#2468ac", loaded.DarkPalette.TextMuted);

        // A saved preset keeps that preset's colour.
        var midnight = new BrandingSettings
        {
            PresetId = BrandingPresets.MidnightId,
            LightPalette = BrandingPresets.GetLightPalette(BrandingPresets.MidnightId),
            DarkPalette = BrandingPresets.GetDarkPalette(BrandingPresets.MidnightId),
        };
        loaded = LoadWithoutMutedText(midnight);
        Assert.Equal("#3b5278", loaded.LightPalette.TextMuted);
        Assert.Equal("#9db4d8", loaded.DarkPalette.TextMuted);

        // The exact old default pair still upgrades to the current default.
        var old = new BrandingSettings { LightPalette = ThemePalette.LegacyQuasarLight(), DarkPalette = ThemePalette.LegacyQuasarDark() };
        loaded = LoadWithoutMutedText(old);
        Assert.Equal("#00c0fd", loaded.DarkPalette.Primary);
        Assert.Equal("#616773", loaded.LightPalette.TextMuted);
        Assert.Equal("#adb1b8", loaded.DarkPalette.TextMuted);
    }

    private static BrandingSettings LoadWithoutMutedText(BrandingSettings settings)
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(settings, Web))!;
        Assert.True(json["lightPalette"]!.AsObject().Remove("textMuted"));
        Assert.True(json["darkPalette"]!.AsObject().Remove("textMuted"));
        return BrandingSettings.Normalize(JsonSerializer.Deserialize<BrandingSettings>(json.ToJsonString(), Web));
    }

    private static async Task<string> RepositoryTextAsync(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return (await File.ReadAllTextAsync(Path.Combine([directory.FullName, .. parts]))).ReplaceLineEndings("\n");
    }
}

// These change the shared Quasar data folder, so they run with the other appearance tests, one at a time.
[Collection("Native appearance")]
public sealed class QuasarMutedTextColourAppearanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "quasar-muted-text-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _previousRoot;

    public QuasarMutedTextColourAppearanceTests()
    {
        _previousRoot = _cache.GetValue(null);
        Directory.CreateDirectory(_root);
        _cache.SetValue(null, _root);
    }

    [Fact]
    public async Task AnOlderBrandingFileOnDiskLoadsWithItsOwnSecondaryText()
    {
        await File.WriteAllTextAsync(MagnetarPaths.GetQuasarBrandingPath(),
            """{ "presetId": null, "appName": "Muted fleet", "lightPalette": { "textSecondary": "#13579b" }, "darkPalette": { "textSecondary": "#2468ac" } }""");

        using var branding = new BrandingService(NullLogger<BrandingService>.Instance);

        Assert.Equal("Muted fleet", branding.Settings.AppName);
        Assert.Equal("#13579b", branding.Settings.LightPalette.TextMuted);
        Assert.Equal("#2468ac", branding.Settings.DarkPalette.TextMuted);
    }

    [Fact]
    public async Task TheAppearanceEditorSavesMutedTextOnItsOwn()
    {
        using var branding = new BrandingService(NullLogger<BrandingService>.Instance);
        await using var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.AddAuthorization().SetAuthorized("admin");
        context.Services.AddDirectCoreOperations();
        context.Services.AddSingleton(provider => new Quasar.Client.DashboardSdk(new DashboardTestTransport(provider)));
        using var darkMode = context.JSInterop.Setup<bool>("quasarSdk.darkMode");
        darkMode.SetResult(true);
        context.Services.AddSingleton(branding);
        using var page = context.Render<Quasar.Client.Administration.AppearancePage>();
        // The settings load after the first render; the form is enabled once they have.
        await page.WaitForAssertionAsync(() => Assert.False(page.Find("fieldset").HasAttribute("disabled")), TimeSpan.FromSeconds(10));

        // One field per palette, light first.
        AngleSharp.Dom.IElement MutedInput(int index) => page.FindAll(".quasar-color-field")
            .Where(field => field.QuerySelector("label")?.TextContent == "Muted text")
            .Select(field => field.QuerySelector("input[type=text]")!).ElementAt(index);
        Assert.Equal("#616773", MutedInput(0).GetAttribute("value"));
        Assert.Equal("#adb1b8", MutedInput(1).GetAttribute("value"));

        await MutedInput(0).ChangeAsync(new ChangeEventArgs { Value = "#13579b" });
        await MutedInput(1).ChangeAsync(new ChangeEventArgs { Value = "#2468ac" });
        Assert.Contains("--quasar-palette-text-muted:#2468acff;", page.Find(".quasar-preview").GetAttribute("style"), StringComparison.Ordinal);
        Assert.Contains("--quasar-palette-text-secondary:#adb1b8ff;", page.Find(".quasar-preview").GetAttribute("style"), StringComparison.Ordinal);

        await page.Find("form").SubmitAsync();
        await page.WaitForAssertionAsync(() => Assert.Equal("#13579b", branding.Settings.LightPalette.TextMuted), TimeSpan.FromSeconds(10));
        Assert.Equal("#2468ac", branding.Settings.DarkPalette.TextMuted);
        Assert.Equal("#616773", branding.Settings.LightPalette.TextSecondary);
        Assert.Equal("#adb1b8", branding.Settings.DarkPalette.TextSecondary);
        Assert.Null(branding.Settings.PresetId);

        // The saved file holds the value, and a fresh load reads it back.
        Assert.Contains("\"textMuted\": \"#13579b\"", await File.ReadAllTextAsync(MagnetarPaths.GetQuasarBrandingPath()), StringComparison.Ordinal);
        using var reloaded = new BrandingService(NullLogger<BrandingService>.Instance);
        Assert.Equal("#13579b", reloaded.Settings.LightPalette.TextMuted);
        Assert.Equal("#2468ac", reloaded.Settings.DarkPalette.TextMuted);
    }

    public void Dispose()
    {
        _cache.SetValue(null, _previousRoot);
        TestDirectories.Delete(_root);
    }
}
