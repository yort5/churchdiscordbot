using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discord;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ChurchDiscordBot.Bots.Features;

// "Verify with Discord" for /introduce (2026-12-08, user: "let's make
// /introduce work with Discord"). Bots can't see a member's email, but a
// "log in with Discord" link with the `email` scope can: the member
// approves sharing it, Discord sends them back to this site
// (/discord/<bot>/verify), and the site trades the one-time code for their
// account's id, email, and whether Discord has verified that email.
//
// Per bot: the application's OAuth2 client secret (DiscordBots__<bot>__ClientSecret,
// never committed), the site's address ("PublicUrl"), and the redirect
// <PublicUrl>/discord/<bot>/verify added under OAuth2 -> Redirects in the
// Discord Developer Portal.
public static class DiscordLogin
{
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(30);

    public static string RedirectUri(string publicUrl, string botName) =>
        $"{publicUrl.TrimEnd('/')}/discord/{Uri.EscapeDataString(botName)}/verify";

    public static string AuthorizeUrl(ulong clientId, string redirectUri, string state) =>
        "https://discord.com/oauth2/authorize" +
        $"?client_id={clientId}&response_type=code&scope=identify%20email" +
        $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&state={Uri.EscapeDataString(state)}";

    // Who asked, where, and until when - signed with a key made from the
    // client secret, so the link can't be forged or reused for someone else,
    // and it survives a restart (each deploy is one).
    public static string SignState(string secret, string botName, ulong guildId, ulong userId, DateTimeOffset expires)
    {
        var payload = $"{botName}|{guildId}|{userId}|{expires.ToUnixTimeSeconds()}";
        return Base64Url(Encoding.UTF8.GetBytes(payload)) + "." + Base64Url(Mac(secret, payload));
    }

    public sealed record LoginState(string BotName, ulong GuildId, ulong UserId);

    // The state, if it's genuine, for this bot, and not expired.
    public static LoginState? ReadState(string secret, string botName, string? state, DateTimeOffset now)
    {
        if (state?.Split('.') is not [var body, var mac]) return null;
        string payload;
        byte[] given;
        try
        {
            payload = Encoding.UTF8.GetString(FromBase64Url(body));
            given = FromBase64Url(mac);
        }
        catch (FormatException)
        {
            return null;
        }
        if (!CryptographicOperations.FixedTimeEquals(given, Mac(secret, payload))) return null;
        if (payload.Split('|') is not [var bot, var guild, var user, var expires]
            || bot != botName
            || !ulong.TryParse(guild, out var guildId) || !ulong.TryParse(user, out var userId)
            || !long.TryParse(expires, out var until) || now.ToUnixTimeSeconds() > until)
            return null;
        return new LoginState(bot, guildId, userId);
    }

    private static byte[] Mac(string secret, string payload) =>
        HMACSHA256.HashData(SHA256.HashData(Encoding.UTF8.GetBytes("introduce-state:" + secret)), Encoding.UTF8.GetBytes(payload));

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }

    // The account behind a one-time code from Discord's redirect.
    public sealed record Account(ulong Id, string Username, string? Email, bool EmailVerified);

    public static async Task<Account> ExchangeAsync(HttpClient http, ulong clientId, string clientSecret, string redirectUri, string code, CancellationToken cancel = default)
    {
        using var tokenResponse = await http.PostAsync("https://discord.com/api/v10/oauth2/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = clientId.ToString(),
            ["client_secret"] = clientSecret,
        }), cancel);
        if (!tokenResponse.IsSuccessStatusCode)
            throw new DiscordLoginException($"Discord refused the sign-in code ({(int)tokenResponse.StatusCode}): {await tokenResponse.Content.ReadAsStringAsync(cancel)}");
        using var token = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(cancel));
        var accessToken = token.RootElement.GetProperty("access_token").GetString();

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://discord.com/api/v10/users/@me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var meResponse = await http.SendAsync(request, cancel);
        if (!meResponse.IsSuccessStatusCode)
            throw new DiscordLoginException($"Discord wouldn't say who signed in ({(int)meResponse.StatusCode}).");
        using var me = JsonDocument.Parse(await meResponse.Content.ReadAsStringAsync(cancel));
        var root = me.RootElement;
        return new Account(
            ulong.Parse(root.GetProperty("id").GetString()!),
            root.TryGetProperty("username", out var name) ? name.GetString() ?? "" : "",
            root.TryGetProperty("email", out var email) && email.ValueKind == JsonValueKind.String ? email.GetString() : null,
            root.TryGetProperty("verified", out var verified) && verified.ValueKind == JsonValueKind.True);
    }
}

