using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChurchDiscordBot.Bots;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ChurchDiscordBot.DiceMasters;

// One printed Dice Masters card, as the community's Google Sheet of card
// stats has it - the source of truth for the cards.
public sealed record DiceMastersCard(
    string Id,              // the sheet's id: "IG058", or number-first for some promos ("1AvXop")
    string Set,             // the sheet tab it's on: "IG", "PROMO", ...
    string Name,
    string Subtitle,
    int? Cost,
    string Energy,          // "Bolt", "Bolt/Fist", "None", ...
    string Rarity,          // "Common", "Uncommon", "Rare", "Super-Rare", "Promo", "Chase"
    string Affiliation,     // "Guardians of the Galaxy", or "None"
    string Ability,
    string StatLine,        // "155 275 387": per level, fielding cost / attack / defense
    string? ImageUrl)
{
    // The card's code in Team Builder links (rollinthunder.xyz and the
    // older tools): number first, then the set in lower case - "IG058" is
    // "58ig". Number-first promo ids just go lower case ("1AvXop" -> "1avxop").
    public string TeamBuilderCode
    {
        get
        {
            var m = Regex.Match(Id, @"^([A-Za-z]+)0*(\d+)$");
            return m.Success ? m.Groups[2].Value + m.Groups[1].Value.ToLowerInvariant() : Id.ToLowerInvariant();
        }
    }

    // "Super" and "Super-Rare" are the same rarity on the sheet.
    public string RarityName => Rarity.Equals("Super", StringComparison.OrdinalIgnoreCase) ? "Super-Rare" : Rarity;

    // The three levels' "fielding cost / attack / defense", or none for an
    // action die (its stat line is burst marks: "- * **"). Each level is its
    // digits run together - "155" - with a 10 written out: "3108" is field
    // 3, attack 10, defense 8. Stray marks around them (* bursts, a ".") are
    // ignored.
    public IReadOnlyList<(int Fielding, int Attack, int Defense)> Levels =>
        StatLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim('*', '.'))
            .Select(ParseLevel)
            .OfType<(int, int, int)>()
            .ToList();

    private static (int, int, int)? ParseLevel(string digits)
    {
        if (digits.Length < 3 || !digits.All(char.IsDigit)) return null;
        var fielding = digits[0] - '0';
        var rest = digits[1..];
        // Split the rest into attack and defense, neither with a leading zero
        // and neither over 20 (the shortest attack first: "110" is 1 and 10).
        for (var cut = 1; cut < rest.Length; cut++)
        {
            string a = rest[..cut], d = rest[cut..];
            if ((a.Length > 1 && a[0] == '0') || (d.Length > 1 && d[0] == '0')) continue;
            if (int.Parse(a) <= 20 && int.Parse(d) <= 20) return (fielding, int.Parse(a), int.Parse(d));
        }
        return null;
    }
}

// All the cards, read from the Google Sheet when the bot starts - one tab per
// set, listed on its SetInfo tab. The last copy read is kept in the bucket, so
// the cards are there even if the sheet can't be reached at a start.
public sealed class DiceMastersCatalog(IHttpClientFactory http, IBotDataStore store, ILogger<DiceMastersCatalog> logger)
{
    public const string SheetId = "19_XaXj37QQSoCvyVdiUFBml4cnUqk3H5YtrO_Di871A";
    public const string SavedCopy = "dicemasters/cards.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private volatile IReadOnlyDictionary<string, DiceMastersCard> _cards = new Dictionary<string, DiceMastersCard>();
    private volatile IReadOnlyDictionary<string, DiceMastersCard> _byCode = new Dictionary<string, DiceMastersCard>();
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // By id, ignoring case. Empty until the first load finishes.
    public IReadOnlyDictionary<string, DiceMastersCard> Cards => _cards;
    public bool Loaded => _loaded.Task.IsCompleted;

    // A card by its id ("IG058") or its Team Builder code ("58ig").
    public DiceMastersCard? Find(string idOrCode)
    {
        var key = idOrCode.Trim();
        return _cards.TryGetValue(key, out var card) || _byCode.TryGetValue(key, out card)
            || _cards.TryGetValue(TeamLinkCodec.ToOurId(key), out card) ? card : null;
    }

    // Waits (a little) for the cards, for a command that arrives at startup.
    public async Task<bool> WaitAsync(TimeSpan most)
    {
        await Task.WhenAny(_loaded.Task, Task.Delay(most));
        return Loaded;
    }

