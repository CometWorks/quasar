using System.Text.Json;
using System.Xml.Linq;
using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

public sealed class QuasarConfigProfileTests
{
    [Fact]
    public void EveryWorldOptionHasATooltipDescription()
    {
        var missing = QuasarConfigMetadata.Options
            .Where(option => string.IsNullOrWhiteSpace(option.Description))
            .Select(option => option.PropertyName)
            .ToList();

        Assert.Empty(missing);
    }

    [Fact]
    public void ProceduralSeedIsRandomizableAndDensityStaysInGameRange()
    {
        var seed = Assert.Single(QuasarConfigMetadata.Options, option => option.PropertyName == "ProceduralSeed");
        Assert.True(seed.AllowRandomize);

        var density = Assert.Single(QuasarConfigMetadata.Options, option => option.PropertyName == "ProceduralDensity");
        Assert.Equal(0, density.Min);
        Assert.Equal(1, density.Max);
    }

    [Theory]
    [InlineData("SyncDistance", 1000, 20000)]
    [InlineData("PhysicsIterations", 2, 8)]
    [InlineData("TotalBotLimit", 16, 1024)]
    [InlineData("MaxFloatingObjects", 2, 1024)]
    [InlineData("ViewDistance", 5, 50000)]
    [InlineData("InventorySizeMultiplier", 1, 100)]
    [InlineData("EconomyTickInSeconds", 300, 3600)]
    [InlineData("TradeFactionsCount", 8, 100)]
    public void WorldOptionsUseTheGameLimits(string propertyName, double min, double max)
    {
        var option = Assert.Single(QuasarConfigMetadata.Options, option => option.PropertyName == propertyName);
        Assert.Equal(min, option.Min);
        Assert.Equal(max, option.Max);
    }

    [Fact]
    public void MaxPlayersHasNoUpperLimitBecauseClustersShareIt()
    {
        var option = Assert.Single(QuasarConfigMetadata.Options, option => option.PropertyName == "MaxPlayers");
        Assert.Equal(2, option.Min);
        Assert.Null(option.Max);
    }

    [Fact]
    public void NewProfile_DefaultsOnlineModeToPublic()
    {
        Assert.Equal(1, new QuasarConfigProfile().SessionSettings.OnlineMode);
    }

