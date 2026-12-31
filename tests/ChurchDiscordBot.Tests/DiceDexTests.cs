using System.Net;
using System.Text;
using System.Text.Json;
using ChurchDiscordBot.DiceMasters;
using Discord;

namespace ChurchDiscordBot.Tests;

// DiceDex messages (the "dicedex" feature): talking to DiceDex's bot API, and what a message looks like. The JSON below is what DiceDex
// actually sends (server/src/routes/bot.js).
public class DiceDexTests
{
    private const string ClaimJson = """
        {"claim":"826b1a3802d04a702cb0f8b9618467d6","messages":[
          {"id":1,"discord_user_id":"100000000000000002","type":"trade_new","title":"DiceDex: trade update",
           "message":"alex wants to trade with you","url":"https://dicedex.com/trade/1","created_at":"2026-12-31T16:08:31.000Z"},
          {"id":2,"discord_user_id":"100000000000000002","type":"friend_request","title":"DiceDex: friend request",
           "message":"alex sent you a friend request","url":"https://dicedex.com/members","created_at":"2026-12-31T16:08:31.000Z"}]}
        """;

    // DiceDex, answering from a list of canned replies and keeping what it was sent.
    private sealed class FakeDiceDex(params HttpResponseMessage[] replies) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> replies = new(replies);
        public List<(HttpMethod Method, string Path, string? Auth, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString(), body));
            return replies.Count > 0 ? replies.Dequeue() : new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Claim_Sends_The_Key_And_Reads_DiceDex_Messages()
    {
        var dicedex = new FakeDiceDex(Json(ClaimJson));
        var client = new DiceDexClient(new HttpClient(dicedex), "https://dicedex.com/", "test-key-0123456789abcdef");

        var claimed = await client.ClaimAsync(default);

        var (method, path, auth, body) = Assert.Single(dicedex.Requests);
        Assert.Equal((HttpMethod.Post, "/api/bot/outbox/claim", "Bearer test-key-0123456789abcdef"), (method, path, auth));
        Assert.Equal("""{"limit":25}""", body);
        Assert.Equal("826b1a3802d04a702cb0f8b9618467d6", claimed.Claim);
        Assert.Equal(2, claimed.Messages.Count);
        var first = claimed.Messages[0];
        Assert.Equal((1L, "100000000000000002", "trade_new", "DiceDex: trade update", "alex wants to trade with you", "https://dicedex.com/trade/1"),
            (first.Id, first.DiscordUserId, first.Type, first.Title, first.Message, first.Url));
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 16, 8, 31, TimeSpan.Zero), first.CreatedAt);
    }

    [Fact]
    public async Task Results_Go_Back_With_The_Claim()
    {
        var dicedex = new FakeDiceDex();
        var client = new DiceDexClient(new HttpClient(dicedex), "https://dev.dicedex.com", "test-key-0123456789abcdef");

        await client.ReportAsync(7, "abc", DiceDexResult.Sent, default);
        await client.ReportAsync(8, "abc", DiceDexResult.Failed("Cannot send messages to this user", 50007, permanent: true), default);

        Assert.Equal("/api/bot/outbox/7/result", dicedex.Requests[0].Path);
        Assert.Equal("""{"claim":"abc","ok":true,"permanent":false}""", dicedex.Requests[0].Body);
        using var failed = JsonDocument.Parse(dicedex.Requests[1].Body!);
        Assert.False(failed.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(50007, failed.RootElement.GetProperty("code").GetInt32());
        Assert.True(failed.RootElement.GetProperty("permanent").GetBoolean());
    }

    [Fact]
    public async Task A_Claim_That_Ran_Out_Is_Not_An_Error()
    {
        var client = new DiceDexClient(new HttpClient(new FakeDiceDex(Json("""{"error":"..."}""", HttpStatusCode.Conflict))),
            "https://dicedex.com", "test-key-0123456789abcdef");
        await client.ReportAsync(7, "old", DiceDexResult.Sent, default); // no exception
    }

    [Fact]
    public async Task A_Wrong_Key_Throws()
    {
        var client = new DiceDexClient(new HttpClient(new FakeDiceDex(Json("""{"error":"Wrong or missing bot key."}""", HttpStatusCode.Unauthorized))),
            "https://dicedex.com", "wrong-key-0123456789abcdef");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PingAsync(default));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, 50007, true)]   // Cannot send messages to this user
    [InlineData(HttpStatusCode.NotFound, 10013, true)]    // Unknown user
    [InlineData(HttpStatusCode.InternalServerError, null, false)]
    [InlineData(HttpStatusCode.BadGateway, null, false)]
    public void Only_Undeliverable_Messages_Are_Given_Up_On(HttpStatusCode status, int? code, bool permanent) =>
        Assert.Equal(permanent, DiceDexFeature.IsPermanent(status, code));

    [Fact]
    public void A_Message_Is_DiceDexs_Words_And_A_Button_To_Open_It()
    {
        var message = new DiceDexMessage(1, "100000000000000002", "trade_new", "DiceDex: trade update", "alex wants to trade with you",
            "https://dicedex.com/trade/1", new DateTimeOffset(2026, 12, 31, 16, 8, 31, TimeSpan.Zero));

        var (embed, components) = DiceDexFeature.Build(message);

        Assert.Equal("DiceDex: trade update", embed.Title);
        Assert.Equal("alex wants to trade with you", embed.Description);
        var button = Assert.IsType<ButtonComponent>(Assert.Single(Assert.IsType<ActionRowComponent>(Assert.Single(components.Components)).Components));
        Assert.Equal(("Open on DiceDex", ButtonStyle.Link, "https://dicedex.com/trade/1"), (button.Label, button.Style, button.Url));
    }

    [Fact]
    public void A_Message_Without_A_Safe_Link_Has_No_Button()
    {
        var message = new DiceDexMessage(1, "1", "trade_new", "DiceDex: trade update", "text", "javascript:alert(1)", null);
        Assert.Empty(DiceDexFeature.Build(message).Components.Components);
    }
}
