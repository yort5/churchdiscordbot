using ChurchDiscordBot.Bots;
using ChurchDiscordBot.DiceMasters;

// The bots (2026-12-08): every bot under "DiscordBots" with a token, each
// connected to Discord for as long as this runs. Meant for an always-on
// machine - the free e2-micro VM (deploy/README.md) - since a bot that
// isn't connected misses its commands. Secrets come from environment
// variables (DiscordBots__church__Token, ANTHROPIC_API_KEY, ...).
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddBotDataStore(builder.Configuration);
builder.Services.AddDiscordBots();
builder.Services.AddSingleton<IBotFeature, DiceMastersFeature>();
builder.Build().Run();
