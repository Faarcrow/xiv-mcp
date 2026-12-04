using XivMcp.Fashion;

namespace XivMcp.Tests;

public class GlamourPlateTests
{
    private const uint Jacket = 17492, Boots = 17494;
    private const byte SootBlack = 6, JetBlack = 102;

    private static List<IReadOnlyList<PlateEntry>> Plates(params (int Plate, int Slot, PlateEntry Entry)[] used)
    {
        var plates = Enumerable.Range(0, GlamourPlates.Count).Select(_ => new PlateEntry[12]).ToList();
        foreach (var (plate, slot, entry) in used) plates[plate - 1][slot] = entry;
        return plates.Cast<IReadOnlyList<PlateEntry>>().ToList();
    }

    private static PlateEntry[] Holding(int slot, PlateEntry entry)
    {
        var plate = new PlateEntry[12];
        plate[slot] = entry;
        return plate;
    }

    private static readonly PlateEntry JacketLook = new(Jacket, 0, 0), BootsLook = new(Boots, 0, 0);

    [Fact]
    public void The_players_chosen_plate_is_used_whatever_it_holds()
    {
        Assert.Equal((7, PlateAsk.No), GlamourPlates.Choose(Plates((7, 3, BootsLook)), null, setting: 7, own: null, ownLooks: null));
    }

    [Fact]
    public void Without_a_chosen_plate_the_last_empty_one_is_used()
    {
        Assert.Equal((20, PlateAsk.No), GlamourPlates.Choose(Plates((1, 3, BootsLook)), null, 0, null, null));
        Assert.Equal((19, PlateAsk.No), GlamourPlates.Choose(Plates((20, 3, BootsLook)), null, 0, null, null));
    }

    [Fact]
    public void The_plate_xiv_mcp_wrote_is_used_again_while_it_holds_what_was_written_dyes_included()
    {
        Assert.Equal((20, PlateAsk.No), GlamourPlates.Choose(Plates((20, 3, JacketLook)), null, 0, own: 20, ownLooks: Holding(3, JacketLook)));
        // The player changed it since: another look, or the same look dyed. It is theirs now.
        Assert.Equal((19, PlateAsk.No), GlamourPlates.Choose(Plates((20, 3, BootsLook)), null, 0, own: 20, ownLooks: Holding(3, JacketLook)));
        Assert.Equal((19, PlateAsk.No), GlamourPlates.Choose(Plates((20, 3, JacketLook with { Stain0 = SootBlack })), null, 0, 20, Holding(3, JacketLook)));
        // An HQ copy's look is the same look.
        Assert.Equal((20, PlateAsk.No), GlamourPlates.Choose(Plates((20, 3, new PlateEntry(1_000_000 + Jacket, 0, 0))), null, 0, 20, Holding(3, JacketLook)));
    }

    [Fact]
    public void With_every_plate_in_use_plate_20_is_only_written_once_the_player_approves()
    {
        var full = Plates(Enumerable.Range(1, 20).Select(p => (p, 3, BootsLook)).ToArray());
        Assert.Equal((20, PlateAsk.AllInUse), GlamourPlates.Choose(full, null, 0, null, null));
    }

    [Fact]
    public void A_plate_asked_for_by_number_is_only_asked_about_when_it_is_the_players()
    {
        var plates = Plates((5, 3, BootsLook), (20, 3, JacketLook));
        Assert.Equal((5, PlateAsk.NamedInUse), GlamourPlates.Choose(plates, requested: 5, 0, null, null));
        Assert.Equal((6, PlateAsk.No), GlamourPlates.Choose(plates, requested: 6, 0, null, null));
        Assert.Equal((5, PlateAsk.No), GlamourPlates.Choose(plates, requested: 5, setting: 5, null, null));
        Assert.Equal((20, PlateAsk.No), GlamourPlates.Choose(plates, requested: 20, 0, own: 20, ownLooks: Holding(3, JacketLook)));
    }