    public void Use(IEnumerable<DiceMastersCard> cards)
    {
        var byId = new Dictionary<string, DiceMastersCard>(StringComparer.OrdinalIgnoreCase);
        var byCode = new Dictionary<string, DiceMastersCard>(StringComparer.OrdinalIgnoreCase);
        // A few promos are numbered like a set card ("134CW" beside "CW134"),
        // so share its Team Builder code; a link means the set card.
        foreach (var card in cards.OrderBy(c => c.Set == "PROMO"))
        {
            byId.TryAdd(card.Id, card);
            byCode.TryAdd(card.TeamBuilderCode, card);
        }
        _byCode = byCode;
        _cards = byId;
        _loaded.TrySetResult();
    }

    public async Task LoadAsync(CancellationToken cancel)
    {
        try
        {
            var cards = await ReadSheetAsync(http.CreateClient(), cancel);
            Use(cards);
            logger.LogInformation("Dice Masters: {Cards} cards from the Google Sheet", _cards.Count);
            try
            {
                var saved = await store.ReadAsync(SavedCopy, cancel);
                await store.TryWriteAsync(SavedCopy, JsonSerializer.SerializeToUtf8Bytes(cards, Json), saved.Version, cancel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Dice Masters: couldn't save a copy of the cards");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Dice Masters: couldn't read the Google Sheet - using the last saved copy");
            var (data, _) = await store.ReadAsync(SavedCopy, cancel);
            var cards = data is null ? [] : JsonSerializer.Deserialize<List<DiceMastersCard>>(data, Json) ?? [];
            Use(cards);
            logger.LogInformation("Dice Masters: {Cards} cards from the saved copy", _cards.Count);
        }
    }

    private static string TabUrl(string tab) =>
        $"https://docs.google.com/spreadsheets/d/{SheetId}/gviz/tq?tqx=out:csv&sheet={Uri.EscapeDataString(tab)}";

    public static async Task<List<DiceMastersCard>> ReadSheetAsync(HttpClient http, CancellationToken cancel)
    {
        var sets = Csv.Parse(await http.GetStringAsync(TabUrl("SetInfo"), cancel))
            .Select(row => row.FirstOrDefault()?.Trim() ?? "")
            .Where(code => code.Length > 0)
            .ToList();
        if (sets.Count == 0) throw new InvalidDataException("The SetInfo tab lists no sets.");
        var cards = new List<DiceMastersCard>();
        foreach (var set in sets)
            cards.AddRange(ParseSet(set, await http.GetStringAsync(TabUrl(set), cancel)));
        if (cards.Count == 0) throw new InvalidDataException("No cards on the sheet's set tabs.");
        return cards;
    }

    // One set tab. Columns: id, Card Name, Sub Title, Cost, Energy, Rarity
    // (or "Stripe"), Affinity, Ability, stat line, image, ...
    public static IEnumerable<DiceMastersCard> ParseSet(string set, string csv)
    {
        foreach (var row in Csv.Parse(csv).Skip(1))
        {
            string Col(int i) => i < row.Count ? Tidy(row[i]) : "";
            var id = Col(0);
            if (id.Length == 0 || Col(1).Length == 0) continue;
            var image = Col(9);
            yield return new DiceMastersCard(
                id, set, Col(1), Col(2),
                int.TryParse(Col(3), out var cost) ? cost : null,
                Col(4) is { Length: > 0 } energy ? energy : "None",
                Col(5),
                Col(6) is { Length: > 0 } affiliation ? affiliation : "None",
                // Line breaks in the ability text are kept; other runs of space aren't.
                string.Join("\n", (row.Count > 7 ? row[7] : "").Replace("\\'", "'")
                    .Split('\n').Select(line => Regex.Replace(line, @"\s+", " ").Trim()).Where(line => line.Length > 0)),
                Col(8),
                image.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? image : null);
        }
    }

    // Spaces tidied, and the backslash-escaped apostrophes a few rows have undone.
    private static string Tidy(string text) => Regex.Replace(text.Replace("\\'", "'"), @"\s+", " ").Trim();
}

// Loads the cards when the bot starts.
public sealed class DiceMastersCatalogLoader(DiceMastersCatalog catalog) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => catalog.LoadAsync(stoppingToken);
}

// A plain CSV reader: quoted fields, doubled quotes, line breaks inside quotes.
public static class Csv
{
    public static List<List<string>> Parse(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                rows.Add(row); row = [];
            }
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
        return rows;
    }
}
