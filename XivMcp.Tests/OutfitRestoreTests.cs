using XivMcp.Fashion;
using XivMcp.Gear;
using Piece = XivMcp.Gear.OutfitRestore.Piece;

namespace XivMcp.Tests;

public class OutfitRestoreTests
{
    private sealed record Held(string Where, Piece Piece);

    [Fact]
    public void The_weapon_goes_back_first_then_the_soul_crystal_then_the_rest()
    {
        int[] slots = [GearSlots.Body, GearSlots.SoulCrystal, GearSlots.Head, GearSlots.MainHand, GearSlots.OffHand];
        Assert.Equal([GearSlots.MainHand, GearSlots.SoulCrystal, GearSlots.OffHand, GearSlots.Head, GearSlots.Body], OutfitRestore.Order(slots, s => s));
    }

    [Fact]
    public void The_very_copy_with_its_glamour_and_dyes_is_put_back()
    {
        // Two Chocobo Pajama Shirts: one plain, one showing a glamour. The one worn before had the glamour.
        var want = new Piece(GearSlots.Body, 100, Glamour: 200, Stain: 5);
        var held = new[] { new Held("plain", new Piece(0, 100)), new Held("glamoured", new Piece(0, 100, Glamour: 200, Stain: 5)) };
        Assert.Equal("glamoured", OutfitRestore.Best(want, held, h => h.Piece)!.Where);
    }

    [Fact]
    public void Without_the_very_copy_the_same_quality_comes_first_then_any_copy()
    {
        var want = new Piece(GearSlots.Head, 100, Hq: true, Stain: 5);
        Assert.Equal("hq", OutfitRestore.Best(want, [new Held("nq", new Piece(0, 100)), new Held("hq", new Piece(0, 100, Hq: true))], h => h.Piece)!.Where);
        Assert.Equal("nq", OutfitRestore.Best(want, [new Held("other", new Piece(0, 101, Hq: true)), new Held("nq", new Piece(0, 100))], h => h.Piece)!.Where);
        Assert.Null(OutfitRestore.Best(want, [new Held("other", new Piece(0, 101))], h => h.Piece));
    }

    [Fact]
    public void A_piece_with_other_dyes_is_not_the_same()
    {
        var want = new Piece(GearSlots.Feet, 100, Stain: 5, Stain2: 6);
        Assert.True(OutfitRestore.Same(want, want));
        Assert.False(OutfitRestore.Same(want, want with { Stain2 = 0 }));
        Assert.False(OutfitRestore.Same(want, want with { Glamour = 3 }));
        Assert.False(OutfitRestore.Same(want, null));
    }

    [Fact]
    public void Only_pieces_the_armoury_chest_did_not_hold_before_go_to_the_bags()
    {
        // Before: the Sage set's robe (1) in the armoury chest, the Dancer outfit (2) worn, a ring (3) in the armoury chest and one worn.
        var before = new Dictionary<uint, int> { [1] = 1, [2] = 1, [3] = 2 };
        // After changing back: the robe is back in the armoury chest, the outfit is worn, and the armoury chest also holds a bought
        // hat (4), a second ring (3) taken from the bags, and the plate's base (5) that was thrown away is gone.
        var armoury = new Dictionary<uint, int> { [1] = 1, [3] = 2, [4] = 1 };
        var worn = new Dictionary<uint, int> { [2] = 1, [3] = 1 };
        Assert.Equal(new Dictionary<uint, int> { [3] = 1, [4] = 1 }, OutfitRestore.ToBags(before, armoury, worn));
    }

    [Fact]
    public void A_piece_still_worn_because_it_could_not_be_put_back_is_not_counted_twice()
    {
        // The bought hat (4) is still worn and one copy is in the armoury chest: only that copy can move.
        var bags = OutfitRestore.ToBags(new Dictionary<uint, int>(), new Dictionary<uint, int> { [4] = 1 }, new Dictionary<uint, int> { [4] = 1 });
        Assert.Equal(1, bags[4]);
    }

    [Theory]
    [InlineData("MainHand", GearSlots.MainHand)]
    [InlineData("soulcrystal", GearSlots.SoulCrystal)]
    [InlineData("LeftRing", GearSlots.RingLeft)]
    [InlineData("left_ring", GearSlots.RingLeft)]
    [InlineData("7", GearSlots.Feet)]
    public void Slots_are_read_by_the_names_tools_report(string name, int slot)
    {
        Assert.Equal(slot, OutfitRestore.SlotOf(name));
    }
}

/// <summary>restore_outfit takes only a snapshot as complete_fashion_report makes it: a partial or empty one would strip slots or empty the armoury chest.</summary>
public class OutfitSnapshotCheckTests
{
    private static readonly Piece Weapon = new(GearSlots.MainHand, 100);
    private static readonly Piece Head = new(GearSlots.Head, 200);

    [Fact]
    public void A_snapshot_with_the_weapon_and_every_worn_item_counted_is_fine()
    {
        Assert.Null(OutfitRestore.SnapshotProblem([Weapon, Head], new Dictionary<uint, int> { [100] = 1, [200] = 1, [300] = 2 }));
    }

    [Fact]
    public void An_outfit_without_a_weapon_is_refused()
    {
        Assert.NotNull(OutfitRestore.SnapshotProblem([Head], new Dictionary<uint, int> { [200] = 1 }));
    }

    [Fact]
    public void An_empty_held_before_is_refused()
    {
        Assert.NotNull(OutfitRestore.SnapshotProblem([Weapon], new Dictionary<uint, int>()));
    }

    [Fact]
    public void A_held_before_that_misses_a_worn_item_is_refused()
    {
        Assert.NotNull(OutfitRestore.SnapshotProblem([Weapon, Head], new Dictionary<uint, int> { [100] = 1 }));
    }

    [Fact]
    public void Without_held_before_only_the_outfit_is_checked()
    {
        Assert.Null(OutfitRestore.SnapshotProblem([Weapon], null));
    }
}
