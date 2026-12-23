using System.Linq;
using XivMcp.Inventory;
using XivMcp.ItemUses;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Ui;

namespace XivMcp.Tests;

public class DiscardingTests
{
    private static readonly int[] Stacks = [99, 12, 40];

    [Fact]
    public void All_stacks_go_small_ones_first()
    {
        Assert.Equal([1, 2, 0], Discarding.Pick(true, Stacks, 0, quantity: null, keep: 0).Stacks);
        Assert.Equal([1, 2], Discarding.Pick(true, Stacks, 0, quantity: 60, keep: 0).Stacks);
        Assert.Equal([1], Discarding.Pick(true, Stacks, 0, quantity: null, keep: 120).Stacks);
    }

    [Fact]
    public void What_the_game_keeps_is_refused()
    {
        var pick = Discarding.Pick(false, Stacks, 0, null, 0);
        Assert.Empty(pick.Stacks);
        Assert.Equal(LeftOutCodes.Refused, pick.Code);
    }

    [Fact]
    public void A_stack_bigger_than_asked_is_left_alone_and_says_how_to_split_it()
    {
        var pick = Discarding.Pick(true, Stacks, 0, quantity: 5, keep: 0);
        Assert.Empty(pick.Stacks);
        Assert.Equal(LeftOutCodes.Refused, pick.Code);
        Assert.Contains("the smallest holds 12", pick.Why);
        Assert.Contains("move_items", pick.Why);
    }

    [Fact]
    public void Keeping_all_is_what_was_asked()
    {
        var pick = Discarding.Pick(true, Stacks, 0, null, keep: 500);
        Assert.Empty(pick.Stacks);
        Assert.Null(pick.Code);
    }

    [Fact]
    public void None_there_says_when_the_saddlebag_holds_some()
    {
        Assert.Equal("None in the bags or the armoury chest.", Discarding.Pick(true, [], 0, null, 0).Why);
        var pick = Discarding.Pick(true, [], 3, null, 0);
        Assert.StartsWith("None in the bags or the armoury chest, but 3 in the saddlebag", pick.Why);
        Assert.Equal(LeftOutCodes.NotFound, pick.Code);
    }

    [Fact]
    public void Worth_is_the_better_of_vendor_and_market_and_says_when_it_is_not_known()
    {
        Assert.Equal("nothing", Discarding.Worth(0, null, marketable: false));
        Assert.Equal(PromptText.Gil(210), Discarding.Worth(210, null, marketable: false));
        Assert.Equal(PromptText.Gil(5000), Discarding.Worth(210, 5000, marketable: true));
        Assert.Equal(PromptText.Gil(210), Discarding.Worth(210, 90, marketable: true));
        Assert.Equal("unknown", Discarding.Worth(0, null, marketable: true));
        Assert.Equal($"at least {PromptText.Gil(210)}", Discarding.Worth(210, null, marketable: true));
    }

    [Fact]
    public void Uses_are_counted_by_kind()
    {
        Assert.Equal("", Discarding.Uses([]));
        Assert.Equal("1 exchange", Discarding.Uses([ItemUseKind.Exchange]));
        Assert.Equal("1 exchange, 2 recipes, 3 more",
            Discarding.Uses([ItemUseKind.Recipe, ItemUseKind.Quest, ItemUseKind.Leve, ItemUseKind.Exchange, ItemUseKind.Recipe, ItemUseKind.Leve]));
        foreach (var kind in System.Enum.GetValues<ItemUseKind>()) Assert.StartsWith("1 ", Discarding.Uses([kind]));
    }

    private static DiscardLine Line(string name, int count = 1, int hq = 0, DiscardCare? care = null, string worth = "nothing", string uses = "") =>
        new(name, 5, count, hq, care ?? new(), worth, uses);

