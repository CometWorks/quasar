using Quasar.Services.Discord;
using Quasar.Services.Players;
using Xunit;
using Grant = Quasar.Services.Players.PrivatePlayerAuthorization.Grant;

namespace Quasar.Tests;

/// <summary>/authorize works out its servers from the Discord server it ran in, so players needn't name one.</summary>
public sealed class AuthorizeTargetInferenceTests
{
    private static readonly PlayerAccessTarget[] Targets =
    [
        new("server:alpha", "Alpha"), new("server:beta", "Beta"), new("cluster:beta", "Beta"),
        new("server:gamma", "Gamma"), new("server:delta", "Delta"),
    ];

    private static readonly PlayerAccessPolicy[] Policies =
    [
        new() { Target = "server:alpha", Enabled = true, GuildId = 42 },
        new() { Target = "server:beta", Enabled = true, GuildId = 42 },
        new() { Target = "cluster:beta", Enabled = true, GuildId = 42 },
        new() { Target = "server:gamma", Enabled = true, GuildId = 77 },
        new() { Target = "server:delta", Enabled = false, GuildId = 42 },
        // A policy whose server no longer exists has nothing to authorize.
        new() { Target = "server:removed", Enabled = true, GuildId = 42 },
    ];

    private static string[] Keys((Grant[] Grants, string? Refusal) selection) => selection.Grants.Select(g => g.Target.Key).ToArray();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void WithoutAServerEveryEnabledPolicyOfTheGuildCounts(string? server)
    {
        var selection = PrivatePlayerAuthorization.Select(Policies, Targets, 42, server);
        Assert.Null(selection.Refusal);
        Assert.Equal(["server:alpha", "server:beta", "cluster:beta"], Keys(selection));
        Assert.Equal(["server:gamma"], Keys(PrivatePlayerAuthorization.Select(Policies, Targets, 77, server)));
    }

    [Fact]
    public void AGuildWithoutPoliciesSaysSo()
    {
        var selection = PrivatePlayerAuthorization.Select(Policies, Targets, 5, null);
        Assert.Empty(selection.Grants);
        Assert.Equal("Player authorization is not enabled for any server or cluster in this Discord server.", selection.Refusal);
    }

    [Theory]
    [InlineData("Alpha", "server:alpha")]
    [InlineData(" alpha ", "server:alpha")]
    [InlineData("SERVER:ALPHA", "server:alpha")]
    [InlineData("cluster:beta", "cluster:beta")]
    public void AServerNarrowsTheRequestByNameOrIdentifier(string server, string expected) =>
        Assert.Equal([expected], Keys(PrivatePlayerAuthorization.Select(Policies, Targets, 42, server)));

    [Theory]
    [InlineData("Beta", "More than one enabled server has that name. Enter its server: or cluster: identifier.")]
    [InlineData("Gamma", "Player authorization is not enabled for that server or cluster.")]
    [InlineData("Delta", "Player authorization is not enabled for that server or cluster.")]
    [InlineData("Nowhere", "Player authorization is not enabled for that server or cluster.")]
    public void AnAmbiguousOrForeignServerIsRefused(string server, string refusal)
    {
        var selection = PrivatePlayerAuthorization.Select(Policies, Targets, 42, server);
        Assert.Empty(selection.Grants);
        Assert.Equal(refusal, selection.Refusal);
    }

    [Fact]
    public void SuggestionsShowIdentifiersOnlyForSharedNames()
    {
        var grants = PrivatePlayerAuthorization.Select(Policies, Targets, 42, null).Grants;
        Assert.Equal(new[] { ("Alpha", "server:alpha"), ("Beta (server:beta)", "server:beta"), ("Beta (cluster:beta)", "cluster:beta") },
            PrivatePlayerAuthorization.Suggestions(grants, "").ToArray());
        Assert.Equal(new[] { ("Beta (cluster:beta)", "cluster:beta") }, PrivatePlayerAuthorization.Suggestions(grants, "CLUSTER").ToArray());
        Assert.Equal(new[] { ("Alpha", "server:alpha") }, PrivatePlayerAuthorization.Suggestions(grants, " alp ").ToArray());

        var many = Enumerable.Range(0, 30).Select(i => new Grant(new() { Target = $"server:s{i}" }, new($"server:s{i}", $"S{i}"))).ToArray();
        Assert.Equal(25, PrivatePlayerAuthorization.Suggestions(many, "").Count());
    }

