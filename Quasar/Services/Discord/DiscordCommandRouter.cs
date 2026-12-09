using Quasar.Plugin.Abstractions.Commands;
using Quasar.Plugin.Abstractions.Discord;
using Quasar.Services.Players;
using SimpleDiscordNet;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Extensions;
using SimpleDiscordNet.Models;

namespace Quasar.Services.Discord;

public sealed class DiscordCommandRouter
{
    private const string WhisperCommandName = "whisper";
    private const string FactionChannelCommandName = "faction-channel";
    private const int StringOption = 3;
    private const string AdministratorPermission = "8";
    private readonly DiscordOptionsCatalog _optionsCatalog;
    private readonly DiscordCommandDispatcher _dispatcher;
    private readonly QuasarChatCommands _requests;
    private readonly IServiceProvider _services;
    private readonly DiscordPluginInteractions _pluginInteractions;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<DiscordCommandRouter> _logger;
    private readonly object _messageSync = new();
    private Task _messageTask = Task.CompletedTask;

    public DiscordCommandRouter(
        DiscordOptionsCatalog optionsCatalog,
        DiscordCommandDispatcher dispatcher,
        QuasarChatCommands requests,
        IServiceProvider services,
        IHostApplicationLifetime lifetime,
        ILogger<DiscordCommandRouter> logger,
        IEnumerable<IQuasarDiscordCommand> pluginCommands,
        IEnumerable<IQuasarDiscordInteractionHandler> pluginInteractionHandlers)
    {
        _optionsCatalog = optionsCatalog;
        _dispatcher = dispatcher;
        _requests = requests;
        _services = services;
        _lifetime = lifetime;
        _logger = logger;
        _pluginInteractions = new DiscordPluginInteractions(requests.Commands, pluginCommands, pluginInteractionHandlers, logger);
    }

    public void Handle(DiscordMessenger discord, MessageCreateEvent message)
    {
        // Keep arrival order (especially start/stop) without making the gateway
        // wait for lifecycle operations or agent replies. The handler logs failures.
        lock (_messageSync)
        {
            var previous = _messageTask;
            _messageTask = Task.Run(async () =>
            {
                await previous;
                await HandleMessageAsync(discord, message);
            });
        }
    }

