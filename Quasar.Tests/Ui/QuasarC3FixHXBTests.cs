using System.Text.RegularExpressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Client.Ui;
using Quasar.Client.Ui.Toasts;
using Quasar.Components.Shared;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The shared reader of the host's script and stylesheet text used by the text-pin tests: the code without its comments and
/// with every run of white space made one space, so a pin that sits in a comment does not count and a reformat does not
/// break one.
/// </summary>
internal static class QuasarSourceText
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The text without block comments and whole-line comments, white space collapsed.</summary>
    public static string Code(string text)
    {
        var withoutBlocks = Regex.Replace(text, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline, RegexTimeout);
        var withoutLines = Regex.Replace(withoutBlocks, @"^[ \t]*//.*$", string.Empty, RegexOptions.Multiline, RegexTimeout);
        return Regex.Replace(withoutLines, @"\s+", " ", RegexOptions.None, RegexTimeout);
    }
}

/// <summary>
/// Security test gaps found by review round C3 (ISSUES-C3 item 52), the ones that sit with the native kit's input checks:
/// the address allow-list, the spreadsheet and file-name defences, forged events on locked controls, the avatar's picture
/// address and the toast time. Fixed by agent HXB.
/// </summary>
public sealed class QuasarC3FixHXBTests
{
    // ---- Addresses: the allow-list refuses every scheme outside http, https, mailto and tel ----

    [Theory]
    [InlineData("file:///c:/windows/win.ini")]
    [InlineData("ftp://example.invalid/file")]
    [InlineData("blob:https://example.invalid/0b0d")]
    [InlineData("ms-msdt:/id PCWDiagnostic")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("  javascript:alert(1)")]
    [InlineData("data:text/html,<b>x</b>")]
    [InlineData("view-source:https://example.invalid/")]
    [InlineData("//example.invalid/x")]
    public void AnAddressWithAnyOtherSchemeIsRefused(string address)
    {
        Assert.False(QuasarUrlSafety.IsSafeHref(address));
        Assert.False(QuasarUrlSafety.IsSafeImageSource(address));
    }

    [Theory]
    [InlineData("https://example.invalid/a")]
    [InlineData("http://example.invalid/a")]
    [InlineData("mailto:someone@example.invalid")]
    [InlineData("tel:+15550100")]
    [InlineData("/relative/path")]
    [InlineData("#anchor")]
    public void TheAllowedAddressesStillPass(string address)
    {
        Assert.True(QuasarUrlSafety.IsSafeHref(address));
    }

