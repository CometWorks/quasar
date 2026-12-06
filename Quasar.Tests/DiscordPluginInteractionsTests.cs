using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Plugin.Abstractions.Commands;
using Quasar.Plugin.Abstractions.Discord;
using Quasar.Services.Discord;
using SimpleDiscordNet;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Models;
using Xunit;

namespace Quasar.Tests;

public class DiscordPluginInteractionsTests
{
    [Fact]
    public async Task CommandsKeepUniqueNamesPerTypeAndRouteSubcommandsAndAutocomplete()
    {
        var slash = new Command(() => new ApplicationCommandDefinition
        {
            name = "demo", type = 1, description = "Test plugin command",
            options = [new() { name = "query", type = 3, description = "Query", autocomplete = true }],
        });
        var user = new Command(() => new ApplicationCommandDefinition { name = "inspect", type = 2, description = "" });
        var grouped = new Command(() => new ApplicationCommandDefinition
        {
            name = "tools", type = 1, description = "Tools",
            options =
            [
                new() { name = "ping", type = 1, description = "Ping" },
                new()
                {
                    name = "admin", type = 2, description = "Admin",
                    options = [new() { name = "reset", type = 1, description = "Reset",
                        options = [new() { name = "who", type = 3, description = "Who", autocomplete = true }] }],
                },
            ],
        });
        var sameNameOtherType = new Command(() => new ApplicationCommandDefinition { name = "demo", type = 3, description = "" });
        var duplicate = Slash("demo");
        var uppercase = Slash("Demo2");
        var core = Slash("whisper");
        var legacy = Slash("ask");
        var undescribed = new Command(() => new ApplicationCommandDefinition { name = "incomplete", type = 1, description = "" });
        var badType = new Command(() => new ApplicationCommandDefinition { name = "option", type = 4, description = "Not a command" });
        var invalid = new Command(() => throw new InvalidOperationException("Invalid definition"));
        var interactions = new DiscordPluginInteractions(
            [new QuasarChatCommandInfo("ask", "Ask a question", "question", "Question")],
            [invalid, badType, undescribed, uppercase, core, legacy, slash, user, grouped, sameNameOtherType, duplicate], [], NullLogger.Instance);

        Assert.Equal(["demo", "demo", "inspect", "tools"], interactions.Definitions.Select(d => d.name).Order());
        var map = Build(interactions, _ => true);

        Assert.Equal(["demo", "tools admin reset", "tools ping"], map.Commands.Keys.Order());
        await map.Commands["demo"](null!, default);
        await map.Menus[(MenuCommandType.User, "inspect")](null!, default);
        await map.Menus[(MenuCommandType.Message, "demo")](null!, default);
        await map.Commands["tools ping"](null!, default);
        await map.Commands["tools admin reset"](null!, default);
        Assert.Equal([("demo", "query"), ("tools admin reset", "who")], map.Autocomplete.Keys.Order());
        var choices = await map.Autocomplete[("demo", "query")](null!, default);

        Assert.Equal(1, slash.Calls);
        Assert.Equal("first", Assert.Single(choices).name);
        Assert.Equal(1, user.Calls);
        Assert.Equal(2, grouped.Calls);
        Assert.Equal(1, sameNameOtherType.Calls);
        Assert.Equal(0, duplicate.Calls);
        Assert.Equal(4, map.Definitions.Count);
    }

    [Fact]
    public async Task GuardStopsInteractionsQuasarDoesNotServe()
    {
        var command = Slash("demo");
        var handler = new Handler("demo");
        var map = Build(new DiscordPluginInteractions([], [command], [handler], NullLogger.Instance), _ => false);

        await map.Commands["demo"](null!, default);
        await Assert.Single(map.Components).Value(null!, default);

        Assert.Equal(0, command.Calls);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ComponentPrefixesAreUniqueAndEndAtTheSeparator()
    {
        var handler = new Handler("demo");
        var duplicate = new Handler("demo");
        var invalid = new Handler("bad:prefix");
        var interactions = new DiscordPluginInteractions([], [], [handler, duplicate, invalid, new Handler("")], NullLogger.Instance);

        var (prefix, component) = Assert.Single(Build(interactions, _ => true).Components);
        Assert.Equal("demo:", prefix);
        await component(null!, default);

        Assert.Equal(1, handler.Calls);
        Assert.Equal(0, duplicate.Calls);
    }

    [Fact]
    public void TheMapRegistersOnARealBot()
    {
        var grouped = new Command(() => new ApplicationCommandDefinition
        {
            name = "tools", type = 1, description = "Tools",
            options = [new() { name = "admin", type = 2, description = "Admin",
                options = [new() { name = "reset", type = 1, description = "Reset",
                    options = [new() { name = "who", type = 3, description = "Who", autocomplete = true }] }] }],
        });
        var menu = new Command(() => new ApplicationCommandDefinition { name = "Inspect Player", type = 2, description = "" });
        var map = Build(new DiscordPluginInteractions([], [grouped, menu], [new Handler("example.demo")], NullLogger.Instance), _ => true);
        using var bot = DiscordBot.NewBuilder().WithToken("token").Build();

        map.MapTo(bot, 100);
    }

    private static DiscordCommandMap Build(DiscordPluginInteractions interactions, Func<InteractionContext, bool> guard)
    {
        var map = new DiscordCommandMap();
        interactions.AddTo(map, guard, default);
        return map;
    }

    private static Command Slash(string name) =>
        new(() => new ApplicationCommandDefinition { name = name, type = 1, description = "Test plugin command" });

    private sealed class Command(Func<ApplicationCommandDefinition> build) : IQuasarDiscordCommand
    {
        public int Calls { get; private set; }

        public ApplicationCommandDefinition BuildCommand() => build();

        public Task HandleAsync(InteractionContext interaction, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.CompletedTask;
        }

        public Task<IEnumerable<CommandChoice>> AutocompleteAsync(InteractionContext interaction, CancellationToken cancellationToken) =>
            Task.FromResult<IEnumerable<CommandChoice>>([CommandChoice.Create("first", "1")]);
    }

    private sealed class Handler(string prefix) : IQuasarDiscordInteractionHandler
    {
        public string CustomIdPrefix => prefix;
        public int Calls { get; private set; }

        public Task HandleAsync(InteractionContext interaction, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }
}
