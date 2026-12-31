using System.Collections.Concurrent;
using System.Text;
using ChurchDiscordBot.Bots;
using ChurchDiscordBot.Bots.Features;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ChurchDiscordBot.DiceMasters;

// "dicemasters": Dice Masters cards, from the community's Google Sheet
// (DiceMastersCatalog).
//
//   /card query          a card by id ("IG058", "58ig") or name, with a link to it on DiceDex
//   /team link           the roster of a Team Builder link
//   /trade card          who has the card on a public DiceDex Trade list, with links to their profile and list (needs the
//                        dicedex feature's DiceDex key: "DiceDex": { "BaseUrl", "ApiKey" })
//   /scan-cards photo    Claude reads the cards in a photo, matched to the
//                        sheet; then a comma-separated list of ids, a Team
//                        Builder link, or each card in full - their choice
//   "Find Dice Masters cards" in a message's Apps menu: the same, for its photos
//
//   "DiceMasters": { "TeamBuilderUrl": "https://rollinthunder.xyz/teambuilder/", "ScanDailyLimit": 10 }
//
// /card and /team date from the original bot (2026-08-05, ported from the
// community bot - DiceFight2026's DESIGN_LOG.md); the bot moved here on
// 2026-12-08, and the photo scan came 2026-12-13. Scans need the Claude API
// key (ClaudeVision), and count against the same daily allowance as the
// board-game scans.
public sealed class DiceMastersFeature(
    DiceMastersCatalog catalog,
    ICardPhotoReader reader,
    GamePhotoScans allowance,
    IHttpClientFactory http) : IBotFeature
{
    public const string FeatureId = "dicemasters";
    private const string CardCommand = "card";
    private const string TeamCommand = "team";
    private const string TradeCommand = "trade";
    public const string ScanCommand = "scan-cards";
    public const string ScanMenu = "Find Dice Masters cards";
    public const string DefaultTeamBuilderUrl = "https://rollinthunder.xyz/teambuilder/";
    public const string DefaultDiceDexUrl = "https://dicedex.com";

    public sealed class Settings
    {
        public string TeamBuilderUrl { get; set; } = DefaultTeamBuilderUrl;
        // Photo scans a member can run a day (each is a paid Claude call); 0: no limit.
        public int ScanDailyLimit { get; set; } = 10;
    }

    private static Settings Read(BotContext bot) => bot.Settings.GetSection("DiceMasters").Get<Settings>() ?? new Settings();

    // DiceDex (dicedex.com), for each card's "Open in DiceDex" link: the same site as the dicedex feature's "DiceDex": { "BaseUrl" }.
    private static string DiceDexUrl(BotContext bot) => bot.Settings["DiceDex:BaseUrl"] is { Length: > 0 } url ? url : DefaultDiceDexUrl;

    // A scan's cards, kept a day so its buttons keep working.
    public sealed record CardScan(string Id, ulong UserId, IReadOnlyList<CardMatch> Matches, IReadOnlyList<string> Unreadable,
        string? Note, string? TeamName, DateTimeOffset Expires)
    {
        // Matches (by index) the person said are the promo / alt-art printing.
        public HashSet<int> AsPromo { get; } = [];

        // The cards found, each as the person says it is.
        public IReadOnlyList<(CardMatch Match, DiceMastersCard Card, int Index)> Found
        {
            get
            {
                lock (AsPromo)
                    return Matches.Select((m, i) => (m, i)).Where(x => x.m.Card is not null)
                        .Select(x => (x.m, AsPromo.Contains(x.i) && x.m.Promos.Count > 0 ? x.m.Promos[0] : x.m.Card!, x.i))
                        .ToList();
            }
        }
    }

    private readonly ConcurrentDictionary<string, CardScan> _scans = new();

    public string Id => FeatureId;

    public IReadOnlyList<SlashCommandProperties> BuildCommands(BotContext bot) =>
    [
        new SlashCommandBuilder()
            .WithName(CardCommand)
            .WithDescription("Look up a Dice Masters card")
            .AddOption("query", ApplicationCommandOptionType.String, "Card id (e.g. IG058 or 58ig) or name", isRequired: true)
            .Build(),
        new SlashCommandBuilder()
            .WithName(TeamCommand)
            .WithDescription("Show the cards in a Team Builder link")
            .AddOption("link", ApplicationCommandOptionType.String, "A Team Builder link (e.g. rollinthunder.xyz/teambuilder)", isRequired: true)
            .Build(),
        new SlashCommandBuilder()
            .WithName(TradeCommand)
            .WithDescription("Find who has a Dice Masters card for trade on DiceDex")
            .AddOption("card", ApplicationCommandOptionType.String, "Card id (e.g. IG058 or 58ig) or name", isRequired: true)
            .Build(),
        new SlashCommandBuilder()
            .WithName(ScanCommand)
            .WithDescription("Find the Dice Masters cards in a photo")
            .AddOption("photo", ApplicationCommandOptionType.Attachment, "A photo of the cards - one, a binder page, a team", isRequired: true)
            .AddOption("team_name", ApplicationCommandOptionType.String, "A name for the Team Builder link", isRequired: false)
            .Build(),
    ];

    public IReadOnlyList<MessageCommandProperties> BuildMessageCommands(BotContext bot) =>
    [
        new MessageCommandBuilder().WithName(ScanMenu).Build(),
    ];

    public Task HandleAsync(SocketSlashCommand command, BotContext bot) => command.Data.Name switch
    {
        CardCommand => CardAsync(command, bot),
        TeamCommand => TeamAsync(command),
        TradeCommand => TradeAsync(command, bot),
        ScanCommand => ScanAsync(command,
            command.Data.Options.FirstOrDefault(o => o.Name == "photo")?.Value is IAttachment photo ? [photo] : [],
            TextOption(command, "team_name"), bot),
        _ => Task.CompletedTask,
    };

    public Task MessageCommandAsync(SocketMessageCommand command, BotContext bot) =>
        ScanAsync(command, command.Data.Message.Attachments, null, bot);

    // The text option of that name, if it was given. (Commands left over from
    // older versions are removed at startup - BotHost - not supported here.)
    private static string? TextOption(SocketSlashCommand command, string name) =>
        command.Data.Options.FirstOrDefault(o => o.Name == name)?.Value is string { Length: > 0 } text ? text : null;

    // The cards load from the sheet as the bot starts; a command that early waits a moment.
    private async Task<bool> CardsReadyAsync(SocketInteraction interaction)
    {
        if (catalog.Loaded || await catalog.WaitAsync(TimeSpan.FromSeconds(2))) return true;
        await interaction.RespondAsync("I'm still loading the cards - try again in a minute.", ephemeral: true);
        return false;
    }

    // ---- /card ----

    private async Task CardAsync(SocketSlashCommand command, BotContext bot)
    {
        if (TextOption(command, "query") is not { } query)
        {
            await command.RespondAsync("Type a card id or name after `/card`, e.g. `/card colossus`.", ephemeral: true);
            return;
        }
        if (!await CardsReadyAsync(command)) return;
        var (card, reply) = Lookup(query);
        if (card is null)
        {
            await command.RespondAsync(reply, ephemeral: true);
            return;
        }
        await command.RespondAsync(embed: CardEmbed(card, DiceDexUrl(bot)));
    }

    // The card a command names: by id or Team Builder code, else the one card whose name (or name and subtitle) has the words.
    // No card, or several: the reply to send instead.
    private (DiceMastersCard? Card, string? Reply) Lookup(string query)
    {
        if (catalog.Find(query) is { } exact) return (exact, null);
        var typed = CardMatcher.Key(query);
        var matches = catalog.Cards.Values
            .Where(c => CardMatcher.Key(c.Name).Contains(typed) || CardMatcher.Key($"{c.Name} {c.Subtitle}").Contains(typed))
            .OrderBy(c => CardMatcher.Key(c.Name) == typed ? 0 : 1).ThenBy(c => c.Name).ThenBy(c => c.Id)
            .Take(11)
            .ToList();
        switch (matches.Count)
        {
            case 0:
                return (null, $"No card found matching \"{query}\".");
            case 1:
                return (matches[0], null);
            default:
                var names = string.Join('\n', matches.Take(10).Select(c => $"- {c.Name} - {c.Subtitle} (`{c.Id}`)"));
                var more = matches.Count > 10 ? "\n(and more - try a more specific name, or an id)" : "";
                return (null, $"Several cards match \"{query}\":\n{names}{more}");
        }
    }

    // A card in full: everything the sheet has on it, then (given DiceDex's address) a link to the card on DiceDex.
    public static Embed CardEmbed(DiceMastersCard card, string? diceDexUrl = null)
    {
        var embed = new EmbedBuilder()
            .WithTitle(card.Name)
            .WithDescription(card.Subtitle)
            .WithColor(card.RarityName switch
            {
                "Common" => new Color(0x9e9e9e),
                "Uncommon" => new Color(0x43a047),
                "Rare" => new Color(0xfdd835),
                "Super-Rare" => new Color(0xe53935),
                _ => new Color(0x8e24aa), // promo, chase
            })
            .AddField("Id", $"`{card.Id}` ({card.TeamBuilderCode})", inline: true)
            .AddField("Rarity", card.RarityName.Length > 0 ? card.RarityName : "-", inline: true)
            .AddField("Cost", card.Cost?.ToString() ?? "-", inline: true)
            .AddField("Energy", card.Energy, inline: true)
            .AddField("Affiliation", card.Affiliation, inline: true)
            .AddField("Set", card.Set, inline: true);
        if (card.Levels.Count > 0)
            embed.AddField("Levels (field cost / attack / defense)",
                string.Join('\n', card.Levels.Select((l, i) => $"Level {i + 1}: {l.Fielding} / {l.Attack}A / {l.Defense}D")));
        embed.AddField("Ability", string.IsNullOrWhiteSpace(card.Ability) ? "(no ability text)" : Truncate(card.Ability, 1024));
        if (card.ImageUrl is { } image) embed.WithThumbnailUrl(image);
        if (diceDexUrl is { Length: > 0 }) embed.AddField("DiceDex", $"[Open in DiceDex]({DiceDexLink(diceDexUrl, card)})");
        return embed.Build();
    }

    // A card's page on DiceDex. DiceDex finds the card from the sheet's id - or its Team Builder code, or its name and subtitle,
    // which go along in case DiceDex numbers it differently - and opens its page (or its Cards page, if it doesn't know it).
    public static string DiceDexLink(string diceDexUrl, DiceMastersCard card) =>
        $"{diceDexUrl.TrimEnd('/')}/api/link/card/{Uri.EscapeDataString(card.Id)}?tb={Uri.EscapeDataString(card.TeamBuilderCode)}" +
        $"&name={Uri.EscapeDataString(card.Name)}&subtitle={Uri.EscapeDataString(card.Subtitle)}";

    // ---- /trade ----

    private async Task TradeAsync(SocketSlashCommand command, BotContext bot)
    {
        if (TextOption(command, "card") is not { } query)
        {
            await command.RespondAsync("Type a card id or name after `/trade`, e.g. `/trade colossus`.", ephemeral: true);
            return;
        }
        if (!await CardsReadyAsync(command)) return;
        var (card, reply) = Lookup(query);
        if (card is null)
        {
            await command.RespondAsync(reply, ephemeral: true);
            return;
        }
        if (bot.Settings["DiceDex:ApiKey"] is not { Length: > 0 } key)
        {
            await command.RespondAsync("Trade lists come from DiceDex, and this bot isn't connected to it.", ephemeral: true);
            return;
        }
        await command.DeferAsync();
        DiceDexTradeList list;
        try
        {
            list = await new DiceDexClient(http.CreateClient(), DiceDexUrl(bot), key).TradeListAsync(card, CancellationToken.None);
        }
        catch (Exception ex)
        {
            bot.Logger.LogWarning(ex, "Bot {Bot}: /trade couldn't get DiceDex's trade lists.", bot.Name);
            await command.FollowupAsync("Couldn't reach DiceDex just now - try again in a minute.");
            return;
        }
        await command.FollowupAsync(embed: TradeEmbed(card, list));
    }

    // /trade's answer: the members with the card on a public DiceDex Trade list, the most copies first, each with their profile and list.
    public static Embed TradeEmbed(DiceMastersCard card, DiceDexTradeList list)
    {
        var embed = new EmbedBuilder().WithColor(new Color(0x25, 0x63, 0xEB));
        if (list.Card is not { } found)
            return embed.WithTitle(Truncate($"{card.Name} - {card.Subtitle}", 256))
                .WithDescription("DiceDex doesn't have this card, so it isn't on anyone's Trade list there.").Build();
        embed.WithTitle(Truncate($"For trade: {found.Name}{(string.IsNullOrEmpty(found.Subtitle) ? "" : $" - {found.Subtitle}")}", 256))
            .WithFooter("DiceDex members with a public Trade list. A profile opens for signed-in DiceDex members, a Trade list for anyone.");
        if (SafeUrl(found.Url) is { } cardUrl) embed.WithUrl(cardUrl);
        if (list.Members.Count == 0)
            return embed.WithDescription("Nobody has it on a public DiceDex Trade list right now.").Build();
        var text = new StringBuilder();
        var shown = 0;
        foreach (var m in list.Members)
        {
            var links = string.Join(" · ", new[] { Link("Profile", m.ProfileUrl), Link("Trade list", m.TradeListUrl) }.OfType<string>());
            var line = $"**{Format.Sanitize(m.Username)}** - {m.Qty}{(m.Foil > 0 ? $" ({m.Foil} foil)" : "")}{(links.Length > 0 ? $" · {links}" : "")}";
            if (text.Length + line.Length + 40 > 4000) break;
            text.AppendLine(line);
            shown++;
        }
        var more = Math.Max(list.TotalMembers, list.Members.Count) - shown;
        if (more > 0) text.Append(SafeUrl(found.Url) is { } url ? $"...and {more} more: [Find for Trade on DiceDex]({url})" : $"...and {more} more on DiceDex");
        return embed.WithDescription(text.ToString().TrimEnd()).Build();
    }

    // An https address, with brackets escaped so it can sit in a [label](link).
    private static string? SafeUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? u.AbsoluteUri.Replace("(", "%28").Replace(")", "%29") : null;

    private static string? Link(string label, string? url) => SafeUrl(url) is { } safe ? $"[{label}]({safe})" : null;

    // ---- /team ----

    private async Task TeamAsync(SocketSlashCommand command)
    {
        if (TextOption(command, "link") is not { } link)
        {
            await command.RespondAsync("Paste a Team Builder link after `/team`.", ephemeral: true);
            return;
        }
        var entries = TeamLinkCodec.Decode(link);
        if (entries.Count == 0)
        {
            await command.RespondAsync("Couldn't find a `cards=` part in that link.", ephemeral: true);
            return;
        }
        if (!await CardsReadyAsync(command)) return;
        var lines = new StringBuilder();
        var unresolved = new List<string>();
        var totalDice = 0;
        foreach (var (code, count) in entries)
        {
            if (catalog.Find(code) is { } card)
            {
                lines.AppendLine($"{count}x {card.Name} - {card.Subtitle}");
                totalDice += count;
            }
            else
                unresolved.Add(code);
        }
        lines.AppendLine().Append($"**Total dice:** {totalDice}");
        if (unresolved.Count > 0) lines.AppendLine().Append($"Couldn't find: {string.Join(", ", unresolved)}");
        await command.RespondAsync(lines.ToString());
    }

    // ---- Photo scans ----

    private async Task ScanAsync(SocketInteraction interaction, IEnumerable<IAttachment> attachments, string? teamName, BotContext bot)
    {
        var photos = attachments.Where(Photos.IsPhoto).Take(Photos.MaxPhotos).ToList();
        if (photos.Count == 0)
        {
            await interaction.RespondAsync("There's no photo there to look at.", ephemeral: true);
            return;
        }
        if (!reader.Configured)
        {
            await interaction.RespondAsync("Photo scanning isn't set up yet - the bot needs a Claude API key.", ephemeral: true);
            return;
        }
        if (!await CardsReadyAsync(interaction)) return;
        var settings = Read(bot);
        var user = interaction.User;
        if (!allowance.TryUse(user.Id, settings.ScanDailyLimit, out var left))
        {
            await interaction.RespondAsync($"You've used today's {settings.ScanDailyLimit} photo scans - try again tomorrow.", ephemeral: true);
            return;
        }

        // Claude takes longer than Discord's 3 seconds: "thinking..." first.
        await interaction.DeferAsync(ephemeral: true);
        CardPhotoReading reading;
        try
        {
            var images = new List<PhotoImage>();
            foreach (var photo in photos) images.Add(await Photos.DownloadAsync(http.CreateClient(), photo));
            reading = await reader.ReadAsync(images);
        }
        catch (PhotoScanException ex)
        {
            allowance.GiveBack(user.Id);
            await interaction.FollowupAsync(ex.Message, ephemeral: true);
            return;
        }
        catch (Exception ex)
        {
            allowance.GiveBack(user.Id);
            bot.Logger.LogError(ex, "Bot {Bot}: card photo scan failed", bot.Name);
            await interaction.FollowupAsync("Couldn't read that photo just now - try again in a bit.", ephemeral: true);
            return;
        }

        var scan = Start(user.Id, reading, teamName);
        var (embed, buttons) = ScanMessage(scan, left);
        await interaction.FollowupAsync(embed: embed, components: buttons, ephemeral: true);
    }

    public CardScan Start(ulong userId, CardPhotoReading reading, string? teamName)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, old) in _scans)
            if (old.Expires <= now) _scans.TryRemove(id, out _);
        var cards = catalog.Cards;
        var scan = new CardScan(Guid.NewGuid().ToString("N")[..12], userId,
            reading.Cards.Select(seen => CardMatcher.Match(seen, cards)).ToList(),
            reading.Unreadable, reading.Note, teamName, now + GamePhotoScans.Lifetime);
        _scans[scan.Id] = scan;
        return scan;
    }

    // What the scan found, and the three ways to have it.
    public static (Embed Embed, MessageComponent Buttons) ScanMessage(CardScan scan, int? scansLeft)
    {
        var found = scan.Found;
        var lines = found.Select(f =>
        {
            var (m, card, _) = f;
            var line = $"• **{card.Name}** - {card.Subtitle} `{card.Id}`";
            if (card.Set == "PROMO" && m.Card!.Set != "PROMO") line += " (promo)";
            if (m.Seen.Dice > 0) line += $" ×{m.Seen.Dice}";
            if (!m.Sure)
                line += m.Others.Count > 0 ? $" *(not sure - or {string.Join(", ", m.Others.Select(o => $"`{o.Id}`"))})*" : " *(not sure)*";
            return line;
        }).ToList();
        var embed = new EmbedBuilder()
            .WithTitle(found.Count == 0 ? "No Dice Masters cards found" : $"Dice Masters cards in your photo ({found.Count})")
            .WithDescription(found.Count == 0 ? (scan.Note ?? "Claude couldn't find any cards it could match.") : Fit(lines, 3800));
        var unmatched = scan.Matches.Where(m => m.Card is null)
            .Select(m => $"• {m.Seen.Name}{(m.Seen.Subtitle.Length > 0 ? " - " + m.Seen.Subtitle : "")} (as read)")
            .Concat(scan.Unreadable.Select(u => "• " + u))
            .ToList();
        if (unmatched.Count > 0) embed.AddField("Couldn't match", Fit(unmatched, 1000));
        var footer = new List<string>();
        if (found.Count > 0 && scan.Note is { } note) footer.Add(note);
        if (found.Count > 0) footer.Add("Pick how you'd like them below.");
        if (scansLeft is { } n and < int.MaxValue) footer.Add($"{n} scan{(n == 1 ? "" : "s")} left today.");
        if (footer.Count > 0) embed.WithFooter(Truncate(string.Join(" ", footer), 2000));

        var buttons = new ComponentBuilder();
        // Cards that also have a promo printing: the photo can't be trusted to
        // tell alt art or foil apart, so ask. The menu shows what's chosen.
        var withPromos = found.Where(f => f.Match.Promos.Count > 0).Take(25).ToList();
        if (withPromos.Count > 0)
        {
            var menu = new SelectMenuBuilder()
                .WithCustomId($"{ScanCommand}:promo:{scan.Id}")
                .WithPlaceholder("Any of these the promo / alt-art version?")
                .WithMinValues(0)
                .WithMaxValues(withPromos.Count);
            foreach (var (m, card, i) in withPromos)
                menu.AddOption(Truncate($"{m.Card!.Name} - {m.Card.Subtitle}", 100), i.ToString(),
                    Truncate($"Promo version: {m.Promos[0].Id}", 100), isDefault: card.Set == "PROMO");
            buttons.WithSelectMenu(menu, row: 0);
        }
        var row = withPromos.Count > 0 ? 1 : 0;
        if (found.Count > 0)
            buttons.WithButton("Comma-separated list", $"{ScanCommand}:csv:{scan.Id}", ButtonStyle.Secondary, row: row)
                .WithButton("Team Builder link", $"{ScanCommand}:link:{scan.Id}", ButtonStyle.Primary, row: row)
                .WithButton("Card details", $"{ScanCommand}:cards:{scan.Id}", ButtonStyle.Secondary, row: row);
        return (embed.Build(), buttons.Build());
    }

    public async Task ButtonAsync(SocketMessageComponent button, BotContext bot)
    {
        if (button.Data.CustomId.Split(':') is not [_, var kind, var scanId]) return;
        if (!_scans.TryGetValue(scanId, out var scan) || scan.UserId != button.User.Id || scan.Expires <= DateTimeOffset.UtcNow)
        {
            await button.RespondAsync("That scan has expired - scan the photo again.", ephemeral: true);
            return;
        }
        var found = scan.Found;
        switch (kind)
        {
            case "csv":
                await button.RespondAsync($"```\n{CommaList(found)}\n```", ephemeral: true);
                break;
            case "link":
                var link = TeamLinkCodec.Link(Read(bot).TeamBuilderUrl, Team(found), scan.TeamName);
                var counted = found.Any(f => f.Match.Seen.Dice > 0);
                await button.RespondAsync(
                    $"[Open in the Team Builder]({link})\n```\n{link}\n```" +
                    (counted ? "Dice counts are the dice in the photo (1 where there were none) - " : "Each card has 1 die - ") +
                    "change them in the Team Builder.", ephemeral: true);
                break;
            case "cards":
                var embeds = found.Select(f => CardEmbed(f.Card, DiceDexUrl(bot))).ToList();
                for (var i = 0; i < embeds.Count; i += 10)
                {
                    var batch = embeds.Skip(i).Take(10).ToArray();
                    if (i == 0) await button.RespondAsync(embeds: batch, ephemeral: true);
                    else await button.FollowupAsync(embeds: batch, ephemeral: true);
                }
                break;
        }
    }

    // The promo / alt-art menu: which cards are the promo printing.
    public async Task SelectMenuAsync(SocketMessageComponent menu, BotContext bot)
    {
        if (menu.Data.CustomId.Split(':') is not [_, "promo", var scanId]) return;
        if (!_scans.TryGetValue(scanId, out var scan) || scan.UserId != menu.User.Id || scan.Expires <= DateTimeOffset.UtcNow)
        {
            await menu.RespondAsync("That scan has expired - scan the photo again.", ephemeral: true);
            return;
        }
        lock (scan.AsPromo)
        {
            scan.AsPromo.Clear();
            foreach (var value in menu.Data.Values)
                if (int.TryParse(value, out var i)) scan.AsPromo.Add(i);
        }
        var (embed, components) = ScanMessage(scan, null);
        await menu.UpdateAsync(m =>
        {
            m.Embed = embed;
            m.Components = components;
        });
    }

    // The ids, once each, in the order they were found.
    public static string CommaList(IEnumerable<(CardMatch Match, DiceMastersCard Card, int Index)> found) =>
        string.Join(",", found.Select(f => f.Card.Id).Distinct(StringComparer.OrdinalIgnoreCase));

    // Each card once, with the dice seen with it (1 if none).
    public static IEnumerable<(DiceMastersCard Card, int Count)> Team(IEnumerable<(CardMatch Match, DiceMastersCard Card, int Index)> found) =>
        found.GroupBy(f => f.Card.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.First().Card, Math.Max(1, g.Sum(f => f.Match.Seen.Dice))));

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    private static string Fit(IReadOnlyList<string> lines, int max)
    {
        var text = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            if (text.Length + lines[i].Length + 20 > max)
            {
                text.Append($"...and {lines.Count - i} more");
                break;
            }
            text.AppendLine(lines[i]);
        }
        return text.ToString();
    }
}

public static class DiceMastersRegistration
{
    // The Dice Masters feature and what it needs (after AddDiscordBots).
    public static IServiceCollection AddDiceMasters(this IServiceCollection services)
    {
        services.AddSingleton<DiceMastersCatalog>();
        services.AddHostedService<DiceMastersCatalogLoader>();
        services.AddSingleton<ICardPhotoReader, ClaudeCardPhotoReader>();
        services.AddSingleton<IBotFeature, DiceMastersFeature>();
        services.AddSingleton<IBotFeature, DiceDexFeature>();
        return services;
    }
}
