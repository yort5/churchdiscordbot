using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Discord;
using Microsoft.Extensions.Configuration;

namespace ChurchDiscordBot.Bots.Features;

// What every photo scan shares (board games, Dice Masters cards): getting
// the photos from Discord, and asking Claude about them.

public sealed record PhotoImage(byte[] Data, string MediaType);

// A scan that failed for a reason worth telling the person.
public sealed class PhotoScanException(string message) : Exception(message);

public static class Photos
{
    // What Claude sees at most: its high-resolution limit on the long edge,
    // and 5 MB a photo. A message can carry up to 10 photos; 4 is plenty.
    public const int MaxEdge = 2576;
    public const int MaxBytes = 5 * 1024 * 1024;
    public const int MaxPhotos = 4;
    private static readonly string[] Types = ["image/jpeg", "image/png", "image/gif", "image/webp"];

    public static bool IsPhoto(IAttachment a) =>
        a.ContentType is { } type ? type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) : a.Width is not null;

    // The photo, shrunk by Discord's media proxy when it's bigger than Claude
    // can use (phone photos usually are), so it also fits the 5 MB limit.
    public static async Task<PhotoImage> DownloadAsync(HttpClient http, IAttachment photo, CancellationToken cancel = default)
    {
        var url = photo.Url;
        if (photo is { Width: int w, Height: int h } && Math.Max(w, h) > MaxEdge && !string.IsNullOrEmpty(photo.ProxyUrl))
        {
            var scale = (double)MaxEdge / Math.Max(w, h);
            url = $"{photo.ProxyUrl}{(photo.ProxyUrl.Contains('?') ? '&' : '?')}width={(int)(w * scale)}&height={(int)(h * scale)}";
        }
        using var response = await http.GetAsync(url, cancel);
        response.EnsureSuccessStatusCode();
        var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? photo.ContentType ?? "";
        if (!Types.Contains(type))
            throw new PhotoScanException($"{photo.Filename} isn't a photo type Claude can read (JPEG, PNG, GIF or WebP).");
        var data = await response.Content.ReadAsByteArrayAsync(cancel);
        if (data.Length > MaxBytes)
            throw new PhotoScanException($"{photo.Filename} is too big to send (5 MB at most) - try a smaller photo.");
        return new PhotoImage(data, type);
    }
}

// Photos plus instructions to Claude, answered as JSON matching a schema.
//
//   "Claude": { "Model": "claude-opus-5-5" }
//
// The API key is never committed: ANTHROPIC_API_KEY (or Claude__ApiKey) on
// the server. Without one, Configured is false and scans say so.
public sealed class ClaudeVision(IConfiguration configuration)
{
    public const string DefaultModel = "claude-opus-5-5";

    private readonly Lazy<AnthropicClient> _client = new(() =>
        configuration["Claude:ApiKey"] is { Length: > 0 } key ? new AnthropicClient { ApiKey = key } : new AnthropicClient());

    public bool Configured =>
        !string.IsNullOrWhiteSpace(configuration["Claude:ApiKey"]) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"));

    private string Model => configuration["Claude:Model"] is { Length: > 0 } model ? model : DefaultModel;

    public async Task<string> AskJsonAsync(IReadOnlyList<PhotoImage> photos, string instructions,
        Dictionary<string, JsonElement> schema, CancellationToken cancel = default)
    {
        var content = new List<BetaContentBlockParam>();
        foreach (var photo in photos)
            content.Add(new BetaImageBlockParam
            {
                Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(photo.Data), MediaType = photo.MediaType },
            });
        content.Add(new BetaTextBlockParam { Text = instructions });

        var response = await _client.Value.Beta.Messages.Create(new MessageCreateParams
        {
            Model = Model,
            MaxTokens = 8000,
            // Should a request ever be declined, Anthropic retries it on a
            // model chosen for the reason, in the same call.
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            OutputConfig = new BetaOutputConfig { Format = new BetaJsonOutputFormat { Schema = schema } },
            Messages = [new BetaUserMessageParam { Content = content }],
        }, cancel);

        if (response.StopReason == "refusal")
            throw new PhotoScanException("Claude declined to look at that photo.");
        if (response.StopReason == "max_tokens")
            throw new PhotoScanException("That photo had more in it than one answer could hold - try a closer photo of part of it.");
        return string.Concat(response.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
    }
}
