using System.Text.RegularExpressions;

namespace ChurchDiscordBot.Bots.Features;

// Charities members recommend, and who vouches for each (2026-12-14, user:
// "accept recommendations for charities, record who recommended them, and
// then be able to list them. That way, when someone is looking for places to
// do year-end donations, they can have some recommendations and people to
// vouch for them"). One list per server. The rules, apart from Discord.
public sealed partial class CharityList
{
    public List<Charity> Charities { get; set; } = [];

    public const int MaxName = 100, MaxLink = 300, MaxWhy = 500;

    public readonly record struct Outcome(string Message, bool Changed)
    {
        public static Outcome No(string message) => new(message, false);
    }

    // Most-vouched-for first, then by name.
    public IEnumerable<Charity> Ranked(string? search = null) =>
        Charities
            .Where(c => string.IsNullOrWhiteSpace(search)
                || c.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)
                || c.Vouches.Any(v => v.Why?.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) == true))
            .OrderByDescending(c => c.Vouches.Count)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase);

    // The charity someone means: its id (autocomplete hands those back), else
    // its name - exact, or the only one containing what they typed.
    public (Charity? Charity, string? Problem) Find(string typed)
    {
        typed = typed.Trim();
        if (Charities.FirstOrDefault(c => c.Id == typed) is { } byId) return (byId, null);
        var exact = Charities.Where(c => SameName(c.Name, typed)).ToList();
        var matches = exact.Count > 0 ? exact : Charities.Where(c => c.Name.Contains(typed, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            1 => (matches[0], null),
            0 => (null, $"No charity matching \"{typed}\" on the list."),
            _ => (null, $"\"{typed}\" could be {string.Join(", ", matches.Take(5).Select(c => $"**{c.Name}**"))} - pick one from the list as you type."),
        };
    }

    // A recommendation: a new charity, or one more voucher for one already
    // listed (same name, ignoring case and punctuation). Recommending again
    // updates your reason; a link fills in one the charity doesn't have yet.
    public Outcome Recommend(string name, string? link, string? why, GameLibrary.Member who, DateTime now)
    {
        name = Regex.Replace(name ?? "", @"\s+", " ").Trim();
        if (name.Length == 0) return Outcome.No("A charity needs a name.");
        if (name.Length > MaxName) return Outcome.No($"That name is too long ({MaxName} characters at most).");
        var (cleanLink, linkProblem) = CleanLink(link);
        if (linkProblem is not null) return Outcome.No(linkProblem);
        why = string.IsNullOrWhiteSpace(why) ? null : why.Trim();
        if (why?.Length > MaxWhy) return Outcome.No($"Keep the reason to {MaxWhy} characters, please.");

        var charity = Charities.FirstOrDefault(c => SameName(c.Name, name));
        if (charity is null)
        {
            charity = new Charity { Id = Guid.NewGuid().ToString("N")[..10], Name = name, Link = cleanLink, AddedUtc = now };
            Charities.Add(charity);
            charity.Vouches.Add(new Vouch { Member = who, Why = why, SinceUtc = now });
            return new($"{who.Name} recommends **{charity.Name}**{(cleanLink is null ? "" : $" ({cleanLink})")}" +
                $"{(why is null ? "." : $": \"{why}\"")}", true);
        }
        var linkNote = cleanLink is not null && charity.Link is null ? " (and added its link)" : "";
        if (charity.Link is null) charity.Link = cleanLink;
        if (charity.Vouches.FirstOrDefault(v => v.Member.UserId == who.UserId) is { } mine)
        {
            if (why is null && linkNote.Length == 0) return Outcome.No($"You already recommend **{charity.Name}**.");
            if (why is not null) mine.Why = why;
            mine.Member = who;
            return new($"Updated your recommendation of **{charity.Name}**{linkNote}.", true);
        }
        charity.Vouches.Add(new Vouch { Member = who, Why = why, SinceUtc = now });
        return new($"{who.Name} also recommends **{charity.Name}**{linkNote} - {charity.Vouches.Count} people vouch for it now" +
            $"{(why is null ? "." : $": \"{why}\"")}", true);
    }

    // Taking back your own recommendation; the charity goes when nobody's left.
    public Outcome Withdraw(string typed, GameLibrary.Member who)
    {
        var (charity, problem) = Find(typed);
        if (charity is null) return Outcome.No(problem!);
        if (charity.Vouches.RemoveAll(v => v.Member.UserId == who.UserId) == 0)
            return Outcome.No($"You don't recommend **{charity.Name}**.");
        if (charity.Vouches.Count > 0) return new($"Took back your recommendation of **{charity.Name}**.", true);
        Charities.Remove(charity);
        return new($"Took back your recommendation - nobody else recommends **{charity.Name}**, so it's off the list.", true);
    }

    // A manager takes a charity off the list altogether.
    public Outcome Remove(string typed)
    {
        var (charity, problem) = Find(typed);
        if (charity is null) return Outcome.No(problem!);
        Charities.Remove(charity);
        return new($"Took **{charity.Name}** off the list.", true);
    }

    // "example.org" or "https://example.org/give" -> an https link; anything else refused.
    public static (string? Link, string? Problem) CleanLink(string? typed)
    {
        var link = (typed ?? "").Trim();
        if (link.Length == 0) return (null, null);
        if (!link.Contains("://")) link = "https://" + link;
        if (link.Length > MaxLink || !Uri.TryCreate(link, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || !uri.Host.Contains('.') || link.Contains(' '))
            return (null, $"\"{typed!.Trim()}\" doesn't look like a web address.");
        return (uri.ToString(), null);
    }

    private static bool SameName(string a, string b) => Key(a) == Key(b);
    private static string Key(string name) => NotLetters().Replace(name.ToLowerInvariant(), "");

    [GeneratedRegex("[^a-z0-9]")]
    private static partial Regex NotLetters();
}

public sealed class Charity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Link { get; set; }
    public DateTime AddedUtc { get; set; }
    public List<Vouch> Vouches { get; set; } = [];
}

public sealed class Vouch
{
    public GameLibrary.Member Member { get; set; } = new(0, "");
    public string? Why { get; set; }
    public DateTime SinceUtc { get; set; }
}

// Each server's list, saved as discord/charities/<server id>.json.
public sealed class CharityStore(IBotDataStore store)
{
    private readonly JsonFileStore<CharityList> _files = new(store, FileName, cache: true);

    public bool Durable => _files.Durable;

    public static string FileName(string serverId) => $"discord/charities/{serverId}.json";

    public Task<T> UseAsync<T>(string serverId, Func<CharityList, (T Result, bool Changed)> use) => _files.UseAsync(serverId, use);

    public Task<CharityList.Outcome> ChangeAsync(string serverId, Func<CharityList, CharityList.Outcome> change) =>
        UseAsync(serverId, list => { var outcome = change(list); return (outcome, outcome.Changed); });
}
