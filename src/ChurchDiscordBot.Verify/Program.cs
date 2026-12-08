using System.Collections.Concurrent;
using System.Net;
using ChurchDiscordBot.Bots;
using ChurchDiscordBot.Bots.Features;
using Discord;
using Discord.Rest;

// The "Verify with Discord" page (2026-12-08), on its own small Cloud Run
// service: /introduce's button sends someone to Discord, which sends them back
// to /discord/<bot>/verify here. This records their email and gives them the
// verified role using the bot's token over plain web calls - it never connects
// as the bot, so it can sleep between visits. It reads the same "DiscordBots"
// settings as the Worker (Token, ClientSecret, PublicUrl - this service's own
// address - and Members:VerifiedRoleId) and the same Storage:Bucket.
var builder = WebApplication.CreateBuilder(args);
if (Environment.GetEnvironmentVariable("PORT") is { } port)
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Services.AddBotDataStore(builder.Configuration);
builder.Services.AddSingleton<MemberDirectoryStore>();
builder.Services.AddSingleton<DiscordVerification>();
builder.Services.AddSingleton<BotRestClients>();

var app = builder.Build();

app.MapGet("/", () => Results.Text("Church Discord bot - verify service.", "text/plain"));

app.MapGet("/discord/{bot}/verify", async (string bot, string? code, string? state, string? error,
    BotRestClients clients, DiscordVerification verification, CancellationToken cancel) =>
{
    var page = await clients.GetAsync(bot) is not { } found
        ? new LoginPage(false, "Not found", "That bot isn't set up here.")
        : await verification.CompleteAsync(found.Client, bot, found.Settings, code, state, error, cancel);
    return VerifyPage.Render(page);
});

app.Run();

// Each configured bot's REST client, signed in with its token on first use.
public sealed class BotRestClients(IConfiguration configuration)
{
    private readonly ConcurrentDictionary<string, Lazy<Task<DiscordRestClient>>> _clients = new(StringComparer.OrdinalIgnoreCase);

    public async Task<(IDiscordClient Client, IConfiguration Settings)?> GetAsync(string bot)
    {
        var settings = configuration.GetSection(DiscordBotsRegistration.Section).GetChildren()
            .FirstOrDefault(s => string.Equals(s.Key, bot, StringComparison.OrdinalIgnoreCase));
        if (settings?["Token"] is not { Length: > 0 } token) return null;
        var client = _clients.GetOrAdd(settings.Key, _ => new Lazy<Task<DiscordRestClient>>(async () =>
        {
            var rest = new DiscordRestClient();
            await rest.LoginAsync(TokenType.Bot, token);
            return rest;
        }));
        try
        {
            return (await client.Value, settings);
        }
        catch
        {
            _clients.TryRemove(settings.Key, out _); // a bad token: try again next time
            throw;
        }
    }
}

public static class VerifyPage
{
    public static IResult Render(LoginPage page)
    {
        var title = WebUtility.HtmlEncode(page.Title);
        var message = WebUtility.HtmlEncode(page.Message);
        var mark = page.Success ? "✅" : "⚠️";
        var html = $$"""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex">
            <title>{{title}}</title>
            <style>
              :root { color-scheme: light dark; --bg: #f4f5f7; --card: #fff; --text: #1f2328; --muted: #59636e; }
              @media (prefers-color-scheme: dark) { :root { --bg: #1e1f22; --card: #2b2d31; --text: #f2f3f5; --muted: #b5bac1; } }
              body { margin: 0; min-height: 100vh; display: grid; place-items: center; background: var(--bg); color: var(--text);
                     font: 16px/1.5 system-ui, -apple-system, "Segoe UI", sans-serif; }
              main { max-width: 26rem; margin: 1rem; padding: 2rem; background: var(--card); border-radius: 12px; text-align: center; }
              .mark { font-size: 2.5rem; } h1 { font-size: 1.4rem; margin: .5rem 0; } p { color: var(--muted); margin: 0; }
            </style>
            </head>
            <body><main><div class="mark">{{mark}}</div><h1>{{title}}</h1><p>{{message}}</p></main></body>
            </html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", statusCode: page.Success ? 200 : 400);
    }
}
public partial class Program;