    [Fact]
    public void InstructionsAreShownOnceWhenSharedAndHeadedByServerOtherwise()
    {
        static Grant Grant(string name, string instructions) =>
            new(new() { Target = "server:" + name, Instructions = instructions }, new("server:" + name, name));

        Assert.Equal("Read the rules.", PrivatePlayerAuthorization.CombinedInstructions([Grant("A", "Read the rules."), Grant("B", "Read the rules.")]));
        Assert.Equal("", PrivatePlayerAuthorization.CombinedInstructions([Grant("A", ""), Grant("B", "")]));
        Assert.Equal("B:\nRead the rules.", PrivatePlayerAuthorization.CombinedInstructions([Grant("A", ""), Grant("B", "Read the rules.")]));
        Assert.Equal("A and C:\nOne.\n\nB:\nTwo.",
            PrivatePlayerAuthorization.CombinedInstructions([Grant("A", "One."), Grant("B", "Two."), Grant("C", "One.")]));
        // Too long for the shared service to show: the player is asked to choose a server instead.
        Assert.Null(PrivatePlayerAuthorization.CombinedInstructions([Grant("A", new('x', 3000)), Grant("B", new('y', 3000))]));
    }

    [Fact]
    public void TheDestinationNamesTheServersWithinTheSharedServiceLimit()
    {
        Assert.Equal("Guild · Alpha", PrivatePlayerAuthorization.Destination("Guild", ["Alpha"]));
        Assert.Equal("Guild · Alpha, Beta and Gamma", PrivatePlayerAuthorization.Destination("Gu\nild", ["Alpha", "Beta", "Gamma"]));
        var names = Enumerable.Range(0, 20).Select(i => "A long server name " + i).ToArray();
        Assert.Equal("Guild · 20 servers and clusters", PrivatePlayerAuthorization.Destination("Guild", names));
        Assert.Equal(200, PrivatePlayerAuthorization.Destination("Guild", [new string('x', 300)]).Length);
    }

    [Fact]
    public void OnlyADefiniteDiscordAnswerSkipsAServer()
    {
        var policy = new PlayerAccessPolicy { Target = "server:alpha", Enabled = true, GuildId = 42, RequiredRoles = [7] };
        var live = DateTimeOffset.UtcNow.AddMinutes(2);
        Assert.Null(PlayerAccessService.MembershipBlocker(policy, new(false, false, [], live)));
        Assert.Null(PlayerAccessService.MembershipBlocker(policy, new(true, false, [], DateTimeOffset.UtcNow.AddMinutes(-1))));
        Assert.Null(PlayerAccessService.MembershipBlocker(policy, new(true, true, [7], live)));
        Assert.Equal("Join the Guild Discord server.", PlayerAccessService.MembershipBlocker(policy, new(true, false, [], live), guildName: "Guild"));
        Assert.Equal("Your Discord account needs the \"Pilot\" role in the Guild Discord.",
            PlayerAccessService.MembershipBlocker(policy, new(true, true, [8], live), id => id == 7 ? "Pilot" : null, "Guild"));
    }

    [Fact]
    public void TheServerOptionIsAnOptionalAutocompletedOverride()
    {
        var command = DiscordCommandRouter.AuthorizeCommand();
        Assert.Equal("authorize", command.name);
        var server = Assert.Single(command.options!);
        Assert.Equal("server", server.name);
        Assert.False(server.required);
        Assert.True(server.autocomplete);
    }

    [Fact]
    public void TheLinkMessageListsTheServersItAuthorizes()
    {
        Assert.Equal("Alpha", DiscordCommandRouter.DescribeServers(["Alpha"]));
        Assert.Equal("Alpha, Beta and Gamma", DiscordCommandRouter.DescribeServers(["Alpha", "Beta", "Gamma"]));
        Assert.Equal("11 servers and clusters", DiscordCommandRouter.DescribeServers(Enumerable.Range(0, 11).Select(i => "S" + i).ToArray()));
    }
}
