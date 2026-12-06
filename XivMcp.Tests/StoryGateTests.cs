using System.Collections.Generic;
using System.Linq;
using XivMcp.Maps;

namespace XivMcp.Tests;

public class StoryGateTests
{
    // Story rows as the game data has them (2026-12): the Sundry Splendors vendors, Eulmore's Aymarks and Radz-at-Han's Cihanti.
    private static readonly List<StoryStep> SundrySplendors = StoryGate.Usable(
    [
        new(1, [65575, 65643, 66130], 2, [], 2),
        new(2099, [70058], 2, [], 2),
        new(2599, [65964], 2, [], 2),
        new(3099, [67205], 2, [], 2),
        new(3599, [67895], 2, [], 2),
        new(4099, [68089], 2, [], 2),
        new(4599, [68721], 2, [], 2),
        new(5099, [69190], 2, [], 2),
        new(5599, [69602], 2, [], 2),
        new(6099, [70000], 2, [], 2),
    ]);

    private static readonly List<StoryStep> Eulmore = StoryGate.Usable(
    [
        new(1, [65575, 65643, 66130], 2, [], 2),
        new(1270, [68823], 2, [], 2),
        new(1280, [68824], 2, [], 2),
        new(4180, [69158], 2, [], 2),
        new(5029, [], 2, [new(69167, 255)], 2),
        new(5030, [69167], 2, [], 2),
        new(5040, [69168], 2, [], 2),
        new(5050, [69169], 2, [], 2),
        new(10000, [69190], 2, [], 2),
        new(53710, [], 2, [new(69313, 1)], 2),
        new(53799, [69313], 2, [], 2),
    ]);

    private static readonly List<StoryStep> RadzAtHan = StoryGate.Usable(
    [
        new(1220, [69913], 2, [], 2),
        new(4013, [], 2, [new(69945, 3)], 2),
        new(4019, [], 2, [new(69945, 255)], 2),
        new(4020, [69945], 2, [], 2),
        new(4042, [], 2, [new(69948, 2)], 2),
        new(4050, [69948], 2, [], 2),
        new(4093, [], 2, [new(69953, 3)], 2),
        new(4099, [], 2, [new(69953, 255)], 2),
        new(4100, [69953], 2, [], 2),
        new(4102, [], 2, [new(69954, 2)], 2),
        new(4200, [69954], 2, [], 2),
        new(7151, [], 2, [new(70000, 1)], 2),
        new(7157, [], 2, [new(70000, 7)], 2),
        new(8000, [70000], 2, [], 2),
    ]);

    private static readonly StoryPart AgoraMerchant = new(SundrySplendors, [new(6099, 65535)]);
    private static readonly StoryPart MowensMerchant = new(SundrySplendors, [new(5099, 65535)]);
    private static readonly StoryPart AymarkVendor = new(Eulmore, [new(10000, 65535)]);
    private static readonly StoryPart AymarkWithoutShop = new(Eulmore, [new(1, 10000)]);
    private static readonly StoryPart Cihanti = new(RadzAtHan, [new(8000, 65535)]);

    // Who stands in the Eulmore crowd 1027582 belongs to: there, then away for one step, then back.
    private static readonly StoryPart EulmoreCrowd = new(Eulmore, [new(1, 1270), new(1280, 4180), new(5040, 65535)]);

    private static readonly Dictionary<uint, string> Names = new()
    {
        [70000] = "Endwalker", [68824] = "A Taste of Honey", [69168] = "Paradise Fallen", [69945] = "Skies Aflame",
        [66949] = "Whorl of a Time", [67066] = "Judgment Bolts and Lightning", [65579] = "Fragments of Truth",
    };

    private static string Name(uint quest) => Names.GetValueOrDefault(quest, $"quest {quest}");

    private static QuestSnapshot Progress(IEnumerable<uint> done, Dictionary<uint, byte>? on = null) => new(done.ToHashSet(), on ?? []);

    // A real character on 2026-12-06: Shadowbringers and its patches done, Endwalker's story not finished.
    private static readonly uint[] Shadowbringers =
        [65643, 70058, 65964, 67205, 67895, 68089, 68721, 68823, 68824, 69158, 69167, 69168, 69169, 69190, 69313, 69602, 69913];

    [Fact]
    public void The_place_is_the_highest_step_whose_conditions_hold()
    {
        Assert.Equal(5599, StoryGate.Place(SundrySplendors, Progress(Shadowbringers)));
        Assert.Equal(6099, StoryGate.Place(SundrySplendors, Progress([.. Shadowbringers, 70000])));
        Assert.Equal(0, StoryGate.Place(SundrySplendors, Progress([])));
    }

    [Fact]
    public void The_agora_merchant_waits_for_endwalker_and_mowens_merchant_does_not()
    {
        var now = Progress(Shadowbringers);
        Assert.False(StoryGate.Live([AgoraMerchant], now));
        Assert.True(StoryGate.Live([MowensMerchant], now));
        Assert.Equal("is there only after you finish \"Endwalker\"", StoryGate.Why([AgoraMerchant], now, Name));
        Assert.True(StoryGate.Live([AgoraMerchant], Progress([.. Shadowbringers, 70000])));
        Assert.Null(StoryGate.Why([AgoraMerchant], Progress([.. Shadowbringers, 70000]), Name));
    }

