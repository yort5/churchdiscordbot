using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChurchDiscordBot.Bots;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ChurchDiscordBot.DiceMasters;

// "dicedex": DiceDex (dicedex.com, a Dice Masters collection and trading site) notifications as direct messages. A DiceDex member who has
// linked their Discord account there and turned on Settings > Discord messages gets their trade updates (a new trade request, agreed,
// locked in, received, cancelled, a rating...) and friend requests from this bot, each with a button that opens it on DiceDex. Nothing is
// done in Discord itself: the message is a heads-up with a link.
//
// No commands; it polls. DiceDex never gets this bot's token: every 20 seconds the bot asks DiceDex for waiting messages with its own key,
// sends them, and reports how each went.
//
//   "DiceDex": { "BaseUrl": "https://dicedex.com", "PollSeconds": 20 }
//
// The key is a setting on the VM, never committed: DiscordBots__dicefight__DiceDex__ApiKey. With no key the feature does nothing.
// A test copy can point at DiceDex's test site instead (BaseUrl https://dev.dicedex.com, with that site's own key).
//
// Discord only lets a bot message someone who shares a server with it and allows direct messages from that server's members; when it
// won't, DiceDex is told (Discord's error code 50007) and shows the member what to change.
public sealed class DiceDexFeature(IHttpClientFactory http) : IBotFeature
{
    public const string FeatureId = "dicedex";

    public sealed class Settings
    {
        public string BaseUrl { get; set; } = "https://dicedex.com";
        public string? ApiKey { get; set; }
        public int PollSeconds { get; set; } = 20;
    }

    public string Id => FeatureId;

    public IReadOnlyList<SlashCommandProperties> BuildCommands(BotContext bot) => [];

    public Task HandleAsync(SocketSlashCommand command, BotContext bot) => Task.CompletedTask;