public sealed class DiscordLoginException(string message) : Exception(message);

// What the verify page shows.
public sealed record LoginPage(bool Success, string Title, string Message);

// The verify page's work, once Discord sends someone back: check the link is
// theirs, read their account's email, record it in the server's member
// directory and give them the verified role. It runs in the verify service
// (Cloud Run), which talks to Discord with the bot's token over plain web
// calls - the bot itself stays connected on its VM.
public sealed class DiscordVerification(MemberDirectoryStore directories, IHttpClientFactory http, ILogger<DiscordVerification> logger)
{
    public async Task<LoginPage> CompleteAsync(IDiscordClient discord, string botName, IConfiguration botSettings,
        string? code, string? state, string? error, CancellationToken cancel = default)
    {
        if (MembersFeature.LoginSettings(botSettings) is not { } login)
            return new(false, "Not set up", "Verifying with Discord isn't switched on for this server.");
        if (error is not null)
            return new(false, "Not verified", error == "access_denied"
                ? "You chose not to share your email, so nothing changed. Run /introduce again if you change your mind."
                : $"Discord said: {error}. Try the button again.");
        var now = DateTimeOffset.UtcNow;
        if (DiscordLogin.ReadState(login.Secret, botName, state, now) is not { } who || code is null)
            return new(false, "Link expired", "That link has expired or isn't valid. Run /introduce in the server again for a fresh one.");

        DiscordLogin.Account account;
        try
        {
            var clientId = (await discord.GetApplicationInfoAsync()).Id;
            account = await DiscordLogin.ExchangeAsync(http.CreateClient(), clientId, login.Secret,
                DiscordLogin.RedirectUri(login.PublicUrl, botName), code, cancel);
        }
        catch (Exception ex) when (ex is DiscordLoginException or HttpRequestException or JsonException or KeyNotFoundException)
        {
            logger.LogWarning(ex, "Bot {Bot}: Discord sign-in failed", botName);
            return new(false, "Didn't work", "Discord didn't accept that sign-in. Go back to Discord and press Verify with Discord again.");
        }
        if (account.Id != who.UserId)
            return new(false, "Wrong account",
                $"You signed in to Discord as {account.Username}, but /introduce was used from a different account. Sign in with that account and try again.");
        if (account.Email is null || !account.EmailVerified)
            return new(false, "Email not verified by Discord",
                "Your Discord account's email hasn't been verified with Discord yet. Verify it in Discord (User Settings > My Account), then press Verify with Discord again.");
        var address = MemberDirectory.CleanEmail(account.Email).Email ?? account.Email.Trim().ToLowerInvariant();

        var guild = await discord.GetGuildAsync(who.GuildId);
        if (guild is null)
            return new(false, "Not verified", "The bot isn't in that server any more.");
        await directories.UseAsync(who.GuildId.ToString(), d => (d.VerifyFromDiscord(who.UserId, account.Username, address, now.UtcDateTime), true));
        var member = await guild.GetUserAsync(who.UserId);
        var roleNote = member is null ? null
            : await MembersFeature.GrantVerifiedRoleAsync(guild, member, MembersFeature.ReadSettings(botSettings).VerifiedRoleId, logger, botName);
        var message = $"{address} is verified for {guild.Name}." + (roleNote is null ? "" : " " + roleNote.Replace("*", "")) +
            " You can close this tab and go back to Discord.";
        return new(true, "You're verified", message);
    }
}