    // ---- The avatar's picture: an unsafe scheme is never drawn, even with remote pictures switched on ----

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("file:///c:/x.png")]
    [InlineData("ftp://example.invalid/x.png")]
    [InlineData("blob:https://example.invalid/0b0d")]
    public async Task AnAvatarDrawsNoPictureForAnUnsafeSchemeEvenWhenRemotePicturesAreAllowed(string address)
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        // The positive control: the same switch draws a safe remote address.
        using var safe = context.Render<QuasarAvatar>(p => p
            .Add(x => x.Name, "Ada Lovelace")
            .Add(x => x.AllowRemoteImage, true)
            .Add(x => x.ImageUrl, "https://example.invalid/ada.png"));
        Assert.Single(safe.FindAll("img"));

        using var cut = context.Render<QuasarAvatar>(p => p
            .Add(x => x.Name, "Ada Lovelace")
            .Add(x => x.AllowRemoteImage, true)
            .Add(x => x.ImageUrl, address));

        Assert.Empty(cut.FindAll("img"));
        Assert.Contains("AL", cut.Markup, StringComparison.Ordinal);
    }

    // ---- Spreadsheet cells: every leader the defence names is defused, as a whole cell and after a break ----

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("+cmd|x", "'+cmd|x")]
    [InlineData("-cmd|x", "'-cmd|x")]
    [InlineData("-5", "-5")]
    [InlineData("plain", "plain")]
    [InlineData("a;=1", "\"a;'=1\"")]
    [InlineData("a\n@x", "\"a\n'@x\"")]
    [InlineData("a\r=1", "\"a\r'=1\"")]
    public void ACsvCellThatCouldRunAsAFormulaGetsAnApostropheAndANumberDoesNot(string value, string expected)
    {
        Assert.Equal(expected, QuasarCsv.Cell(value));
    }

    [Theory]
    [InlineData("\t=1+1")]
    [InlineData("\r=1+1")]
    [InlineData("\"=1+1\"")]
    public void ACsvCellThatStartsWithATabOrACarriageReturnOrAQuoteBeforeAFormulaIsDefused(string value)
    {
        var cell = QuasarCsv.Cell(value);

        // Every part that could start a spreadsheet cell now starts with an apostrophe, so no formula start is left.
        Assert.Contains("'", cell, StringComparison.Ordinal);
        Assert.DoesNotContain("\t=", cell, StringComparison.Ordinal);
        Assert.DoesNotContain("\r=", cell, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("=1+1")]
    [InlineData("-cmd")]
    [InlineData("@x")]
    public void ACellCopiedForTheClipboardIsDefusedAndHasNoTabOrLineBreak(string value)
    {
        var cell = QuasarCsv.TsvCell(value);

        Assert.StartsWith("'", cell, StringComparison.Ordinal);
        Assert.DoesNotContain('\t', cell);
        Assert.DoesNotContain('\r', cell);
        Assert.DoesNotContain('\n', cell);
    }

    [Fact]
    public void ACellCopiedForTheClipboardLosesItsTabsAndLineBreaks()
    {
        var cell = QuasarCsv.TsvCell("one\ttwo\r\nthree\nfour\r=1");

        Assert.DoesNotContain('\t', cell);
        Assert.DoesNotContain('\r', cell);
        Assert.DoesNotContain('\n', cell);
        Assert.Contains("one two", cell, StringComparison.Ordinal);
    }

    // ---- File names: each class of character the defence replaces is gone from the name ----

    [Theory]
    [InlineData("a\\b\\..\\x:y.csv")]
    [InlineData("rep*ort?\"<>|.csv")]
    [InlineData("tab\there.csv")]
    [InlineData("line\nbreak.csv")]
    [InlineData("rlo\u202Etxt.csv")]
    [InlineData("zero\u200Bwidth.csv")]
    [InlineData("C:\\Windows\\system32\\drivers.csv")]
    [InlineData("../../etc/passwd")]
    public void AFileNameKeepsNoPathNoReservedCharacterAndNoInvisibleOne(string requested)
    {
        var name = QuasarCsv.FileName(requested);

        Assert.EndsWith(".csv", name, StringComparison.Ordinal);
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain('\\', name);
        Assert.All(name, character =>
        {
            Assert.DoesNotContain(character, "\"<>|:*?");
            Assert.False(char.IsControl(character));
            Assert.NotEqual(System.Globalization.UnicodeCategory.Format, char.GetUnicodeCategory(character));
        });
    }

    // ---- Forged events: an input event on a locked Immediate field and a change on a read-only select ----

    // Forges the event; a locked control that draws no such handler has refused it already, which is the same outcome.
    private static async Task TryForgeAsync<TComponent>(BunitContext context, IRenderedComponent<TComponent> cut, AngleSharp.Dom.IElement element, string eventName, EventArgs args)
        where TComponent : IComponent
    {
        try
        {
            await QuasarServerGuardTests.ForgeAsync(context, cut, element, eventName, args);
        }
        catch (InvalidOperationException)
        {
            // No handler for the event: nothing to reach.
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AForgedInputEventOnAnImmediateTextFieldIsTakenOnlyWhileTheFieldIsOpen(bool disabled, bool readOnly)
    {
        var raised = new List<string>();
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Value, "start")
            .Add(x => x.Immediate, true)
            .Add(x => x.Disabled, disabled)
            .Add(x => x.ReadOnly, readOnly)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, raised.Add)));

        await TryForgeAsync(context, cut, cut.Find("input"), "oninput", new ChangeEventArgs { Value = "forged" });
        time.Advance(TimeSpan.FromSeconds(10));
        await QuasarFieldClock.SettleAsync(cut);

        // The open field (the positive control) takes the typed value after its pause; a locked one takes nothing.
        if (disabled || readOnly)
            Assert.Empty(raised);
        else
            Assert.Equal("forged", Assert.Single(raised));
    }

    [Fact]
    public async Task AForgedChangeOnAReadOnlySelectRaisesNothingAndTheOpenSelectDoes()
    {
        var raised = new List<string>();
        await using var context = QuasarFieldClock.Context(out _);
        QuasarOption<string>[] options = [new("a", "Alpha"), new("b", "Bravo")];

        using var open = context.Render<QuasarSelect<string>>(p => p
            .Add(x => x.Items, options)
            .Add(x => x.Value, "a")
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, raised.Add)));
        var bravo = open.FindAll("option")[1].GetAttribute("value");
        await TryForgeAsync(context, open, open.Find("select"), "onchange", new ChangeEventArgs { Value = bravo });
        Assert.Equal("b", Assert.Single(raised));

        raised.Clear();
        using var locked = context.Render<QuasarSelect<string>>(p => p
            .Add(x => x.Items, options)
            .Add(x => x.Value, "a")
            .Add(x => x.ReadOnly, true)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, raised.Add)));
        await TryForgeAsync(context, locked, locked.Find("select"), "onchange", new ChangeEventArgs { Value = bravo });

        Assert.Empty(raised);
    }

    // ---- Toast time: a negative duration is a toast that stays, and stays until it is removed ----

    [Fact]
    public void ANegativeToastDurationIsTreatedAsNoTimeoutAndTheToastStays()
    {
        var time = new FakeTimeProvider();
        using var service = new QuasarToastService(time, new QuasarToastHostOptions());

        service.Add("Stays", configure: options => options.Duration = TimeSpan.FromSeconds(-5));
        time.Advance(TimeSpan.FromHours(30));

        var toast = Assert.Single(service.Snapshot);
        Assert.Equal(TimeSpan.Zero, toast.Options.Duration);
    }

    [Fact]
    public async Task AToastMessageWithMarkupIsDrawnAsEncodedText()
    {
        await using var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLogging();
        context.Services.AddQuasarUi();
        using var cut = context.Render<QuasarToastHost>();
        var toasts = context.Services.GetRequiredService<IQuasarToastService>();

        toasts.Add("<img src=x onerror=alert(1)>", QuasarSeverity.Normal, options => options.Duration = TimeSpan.FromMinutes(1));

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll(".quasar-toast")));
        Assert.Empty(cut.FindAll("img"));
        Assert.Equal("<img src=x onerror=alert(1)>", cut.Find(".quasar-toast-message").TextContent);
    }
}
