using ChurchDiscordBot.Bots;
using ChurchDiscordBot.DiceMasters;
using Discord;
using Microsoft.Extensions.Logging.Abstractions;

namespace ChurchDiscordBot.Tests;

// The Dice Masters bot (2026-12-13): cards from the Google Sheet, cards read
// off a photo matched to it, and the three ways a scan can be had. The rows
// below are real sheet rows (trimmed), including cards printed more than once.
public class DiceMastersTests
{
    private const string Header = "\"\",\"Card Name\",\"Sub Title\",\"Cost\",\"Energy\",\"Rarity\",\"Affinity\",\"Ability\",\"stat line\",\"image\",\"dice image\",\"Nick\"\n";

    private static readonly Dictionary<string, string> Tabs = new()
    {
        ["SetInfo"] = "\"AOU\",\"Age of Ultron\"\n\"CW\",\"Civil War\"\n\"FUS\",\"Faerun Under Siege\"\n\"IG\",\"Infinity Gauntlet\"\n\"PROMO\",\"Promos\"\n",
        ["AOU"] = Header +
            "\"AOU075\",\"Baron Zemo\",\"Master of Evil\",\"4\",\"Mask\",\"Rare\",\"Villains\",\"Zemo text.\",\"133 244 255\",\"http://x/AOU/75large.jpg\",\"\",\"\"\n" +
            "\"AOU068\",\"Thanos\",\"Courting Death\",\"7\",\"Fist\",\"Super\",\"None\",\"Thanos text.\",\"166 287 399\",\"\",\"\",\"\"\n",
        ["CW"] = Header +
            "\"CW074\",\"Baron Zemo\",\"Master of Evil\",\"3\",\"Mask\",\"Common\",\"None\",\"Other Zemo.\",\"122 233 244\",\"\",\"\",\"\"\n",
        ["IG"] = Header +
            "\"IG058\",\"Angela\",\"Odinsdottir\",\"4\",\"Bolt\",\"Uncommon\",\"Guardians of the Galaxy\",\"While Angela is active, ignore your opponents \"\"When fielded\"\" abilities.\",\"023 143 144\",\"http://www.dicecoalition.com/cardservice/Cards/IG/58large.jpg\",\"\",\"\"\n" +
            "\"IG049\",\"Thanos\",\"Courting Death\",\"7\",\"Fist\",\"Rare\",\"None\",\"Thanos again.\",\"166 287 399\",\"\",\"\",\"\"\n" +
            "\"IG010\",\"Poker Night\",\"Basic Action Card\",\"3\",\"None\",\"Common\",\"None\",\"Gain 1 life.\nYou and your opponent each roll a die, can\\'t you?\",\"- * **\",\"\",\"\",\"\"\n" +
            "\"\",\"\",\"\",\"\",\"\",\"\",\"\",\"\",\"\",\"\",\"\",\"\"\n",
        ["FUS"] = Header +
            "\"FUS143\",\"Belaphoss\",\"Lord of the Pit\",\"7\",\"Fist\",\"Super\",\"None\",\"Belaphoss text.\",\"155 266 377\",\"\",\"\",\"\"\n",
        ["PROMO"] = Header +
            "\"143FUS\",\"Belaphoss\",\"Lord of the Pit\",\"7\",\"Fist\",\"Promo\",\"None\",\"Belaphoss text.\",\"155 266 377\",\"\",\"\",\"\"\n" +
            "\"1AvXop\",\"Teamwork\",\"Basic Action Card\",\"\",\"None\",\"Promo\",\"None\",\"Teamwork text.\",\"- * **\",\"\",\"\",\"\"\n",
    };