    [Theory]
    [InlineData("body", GearSlots.Body)]
    [InlineData("weapon", GearSlots.MainHand)]
    [InlineData("left_ring", GearSlots.RingLeft)]
    [InlineData("right ring", GearSlots.RingRight)]
    [InlineData("ring", GearSlots.RingRight)]
    public void Plate_slots_are_named_like_gear_slots(string name, int gearSlot)
    {
        Assert.Equal(gearSlot, GlamourPlates.Slots[GlamourPlates.SlotNamed(name)]);
    }

    [Fact]
    public void A_plate_has_no_waist_or_soul_crystal_slot_and_follows_the_games_order()
    {
        Assert.Throws<ArgumentException>(() => GlamourPlates.SlotNamed("waist"));
        Assert.Equal(-1, GlamourPlates.SlotOf(GearSlots.SoulCrystal));
        Assert.Equal(5, GlamourPlates.SlotOf(GearSlots.Legs));
        Assert.Equal([GearSlots.RingRight, GearSlots.RingLeft], GlamourPlates.Slots[10..]);
    }

    [Fact]
    public void Only_a_channel_that_changes_to_another_color_uses_a_dye()
    {
        Assert.Equal([58], GlamourPlates.DyesUsed(0, 0, 58, 0));
        Assert.Empty(GlamourPlates.DyesUsed(58, 0, 58, 0));
        Assert.Equal([29, 58], GlamourPlates.DyesUsed(1, 2, 29, 58));
        Assert.Empty(GlamourPlates.DyesUsed(1, 2, 0, 0));
    }

    private const uint Spectrum = 52254, GeneralJetBlack = 13115;

    private static IReadOnlyList<uint> DyeItems(byte color) => color == JetBlack ? [GeneralJetBlack] : [Spectrum];

    [Fact]
    public void Dyes_are_taken_stack_by_stack_counting_what_earlier_channels_took()
    {
        var (taken, missing) = GlamourPlates.AllocateDyes([(0, 0, SootBlack, 0), (0, 0, SootBlack, SootBlack)], DyeItems,
            [new DyeStack(Spectrum, 1), new DyeStack(Spectrum, 5)]);
        Assert.Empty(missing);
        Assert.Equal(0, taken[(0, 0)]);
        Assert.Equal(1, taken[(1, 0)]);
        Assert.Equal(1, taken[(1, 1)]);
    }

    [Fact]
    public void A_channel_that_keeps_its_color_takes_no_dye_and_a_missing_color_is_named()
    {
        var (taken, missing) = GlamourPlates.AllocateDyes([(SootBlack, 0, SootBlack, JetBlack)], DyeItems, [new DyeStack(Spectrum, 3)]);
        Assert.Empty(taken);
        Assert.Equal([(0, 1, JetBlack)], missing);
    }
}

public class EquipLookTests
{
    [Fact]
    public void Any_copy_matches_without_a_look_and_none_wants_a_copy_without_a_glamour()
    {
        Assert.True(EquipLook.Matches(17492, null));
        Assert.True(EquipLook.Matches(0, EquipLook.None));
        Assert.False(EquipLook.Matches(17492, EquipLook.None));
    }

    [Fact]
    public void A_look_matches_the_copy_showing_it_also_from_an_hq_item()
    {
        Assert.True(EquipLook.Matches(17492, 17492));
        Assert.True(EquipLook.Matches(1_017_492, 17492));
        Assert.False(EquipLook.Matches(0, 17492));
        Assert.False(EquipLook.Matches(22510, 17492));
    }

    [Fact]
    public void For_a_plates_base_an_undyed_copy_comes_first()
    {
        Assert.True(EquipLook.Rank(EquipLook.None, 0, 0) < EquipLook.Rank(EquipLook.None, 6, 0));
        Assert.Equal(EquipLook.Rank(null, 6, 0), EquipLook.Rank(null, 0, 0));
    }
}