    private async Task HandleMessageAsync(DiscordMessenger discord, MessageCreateEvent message)
    {
        try
        {
            if (message.Author.IsBot || string.IsNullOrWhiteSpace(message.Content))
                return;

            var guildId = message.Guild?.Id ?? message.Channel.Guild_Id;
            var channelId = message.Channel.Id;
            var options = _optionsCatalog.GetOptions();
            if (!options.Enabled || options.GuildId == 0 || guildId != options.GuildId)
                return;

            var command = new DiscordCommandMessage(message.Id, channelId, message.Author.Id, message.Author.Username,
                reply => discord.SendAsync(channelId, reply, _lifetime.ApplicationStopping),
                (channel, text) => discord.SendAsync(channel, text, _lifetime.ApplicationStopping));
            Task<bool> IsAdministratorAsync() => DiscordCommandRouter.IsAdministratorAsync(discord.Bot, options.GuildId, message.Author.Id, _lifetime.ApplicationStopping);

            foreach (var serverOptions in options.Servers)
            {
                if (serverOptions.CommandChannelId != channelId || string.IsNullOrWhiteSpace(serverOptions.CommandPrefix))
                    continue;

                if (!message.Content.StartsWith(serverOptions.CommandPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                var remainder = message.Content[serverOptions.CommandPrefix.Length..].Trim();
                if (string.IsNullOrWhiteSpace(remainder))
                {
                    await _dispatcher.DispatchAsync(serverOptions, "help", string.Empty, command);
                    return;
                }

                var tokens = remainder.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var verb = tokens[0].ToLowerInvariant();
                var args = tokens.Length > 1 ? tokens[1] : string.Empty;
                if (verb is not ("chat" or "status" or "help") && !await IsAdministratorAsync())
                {
                    await command.ReplyAsync(DiscordMessenger.Text("Discord Administrator permission required."));
                    return;
                }
                await _dispatcher.DispatchAsync(serverOptions, verb, args, command);
                return;
            }

            foreach (var serverOptions in options.Servers)
            {
                var factionChannel = ResolveFactionBinding(serverOptions, channelId);
                if (!serverOptions.EnableChatRelay || factionChannel is null)
                    continue;

                if (!await IsAdministratorAsync())
                {
                    _logger.LogWarning(
                        "Ignored Discord faction chat from non-administrator {UserId} in channel {ChannelId}",
                        message.Author.Id,
                        channelId);
                    return;
                }

                await _dispatcher.RelayFactionChatAsync(
                    serverOptions,
                    factionChannel.FactionTag,
                    message.Content,
                    command);
                return;
            }

            foreach (var serverOptions in options.Servers)
            {
                if (!serverOptions.EnableChatRelay ||
                    serverOptions.ChatRelayChannelId != channelId)
                {
                    continue;
                }

                await _dispatcher.RelayChatAsync(serverOptions, message.Content, command);
                return;
            }

        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Discord command routing failed for message {MessageId}", message.Id);
        }
    }

    /// <summary>Whether the member has Discord's Administrator permission: the owner, or a role (including @everyone)
    /// granting it. Roles come from Discord, not the cache, so a removed role takes effect at once.</summary>
    internal static async Task<bool> IsAdministratorAsync(DiscordBot bot, ulong guildId, ulong userId, CancellationToken token)
    {
        if (DiscordContext.GetGuild(guildId) is not { } guild)
            return false;
        if (guild.Owner_Id == userId)
            return true;
        var member = await bot.GetGuildMemberAsync(guildId, userId, token, useCache: false);
        return member is not null && IsAdministrator(guild, member.Roles);
    }

    internal static bool IsAdministrator(DiscordGuild guild, IReadOnlyCollection<ulong> roles) =>
        (guild.Roles ?? []).Any(role => role.IsAdministrator && (role.Id == guild.Id || roles.Contains(role.Id)));

    private static ApplicationCommandDefinition Slash(string name, string description, params (string Name, string Description)[] options) => new()
    {
        name = name,
        type = 1,
        description = description,
        contexts = [0],
        options = options.Length == 0 ? null : options.Select(option => new ApplicationCommandDefinition
        {
            name = option.Name,
            description = option.Description,
            type = StringOption,
            required = true,
        }).ToArray(),
    };

    /// <summary>/authorize covers every server and cluster this Discord server's access policies bind, so the server
    /// option is optional. It narrows the request to one of them and autocompletes their names.</summary>
    internal static ApplicationCommandDefinition AuthorizeCommand()
    {
        var command = Slash("authorize", "Link Steam and Discord and authorize access to this Discord's game servers.",
            ("server", "Only this game server or cluster. Leave empty for all of them."));
        command.options![0].required = false;
        command.options[0].autocomplete = true;
        return command;
    }

    private ValueTask<IEnumerable<CommandChoice>> SuggestAuthorizeServers(InteractionContext context, CancellationToken token) =>
        new(!Guard(context) ? []
            : _services.GetRequiredService<PrivatePlayerAuthorization>()
                .Suggest(ulong.Parse(context.GuildId!), GetOption(context, "server"))
                .Select(choice => CommandChoice.Create(choice.Name, choice.Value)).ToArray());

    /// <summary>Every command and component Quasar handles for this bot: the built-in ones, chat commands from plugins,
    /// and Discord commands and handlers from plugins.</summary>
    internal DiscordCommandMap CreateCommands(DiscordMessenger discord)
    {
        var stopping = _lifetime.ApplicationStopping;
        var manifest = new DiscordCommandMap();
        DiscordCommandMap.Handler Handler(Func<InteractionContext, DiscordOptions, Task> handle) =>
            (context, _) => Guard(context) ? new ValueTask(RunAsync(context, handle)) : ValueTask.CompletedTask;

        manifest.AddCommand(Slash(WhisperCommandName, "Whisper to an online Space Engineers player.",
            ("server", "Server name, or cluster:<name>"), ("user", "Online player name or Steam ID"), ("message", "Whisper text")),
            Handler(HandleWhisperAsync));
        var factionChannel = Slash(FactionChannelCommandName, "Create an admin-only Discord channel for a game faction.",
            ("server", "Server name, or cluster:<name>"), ("faction", "Space Engineers faction tag"));
        factionChannel.default_member_permissions = AdministratorPermission;
        manifest.AddCommand(factionChannel, Handler((context, options) => HandleFactionChannelAsync(discord, context, options)));
        manifest.AddCommand(AuthorizeCommand(), Handler(HandlePlayerAccountAsync), SuggestAuthorizeServers);
        manifest.AddCommand(Slash("unlink-accounts", "Unlink your Steam account and revoke its linked server access."),
            Handler(HandlePlayerAccountAsync));
        // Chat commands are registered alongside Discord-specific plugin commands.
        foreach (var command in _requests.Commands)
            manifest.AddCommand(Slash(command.Name, QuasarChatCommands.Short(command.Description),
                    (command.ArgumentName, QuasarChatCommands.Short(command.ArgumentDescription))),
                Handler((context, _) => HandlePluginCommandAsync(context, command)));

        _pluginInteractions.AddTo(manifest, Guard, stopping);
        return manifest;
    }

    // Only the configured guild is served. Commands are only registered there, so anything else is stale.
    private bool Guard(InteractionContext context)
    {
        var options = _optionsCatalog.GetOptions();
        return options.Enabled && options.GuildId != 0 && context.GuildId == options.GuildId.ToString();
    }

    private async Task RunAsync(InteractionContext context, Func<InteractionContext, DiscordOptions, Task> handle)
    {
        try
        {
            await handle(context, _optionsCatalog.GetOptions());
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Discord slash command {CommandName} failed", context.Command?.Name);
            try
            {
                // After a deferral this is the follow-up that replaces "thinking…"; otherwise it is a private reply.
                await context.RespondAsync(DiscordMessenger.Text($"Error: {exception.Message}"), ephemeral: true);
            }
            catch (Exception responseError)
            {
                _logger.LogDebug(responseError, "Could not report a Discord command failure.");
            }
        }
    }

    private Task HandlePlayerAccountAsync(InteractionContext context, DiscordOptions options)
    {
        if (context.User is not { IsBot: false } user || context.GuildId is null)
            return Task.CompletedTask;
        // The browser handoff can take minutes, so it runs off the interaction handler.
        return CompletePlayerAccountCommandAsync(context, ulong.Parse(context.GuildId), user.Id);
    }

    private async Task CompletePlayerAccountCommandAsync(InteractionContext context, ulong guild, ulong user)
    {
        await context.DeferAsync(ephemeral: true);
        var token = _lifetime.ApplicationStopping;
        try
        {
            // Resolve after the bot starts. Player access uses this bot for membership checks.
            var authorization = _services.GetRequiredService<PrivatePlayerAuthorization>();
            string message;
            try
            {
                message = context.Command?.Name == "unlink-accounts"
                    ? await authorization.UnlinkAsync(guild, user, token)
                    : await authorization.AuthorizeAsync(guild, context.Guild?.Name ?? "your Discord server",
                        user, GetOption(context, "server"),
                        (url, servers) => context.EditOriginalResponseAsync(DiscordMessenger.Text(
                            $"[Verify Steam and Discord]({url.AbsoluteUri}) within five minutes to authorize {DescribeServers(servers)}. This message will update when Quasar checks your access.")), token);
            }
            catch (InvalidOperationException error) { message = error.Message; }
            // A Discord server with many game servers can list more reasons than one message holds.
            if (message.Length > QuasarTextSplitter.DiscordLength)
                message = message[..(QuasarTextSplitter.DiscordLength - QuasarTextSplitter.CutLine.Length - 1)] + "\n" + QuasarTextSplitter.CutLine;
            await context.EditOriginalResponseAsync(DiscordMessenger.Text(message));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            _logger.LogWarning(error, "Discord player account command failed");
            try
            {
                await context.EditOriginalResponseAsync(DiscordMessenger.Text("The account request could not finish. Try the command again shortly."));
            }
            catch (Exception responseError)
            {
                _logger.LogDebug(responseError, "Could not update the Discord player account response");
            }
        }
    }

    /// <summary>The servers a verification link authorizes, short enough for Discord's message limit.</summary>
    internal static string DescribeServers(IReadOnlyList<string> servers)
    {
        var listed = servers.Count <= 1 ? string.Concat(servers)
            : string.Join(", ", servers.Take(servers.Count - 1)) + " and " + servers[^1];
        return servers.Count <= 10 && listed.Length <= 1000 ? listed : $"{servers.Count} servers and clusters";
    }

    private async Task HandleWhisperAsync(InteractionContext context, DiscordOptions options)
    {
        await context.DeferAsync(ephemeral: true);

        var server = ResolveServer(options, GetOption(context, "server"));
        if (!IsBridgeChannel(server, ulong.TryParse(context.ChannelId, out var channelId) ? channelId : null))
            throw new InvalidOperationException("Use /whisper in a channel configured for that server's Discord bridge.");

        var recipient = GetOption(context, "user");
        var message = GetOption(context, "message");
        var author = context.Member?.DisplayName ?? context.User?.DisplayName ?? "Discord user";

        await _dispatcher.SendWhisperAsync(server, recipient, message, author);
        await context.EditOriginalResponseAsync(DiscordMessenger.Text($"Whisper sent to {recipient}."));
    }

    // Player commands answer privately (ephemeral); admin commands answer in the channel. The answer can take
    // minutes, so it runs off the interaction handler.
    private async Task HandlePluginCommandAsync(InteractionContext context, QuasarChatCommandInfo plugin)
    {
        var ephemeral = plugin.Scope == QuasarChatCommandScope.Player;
        await context.DeferAsync(ephemeral: ephemeral);
        var text = GetOption(context, plugin.ArgumentName);
        var responded = 0;
        async Task ReplyAsync(string reply, CancellationToken token)
        {
            foreach (var part in QuasarTextSplitter.Split(reply, QuasarTextSplitter.DiscordLength, QuasarTextSplitter.MaxDiscordMessages))
            {
                if (Interlocked.Exchange(ref responded, 1) == 0)
                    await context.EditOriginalResponseAsync(DiscordMessenger.Text(part), CancellationToken.None);
                else
                    await context.FollowupAsync(DiscordMessenger.Text(part), ephemeral, CancellationToken.None);
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _requests.HandleDiscordAsync(plugin.Name, context.User?.Id.ToString() ?? string.Empty,
                    context.ChannelId ?? string.Empty, text, ReplyAsync, _lifetime.ApplicationStopping);
                if (Volatile.Read(ref responded) == 0)
                    await context.DeleteOriginalResponseAsync();
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Discord /{CommandName} failed", plugin.Name);
                try { await ReplyAsync("The command failed: " + exception.Message, CancellationToken.None); }
                catch (Exception) { }
            }
        });
    }

    private async Task HandleFactionChannelAsync(DiscordMessenger discord, InteractionContext context, DiscordOptions options)
    {
        if (context.Member?.HasPermission(PermissionFlags.Administrator) != true)
            throw new InvalidOperationException("Discord Administrator permission required.");

        await context.DeferAsync(ephemeral: true);

        var server = ResolveServer(options, GetOption(context, "server"));
        var factionTag = GetOption(context, "faction").ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(factionTag))
            throw new InvalidOperationException("Faction tag is required.");

        var bot = discord.Bot;
        var guildId = options.GuildId;
        var botUserId = DiscordContext.BotUser?.Id ?? throw new InvalidOperationException("The bot is not connected.");
        var topic = $"Admin-only Space Engineers faction chat relay for {server.UniqueName} / {factionTag}.";
        var overwrites = BuildAdminOnlyPermissionOverwrites(guildId, botUserId);
        var existing = server.FactionChannels.FirstOrDefault(channel =>
            string.Equals(channel.FactionTag, factionTag, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && DiscordContext.GetChannel(existing.ChannelId) is { Guild_Id: { } existingGuild, IsTextChannel: true } existingChannel
            && existingGuild == guildId)
        {
            await bot.ModifyChannelAsync(existingChannel.Id, topic: topic);
            foreach (var overwrite in overwrites)
                await bot.SetChannelPermissionAsync(existingChannel.Id.ToString(), overwrite.Id.ToString(), overwrite.Type, overwrite.Allow, overwrite.Deny);
            foreach (var other in (existingChannel.Permission_Overwrites ?? []).Where(o => overwrites.All(kept => kept.Id != o.Id)))
                await bot.DeleteChannelPermissionAsync(existingChannel.Id.ToString(), other.Id.ToString());
            await context.EditOriginalResponseAsync(DiscordMessenger.Text(
                $"Secured {DiscordFormatting.MentionChannel(existingChannel.Id.ToString())} for faction {factionTag}. Only Discord administrators and the bot can view it."));
            return;
        }

        var channelName = BuildFactionChannelName(server.UniqueName, factionTag);
        var categoryId = context.Channel is { IsTextChannel: true } current ? current.Parent_Id : null;

        var channel = await bot.CreateChannelAsync(guildId, channelName, ChannelType.GuildText, categoryId, overwrites)
            ?? throw new InvalidOperationException("Discord did not create the channel.");
        await bot.ModifyChannelAsync(channel.Id, topic: topic);

        server.FactionChannels.RemoveAll(item =>
            string.Equals(item.FactionTag, factionTag, StringComparison.OrdinalIgnoreCase));
        server.FactionChannels.Add(new DiscordFactionChannelOptions
        {
            FactionTag = factionTag,
            ChannelId = channel.Id,
        });

        await context.EditOriginalResponseAsync(DiscordMessenger.Text(
            $"Created {DiscordFormatting.MentionChannel(channel.Id.ToString())} for faction {factionTag}. Only Discord administrators and the bot can view it."));
        await _optionsCatalog.SaveAsync(options);
    }

    /// <summary>@everyone can't view the channel; the bot can view, post, read history, embed links and attach files.</summary>
    internal static ChannelPermissionOverwrite[] BuildAdminOnlyPermissionOverwrites(ulong guildId, ulong botUserId) =>
    [
        new() { Id = guildId, Type = 0, Allow = 0, Deny = (ulong)PermissionFlags.ViewChannel },
        new()
        {
            Id = botUserId, Type = 1, Deny = 0,
            Allow = (ulong)(PermissionFlags.ViewChannel | PermissionFlags.SendMessages | PermissionFlags.ReadMessageHistory
                | PermissionFlags.EmbedLinks | PermissionFlags.AttachFiles),
        },
    ];

    private static DiscordServerOptions ResolveServer(DiscordOptions options, string uniqueName)
    {
        return options.Servers.FirstOrDefault(server =>
                   string.Equals(server.TargetKey, uniqueName.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException($"Discord bridge server '{uniqueName}' was not found.");
    }

    private static bool IsBridgeChannel(DiscordServerOptions server, ulong? channelId)
    {
        return channelId.HasValue &&
               (server.CommandChannelId == channelId ||
                server.ChatRelayChannelId == channelId ||
                server.AdminChannelId == channelId ||
                server.FactionChannels.Any(channel => channel.ChannelId == channelId));
    }

    internal static DiscordFactionChannelOptions? ResolveFactionBinding(
        DiscordServerOptions server,
        ulong channelId)
    {
        return server.FactionChannels.FirstOrDefault(channel => channel.ChannelId == channelId);
    }

    private static string GetOption(InteractionContext context, string name) => context.GetOption(name)?.Trim() ?? string.Empty;

    internal static string BuildFactionChannelName(string uniqueName, string factionTag)
    {
        var value = $"faction-{uniqueName}-{factionTag}".ToLowerInvariant();
        var normalized = new string(value.Select(character =>
            character is >= 'a' and <= 'z' or >= '0' and <= '9' ? character : '-').ToArray());
        while (normalized.Contains("--", StringComparison.Ordinal))
            normalized = normalized.Replace("--", "-", StringComparison.Ordinal);

        normalized = normalized.Trim('-');
        if (normalized.Length > 100)
            normalized = normalized[..100].TrimEnd('-');

        return normalized.Length >= 2 ? normalized : "faction-chat";
    }
}