    // The sheet's CSV export, served from Tabs (or failing, when `up` is false).
    private sealed class FakeSheet(bool up) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var tab = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["sheet"];
            return Task.FromResult(up && tab is not null && Tabs.TryGetValue(tab, out var csv)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(csv) }
                : new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
    }

    private static async Task<DiceMastersCatalog> LoadedCatalog(IBotDataStore? store = null)
    {
        var catalog = new DiceMastersCatalog(new FakeSheet(true), store ?? new MemoryBotDataStore(), NullLogger<DiceMastersCatalog>.Instance);
        await catalog.LoadAsync(default);
        return catalog;
    }

    [Fact]
    public async Task Cards_Come_From_Every_Set_Tab_The_SetInfo_Tab_Lists()
    {
        var catalog = await LoadedCatalog();
        Assert.Equal(9, catalog.Cards.Count); // the blank row is skipped

        var angela = catalog.Cards["ig058"];
        Assert.Equal(("Angela", "Odinsdottir", 4, "Bolt", "Uncommon", "Guardians of the Galaxy", "IG"),
            (angela.Name, angela.Subtitle, angela.Cost, angela.Energy, angela.Rarity, angela.Affiliation, angela.Set));
        Assert.Equal("While Angela is active, ignore your opponents \"When fielded\" abilities.", angela.Ability);
        Assert.Equal([(0, 2, 3), (1, 4, 3), (1, 4, 4)], angela.Levels);
        Assert.Equal("58ig", angela.TeamBuilderCode);
        Assert.Equal("http://www.dicecoalition.com/cardservice/Cards/IG/58large.jpg", angela.ImageUrl);

        var poker = catalog.Cards["IG010"];
        Assert.Equal("Gain 1 life.\nYou and your opponent each roll a die, can't you?", poker.Ability); // line kept, \' undone
        Assert.Empty(poker.Levels); // an action die: burst marks, not stats

        Assert.Equal("Super-Rare", catalog.Cards["AOU068"].RarityName);

        // Stats of 10 are written out ("3108": 3 / 10 / 8); stray marks are ignored.
        DiceMastersCard Stats(string line) => angela with { StatLine = line };
        Assert.Equal([(1, 7, 5), (2, 8, 6), (3, 10, 8)], Stats("175 286 3108").Levels);
        Assert.Equal([(0, 2, 2), (0, 3, 3), (1, 4, 10)], Stats("022 033 1410").Levels);
        Assert.Equal([(0, 2, 2), (1, 2, 3), (1, 3, 3)], Stats("*022 123* 133.").Levels);
        Assert.Null(catalog.Cards["1AvXop"].Cost);
        Assert.Equal("1avxop", catalog.Cards["1AvXop"].TeamBuilderCode);
    }

    [Fact]
    public async Task Without_The_Sheet_The_Last_Saved_Copy_Is_Used()
    {
        var bucket = new MemoryBotDataStore();
        await LoadedCatalog(bucket); // saves a copy

        var offline = new DiceMastersCatalog(new FakeSheet(false), bucket, NullLogger<DiceMastersCatalog>.Instance);
        Assert.False(offline.Loaded);
        await offline.LoadAsync(default);
        Assert.True(offline.Loaded);
        Assert.Equal("Angela", offline.Cards["IG058"].Name);
    }

    [Fact]
    public async Task Cards_Are_Found_By_Id_Or_Team_Builder_Code_Including_The_Links_People_Share()
    {
        var catalog = await LoadedCatalog();
        Assert.Equal("Angela", catalog.Find("IG058")?.Name);
        Assert.Equal("Angela", catalog.Find("58ig")?.Name);
        Assert.Equal("Teamwork", catalog.Find("1avxop")?.Name);
        Assert.Null(catalog.Find("99zzz"));

        var team = TeamLinkCodec.Decode("https://rollinthunder.xyz/teambuilder/?view&cards=3x58ig;1x74cw;2x1avxop&name=Tag-Jubilee%20Bolt");
        Assert.Equal([("58ig", 3), ("74cw", 1), ("1avxop", 2)], team);
        Assert.Equal(["Angela", "Baron Zemo", "Teamwork"], team.Select(e => catalog.Find(e.CardId)!.Name));
    }

    private static SeenCard Seen(string name, string subtitle = "", string cost = "", string set = "", string number = "", int dice = 0) =>
        new(name, subtitle, cost, set, number, dice, "");

    [Fact]
    public async Task A_Card_Read_Off_A_Photo_Is_Matched_To_Its_Printing()
    {
        var cards = (await LoadedCatalog()).Cards;

        // The printed set and number settle it.
        var printed = CardMatcher.Match(Seen("Thanos", "Courting Death", "7", "IG", "49"), cards);
        Assert.Equal(("IG049", true), (printed.Card?.Id, printed.Sure));

        // One printing of that name and subtitle.
        var angela = CardMatcher.Match(Seen("Angela", "Odinsdottir"), cards);
        Assert.Equal(("IG058", true), (angela.Card?.Id, angela.Sure));

        // Two printings with different costs: the cost picks.
        var zemo = CardMatcher.Match(Seen("Baron Zemo", "Master of Evil", "3"), cards);
        Assert.Equal(("CW074", true), (zemo.Card?.Id, zemo.Sure));

        // Two printings nothing tells apart: a best guess, flagged, with the other offered.
        var thanos = CardMatcher.Match(Seen("Thanos", "Courting Death", "7"), cards);
        Assert.False(thanos.Sure);
        Assert.Equal(["AOU068", "IG049"], new[] { thanos.Card!.Id }.Concat(thanos.Others.Select(o => o.Id)).Order());

        // A misread name still finds the card, but isn't sure of it.
        var misread = CardMatcher.Match(Seen("Angla", "Odinsdotir"), cards);
        Assert.Equal(("IG058", false), (misread.Card?.Id, misread.Sure));

        // A card with a promo printing (alt art or foil): the set card, sure,
        // with the promo offered rather than doubted.
        var belaphoss = CardMatcher.Match(Seen("Belaphoss", "Lord of the Pit", "7"), cards);
        Assert.Equal(("FUS143", true), (belaphoss.Card?.Id, belaphoss.Sure));
        Assert.Empty(belaphoss.Others);
        Assert.Equal(["143FUS"], belaphoss.Promos.Select(p => p.Id));

        // Nothing like it.
        Assert.Null(CardMatcher.Match(Seen("Pikachu", "Electric Mouse"), cards).Card);
    }

    [Fact]
    public async Task A_Scan_Offers_A_Comma_List_A_Team_Builder_Link_And_The_Cards()
    {
        var catalog = await LoadedCatalog();
        var feature = new DiceMastersFeature(catalog, null!, new ChurchDiscordBot.Bots.Features.GamePhotoScans(TimeProvider.System), null!);
        var reading = new CardPhotoReading(
            [Seen("Angela", "Odinsdottir", dice: 3), Seen("Baron Zemo", "Master of Evil", "3"), Seen("Thanos", "Courting Death"), Seen("Pikachu")],
            ["blue card, bottom right"], "A bit of glare.");
        var scan = feature.Start(7, reading, "Tag Team");

        var (embed, buttons) = DiceMastersFeature.ScanMessage(scan, 9);
        Assert.Equal("Dice Masters cards in your photo (3)", embed.Title);
        Assert.Contains("**Angela** - Odinsdottir `IG058` ×3", embed.Description);
        Assert.Contains("*(not sure - or `IG049`)*", embed.Description);
        Assert.Contains("Pikachu (as read)", embed.Fields.Single().Value);
        Assert.Contains("blue card, bottom right", embed.Fields.Single().Value);
        Assert.Contains("9 scans left today.", embed.Footer!.Value.Text);
        var labels = buttons.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components).OfType<ButtonComponent>()
            .Select(b => (b.Label, b.CustomId)).ToList();
        Assert.Equal([("Comma-separated list", $"scan-cards:csv:{scan.Id}"), ("Team Builder link", $"scan-cards:link:{scan.Id}"),
            ("Card details", $"scan-cards:cards:{scan.Id}")], labels);

        Assert.Equal("IG058,CW074,AOU068", DiceMastersFeature.CommaList(scan.Found));
        Assert.Equal("https://rollinthunder.xyz/teambuilder/?view&cards=3x58ig;1x74cw;1x68aou&name=Tag%20Team",
            TeamLinkCodec.Link(DiceMastersFeature.DefaultTeamBuilderUrl, DiceMastersFeature.Team(scan.Found), scan.TeamName));

        var card = DiceMastersFeature.CardEmbed(catalog.Cards["IG058"]);
        Assert.Equal(("Angela", "Odinsdottir"), (card.Title, card.Description));
        Assert.Equal("`IG058` (58ig)", card.Fields.Single(f => f.Name == "Id").Value);
        Assert.Equal("Level 1: 0 / 2A / 3D\nLevel 2: 1 / 4A / 3D\nLevel 3: 1 / 4A / 4D", card.Fields.Single(f => f.Name.StartsWith("Levels")).Value);
        Assert.Equal("http://www.dicecoalition.com/cardservice/Cards/IG/58large.jpg", card.Thumbnail?.Url);
        Assert.DoesNotContain(card.Fields, f => f.Name == "DiceDex");

        // With DiceDex's address, the card ends with a link to it there: the sheet's id, its Team Builder code, name and subtitle.
        var linked = DiceMastersFeature.CardEmbed(catalog.Cards["IG058"], "https://dicedex.com/");
        Assert.Equal(("DiceDex", "[Open in DiceDex](https://dicedex.com/api/link/card/IG058?tb=58ig&name=Angela&subtitle=Odinsdottir)"),
            (linked.Fields[^1].Name, linked.Fields[^1].Value));
        Assert.Equal("https://dev.dicedex.com/api/link/card/X1?tb=1x&name=Ant-Man%20%28Scott%29&subtitle=Tiny%20%26%20Mighty",
            DiceMastersFeature.DiceDexLink("https://dev.dicedex.com",
                new DiceMastersCard("X1", "X", "Ant-Man (Scott)", "Tiny & Mighty", 1, "Fist", "Common", "None", "", "", null)));

        // A card with a promo printing: asked which, and the answer is used.
        var promoScan = feature.Start(7, new CardPhotoReading([Seen("Angela", "Odinsdottir"), Seen("Belaphoss", "Lord of the Pit")], [], null), null);
        var (_, promoParts) = DiceMastersFeature.ScanMessage(promoScan, null);
        var promoMenu = promoParts.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components).OfType<SelectMenuComponent>().Single();
        Assert.Equal($"scan-cards:promo:{promoScan.Id}", promoMenu.CustomId);
        Assert.Equal([("Belaphoss - Lord of the Pit", "1", "Promo version: 143FUS", false)],
            promoMenu.Options.Select(o => (o.Label, o.Value, o.Description, o.IsDefault ?? false)));
        Assert.Equal("IG058,FUS143", DiceMastersFeature.CommaList(promoScan.Found));
        promoScan.AsPromo.Add(1);
        Assert.Equal("IG058,143FUS", DiceMastersFeature.CommaList(promoScan.Found));
        var (promoEmbed, promoParts2) = DiceMastersFeature.ScanMessage(promoScan, null);
        Assert.Contains("**Belaphoss** - Lord of the Pit `143FUS` (promo)", promoEmbed.Description);
        Assert.True(promoParts2.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components).OfType<SelectMenuComponent>()
            .Single().Options.Single().IsDefault);

        // Nothing found: no buttons.
        var empty = feature.Start(7, new CardPhotoReading([], [], "No cards here."), null);
        var (none, noButtons) = DiceMastersFeature.ScanMessage(empty, null);
        Assert.Equal(("No Dice Masters cards found", "No cards here."), (none.Title, none.Description));
        Assert.Empty(noButtons.Components);
    }

    [Fact]
    public void Claudes_Answer_Is_Tidied()
    {
        var reading = CardPhotoReading.Parse("""
            {"cards":[{"name":" Angela ","subtitle":"Odinsdottir","cost":"4","set_code":"IG","number":"58","dice":-1,"where":"left"},
                      {"name":"","subtitle":"x","cost":"","set_code":"","number":"","dice":0,"where":""}],
             "unreadable":["", "glare, top"], "note":""}
            """);
        Assert.Equal([new SeenCard("Angela", "Odinsdottir", "4", "IG", "58", 0, "left")], reading.Cards);
        Assert.Equal(["glare, top"], reading.Unreadable);
        Assert.Null(reading.Note);
    }
}
