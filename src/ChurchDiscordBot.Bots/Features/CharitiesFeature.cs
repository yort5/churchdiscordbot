using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;

namespace ChurchDiscordBot.Bots.Features;

// "charities": charities members recommend for giving (CharityList). One
// /charity command:
//
//   recommend name [link] [why]   add one, or vouch for one already listed
//   list [search]                 every charity, most-vouched-for first
//   show name                     one charity, with everyone's reasons
//   withdraw name                 take back your recommendation
//   remove name                   (managers) take a charity off the list
//
//   "Charities": { "ManagerRoleIds": [ 1234567890 ] }
//
// Managers: Manage Server, or one of ManagerRoleIds here or under Members.
// One list per server.
public sealed class CharitiesFeature(CharityStore lists) : IBotFeature
{
    public const string FeatureId = "charities";
    private const string CommandName = "charity";

    public sealed class Settings
    {
        public List<ulong> ManagerRoleIds { get; set; } = [];
    }

    public string Id => FeatureId;

    // Its own manager roles, plus the members feature's (so one setting covers both).
    private static Settings Read(BotContext bot)
    {
        var settings = bot.Settings.GetSection("Charities").Get<Settings>() ?? new Settings();
        settings.ManagerRoleIds.AddRange(bot.Settings.GetSection("Members:ManagerRoleIds").Get<List<ulong>>() ?? []);
        return settings;
    }

    public IReadOnlyList<SlashCommandProperties> BuildCommands(BotContext bot) =>
    [
        new SlashCommandBuilder()
            .WithName(CommandName)
            .WithDescription("Charities members recommend for giving")
            .WithContextTypes(InteractionContextType.Guild)
            .AddOption(Sub("recommend", "Recommend a charity (or vouch for one already listed)")
                .AddOption("name", ApplicationCommandOptionType.String, "The charity's name", isRequired: true,
                    isAutocomplete: true, maxLength: CharityList.MaxName)
                .AddOption("link", ApplicationCommandOptionType.String, "Its website or donation page", isRequired: false,
                    maxLength: CharityList.MaxLink)
                .AddOption("why", ApplicationCommandOptionType.String, "Why you recommend it", isRequired: false,
                    maxLength: CharityList.MaxWhy))
            .AddOption(Sub("list", "Every charity recommended here, most-vouched-for first")
                .AddOption("search", ApplicationCommandOptionType.String, "Only names (or reasons) containing this", isRequired: false))
            .AddOption(Sub("show", "One charity, and why people recommend it").AddOption(CharityOption()))
            .AddOption(Sub("withdraw", "Take back your recommendation").AddOption(CharityOption()))
            .AddOption(Sub("remove", "Take a charity off the list (managers)").AddOption(CharityOption()))
            .Build(),
    ];

    private static SlashCommandOptionBuilder Sub(string name, string description) =>
        new SlashCommandOptionBuilder().WithName(name).WithDescription(description).WithType(ApplicationCommandOptionType.SubCommand);

    private static SlashCommandOptionBuilder CharityOption() =>
        new SlashCommandOptionBuilder().WithName("name").WithDescription("The charity")
            .WithType(ApplicationCommandOptionType.String).WithRequired(true).WithAutocomplete(true);

    private static GameLibrary.Member Member(IUser user) =>
        new(user.Id, (user as SocketGuildUser)?.DisplayName ?? user.GlobalName ?? user.Username);

    private static bool IsManager(IUser user, Settings settings) =>
        user is SocketGuildUser member && (member.GuildPermissions.ManageGuild || member.Roles.Any(r => settings.ManagerRoleIds.Contains(r.Id)));

    public async Task HandleAsync(SocketSlashCommand command, BotContext bot)
    {
        if (command.GuildId is not { } guildId)
        {
            await command.RespondAsync("Use this in the server.", ephemeral: true);
            return;
        }
        var server = guildId.ToString();
        var sub = command.Data.Options.First();
        string? Option(string name) => sub.Options.FirstOrDefault(o => o.Name == name)?.Value as string;
        var who = Member(command.User);

        switch (sub.Name)
        {
            case "recommend":
                // Autocomplete may hand back a listed charity's id: recommend it by its name.
                var typed = Option("name")!;
                var name = await lists.UseAsync(server, l => (l.Charities.FirstOrDefault(c => c.Id == typed)?.Name ?? typed, false));
                await Reply(command, await lists.ChangeAsync(server, l => l.Recommend(name, Option("link"), Option("why"), who, DateTime.UtcNow)));
                break;
            case "withdraw":
                await Reply(command, await lists.ChangeAsync(server, l => l.Withdraw(Option("name")!, who)));
                break;
            case "remove":
                if (!IsManager(command.User, Read(bot)))
                {
                    await command.RespondAsync("Only managers can take a charity off the list - you can `/charity withdraw` your own recommendation.", ephemeral: true);
                    break;
                }
                await Reply(command, await lists.ChangeAsync(server, l => l.Remove(Option("name")!)));
                break;
            case "show":
                var (charity, problem) = await lists.UseAsync(server, l => (l.Find(Option("name")!), false));
                if (charity is null) await command.RespondAsync(problem, ephemeral: true);
                else await command.RespondAsync(embed: CharityEmbed(charity), allowedMentions: AllowedMentions.None);
                break;
            case "list":
                var search = Option("search");
                var ranked = await lists.UseAsync(server, l => (l.Ranked(search).ToList(), false));
                await command.RespondAsync(embed: ListEmbed(ranked, search, lists.Durable), allowedMentions: AllowedMentions.None);
                break;
        }
    }