    public async Task RunAsync(BotContext bot, CancellationToken stop)
    {
        var settings = bot.Settings.GetSection("DiceDex").Get<Settings>() ?? new Settings();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            bot.Logger.LogWarning("Bot {Bot}: dicedex has no key (DiscordBots__{Bot}__DiceDex__ApiKey) - no DiceDex messages.", bot.Name, bot.Name);
            return;
        }
        var dicedex = new DiceDexClient(http.CreateClient(), settings.BaseUrl, settings.ApiKey);
        try
        {
            await dicedex.PingAsync(stop);
            bot.Logger.LogInformation("Bot {Bot}: dicedex is sending DiceDex messages from {Site}.", bot.Name, settings.BaseUrl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep polling anyway: DiceDex may just be restarting.
            bot.Logger.LogError(ex, "Bot {Bot}: dicedex couldn't reach {Site} with its key.", bot.Name, settings.BaseUrl);
        }
        var wait = TimeSpan.FromSeconds(Math.Max(10, settings.PollSeconds));
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var claimed = await dicedex.ClaimAsync(stop);
                foreach (var message in claimed.Messages)
                    await dicedex.ReportAsync(message.Id, claimed.Claim, await SendAsync(bot, message), stop);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                bot.Logger.LogError(ex, "Bot {Bot}: dicedex poll failed.", bot.Name);
            }
            await Task.Delay(wait, stop);
        }
    }

    // One direct message; never throws (a failure is reported to DiceDex instead).
    private static async Task<DiceDexResult> SendAsync(BotContext bot, DiceDexMessage message)
    {
        try
        {
            if (!ulong.TryParse(message.DiscordUserId, out var userId))
                return DiceDexResult.Failed("Not a Discord user id.", null, permanent: true);
            IUser? user = bot.Client.GetUser(userId); // cached when they share a server with the bot
            user ??= await bot.Client.Rest.GetUserAsync(userId);
            if (user is null) return DiceDexResult.Failed("Discord has no such user.", 10013, permanent: true);
            var dm = await user.CreateDMChannelAsync();
            var (embed, components) = Build(message);
            await dm.SendMessageAsync(embed: embed, components: components);
            return DiceDexResult.Sent;
        }
        catch (HttpException ex)
        {
            var code = (int?)ex.DiscordCode;
            bot.Logger.LogInformation("Bot {Bot}: DiceDex message {Id} not delivered ({Code} {Status}).", bot.Name, message.Id, code, ex.HttpCode);
            return DiceDexResult.Failed(ex.Reason ?? ex.Message, code, IsPermanent(ex.HttpCode, code));
        }
        catch (Exception ex)
        {
            bot.Logger.LogWarning(ex, "Bot {Bot}: DiceDex message {Id} failed.", bot.Name, message.Id);
            return DiceDexResult.Failed(ex.Message, null, permanent: false);
        }
    }

    // Retrying won't help: the person can't be messaged (50007), doesn't exist (10013), or Discord refused outright (403 / 404).
    // Anything else (Discord having a bad moment) is tried again later, up to DiceDex's limit.
    public static bool IsPermanent(HttpStatusCode status, int? discordCode) =>
        discordCode is 50007 or 10013 || status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound;

    private static readonly Color DiceDexBlue = new(0x25, 0x63, 0xEB);

    // The message: DiceDex's words, and a button to open it there.
    public static (Embed Embed, MessageComponent Components) Build(DiceDexMessage message)
    {
        var embed = new EmbedBuilder()
            .WithTitle(Trim(message.Title, 256))
            .WithDescription(Trim(message.Message, 2000))
            .WithColor(DiceDexBlue)
            .WithFooter("From DiceDex. Turn these off in DiceDex Settings > Discord.");
        if (message.CreatedAt is { } at) embed.WithTimestamp(at);
        var components = new ComponentBuilder();
        if (Uri.TryCreate(message.Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps)
            components.WithButton("Open on DiceDex", style: ButtonStyle.Link, url: url.ToString());
        return (embed.Build(), components.Build());
    }

    private static string Trim(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "DiceDex" : text.Length <= max ? text : text[..(max - 1)] + "…";
}

// What DiceDex hands over (POST /api/bot/outbox/claim).
public sealed record DiceDexMessage(
    long Id,
    string DiscordUserId,
    string Type,
    string Title,
    string Message,
    string? Url,
    DateTimeOffset? CreatedAt);

public sealed record DiceDexClaim(string? Claim, IReadOnlyList<DiceDexMessage> Messages);

// How sending one went, for POST /api/bot/outbox/{id}/result.
public sealed record DiceDexResult(bool Ok, string? Error, int? Code, bool Permanent)
{
    public static readonly DiceDexResult Sent = new(true, null, null, false);
    public static DiceDexResult Failed(string error, int? code, bool permanent) => new(false, error, code, permanent);
}

// The members with a card on a public DiceDex Trade list (GET /api/bot/trade-list, for /trade). Card is null when DiceDex doesn't know
// the card. At most 25 members, the most copies first; TotalMembers counts them all.
public sealed record DiceDexTradeList(DiceDexTradeCard? Card, IReadOnlyList<DiceDexTrader> Members, int TotalMembers);

public sealed record DiceDexTradeCard(string Code, string Name, string? Subtitle, string Url);

// Qty is every copy for trade, Foil how many of them are foil. The profile opens for signed-in DiceDex members, the Trade list for anyone.
public sealed record DiceDexTrader(string Username, int Qty, int Foil, string ProfileUrl, string TradeListUrl);

// DiceDex's bot API (dicedex.com/api/bot): the bot's key in every request, JSON with snake_case names.
public sealed class DiceDexClient
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient client;
    private readonly Uri baseUrl;

    public DiceDexClient(HttpClient client, string baseUrl, string apiKey)
    {
        this.client = client;
        this.baseUrl = new Uri(baseUrl.TrimEnd('/') + "/api/bot/");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DiceFightDiscordBot/1.0");
        client.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task PingAsync(CancellationToken stop)
    {
        using var response = await client.GetAsync(new Uri(baseUrl, "ping"), stop);
        response.EnsureSuccessStatusCode();
    }

    public async Task<DiceDexClaim> ClaimAsync(CancellationToken stop)
    {
        using var response = await client.PostAsJsonAsync(new Uri(baseUrl, "outbox/claim"), new { limit = 25 }, Json, stop);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DiceDexClaim>(Json, stop) ?? new DiceDexClaim(null, []);
    }

    // Who has this card for trade. DiceDex finds it from the sheet's id, Team Builder code, name and subtitle, as for the card links.
    public async Task<DiceDexTradeList> TradeListAsync(DiceMastersCard card, CancellationToken stop)
    {
        static string E(string? text) => Uri.EscapeDataString(text ?? "");
        var query = $"trade-list?id={E(card.Id)}&tb={E(card.TeamBuilderCode)}&name={E(card.Name)}&subtitle={E(card.Subtitle)}";
        using var response = await client.GetAsync(new Uri(baseUrl, query), stop);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DiceDexTradeList>(Json, stop) ?? new DiceDexTradeList(null, [], 0);
    }

    // A 409 means the claim ran out first and the message went back in DiceDex's queue; nothing to do.
    public async Task ReportAsync(long id, string? claim, DiceDexResult result, CancellationToken stop)
    {
        var body = new { claim, ok = result.Ok, error = result.Error, code = result.Code, permanent = result.Permanent };
        using var response = await client.PostAsJsonAsync(new Uri(baseUrl, $"outbox/{id}/result"), body, Json, stop);
        if (response.StatusCode != HttpStatusCode.Conflict) response.EnsureSuccessStatusCode();
    }
}