    [Theory]
    [InlineData("OFFLINE")]
    [InlineData("PUBLIC")]
    [InlineData("FRIENDS")]
    [InlineData("PRIVATE")]
    public void WorldTemplateProfile_DefaultsOnlineModeToPublic(string sourceOnlineMode)
    {
        var path = Path.Combine(Path.GetTempPath(), $"quasar-template-{Guid.NewGuid():N}.sbc");
        try
        {
            File.WriteAllText(path, $"<MyObjectBuilder_Checkpoint><Settings><OnlineMode>{sourceOnlineMode}</OnlineMode></Settings></MyObjectBuilder_Checkpoint>");

            var import = WorldSandboxConfigEditor.ReadConfigProfile(path);

            Assert.Equal(1, import.Profile.SessionSettings.OnlineMode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ExistingServerProfile_CanImportOnlineMode()
    {
        var path = Path.Combine(Path.GetTempPath(), $"quasar-import-{Guid.NewGuid():N}.sbc");
        try
        {
            File.WriteAllText(path, "<MyObjectBuilder_WorldConfiguration><Settings><OnlineMode>PRIVATE</OnlineMode></Settings></MyObjectBuilder_WorldConfiguration>");

            var import = WorldSandboxConfigEditor.ReadConfigProfile(path, includeOnlineMode: true);

            Assert.Equal(3, import.Profile.SessionSettings.OnlineMode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("AllowGravityDrives", "combat", "false", "true")]
    [InlineData("AllowDampeningToHostileGrids", "combat", "false", "true")]
    [InlineData("EnableJumpSignatures", "combat", "true", "false")]
    [InlineData("GridStorageMinutesPerKm", "economy", "0.004", "0.0125")]
    [InlineData("GridStorageCombatCooldown", "economy", "60", "0")]
    [InlineData("GridStorageMaxDistance", "economy", "0", "10000000000")]
    [InlineData("StartInRespawnScreen", "survival", "false", "true")]
    [InlineData("EnableAutorespawn", "survival", "true", "false")]
    public async Task WorldOptionsKeepGameDefaultsAndRoundTripExplicitValues(
        string elementName, string category, string gameDefault, string overrideValue)
    {
        var option = Assert.Single(QuasarConfigMetadata.Options, option =>
            option.Scope == QuasarConfigOptionScope.Session && option.ElementName == elementName);
        Assert.False(option.Hidden);
        Assert.Equal(category, option.CategoryKey);

        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var existingProfile = JsonSerializer.Deserialize<QuasarConfigProfile>("""{"sessionSettings":{}}""", jsonOptions)!;
        Assert.Equal(gameDefault, QuasarConfigMetadata.FormatValue(option, existingProfile.SessionSettings));
        Assert.Equal(gameDefault, QuasarConfigMetadata.FormatValue(option, new QuasarConfigProfile().SessionSettings));

        var directory = Directory.CreateTempSubdirectory("quasar-world-options-");
        try
        {
            var path = Path.Combine(directory.FullName, WorldSandboxConfigEditor.SandboxConfigFileName);
            new XDocument(new XElement("MyObjectBuilder_WorldConfiguration",
                new XElement("Settings", new XElement(elementName, overrideValue)))).Save(path);
            var imported = WorldSandboxConfigEditor.ReadConfigProfile(path);
            Assert.Equal(1, imported.SessionSettingCount);
            var savedProfile = JsonSerializer.Serialize(imported.Profile, jsonOptions);
            var reloaded = JsonSerializer.Deserialize<QuasarConfigProfile>(savedProfile, jsonOptions)!;

            // Start with an empty world config so the assertion requires the profile writer to emit the element.
            await File.WriteAllTextAsync(path, "<MyObjectBuilder_WorldConfiguration><Settings /></MyObjectBuilder_WorldConfiguration>");
            await WorldSandboxConfigEditor.WriteProfileAsync(path, reloaded, "World");
            Assert.Equal(overrideValue, XDocument.Load(path).Root?.Element("Settings")?.Element(elementName)?.Value);

            var patch = XDocument.Parse(await ClusterWorkshopModStager.ProfileSettingsXmlAsync(directory.FullName, reloaded, "World", default));
            Assert.Equal(overrideValue, patch.Root?.Element("Settings")?.Element(elementName)?.Value);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("earthlike", "earthlike", true)]
    [InlineData("earthlike", "EARTHLIKE", true)]
    [InlineData("earthlike", "mars", false)]
    [InlineData("", "earthlike", false)]
    [InlineData("earthlike", "", false)]
    public void WasCreatedFromWorldTemplate_MatchesOnlyLinkedTemplate(
        string sourceWorldTemplateId,
        string worldTemplateId,
        bool expected)
    {
        var profile = new QuasarConfigProfile
        {
            SourceWorldTemplateId = sourceWorldTemplateId,
        };

        Assert.Equal(expected, profile.WasCreatedFromWorldTemplate(worldTemplateId));
    }

    [Fact]
    public async Task WriteProfileAsync_UpdatesAdvertisedWorldName()
    {
        var path = Path.Combine(Path.GetTempPath(), $"quasar-world-{Guid.NewGuid():N}.sbc");
        try
        {
            await File.WriteAllTextAsync(
                path,
                "<MyObjectBuilder_WorldConfiguration><SessionName>Old World</SessionName><Settings /></MyObjectBuilder_WorldConfiguration>");

            await WorldSandboxConfigEditor.WriteProfileAsync(
                path,
                new QuasarConfigProfile(),
                "New World");

            var document = XDocument.Load(path);
            Assert.Equal("New World", document.Root?.Element("SessionName")?.Value);
        }
        finally
        {
            File.Delete(path);
        }
    }
    [Fact]
    public async Task ProfileSettingsPatch_ClusterNodesKeepNoGameBackups()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"quasar-patch-{Guid.NewGuid():N}");
        var path = Path.Combine(Path.GetTempPath(), $"quasar-world-{Guid.NewGuid():N}.sbc");
        try
        {
            var profile = new QuasarConfigProfile();
            Assert.Equal(5, profile.SessionSettings.MaxBackupSaves);
            var patch = XDocument.Parse(await ClusterWorkshopModStager.ProfileSettingsXmlAsync(directory, profile, "World", default));
            Assert.Equal("0", patch.Root?.Element("Settings")?.Element("MaxBackupSaves")?.Value);

            // A single server keeps the profile's value: Quasar clones and backs up its world from those backups.
            await File.WriteAllTextAsync(path, "<MyObjectBuilder_WorldConfiguration><Settings /></MyObjectBuilder_WorldConfiguration>");
            await WorldSandboxConfigEditor.WriteProfileAsync(path, profile, "World");
            Assert.Equal("5", XDocument.Load(path).Root?.Element("Settings")?.Element("MaxBackupSaves")?.Value);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
            File.Delete(path);
        }
    }
}
