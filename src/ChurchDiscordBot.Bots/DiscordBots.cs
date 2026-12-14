using ChurchDiscordBot.Bots.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ChurchDiscordBot.Bots;

// Every Discord bot this program runs (2026-11-02), one entry per bot under
// "DiscordBots" in configuration:
//
//   "DiscordBots": {
//     "church": {
//       "Features": [ "game-library", "members" ],
//       "GameLibrary": { "LibraryId": "church" }
//     }
//   }
//
// The token is never committed - set it as DiscordBots__church__Token (an
// environment variable). A bot with no token is skipped.
//
// Every bot holds its own gateway connection, which is long-lived - so they
// run in the Worker on an always-on VM (deploy/README.md), not on Cloud Run.
public sealed class BotOptions
{
    public string? Token { get; set; }
    // Feature ids (IBotFeature.Id) - which commands and background work it runs.
    public List<string> Features { get; set; } = [];
    // Register the commands in this one server only - near-instant, for
    // trying things out - instead of everywhere (up to an hour).
    public ulong? DevGuildId { get; set; }
    // The Discord application's OAuth2 client secret, for "Verify with
    // Discord" (members) - never committed: DiscordBots__<name>__ClientSecret.
    public string? ClientSecret { get; set; }
    // The verify service's address (the Verify project, on Cloud Run).
    public string? PublicUrl { get; set; }
}

public static class DiscordBotsRegistration
{
    public const string Section = "DiscordBots";

    // The features every bot can name, and the bots' service. Features that
    // live in another project (Dice Masters) are added by the program.
    public static IServiceCollection AddDiscordBots(this IServiceCollection services)
    {
        services.AddHttpClient();
        services.AddSingleton<IBotFeature, RadioFeature>();
        services.AddSingleton<IBotFeature, GameLibraryFeature>();
        services.AddSingleton<GameLibraryStore>();
        services.AddSingleton<ClaudeVision>();
        services.AddSingleton<IBoardGamePhotoReader, ClaudeBoardGamePhotoReader>();
        services.AddSingleton(_ => new GamePhotoScans(TimeProvider.System));
        services.AddSingleton<IBotFeature, MembersFeature>();
        services.AddSingleton<IBotFeature, CharitiesFeature>();
        services.AddSingleton<CharityStore>();
        services.AddSingleton<MemberDirectoryStore>();
        services.AddSingleton(_ => new VerificationCodes(TimeProvider.System));
        services.AddSingleton<IEmailSender, SmtpEmailSender>();
        services.AddHostedService<DiscordBotsService>();
        return services;
    }

    // Where bot data is kept: "Storage:Bucket" names a Cloud Storage bucket;
    // without one it's memory only (and the features say so).
    public static IServiceCollection AddBotDataStore(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpClient();
        services.AddSingleton<IBotDataStore>(sp => configuration["Storage:Bucket"] is { Length: > 0 } bucket
            ? new CloudStorageBotDataStore(bucket, sp.GetRequiredService<IHttpClientFactory>().CreateClient())
            : new MemoryBotDataStore());
        return services;
    }

    // The configured bots.
    public static IReadOnlyList<(string Name, BotOptions Options, IConfiguration Settings)> ReadBots(IConfiguration configuration) =>
        configuration.GetSection(Section).GetChildren()
            .Select(section => (section.Key, section.Get<BotOptions>() ?? new BotOptions(), (IConfiguration)section))
            .ToList();
}

public sealed class DiscordBotsService(
    IConfiguration configuration,
    IEnumerable<IBotFeature> features,
    ILoggerFactory loggers,
    ILogger<DiscordBotsService> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var known = features.ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);
        var runs = new List<Task>();
        foreach (var (name, options, settings) in DiscordBotsRegistration.ReadBots(configuration))
        {
            if (string.IsNullOrWhiteSpace(options.Token))
            {
                logger.LogInformation("Discord bot {Bot} has no token (DiscordBots__{Bot}__Token) - not started.", name, name);
                continue;
            }
            var botFeatures = new List<IBotFeature>();
            foreach (var id in options.Features)
                if (known.TryGetValue(id, out var feature)) botFeatures.Add(feature);
                else logger.LogError("Discord bot {Bot}: no feature called {Feature} (known: {Known}).", name, id, string.Join(", ", known.Keys));
            var host = new BotHost(name, options, settings, botFeatures, loggers.CreateLogger($"DiscordBot.{name}"));
            runs.Add(Task.Run(async () =>
            {
                try { await host.RunAsync(stoppingToken); }
                catch (Exception ex) { logger.LogError(ex, "Discord bot {Bot} stopped.", name); }
            }, CancellationToken.None));
        }
        if (runs.Count == 0) logger.LogInformation("No Discord bots configured with a token.");
        return Task.WhenAll(runs);
    }
}
