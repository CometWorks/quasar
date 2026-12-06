using System.Net.WebSockets;
using SimpleDiscordNet.Models;
using Quasar.Services.Discord;
using Quasar.Services.Plugins;
using Xunit;

namespace Quasar.Tests;

public sealed class DiscordBotHealthTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MissingIntentsNamesOnlyRequestedPrivilegedIntentsThatAreOff()
    {
        Assert.Equal(["Message Content Intent"], DiscordBotService.MissingIntents(0, new()));
        Assert.Empty(DiscordBotService.MissingIntents(ApplicationFlags.GatewayMessageContentLimited, new()));
        Assert.Empty(DiscordBotService.MissingIntents(ApplicationFlags.GatewayMessageContent, new()));
        Assert.Equal(["Server Members Intent"],
            DiscordBotService.MissingIntents(ApplicationFlags.GatewayMessageContent, new() { TrackMembers = true }));
        Assert.Equal(["Message Content Intent", "Server Members Intent"], DiscordBotService.MissingIntents(0, new() { TrackMembers = true }));
        Assert.Empty(DiscordBotService.MissingIntents(
            ApplicationFlags.GatewayMessageContentLimited | ApplicationFlags.GatewayGuildMembersLimited, new() { TrackMembers = true }));
    }

    [Fact]
    public void MissingIntentsMessageNamesEachIntentAndThePortalSetting()
    {
        string message = DiscordBotService.MissingIntentsMessage(["Message Content Intent", "Server Members Intent"]);
        Assert.Contains("Message Content Intent and Server Members Intent", message);
        Assert.Contains("Bot → Privileged Gateway Intents", message);
        Assert.Contains("turn them on", message);
        Assert.Contains("turn it on", DiscordBotService.MissingIntentsMessage(["Message Content Intent"]));
    }

    [Fact]
    public void CloseCodeIsFoundInsideTheWrappedGatewayError()
    {
        // SimpleDiscordNet reports the close code as the WebSocketException's native error code.
        Assert.Equal(4014, DiscordBotService.CloseCode(new WebSocketException(4014, "Close: 4014 - Disallowed intent(s).")));
        Assert.Equal(4004, DiscordBotService.CloseCode(new InvalidOperationException("wrapped", new WebSocketException(4004, "Close: 4004"))));
        Assert.Null(DiscordBotService.CloseCode(new WebSocketException("closed")));
        Assert.Null(DiscordBotService.CloseCode(null));
    }

    [Fact]
    public void ProblemsReportErrorsMissingGuildAndLongDisconnects()
    {
        Assert.Empty(DiscordBotService.CollectProblems("", "", running: true, connected: true, null, null, Now));
        Assert.Equal(["Bot token and guild ID required."],
            DiscordBotService.CollectProblems("Bot token and guild ID required.", "", false, false, null, null, Now));

        string refused = DiscordBotService.RefusedIntentsMessage(new());
        Assert.Equal([refused], DiscordBotService.CollectProblems("", refused, true, false, null, Now.AddHours(-1), Now));
        Assert.Equal(
            [DiscordBotService.RefusedChannelMessage(5, 403), DiscordBotService.RefusedChannelMessage(9, 404)],
            DiscordBotService.CollectProblems("", "", true, true, null, null, Now, new Dictionary<ulong, int> { [9] = 404, [5] = 403 }));

        string[] guild = DiscordBotService.CollectProblems("", "", true, true, 42UL, null, Now);
        Assert.Contains("not a member of the Discord server 42", Assert.Single(guild));

        // A short reconnect is not a problem; a long one is.
        Assert.Empty(DiscordBotService.CollectProblems("", "", true, false, null, Now.AddSeconds(-30), Now));
        Assert.Contains("has not been connected to Discord since 2026-12-03 11:00 UTC",
            Assert.Single(DiscordBotService.CollectProblems("", "", true, false, null, Now.AddHours(-1), Now)));
    }

    [Fact]
    public void BellNoticeAppearsOnlyForAnEnabledBotWithAProblem()
    {
        Assert.Null(QuasarNotificationDashboardOperations.DiscordBotNotice(null));
        Assert.Null(QuasarNotificationDashboardOperations.DiscordBotNotice(new() { Enabled = true }));
        Assert.Null(QuasarNotificationDashboardOperations.DiscordBotNotice(new() { Enabled = false, Problems = ["x"] }));
        var notice = QuasarNotificationDashboardOperations.DiscordBotNotice(new() { Enabled = true, Problems = ["Intents are off.", "Other"] });
        Assert.NotNull(notice);
        Assert.Equal("Intents are off.", notice.Body);
        Assert.Equal("/discord", notice.Url);
        Assert.Equal("warning", notice.Severity);
    }
}
