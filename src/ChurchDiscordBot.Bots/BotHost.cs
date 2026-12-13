using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ChurchDiscordBot.Bots;

// One configured bot: its gateway connection, the commands of the features
// it runs (registered as a set, so a feature taken off a bot takes its
// commands with it), each command routed to the feature that owns it, and
// the features' background work.
public sealed class BotHost
{
    private readonly BotOptions _options;
    private readonly IReadOnlyList<IBotFeature> _features;
    private readonly ILogger _logger;
    private readonly Dictionary<string, IBotFeature> _byCommand = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ApplicationCommandProperties> _commands = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _background = [];
    private int _started;

    public BotHost(string name, BotOptions options, IConfiguration settings, IReadOnlyList<IBotFeature> features, ILogger logger)
    {
        _options = options;
        _features = features;
        _logger = logger;
        Client = new DiscordSocketClient(new DiscordSocketConfig { GatewayIntents = GatewayIntents.Guilds });
        Context = new BotContext(name, Client, settings, logger);

        foreach (var feature in features)
            foreach (var command in feature.BuildCommands(Context))
            {
                var commandName = command.Name.GetValueOrDefault()
                    ?? throw new InvalidOperationException($"A {feature.Id} command has no name.");
                if (!_byCommand.TryAdd(commandName, feature))
                {
                    logger.LogError("Bot {Bot}: /{Command} from {Feature} is already {Other}'s - skipped.",
                        name, commandName, feature.Id, _byCommand[commandName].Id);
                    continue;
                }
                _commands.Add(command);
            }
        foreach (var feature in features)
            foreach (var command in feature.BuildMessageCommands(Context))
            {
                var commandName = command.Name.GetValueOrDefault()
                    ?? throw new InvalidOperationException($"A {feature.Id} menu command has no name.");
                if (!_byCommand.TryAdd(commandName, feature))
                {
                    logger.LogError("Bot {Bot}: \"{Command}\" from {Feature} is already {Other}'s - skipped.",
                        name, commandName, feature.Id, _byCommand[commandName].Id);
                    continue;
                }
                _commands.Add(command);
            }

        Client.Log += OnDiscordLog;
        Client.Ready += OnReadyAsync;
        Client.SlashCommandExecuted += OnSlashCommandAsync;
        Client.AutocompleteExecuted += OnAutocompleteAsync;
        Client.MessageCommandExecuted += OnMessageCommandAsync;
        Client.ButtonExecuted += OnButtonAsync;
        Client.SelectMenuExecuted += OnSelectMenuAsync;
        Client.ModalSubmitted += OnModalAsync;
    }

    public DiscordSocketClient Client { get; }
    public IReadOnlyList<IBotFeature> Features => _features;
    public BotContext Context { get; }

    // Command name -> the feature that answers it.
    public IReadOnlyDictionary<string, IBotFeature> Commands => _byCommand;

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        await Client.LoginAsync(TokenType.Bot, _options.Token);
        await Client.StartAsync();
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        finally
        {
            await _stop.CancelAsync();
            await Task.WhenAll(_background.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
            await Client.StopAsync();
            await Client.LogoutAsync();
        }
    }

    private Task OnDiscordLog(LogMessage message)
    {
        var level = message.Severity switch
        {
            LogSeverity.Critical => LogLevel.Critical,
            LogSeverity.Error => LogLevel.Error,
            LogSeverity.Warning => LogLevel.Warning,
            LogSeverity.Info => LogLevel.Information,
            LogSeverity.Verbose => LogLevel.Debug,
            _ => LogLevel.Trace,
        };
        _logger.Log(level, message.Exception, "Bot {Bot} {Source}: {Message}", Context.Name, message.Source, message.Message);
        return Task.CompletedTask;
    }

    // Ready fires again after every reconnect; the commands and background
    // work only need starting once.
    private async Task OnReadyAsync()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        try
        {
            var all = _commands.ToArray();
            if (_options.DevGuildId is { } guildId)
                await Client.Rest.BulkOverwriteGuildCommands(all, guildId);
            else
                await Client.BulkOverwriteGlobalApplicationCommandsAsync(all);
            _logger.LogInformation("Bot {Bot}: registered {Commands} ({Where})", Context.Name,
                string.Join(", ", _commands.Select(c => c is SlashCommandProperties ? "/" + c.Name.Value : $"\"{c.Name.Value}\" (menu)")), _options.DevGuildId is { } g ? $"guild {g}" : "global");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bot {Bot}: failed to register slash commands", Context.Name);
        }
        await RemoveOldServerCommandsAsync();

        foreach (var feature in _features)
            _background.Add(Task.Run(async () =>
            {
                try { await feature.RunAsync(Context, _stop.Token); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { _logger.LogError(ex, "Bot {Bot}: {Feature} stopped", Context.Name, feature.Id); }
            }));
    }

