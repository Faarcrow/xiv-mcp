using System;
using XivMcp.Inventory;

namespace XivMcp.Tests;

public class WholeStacksTests
{
    private static readonly int[] Stacks = [999, 999, 352, 40];

    [Fact]
    public void Without_a_quantity_every_stack_goes()
    {
        Assert.Equal([3, 2, 0, 1], WholeStacks.Pick(Stacks, quantity: null, keep: 0));
    }

    [Fact]
    public void Keeping_some_leaves_whole_stacks_behind()
    {
        // Small stacks go first, so the large ones stay.
        Assert.Equal([3, 2], WholeStacks.Pick(Stacks, quantity: null, keep: 1000));
        Assert.Empty(WholeStacks.Pick(Stacks, quantity: null, keep: 5000));
    }

    [Fact]
    public void A_quantity_is_never_exceeded()
    {
        Assert.Equal([3, 2], WholeStacks.Pick(Stacks, quantity: 500, keep: 0));
        Assert.Equal([3], WholeStacks.Pick(Stacks, quantity: 45, keep: 0));
        Assert.Empty(WholeStacks.Pick(Stacks, quantity: 10, keep: 0));
    }

    [Fact]
    public void Nonsense_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WholeStacks.Pick(Stacks, quantity: 0, keep: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => WholeStacks.Pick(Stacks, quantity: null, keep: -1));
    }

    private static readonly SlotContent Planned = new(ItemId: 5057, Hq: false, Quantity: 40);

    [Fact]
    public void A_slot_that_still_holds_the_planned_stack_may_go()
    {
        Assert.Null(WholeStacks.Changed(Planned, new SlotContent(5057, false, 40)));
    }

    [Fact]
    public void A_slot_the_player_changed_meanwhile_is_left_alone()
    {
        // The approval prompt can stay open for minutes: the player may sort, move, use or split the stack meanwhile.
        Assert.Equal("the slot is empty now", WholeStacks.Changed(Planned, null));
        Assert.Equal("the slot is empty now", WholeStacks.Changed(Planned, new SlotContent(0, false, 0)));
        Assert.Equal("another item is in the slot now", WholeStacks.Changed(Planned, new SlotContent(5058, false, 40)));
        Assert.Equal("the slot holds the high-quality one now", WholeStacks.Changed(Planned, new SlotContent(5057, true, 40)));
        Assert.Equal("the slot holds the normal-quality one now", WholeStacks.Changed(Planned with { Hq = true }, new SlotContent(5057, false, 40)));
        Assert.Equal("the slot holds 12 now, not 40", WholeStacks.Changed(Planned, new SlotContent(5057, false, 12)));
        Assert.Equal("the slot holds 99 now, not 40", WholeStacks.Changed(Planned, new SlotContent(5057, false, 99)));
    }
}