    [Fact]
    public void Two_npcs_on_one_spot_take_turns()
    {
        var before = Progress([65643, 68823, 68824, 69158, 69167, 69168, 69169]);
        Assert.True(StoryGate.Live([AymarkWithoutShop], before));
        Assert.False(StoryGate.Live([AymarkVendor], before));
        var after = Progress(Shadowbringers);
        Assert.False(StoryGate.Live([AymarkWithoutShop], after));
        Assert.True(StoryGate.Live([AymarkVendor], after));
        Assert.Equal("is no longer there at this point of your story", StoryGate.Why([AymarkWithoutShop], after, Name));
    }

    [Fact]
    public void A_range_ends_before_its_end_and_the_next_range_is_named()
    {
        // Free to Sightsee done, A Taste of Honey not: place 1270, between the first two ranges.
        var gap = Progress([65643, 68823]);
        Assert.Equal(1270, StoryGate.Place(Eulmore, gap));
        Assert.False(StoryGate.Live([EulmoreCrowd], gap));
        Assert.Equal("is there only after you finish \"A Taste of Honey\"", StoryGate.Why([EulmoreCrowd], gap, Name));
        // More than a Hunch done: place 4180, the end of the second range, which is not part of it.
        var atEnd = Progress([65643, 68823, 68824, 69158]);
        Assert.False(StoryGate.Live([EulmoreCrowd], atEnd));
        Assert.Equal("is there only after you finish \"Paradise Fallen\"", StoryGate.Why([EulmoreCrowd], atEnd, Name));
    }

    [Fact]
    public void A_step_on_an_accepted_quest_counts_from_its_step_on()
    {
        uint[] done = [69913];
        Assert.Equal(1220, StoryGate.Place(RadzAtHan, Progress(done, new() { [69945] = 2 })));
        Assert.Equal(4013, StoryGate.Place(RadzAtHan, Progress(done, new() { [69945] = 3 })));
        Assert.Equal(4019, StoryGate.Place(RadzAtHan, Progress(done, new() { [69945] = 255 })));
        // A quest that is not in the journal is on no step, even for a step asking for step 0.
        Assert.False(StoryGate.Holds(new StoryStep(1, [], StoryGate.Any, [new(69945, 0)], StoryGate.Any), Progress(done)));
    }

    [Fact]
    public void While_on_endwalker_cihanti_still_waits_for_its_end()
    {
        var on = Progress([69913, 69945, 69948, 69953, 69954], new() { [70000] = 7 });
        Assert.Equal(7157, StoryGate.Place(RadzAtHan, on));
        Assert.False(StoryGate.Live([Cihanti], on));
        Assert.Equal("is there only after you finish \"Endwalker\"", StoryGate.Why([Cihanti], on, Name));
    }

    [Fact]
    public void An_all_step_needs_every_quest()
    {
        List<StoryStep> primals = StoryGate.Usable([new(1, [65575, 65643, 66130], 2, [], 2), new(100, [66949, 67066, 65579], 1, [], 2)]);
        Assert.Equal(1, StoryGate.Place(primals, Progress([65643, 66949, 67066])));
        Assert.Equal(100, StoryGate.Place(primals, Progress([65643, 66949, 67066, 65579])));
        Assert.Equal("is there only after you finish \"Whorl of a Time\", \"Judgment Bolts and Lightning\" and \"Fragments of Truth\"",
                     StoryGate.Why([new StoryPart(primals, [new(100, 65535)])], Progress([65643]), Name));
    }

    [Fact]
    public void Steps_without_quests_or_out_of_order_are_passed_over_and_unknown_operators_never_hold()
    {
        var kept = StoryGate.Usable([new(5, [1], 2, [], 2), new(6, [], 2, [], 2), new(4, [2], 2, [], 2), new(9, [3], 2, [], 2)]);
        Assert.Equal([5, 9], kept.Select(s => (int)s.Sequence));
        Assert.False(StoryGate.Holds(new StoryStep(1, [1], 3, [], 2), Progress([1])));
    }

    [Fact]
    public void An_npc_in_no_story_is_there_and_one_story_of_several_is_enough()
    {
        Assert.True(StoryGate.Live([], Progress([])));
        Assert.True(StoryGate.Live([AgoraMerchant, MowensMerchant], Progress(Shadowbringers)));
    }

    [Fact]
    public void A_step_with_both_parts_names_both()
    {
        var step = new StoryStep(10, [68824], StoryGate.Any, [new(69945, 255)], StoryGate.Any);
        Assert.Equal("after you finish \"A Taste of Honey\" and while \"Skies Aflame\" is ready to turn in", StoryGate.Condition(step, Name));
        var two = new StoryStep(10, [], StoryGate.Any, [new(69945, 1), new(70000, 4)], StoryGate.Any);
        Assert.Equal("while you are on \"Skies Aflame\" or you are on \"Endwalker\" (from its step 4)", StoryGate.Condition(two, Name));
    }

    [Fact]
    public void A_range_no_step_reaches_is_passed_over_for_the_next()
    {
        List<StoryStep> steps = StoryGate.Usable([new(1, [65643], 2, [], 2), new(400, [68824], 2, [], 2), new(1000, [70000], 2, [], 2)]);
        var part = new StoryPart(steps, [new(300, 305), new(1000, 65535)]);
        Assert.Equal(1000, StoryGate.Opening(part, 1)!.Sequence);
        Assert.Equal("is there only after you finish \"Endwalker\"", StoryGate.Why([part], Progress([65643, 68824]), Name));
    }
}
