using ChurchDiscordBot.Bots;
using ChurchDiscordBot.Bots.Features;

namespace ChurchDiscordBot.Tests;

// Charity recommendations (2026-12-14): who recommends what, and the list.
public class CharitiesTests
{
    private static readonly GameLibrary.Member Ann = new(1, "Ann"), Bo = new(2, "Bo"), Cy = new(3, "Cy");
    private static readonly DateTime Now = new(2026, 12, 14);

    [Fact]
    public void A_Recommendation_Adds_A_Charity_And_Others_Vouch_For_It()
    {
        var list = new CharityList();
        var first = list.Recommend("  Habitat for   Humanity ", "habitat.org", "Built a house with them.", Ann, Now);
        Assert.True(first.Changed);
        Assert.Equal("Ann recommends **Habitat for Humanity** (https://habitat.org/): \"Built a house with them.\"", first.Message);

        // Same charity however it's typed: another voucher, not a duplicate.
        var second = list.Recommend("habitat for humanity!", null, null, Bo, Now);
        Assert.Equal("Bo also recommends **Habitat for Humanity** - 2 people vouch for it now.", second.Message);
        Assert.Single(list.Charities);
        Assert.Equal(["Ann", "Bo"], list.Charities[0].Vouches.Select(v => v.Member.Name));

        // Recommending again: nothing new is refused; a new reason updates yours.
        Assert.False(list.Recommend("Habitat for Humanity", null, null, Ann, Now).Changed);
        Assert.True(list.Recommend("Habitat for Humanity", null, "Still great.", Ann, Now).Changed);
        Assert.Equal("Still great.", list.Charities[0].Vouches[0].Why);

        // A link fills in one that's missing, but doesn't replace one.
        list.Recommend("Food Bank", null, null, Cy, Now);
        Assert.Contains("added its link", list.Recommend("Food Bank", "https://foodbank.example/give", null, Ann, Now).Message);
        list.Recommend("Food Bank", "other.example", null, Bo, Now);
        Assert.Equal("https://foodbank.example/give", list.Charities[1].Link);
    }

    [Fact]
    public void The_List_Puts_The_Most_Vouched_For_First_And_Can_Be_Searched()
    {
        var list = new CharityList();
        list.Recommend("Zebra Rescue", null, "Zebras!", Ann, Now);
        list.Recommend("Food Bank", null, "Feeds our neighbours", Ann, Now);
        list.Recommend("Food Bank", null, null, Bo, Now);
        list.Recommend("Apple Orchard Trust", null, null, Cy, Now);
        Assert.Equal(["Food Bank", "Apple Orchard Trust", "Zebra Rescue"], list.Ranked().Select(c => c.Name));
        Assert.Equal(["Food Bank"], list.Ranked("neighbours").Select(c => c.Name)); // reasons are searched too
        Assert.Equal(["Zebra Rescue"], list.Ranked("zebra").Select(c => c.Name));
    }

    [Fact]
    public void Withdrawing_Takes_Back_Only_Your_Own_And_An_Unvouched_Charity_Goes()
    {
        var list = new CharityList();
        list.Recommend("Food Bank", null, null, Ann, Now);
        list.Recommend("Food Bank", null, null, Bo, Now);
        Assert.False(list.Withdraw("Food Bank", Cy).Changed);
        Assert.True(list.Withdraw("food", Ann).Changed); // the only one containing "food"
        Assert.Equal(["Bo"], list.Charities[0].Vouches.Select(v => v.Member.Name));
        Assert.Contains("off the list", list.Withdraw(list.Charities[0].Id, Bo).Message); // autocomplete hands back ids
        Assert.Empty(list.Charities);

        list.Recommend("Food Bank", null, null, Ann, Now);
        Assert.True(list.Remove("Food Bank").Changed); // a manager
        Assert.Empty(list.Charities);
    }

    [Fact]
    public void Names_Links_And_Reasons_Are_Checked()
    {
        var list = new CharityList();
        Assert.False(list.Recommend("   ", null, null, Ann, Now).Changed);
        Assert.False(list.Recommend(new string('x', 101), null, null, Ann, Now).Changed);
        Assert.False(list.Recommend("Food Bank", "not a link", null, Ann, Now).Changed);
        Assert.False(list.Recommend("Food Bank", "javascript:alert(1)", null, Ann, Now).Changed);
        Assert.False(list.Recommend("Food Bank", null, new string('x', 501), Ann, Now).Changed);
        Assert.Equal(("https://give.example.org/now?x=1", null), CharityList.CleanLink("give.example.org/now?x=1"));
        Assert.Equal(("http://old.example/", null), CharityList.CleanLink("http://old.example"));
        Assert.Empty(list.Charities);
    }

    [Fact]
    public async Task Each_Server_Has_Its_Own_List_And_It_Is_Saved()
    {
        var bucket = new MemoryBotDataStore();
        await new CharityStore(bucket).ChangeAsync("100", l => l.Recommend("Food Bank", null, "Local", Ann, Now));
        var reloaded = new CharityStore(bucket);
        Assert.Equal(["Food Bank"], await reloaded.UseAsync("100", l => (l.Charities.Select(c => c.Name).ToList(), false)));
        Assert.Empty(await reloaded.UseAsync("200", l => (l.Charities, false)));
        Assert.Equal("Local", await reloaded.UseAsync("100", l => (l.Charities[0].Vouches[0].Why, false)));
    }

    [Fact]
    public void The_List_And_A_Charity_Show_Who_Vouches()
    {
        var list = new CharityList();
        list.Recommend("Food Bank", "foodbank.example", "Feeds our neighbours", Ann, Now);
        list.Recommend("Food Bank", null, null, Bo, Now);
        list.Recommend("Zebra Rescue", null, null, Cy, Now);

        var all = CharitiesFeature.ListEmbed(list.Ranked().ToList(), null, durable: true);
        Assert.Equal("Charities members recommend", all.Title);
        Assert.Equal("**[Food Bank](https://foodbank.example/)** - recommended by Ann, Bo\n**Zebra Rescue** - recommended by Cy\n", all.Description);

        var one = CharitiesFeature.CharityEmbed(list.Charities[0]);
        Assert.Equal(("Food Bank", "https://foodbank.example/"), (one.Title, one.Url));
        Assert.Equal("• **Ann**: Feeds our neighbours\n• **Bo**\n", one.Description);
        Assert.StartsWith("Recommended by 2 people", one.Footer!.Value.Text);

        Assert.Contains("None yet", CharitiesFeature.ListEmbed([], null, durable: true).Description);
    }
}