    public async Task AutocompleteAsync(SocketAutocompleteInteraction interaction, BotContext bot)
    {
        if (interaction.GuildId is not { } guildId) return;
        var typed = (interaction.Data.Current.Value as string ?? "").Trim();
        var sub = interaction.Data.Options.FirstOrDefault()?.Name;
        var userId = interaction.User.Id;
        var (choices, listedExactly) = await lists.UseAsync(guildId.ToString(), l =>
        {
            var found = l.Ranked()
                .Where(c => c.Name.Contains(typed, StringComparison.OrdinalIgnoreCase))
                .Where(c => sub != "withdraw" || c.Vouches.Any(v => v.Member.UserId == userId))
                .ToList();
            return ((found.Take(25)
                .Select(c => new AutocompleteResult(Truncate($"{c.Name} ({c.Vouches.Count} recommend)", 100), c.Id))
                .ToList(), found.Any(c => string.Equals(c.Name, typed, StringComparison.OrdinalIgnoreCase))), false);
        });
        // Recommending something not listed yet: offer what they've typed, as typed.
        if (sub == "recommend" && typed.Length > 0 && !listedExactly)
            choices.Insert(0, new AutocompleteResult(Truncate(typed, 100), Truncate(typed, 100)));
        await interaction.RespondAsync(choices.Take(25));
    }

    // One charity: its link, and each person who vouches for it with their reason.
    public static Embed CharityEmbed(Charity charity)
    {
        var embed = new EmbedBuilder()
            .WithTitle(charity.Name)
            .WithColor(new Color(0x2e7d32))
            .WithDescription(Fit(charity.Vouches.Select(v =>
                $"• **{v.Member.Name}**{(v.Why is null ? "" : $": {v.Why}")}").ToList(), 3800))
            .WithFooter($"Recommended by {charity.Vouches.Count} {(charity.Vouches.Count == 1 ? "person" : "people")} · " +
                "add yours with /charity recommend");
        if (charity.Link is not null) embed.WithUrl(charity.Link);
        return embed.Build();
    }

    // The list: each charity (linked), how many vouch for it, and who.
    public static Embed ListEmbed(IReadOnlyList<Charity> ranked, string? search, bool durable)
    {
        var lines = ranked.Select(c =>
        {
            var name = c.Link is null ? $"**{c.Name}**" : $"**[{c.Name}]({c.Link})**";
            var names = string.Join(", ", c.Vouches.Take(5).Select(v => v.Member.Name));
            var more = c.Vouches.Count > 5 ? $" and {c.Vouches.Count - 5} more" : "";
            return $"{name} - recommended by {names}{more}";
        }).ToList();
        var embed = new EmbedBuilder()
            .WithTitle(string.IsNullOrWhiteSpace(search) ? "Charities members recommend" : $"Charities matching \"{search.Trim()}\"")
            .WithColor(new Color(0x2e7d32))
            .WithDescription(lines.Count == 0
                ? (string.IsNullOrWhiteSpace(search) ? "None yet - recommend one with `/charity recommend`." : "Nothing matches that.")
                : Fit(lines, 3900))
            .WithFooter("/charity show <name> for everyone's reasons · /charity recommend to add or vouch" +
                (durable ? "" : " · not saved anywhere yet - resets when the bot restarts"));
        return embed.Build();
    }

    // Additions are announced in the channel; refusals only to the person.
    private static Task Reply(SocketSlashCommand command, CharityList.Outcome outcome) =>
        command.RespondAsync(outcome.Message, ephemeral: !outcome.Changed, allowedMentions: AllowedMentions.None);

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    // Discord's limit: 4096 characters in a description.
    private static string Fit(IReadOnlyList<string> lines, int max)
    {
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            if (text.Length + lines[i].Length + 50 > max)
            {
                text.Append($"...and {lines.Count - i} more - narrow it with `search:`");
                break;
            }
            text.AppendLine(lines[i]);
        }
        return text.ToString();
    }
}
