using System.Text.Json;
using System.Text.RegularExpressions;
using ChurchDiscordBot.Bots.Features;

namespace ChurchDiscordBot.DiceMasters;

// Reading the Dice Masters cards in a photo (2026-12-13, user: "parse an
// image of a card and return the card's identifier, similar to the board
// game functionality"). Claude reads what's printed on each card; the cards
// themselves are then found on the sheet here, in code - a name copied off a
// card can be matched, an id remembered by a model could be wrong.

// One card as read off the photo.
public sealed record SeenCard(string Name, string Subtitle, string Cost, string SetCode, string Number, int Dice, string Where);

public sealed record CardPhotoReading(IReadOnlyList<SeenCard> Cards, IReadOnlyList<string> Unreadable, string? Note)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static CardPhotoReading Parse(string json)
    {
        var raw = JsonSerializer.Deserialize<Raw>(json, Json) ?? new Raw();
        var cards = (raw.Cards ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .Select(c => new SeenCard(c.Name!.Trim(), c.Subtitle?.Trim() ?? "", c.Cost?.Trim() ?? "",
                c.Set_code?.Trim() ?? "", c.Number?.Trim() ?? "", Math.Max(0, c.Dice ?? 0), c.Where?.Trim() ?? ""))
            .ToList();
        var unreadable = (raw.Unreadable ?? []).Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).ToList();
        return new CardPhotoReading(cards, unreadable, string.IsNullOrWhiteSpace(raw.Note) ? null : raw.Note.Trim());
    }

    private sealed class Raw
    {
        public List<RawCard>? Cards { get; set; }
        public List<string>? Unreadable { get; set; }
        public string? Note { get; set; }
    }

    private sealed class RawCard
    {
        public string? Name { get; set; }
        public string? Subtitle { get; set; }
        public string? Cost { get; set; }
        public string? Set_code { get; set; }
        public string? Number { get; set; }
        public int? Dice { get; set; }
        public string? Where { get; set; }
    }

    public static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            cards = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        name = new { type = "string" },
                        subtitle = new { type = "string" },
                        cost = new { type = "string" },
                        set_code = new { type = "string" },
                        number = new { type = "string" },
                        dice = new { type = "integer" },
                        where = new { type = "string" },
                    },
                    required = new[] { "name", "subtitle", "cost", "set_code", "number", "dice", "where" },
                    additionalProperties = false,
                },
            },
            unreadable = new { type = "array", items = new { type = "string" } },
            note = new { type = "string" },
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "cards", "unreadable", "note" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };
}

public interface ICardPhotoReader
{
    bool Configured { get; }
    Task<CardPhotoReading> ReadAsync(IReadOnlyList<PhotoImage> photos, CancellationToken cancel = default);
}

public sealed class ClaudeCardPhotoReader(ClaudeVision vision) : ICardPhotoReader
{
    private const string Instructions = """
        These are photos of Dice Masters cards (the collectible dice game by WizKids) - one
        card, a binder page, or a team laid out on a table, maybe with dice on or beside them.
        For every card you can see, copy what's printed on it:

        - name: the big name at the top, e.g. "Angela" or "Rolling Thunder".
        - subtitle: the line under the name, e.g. "Odinsdottir" ("Basic Action Card" on basic actions).
        - cost: the purchase cost in the top corner, as printed ("4"), or "" if you can't read it.
        - set_code: the set's letters if printed near the card number at the bottom (e.g. "IG",
          "AvX", "XMF"), or "".
        - number: the card's collector number at the bottom, digits only ("58"), or "".
        - dice: how many dice sit on or right next to this card, or 0 if none.
        - where: a few words to find it in the photo, e.g. "top row, second from left".

        Copy the words as printed - don't correct or guess names. List each card once even if
        it's there twice; a card you can't read well enough goes in unreadable instead.
        - unreadable: a short description of each card you can see but can't read, e.g.
          "blue card, bottom right".
        - note: anything the person should know (blurry, glare, cut off), or "".
        If there are no Dice Masters cards in the photos, return empty lists and say so in the note.
        """;

    public bool Configured => vision.Configured;

    public async Task<CardPhotoReading> ReadAsync(IReadOnlyList<PhotoImage> photos, CancellationToken cancel = default)
    {
        var text = await vision.AskJsonAsync(photos, Instructions, CardPhotoReading.Schema, cancel);
        try
        {
            return CardPhotoReading.Parse(text);
        }
        catch (JsonException)
        {
            throw new PhotoScanException("Claude's answer couldn't be read - try again.");
        }
    }
}

