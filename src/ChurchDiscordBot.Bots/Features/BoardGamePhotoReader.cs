using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace ChurchDiscordBot.Bots.Features;

// Reads the board games in a photo - a shelf, a stack, a table - by asking
// Claude (2026-12-07, user: "a user could take a picture of their board
// game stack and Claude could figure out which board games they were").
// Used by /games scan and the "Find board games" message menu.
//
// Claude is asked through ClaudeVision (PhotoTools.cs), which holds the key
// and model settings.
public interface IBoardGamePhotoReader
{
    bool Configured { get; }
    Task<PhotoScan> ReadAsync(IReadOnlyList<PhotoImage> photos, CancellationToken cancel = default);
}

// Confidence: "high" (the title is clearly legible), "medium" or "low".
public sealed record SpottedGame(string Title, string Confidence, string Where)
{
    public bool Sure => string.Equals(Confidence, "high", StringComparison.OrdinalIgnoreCase);
}

public sealed record PhotoScan(IReadOnlyList<SpottedGame> Games, IReadOnlyList<string> Unreadable, string? Note)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // The JSON the model answers with (its schema is Schema below). Titles
    // are tidied, and a game named twice is kept once.
    public static PhotoScan Parse(string json)
    {
        var raw = JsonSerializer.Deserialize<Raw>(json, Json) ?? new Raw();
        var games = (raw.Games ?? [])
            .Where(g => !string.IsNullOrWhiteSpace(g.Title))
            .Select(g => new SpottedGame(g.Title!.Trim(), (g.Confidence ?? "low").Trim().ToLowerInvariant(), g.Where?.Trim() ?? ""))
            .DistinctBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var unreadable = (raw.Unreadable ?? []).Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).ToList();
        return new PhotoScan(games, unreadable, string.IsNullOrWhiteSpace(raw.Note) ? null : raw.Note.Trim());
    }

    private sealed class Raw
    {
        public List<RawGame>? Games { get; set; }
        public List<string>? Unreadable { get; set; }
        public string? Note { get; set; }
    }

    private sealed class RawGame
    {
        public string? Title { get; set; }
        public string? Confidence { get; set; }
        public string? Where { get; set; }
    }

    public static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            games = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        title = new { type = "string" },
                        confidence = new { type = "string", @enum = new[] { "high", "medium", "low" } },
                        where = new { type = "string" },
                    },
                    required = new[] { "title", "confidence", "where" },
                    additionalProperties = false,
                },
            },
            unreadable = new { type = "array", items = new { type = "string" } },
            note = new { type = "string" },
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "games", "unreadable", "note" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };
}

public sealed class ClaudeBoardGamePhotoReader(ClaudeVision vision) : IBoardGamePhotoReader
{
    private const string Instructions = """
        These are photos of board games - a shelf, a stack, a table, a game night.
        List every board game (card games and expansions count) whose box you can see.

        - title: the game's published name as you'd look it up, e.g. "Ticket to Ride: Europe".
          Include the edition or expansion name when the box shows one. Name a game once,
          even if it's in the photo more than once.
        - confidence: "high" when you can read the title on the box; "medium" when you can
          partly read it or recognise the box art; "low" when it's a guess.
        - where: a few words to find it in the photo, e.g. "third from the top" or "left shelf, red spine".
        - unreadable: a short description of each box you can see but can't identify,
          e.g. "blue spine near the bottom".
        - note: anything the person should know (the photo is blurry, too dark, cut off),
          or an empty string.

        If there are no board games in the photos, return empty lists and say so in the note.
        """;

    public bool Configured => vision.Configured;

    public async Task<PhotoScan> ReadAsync(IReadOnlyList<PhotoImage> photos, CancellationToken cancel = default)
    {
        var text = await vision.AskJsonAsync(photos, Instructions, PhotoScan.Schema, cancel);
        try
        {
            return PhotoScan.Parse(text);
        }
        catch (JsonException)
        {
            throw new PhotoScanException("Claude's answer couldn't be read - try again.");
        }
    }
}
