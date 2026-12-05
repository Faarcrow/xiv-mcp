using XivMcp.Deliveries;

namespace XivMcp.Tests;

public class ExpertDeliveryTests
{
    // Read from the list on 2026-12-05: the Afflatus Hatchet in the second bag (InventoryType 1, slot 1) and armoury pieces (3500 is
    // ArmoryMainHand, 3300 ArmoryRings); "Hide Armoury Chest Items" listed only the hatchet.
    private static readonly ExpertEntry Hatchet = new(39834, 1, 1, true, 1929);
    private static readonly ExpertEntry Pistol = new(32505, 3500, 0, true, 1778);
    private static readonly ExpertEntry Ring = new(4549, 0, 7, true, 600);
    private static readonly HashSet<uint> NoGearsets = [];

    [Fact]
    public void The_shown_rows_follow_the_filter_and_must_match_the_window()
    {
        ExpertEntry[] ordered = [Pistol, Hatchet, Ring];
        Assert.Equal([Hatchet, Ring], ExpertDelivery.Shown(ordered, [39834, 4549], (int)ExpertDelivery.Filter.HideArmouryChestItems, NoGearsets));
        Assert.Equal(ordered, ExpertDelivery.Shown(ordered, [32505, 39834, 4549], (int)ExpertDelivery.Filter.ShowAll, NoGearsets));
        Assert.Equal([Pistol, Hatchet], ExpertDelivery.Shown(ordered, [32505, 39834], (int)ExpertDelivery.Filter.HideGearSetItems, new HashSet<uint> { 4549 }));
        Assert.Null(ExpertDelivery.Shown(ordered, [39834], (int)ExpertDelivery.Filter.HideArmouryChestItems, NoGearsets)); // the window lists something else
        Assert.Null(ExpertDelivery.Shown(ordered, [39834, 4549], 7, NoGearsets)); // a filter XIV MCP doesn't know
    }

    [Fact]
    public void The_armoury_chest_is_told_by_where_the_copy_sits()
    {
        Assert.True(Pistol.InArmoury);
        Assert.True((Pistol with { Container = 3300 }).InArmoury);
        Assert.False(Hatchet.InArmoury);
        Assert.False((Hatchet with { Container = 1000 }).InArmoury); // equipped
    }

    [Fact]
    public void Only_bag_items_no_gear_set_uses_go()
    {
        var (handIn, left) = ExpertDelivery.Plan([Pistol, Hatchet, Ring], new HashSet<uint> { 4549 }, seals: 41_121, maxSeals: 90_000);
        Assert.Equal([Hatchet], handIn);
        Assert.Contains(left, l => l.Entry == Pistol && l.Why.Contains("not in the bags"));
        Assert.Contains(left, l => l.Entry == Ring && l.Why.Contains("gear set"));
    }

    [Fact]
    public void The_seal_cap_stops_the_list()
    {
        var second = Hatchet with { Slot = 2 };
        var (handIn, left) = ExpertDelivery.Plan([Hatchet, second, Ring], NoGearsets, seals: 87_000, maxSeals: 90_000);
        Assert.Equal([Hatchet, Ring], handIn); // 87,000 + 1,929 = 88,929; the second hatchet would pass 90,000, the ring still fits
        Assert.Contains("cap", Assert.Single(left).Why);
    }

    [Fact]
    public void Items_the_game_does_not_take_now_are_left()
    {
        var (handIn, left) = ExpertDelivery.Plan([Hatchet with { TurnInAvailable = false }], NoGearsets, 0, 90_000);
        Assert.Empty(handIn);
        Assert.Contains("doesn't take it", Assert.Single(left).Why);
    }

    [Fact]
    public void A_row_is_found_by_item_container_and_slot()
    {
        var other = Hatchet with { Container = 2 };
        Assert.Equal(1, ExpertDelivery.RowOf([other, Hatchet], Hatchet));
        Assert.Equal(-1, ExpertDelivery.RowOf([other], Hatchet));
    }
}
