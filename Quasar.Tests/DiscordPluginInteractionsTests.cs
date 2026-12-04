using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Plugin.Abstractions.Commands;
using Quasar.Plugin.Abstractions.Discord;
using Quasar.Services.Discord;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Models;
using Xunit;

namespace Quasar.Tests;

public class DiscordPluginInteractionsTests
{
    [Fact]
    public async Task CommandsKeepUniqueNamesAndRouteSubcommandsAndAutocomplete()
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
        var core = Slash("whisper");
        var legacy = Slash("ask");
        var undescribed = new Command(() => new ApplicationCommandDefinition { name = "incomplete", type = 1, description = "" });
        var badType = new Command(() => new ApplicationCommandDefinition { name = "option", type = 4, description = "Not a command" });
        var invalid = new Command(() => throw new InvalidOperationException("Invalid definition"));
        var interactions = new DiscordPluginInteractions(
            [new QuasarChatCommandInfo("ask", "Ask a question", "question", "Question")],
            [invalid, badType, undescribed, core, legacy, slash, user, grouped, sameNameOtherType], [], NullLogger.Instance);

        Assert.Equal(["demo", "inspect", "tools"], interactions.Definitions.Select(d => d.name).Order());
        var manifest = Build(interactions, _ => true);

        await manifest.Ungrouped["demo"].Invoke(null!, default);
        await manifest.Ungrouped["inspect"].Invoke(null!, default);
        await manifest.Grouped["tools"]["ping"].Invoke(null!, default);
        await manifest.SubGrouped["tools"]["admin"]["reset"].Invoke(null!, default);
        Assert.Equal(["demo:query", "tools:admin:reset:who"], manifest.AutocompleteHandlers.Keys.Order());
        var choices = await manifest.AutocompleteHandlers["demo:query"].Invoke(null!, default);

        Assert.Equal(1, slash.Calls);
        Assert.Equal("first", Assert.Single(choices).name);
        Assert.Equal(1, user.Calls);
        Assert.Equal(2, grouped.Calls);
        Assert.Equal(0, sameNameOtherType.Calls);
        Assert.Equal(3, manifest.Definitions.Length);
    }

    [Fact]
    public async Task GuardStopsInteractionsQuasarDoesNotServe()
    {
        var command = Slash("demo");
        var handler = new Handler("demo");
        var manifest = Build(new DiscordPluginInteractions([], [command], [handler], NullLogger.Instance), _ => false);

        await manifest.Ungrouped["demo"].Invoke(null!, default);
        await Assert.Single(manifest.Components).Invoke(null!, default);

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

        var component = Assert.Single(Build(interactions, _ => true).Components);
        Assert.Equal("demo:", component.Id);
        Assert.True(component.Prefix);
        await component.Invoke(null!, default);

        Assert.Equal(1, handler.Calls);
        Assert.Equal(0, duplicate.Calls);
    }

    private static RuntimeManifest Build(DiscordPluginInteractions interactions, Func<InteractionContext, bool> guard)
    {
        var builder = new DiscordManifestBuilder();
        interactions.AddTo(builder, guard, default);
        return builder.Build();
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
