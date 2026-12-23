using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Client.Configs;
using Quasar.Components.Pages;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class FilePickerTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ManifestPickerNavigatesToTypedPathOnEnter()
    {
        await using var context = new QuasarBunitContext();
        const string start = @"C:\Plugins";
        const string target = @"D:\Servers\Plugins";
        var requests = new List<string>();
        SetupBrowse(context, start, new(start, false, [], [], [], []), requests);
        SetupBrowse(context, target, new(target, false, [], [], [], [new("Plugin.xml", target + @"\Plugin.xml")]), requests);
        SetupBrowse(context, "", new("", false, [], [new("Drives", "")], [new("D:", @"D:\", false)], []), requests);

        var picker = context.Render<PluginManifestPickerDialog>(p => p.Add(x => x.InitialPath, start));
        picker.Find("input[type=text]").Input(target);
        await picker.Find("input[type=text]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        Assert.Equal([start, target], requests);
        Assert.Contains("Plugin.xml", picker.Markup);

        bool CanUseManifest() => !picker.FindAll("button").Single(button =>
            button.TextContent.Trim() == "Use this manifest").HasAttribute("disabled");
        picker.Find("li button").Click();
        Assert.True(CanUseManifest());
        picker.Find("input[type=text]").Change("");
        Assert.False(CanUseManifest());
        await picker.Find("input[type=text]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Assert.Equal([start, target, ""], requests);
        Assert.Contains("Drives", picker.Markup);
        Assert.DoesNotContain("Plugin.xml", picker.Markup);
        Assert.False(CanUseManifest());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PickerCanGoUpFromDriveRootAndOpenAnotherDrive(bool manifestPicker)
    {
        await using var context = new QuasarBunitContext();
        const string firstDrive = @"C:\";
        const string secondDrive = @"D:\";
        const string upButton = "button[aria-label='Up']";
        var requests = new List<string>();
        var drives = new FileBrowserBreadcrumb("Drives", "");
        SetupBrowse(context, firstDrive, new(firstDrive, false, [], [drives, new("C:", firstDrive)], [], []), requests);
        SetupBrowse(context, "", new("", false, [], [drives], [new("D:", secondDrive, false)], []), requests);
        SetupBrowse(context, secondDrive, new(secondDrive, false, [], [drives, new("D:", secondDrive)], [], []), requests);

        IRenderedComponent<IComponent> picker = manifestPicker
            ? context.Render<PluginManifestPickerDialog>(p => p.Add(x => x.InitialPath, firstDrive))
            : context.Render<FolderPickerDialog>(p => p.Add(x => x.InitialPath, firstDrive).Add(x => x.RequireWorldFolder, false));

        await picker.Find(upButton).ClickAsync(new MouseEventArgs());
        Assert.True(picker.Find(upButton).HasAttribute("disabled"));
        Assert.DoesNotContain("No XML manifests in this folder", picker.Markup);
        Assert.True(picker.FindAll("button").Single(button => button.TextContent.Trim() ==
            (manifestPicker ? "Use this manifest" : "Use this folder")).HasAttribute("disabled"));

        await picker.Find("li button").ClickAsync(new MouseEventArgs());

        Assert.Equal([firstDrive, "", secondDrive], requests);
        Assert.False(picker.Find(upButton).HasAttribute("disabled"));
    }

    [Fact]
    public void BrowseUsesTheHostFilesystemRoots()
    {
        var browser = new FileBrowserService();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(home, FileBrowserService.ResolveBrowsePath(null));

        var path = FileBrowserService.ResolveBrowsePath("");
        var root = Path.GetPathRoot(home)!;
        var crumbs = FileBrowserService.GetBreadcrumbs(root);
        if (OperatingSystem.IsWindows())
        {
            Assert.Empty(path);
            Assert.Equal(new("Drives", ""), crumbs[0]);
            Assert.Equal(root, crumbs[1].FullPath);
            Assert.Equal(Directory.GetLogicalDrives().OrderBy(drive => drive, StringComparer.OrdinalIgnoreCase),
                browser.ListDirectories(path).Select(entry => entry.FullPath));
            Assert.Empty(browser.ListXmlFiles(path));
            Assert.False(FileBrowserService.IsWorldFolder(path));
        }
        else
        {
            Assert.Equal(home, path);
            Assert.Equal(root, Assert.Single(crumbs).FullPath);
        }
    }

    private static void SetupBrowse(QuasarBunitContext context, string path, ConfigDirectory result, List<string> requests)
    {
        context.JSInterop.Setup<JsonElement>("quasarSdk.readJson", call =>
        {
            if (call.Arguments[1] as string != "configs.directory" ||
                call.Arguments[2] is not JsonElement input ||
                input.GetProperty("path").GetString() != path)
                return false;

            requests.Add(path);
            return true;
        }).SetResult(JsonSerializer.SerializeToElement(result, Wire));
    }
}
