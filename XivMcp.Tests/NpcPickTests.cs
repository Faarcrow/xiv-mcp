using XivMcp.Maps;

namespace XivMcp.Tests;

public class NpcPickTests
{
    // House Fortemps manservant as the game data has him (2026-11): quest copies in the Foundation and the Pillars, the one who plays
    // Triple Triad in Fortemps Manor (433).
    private const uint Ishgard = 512, Coerthas = 2;

    private static readonly NpcCandidate FoundationCopy = new(1012310, 418, Ishgard, [0x1062C]);
    private static readonly NpcCandidate PillarsCopy = new(1012316, 419, Ishgard, [0x1062D, 0x1025F]);
    private static readonly NpcCandidate InTheManor = new(1012337, 433, Ishgard, [0x1A000F, 0x1F0103, 0x10668, 0x230038]);

    [Fact]
    public void The_npc_that_does_more_than_quests_wins_over_quest_copies_even_in_the_players_zone() =>
        Assert.Equal(InTheManor, NpcPick.Best([FoundationCopy, PillarsCopy, InTheManor], playerTerritory: 418, playerArea: Ishgard));

    [Fact]
    public void Among_equals_the_players_zone_comes_first_then_the_npc_with_the_most_data()
    {
        Assert.Equal(PillarsCopy, NpcPick.Best([FoundationCopy, PillarsCopy], playerTerritory: 419, playerArea: Ishgard));
        Assert.Equal(PillarsCopy, NpcPick.Best([FoundationCopy, PillarsCopy], playerTerritory: 1, playerArea: 0));
    }

    [Fact]
    public void An_npc_with_no_data_counts_as_a_quest_copy() =>
        Assert.True(NpcPick.OnlyQuests(new NpcCandidate(1, 1, 0, [])));

    // E'bolaff, Rhalgr's Reach's gear exchange, has no Level row: only the zone's layout places him (MappingTheRealm finds him by id).
    private static readonly NpcCandidate Unplaced = new(1019453, 0, 0, [0x320086, 0x320088]);

    [Fact]
    public void An_unplaced_npc_that_stands_there_for_good_wins_over_a_placed_quest_copy() =>
        Assert.Equal(Unplaced, NpcPick.Best([FoundationCopy, Unplaced], playerTerritory: 418, playerArea: Ishgard));

    [Fact]
    public void A_placed_npc_wins_over_an_unplaced_one_of_the_same_kind()
    {
        var placed = new NpcCandidate(7, 129, 0, [0x40001]);
        Assert.Equal(placed, NpcPick.Best([Unplaced, placed], playerTerritory: 1, playerArea: 0));
        Assert.Empty(NpcPick.UnplacedTies([Unplaced, placed], placed));
    }

    [Fact]
    public void Several_unplaced_npcs_that_stand_there_for_good_are_a_guess()
    {
        // Sundries Vendors: many with no Level row.
        var a = new NpcCandidate(1051633, 0, 0, [0x40001]);
        var b = new NpcCandidate(1054385, 0, 0, [0x40002]);
        var copy = new NpcCandidate(9, 0, 0, [0x10001]);
        var best = NpcPick.Best([a, b, copy], playerTerritory: 1, playerArea: 0)!;
        Assert.Equal([best == a ? b : a], NpcPick.UnplacedTies([a, b, copy], best));
    }

    [Fact]
    public void One_unplaced_npc_that_stands_there_for_good_is_sure_even_with_unplaced_quest_copies()
    {
        var copy = new NpcCandidate(9, 0, 0, [0x10001]);
        Assert.Equal(Unplaced, NpcPick.Best([copy, Unplaced], playerTerritory: 1, playerArea: 0));
        Assert.Empty(NpcPick.UnplacedTies([copy, Unplaced], Unplaced));
    }

    [Fact]
    public void Of_two_npcs_that_both_stand_there_for_good_the_one_in_the_players_area_wins()
    {
        // The two House Fortemps guards: the door into Fortemps Manor in the Pillars, and one in Coerthas with more data.
        var pillars = new NpcCandidate(1011217, 419, Ishgard, [0x20078, 0x1A0011]);
        var coerthas = new NpcCandidate(1009973, 155, Coerthas, [0x1A0002, 0x1A000F, 0x2005E]);
        Assert.Equal(pillars, NpcPick.Best([coerthas, pillars], playerTerritory: 433, playerArea: Ishgard));
        Assert.Equal(coerthas, NpcPick.Best([coerthas, pillars], playerTerritory: 1, playerArea: 0));
    }

    // Eulmore's Aymarks stand on one spot and take turns with the story: 1031408 (no shop) until Shadowbringers, the vendor after.
    private static readonly NpcCandidate AymarkWithoutShop = new(1031408, 820, 0, [0x1A0077, 0x91607], Live: false);
    private static readonly NpcCandidate AymarkVendor = new(1027564, 0, 0, [0x1A0077, 0x1B0246, 0x1B0243]);

    [Fact]
    public void The_npc_the_story_has_put_up_wins_even_over_a_placed_one_in_the_players_zone() =>
        Assert.Equal(AymarkVendor, NpcPick.Best([AymarkWithoutShop, AymarkVendor], playerTerritory: 820, playerArea: 0));

    [Fact]
    public void A_copy_the_story_has_not_put_up_is_no_tie_for_one_it_has()
    {
        var hidden = new NpcCandidate(2, 0, 0, [0x1A0001, 0x40001], Live: false);
        var up = new NpcCandidate(3, 0, 0, [0x1A0001, 0x40001]);
        Assert.Equal(up, NpcPick.Best([hidden, up], playerTerritory: 1, playerArea: 0));
        Assert.Empty(NpcPick.UnplacedTies([hidden, up], up));
    }

    [Fact]
    public void A_vendor_the_story_has_not_put_up_still_wins_over_a_quest_copy()
    {
        var vendor = new NpcCandidate(1050993, 962, 0, [0x1A0094, 0x360065], Live: false);
        var questCopy = new NpcCandidate(9, 962, 0, [0x10001]);
        Assert.Equal(vendor, NpcPick.Best([questCopy, vendor], playerTerritory: 962, playerArea: 0));
    }
}
