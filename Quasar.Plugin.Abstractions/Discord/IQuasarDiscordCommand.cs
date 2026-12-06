using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Models;

namespace Quasar.Plugin.Abstractions.Discord;

/// <summary>A slash, user menu, or message menu command for Quasar's configured Discord guild.
/// Register implementations as singletons in the UI plugin's <see cref="IQuasarPlugin.ConfigureServices"/>.</summary>
public interface IQuasarDiscordCommand
{
    /// <summary>The command definition. Set <c>type</c> to 1 (slash), 2 (user menu) or 3 (message menu); menu commands
    /// use an empty description. The definition is reused when the bot reconnects.</summary>
    ApplicationCommandDefinition BuildCommand();

    /// <summary>Checks feature permissions and acknowledges the interaction. Calls can run concurrently.</summary>
    Task HandleAsync(InteractionContext interaction, CancellationToken cancellationToken);

    /// <summary>Returns choices for a slash command option with <c>autocomplete</c> turned on.</summary>
    Task<IEnumerable<CommandChoice>> AutocompleteAsync(InteractionContext interaction, CancellationToken cancellationToken) =>
        Task.FromResult(Enumerable.Empty<CommandChoice>());
}