    [Fact]
    public void One_item_is_asked_by_name()
    {
        var prompt = Discarding.Approval([Line("Old Token", 3, uses: "1 exchange")]);
        prompt.Check();
        Assert.Equal("Discard 3x Old Token?", prompt.Title.Plain);
        Assert.Equal([new("Worth", "nothing"), new("Still used for", "1 exchange")], prompt.Facts);
        Assert.Empty(prompt.Sections);
        Assert.Null(prompt.Warning);
        Assert.True(prompt.Irreversible);
        Assert.Equal(RiskLevel.Critical, prompt.Risk);
        Assert.False(prompt.OfferSession || prompt.OfferAlways);
    }

    [Fact]
    public void Several_items_are_a_table_with_only_the_columns_needed()
    {
        var prompt = Discarding.Approval([Line("Old Token", 3), Line("Spare Ring")]);
        prompt.Check();
        Assert.Equal("Discard 4 items?", prompt.Title.Plain);
        var table = Assert.IsType<PromptTable>(Assert.Single(prompt.Sections));
        Assert.Equal(["Item", "Qty", "Worth"], table.Columns.Select(c => c.Name));
    }

    [Fact]
    public void Gear_to_be_careful_about_comes_first_and_is_warned_about()
    {
        var prompt = Discarding.Approval(
        [
            Line("Old Token", 3, uses: "1 exchange"),
            Line("Spare Ring", 2, hq: 1, care: new(InGearset: true, Materia: 2, Glamoured: true)),
        ]);
        prompt.Check();
        Assert.Equal("A gear set uses one of them. The materia and glamour on them will be lost too.", prompt.Warning);
        var table = Assert.IsType<PromptTable>(Assert.Single(prompt.Sections));
        Assert.Equal(["Item", "Qty", "HQ", "Careful", "Worth", "Still used for"], table.Columns.Select(c => c.Name));
        Assert.Equal(["Spare Ring", "2", "1", "gear set, 2 materia, glamour", "nothing", ""], table.Rows[0].Select(c => c.Plain));
        Assert.Equal(["Old Token", "3", "", "", "nothing", "1 exchange"], table.Rows[1].Select(c => c.Plain));
    }

    [Theory]
    [InlineData(true, 0, false, "A gear set uses it.")]
    [InlineData(false, 2, false, "The materia on it will be lost too.")]
    [InlineData(false, 0, true, "The glamour on it will be lost too.")]
    [InlineData(true, 1, true, "A gear set uses it. The materia and glamour on it will be lost too.")]
    [InlineData(false, 0, false, null)]
    public void One_item_is_warned_about_by_what_goes_with_it(bool gearset, int materia, bool glamoured, string? warning)
    {
        Assert.Equal(warning, Discarding.Approval([Line("Spare Ring", care: new(gearset, materia, glamoured))]).Warning);
    }

    // The game's question (Addon row 110) in each client language, as the game builds it and as the window shows it.
    [Theory]
    [InlineData("Discard a covering permission G1-F?", "Discard a covering \npermission G1-F?")]
    [InlineData("Einen Deckschein G1-W wirklich wegwerfen?", "Einen Deck\u00ADschein G1-W wirklich\nwegwerfen?")]
    [InlineData("Jeter un permis de reproduction\u00A0?", "Jeter un permis de \u0002\u0010\u0001\u0003reproduction ?")]
    [InlineData("交配許可証×1を捨てます。\nよろしいですか？", "交配許\n可証×1を捨てます。\u0002\u0010\u0001\u0003よろしいですか？")]
    public void The_question_about_the_stack_is_recognized_in_every_language(string expected, string shown)
    {
        Assert.True(PromptTemplate.Same(shown, expected));
    }

    [Theory]
    [InlineData("Discard a covering permission G1-F?", "Discard a covering permission G3-F?")]
    [InlineData("Discard a covering permission G1-F?", "Discard 9 covering permissions G1-F?")]
    [InlineData("Discard a covering permission G1-F?", "Discard changes?")]
    [InlineData("Discard a covering permission G1-F?", "Really? Discard a covering permission G1-F?")]
    [InlineData("交配許可証×1を捨てます。\nよろしいですか？", "交配許可証×10を捨てます。\nよろしいですか？")]
    [InlineData("", "")]
    public void Another_question_is_not(string expected, string shown)
    {
        Assert.False(PromptTemplate.Same(shown, expected));
    }
}
