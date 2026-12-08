using System.Text.Json;

namespace ChurchDiscordBot.DiceMasters;

// The Dice Masters cards /card and /team look up: a snapshot in
// Data/DiceMastersCards.json, exported from Dice Kingdom's catalog on
// 2026-12-08. The cards don't change; the source of truth for them is the
// community's Google Sheet of card stats, so a refresh would come from there.
public sealed record DiceMastersCard(string Id, string Name, string Subtitle, string Type, int Cost, string Text);

public static class DiceMastersCards
{
    // By id (e.g. "MSW018"), ignoring case.
    public static IReadOnlyDictionary<string, DiceMastersCard> Load()
    {
        using var stream = typeof(DiceMastersCards).Assembly.GetManifestResourceStream("DiceMastersCards.json")
            ?? throw new InvalidOperationException("DiceMastersCards.json isn't embedded.");
        var cards = JsonSerializer.Deserialize<List<DiceMastersCard>>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
        return cards.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
    }
}