    // Commands an older version registered in one server only (not globally)
    // stay in Discord's menus until removed, and using one fails - the global
    // registration above doesn't touch them. So clear every server's own list,
    // apart from the DevGuildId server, whose list is the current one.
    private async Task RemoveOldServerCommandsAsync()
    {
        foreach (var guild in Client.Guilds)
        {
            if (guild.Id == _options.DevGuildId) continue;
            try
            {
                var old = await Client.Rest.GetGuildApplicationCommands(guild.Id);
                if (old.Count == 0) continue;
                await Client.Rest.BulkOverwriteGuildCommands([], guild.Id);
                _logger.LogInformation("Bot {Bot}: removed old commands from server {Guild} ({Id}): {Commands}",
                    Context.Name, guild.Name, guild.Id, string.Join(", ", old.Select(c => c.Name)));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Bot {Bot}: couldn't check server {Guild}'s old commands", Context.Name, guild.Id);
            }
        }
    }

    // Something from Discord that no feature of this bot handles - usually a
    // command an older version registered that Discord hasn't forgotten yet.
    // Logged, and answered so the person doesn't just see "did not respond".
    private async Task UnknownAsync(string kind, string name, SocketInteraction? reply)
    {
        _logger.LogWarning("Bot {Bot}: no feature handles {Kind} \"{Name}\" (this bot has: {Known})",
            Context.Name, kind, name, string.Join(", ", _byCommand.Keys));
        if (reply is { HasResponded: false })
            try
            {
                await reply.RespondAsync("I don't know that one any more - it may be left over from an older version of me. " +
                    "Discord can take up to an hour to catch up; try again later.", ephemeral: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Bot {Bot}: couldn't answer an unknown {Kind}", Context.Name, kind);
            }
    }

    private async Task OnSlashCommandAsync(SocketSlashCommand command)
    {
        _logger.LogInformation("Bot {Bot}: /{Command} from {User} in {Guild}", Context.Name, command.Data.Name, command.User.Username, command.GuildId);
        if (!_byCommand.TryGetValue(command.Data.Name, out var feature))
        {
            await UnknownAsync("command", command.Data.Name, command);
            return;
        }
        try
        {
            await feature.HandleAsync(command, Context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bot {Bot}: /{Command} failed", Context.Name, command.Data.Name);
            if (!command.HasResponded)
                await command.RespondAsync("Something went wrong handling that command.", ephemeral: true);
        }
    }

    private async Task OnMessageCommandAsync(SocketMessageCommand command)
    {
        _logger.LogInformation("Bot {Bot}: \"{Command}\" from {User} in {Guild}", Context.Name, command.Data.Name, command.User.Username, command.GuildId);
        if (!_byCommand.TryGetValue(command.Data.Name, out var feature))
        {
            await UnknownAsync("menu command", command.Data.Name, command);
            return;
        }
        try
        {
            await feature.MessageCommandAsync(command, Context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bot {Bot}: \"{Command}\" failed", Context.Name, command.Data.Name);
            if (!command.HasResponded)
                await command.RespondAsync("Something went wrong with that.", ephemeral: true);
        }
    }

    private async Task OnSelectMenuAsync(SocketMessageComponent menu)
    {
        var commandName = menu.Data.CustomId.Split(':')[0];
        if (!_byCommand.TryGetValue(commandName, out var feature))
        {
            await UnknownAsync("menu", menu.Data.CustomId, menu);
            return;
        }
        try
        {
            await feature.SelectMenuAsync(menu, Context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bot {Bot}: menu {Menu} failed", Context.Name, menu.Data.CustomId);
            if (!menu.HasResponded)
                await menu.RespondAsync("Something went wrong with that menu.", ephemeral: true);
        }
    }

    private async Task OnButtonAsync(SocketMessageComponent button)
    {
        var commandName = button.Data.CustomId.Split(':')[0];
        if (!_byCommand.TryGetValue(commandName, out var feature))
        {
            await UnknownAsync("button", button.Data.CustomId, button);
            return;
        }
        try
        {
            await feature.ButtonAsync(button, Context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bot {Bot}: button {Button} failed", Context.Name, button.Data.CustomId);
            if (!button.HasResponded)
                await button.RespondAsync("Something went wrong with that button.", ephemeral: true);
        }
    }

    private async Task OnModalAsync(SocketModal modal)
    {
        var commandName = modal.Data.CustomId.Split(':')[0];
        if (!_byCommand.TryGetValue(commandName, out var feature))
        {
            await UnknownAsync("form", modal.Data.CustomId, modal);
            return;
        }
        try
        {
            await feature.ModalAsync(modal, Context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bot {Bot}: form {Form} failed", Context.Name, modal.Data.CustomId);
            if (!modal.HasResponded)
                await modal.RespondAsync("Something went wrong with that form.", ephemeral: true);
            else
                await modal.FollowupAsync("Something went wrong with that form.", ephemeral: true);
        }
    }

    private async Task OnAutocompleteAsync(SocketAutocompleteInteraction interaction)
    {
        if (!_byCommand.TryGetValue(interaction.Data.CommandName, out var feature))
        {
            await UnknownAsync("autocomplete", interaction.Data.CommandName, null);
            return;
        }
        try
        {
            await feature.AutocompleteAsync(interaction, Context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bot {Bot}: autocomplete for /{Command} failed", Context.Name, interaction.Data.CommandName);
        }
    }
}