// A card read off the photo, and the sheet card it is - or the candidates
// when it could be several printings, or nothing when no card is close.
// Promos: the same card's promo printings (PROMO tab, e.g. "143FUS" for
// "FUS143") - alt art or foil, which a photo can't be trusted to tell, so
// the person is asked.
public sealed record CardMatch(SeenCard Seen, DiceMastersCard? Card, bool Sure, IReadOnlyList<DiceMastersCard> Others)
{
    public IReadOnlyList<DiceMastersCard> Promos { get; init; } = [];
}

public static class CardMatcher
{
    public static CardMatch Match(SeenCard seen, IReadOnlyDictionary<string, DiceMastersCard> cards)
    {
        var name = Key(seen.Name);
        var subtitle = Key(seen.Subtitle);

        // The printed set and number, when they agree with the name, settle it.
        if (seen.SetCode.Length > 0 && int.TryParse(seen.Number, out var number)
            && cards.TryGetValue($"{seen.SetCode}{number:D3}", out var printed)
            && Similarity(Key(printed.Name), name) >= 0.8)
            return new(seen, printed, true, []) { Promos = PromosOf(printed, cards.Values) };

        // Otherwise by name: exact, else the closest names.
        var pool = cards.Values.Where(c => Key(c.Name) == name).ToList();
        if (pool.Count == 0)
        {
            var scored = cards.Values.Select(c => (c, score: Similarity(Key(c.Name), name))).Where(x => x.score >= 0.8).ToList();
            if (scored.Count == 0) return new(seen, null, false, []);
            var best = scored.Max(x => x.score);
            pool = scored.Where(x => x.score == best).Select(x => x.c).ToList();
        }
        var exactName = Key(pool[0].Name) == name;

        // Then the subtitle - exactly, else the closest.
        if (subtitle.Length > 0)
        {
            var same = pool.Where(c => Key(c.Subtitle) == subtitle).ToList();
            if (same.Count > 0) pool = same;
            else
            {
                var best = pool.Max(c => Similarity(Key(c.Subtitle), subtitle));
                if (best >= 0.6) pool = pool.Where(c => Similarity(Key(c.Subtitle), subtitle) == best).ToList();
                else exactName = false; // the name fits but the subtitle doesn't: say so
            }
        }

        // Several printings left: the cost, then the printed set, narrow it.
        if (pool.Count > 1 && int.TryParse(seen.Cost, out var cost) && pool.Any(c => c.Cost == cost))
            pool = pool.Where(c => c.Cost == cost).ToList();
        if (pool.Count > 1 && seen.SetCode.Length > 0 && pool.Any(c => c.Set.Equals(seen.SetCode, StringComparison.OrdinalIgnoreCase)))
            pool = pool.Where(c => c.Set.Equals(seen.SetCode, StringComparison.OrdinalIgnoreCase)).ToList();

        // A promo printing is the less likely card when a set printing fits as
        // well; it's offered separately as a promo version, not as a doubt.
        var ordered = pool.OrderBy(c => c.Set == "PROMO").ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
        var chosen = ordered[0];
        var promos = PromosOf(chosen, cards.Values);
        var others = ordered.Skip(1).Where(c => !promos.Contains(c)).ToList();
        return new(seen, chosen, exactName && others.Count == 0, others.Take(4).ToList()) { Promos = promos };
    }

    // The same card's promo printings, for a card from a set.
    public static IReadOnlyList<DiceMastersCard> PromosOf(DiceMastersCard card, IEnumerable<DiceMastersCard> cards) =>
        card.Set == "PROMO" ? [] :
        cards.Where(c => c.Set == "PROMO" && Key(c.Name) == Key(card.Name) && Key(c.Subtitle) == Key(card.Subtitle))
            .OrderBy(c => c.Id, StringComparer.Ordinal).ToList();

    // Lower case letters and digits only: "Rolling Thunder!" -> "rollingthunder".
    public static string Key(string text) => Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9]", "");

    // 1 for the same, 0 for nothing alike (edit distance over the longer length).
    public static double Similarity(string a, string b)
    {
        if (a == b) return 1;
        if (a.Length == 0 || b.Length == 0) return 0;
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = current;
        }
        return 1 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }
}
