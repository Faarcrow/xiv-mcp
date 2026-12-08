using XivMcp.Fashion;

namespace XivMcp.Tests;

/// <summary>Week 461's body hint ("Too Cool") with the Scion Adventurer's Jacket in the glamour dresser, and Jet Black on the body.</summary>
public class FashionPlateLookTests
{
    private const uint Jacket = 17492, Robe = 32547, Pajamas = 27080, Shirt = 3000;
    private const byte JetBlack = 102;
    private const int Body = GearSlots.Body;

    private static FashionCandidate WornRobe => new(Robe, "robe", PieceSource.Worn, false, 0, 1);

    private static FashionCandidate Bought(uint id = Jacket, long price = 100) => new(id, "jacket", PieceSource.Vendor, true, 0, 2, price);

    private static FashionCandidate Look(PlateBase on, byte stain = 0) => new(Jacket, "jacket", PieceSource.Plate, true, stain, 2, Base: on);

    private static readonly PlateBase Spare = new(Pajamas, "Chocobo Pajama Shirt", PieceSource.Carried);

    /// <summary>Only the body has pieces, so the score is the body's: 2 for the worn robe, 10 for a match, 12 with the week's dye.</summary>
    private static List<FashionSlot> Outfit(params FashionCandidate[] body) =>
        FashionScore.Judged.Select(slot => slot == Body ? new FashionSlot(Body, true, JetBlack, [WornRobe, .. body]) : new FashionSlot(slot, false, null, [])).ToList();

    private static FashionChoice BodyOf(FashionOutfit o) => o.Choices.Single(c => c.Slot == Body);

    private static FashionOutfit Plan(List<FashionSlot> slots, int target = 10, bool allowReplace = false) =>
        FashionPlanner.Plan(slots, target, _ => FashionPlanner.Buy + 216, allowReplace);

    [Fact]
    public void A_look_from_the_dresser_on_a_spare_piece_beats_buying_the_piece()
    {
        var body = BodyOf(Plan(Outfit(Bought(), Look(Spare))));
        Assert.Equal(PieceSource.Plate, body.Piece!.Source);
        Assert.Equal(10, body.Points);
    }

    [Fact]
    public void A_plates_look_takes_the_weeks_dye_from_the_plate()
    {
        var body = BodyOf(Plan(Outfit(Look(Spare)), target: 12));
        Assert.Equal(DyeChange.Dye, body.Dye);
        Assert.Equal(12, body.Points);
        // A stored copy already in the color needs no dye.
        Assert.Equal(DyeChange.AlreadyRight, BodyOf(Plan(Outfit(Look(Spare, JetBlack)), target: 12)).Dye);
    }

    [Fact]
    public void A_bought_base_costs_its_price_and_a_spare_one_nearly_nothing()
    {
        var spare = FashionPlanner.SourceCost(Look(Spare));
        var bought = FashionPlanner.SourceCost(Look(new PlateBase(Shirt, "shirt", PieceSource.Vendor, 50)));
        Assert.Equal(FashionPlanner.Trip + FashionPlanner.Carry, spare);
        Assert.Equal(FashionPlanner.Trip + FashionPlanner.Buy + 50, bought);
        Assert.True(bought < FashionPlanner.SourceCost(Bought()) + FashionPlanner.Buy);
    }

    [Fact]
    public void The_gear_sets_own_piece_only_takes_a_look_once_the_player_may_be_asked()
    {
        var onRobe = Look(new PlateBase(Robe, "robe", PieceSource.Worn));
        Assert.False(Plan(Outfit(onRobe)).ReachesTarget);
        var body = BodyOf(Plan(Outfit(onRobe), allowReplace: true));
        Assert.True(body.Piece!.ReplacesLook);
        // Anything else that reaches the score comes first.
        Assert.Equal(PieceSource.Vendor, BodyOf(Plan(Outfit(onRobe, Bought()), allowReplace: true)).Piece!.Source);
    }

    [Fact]
    public void The_plan_says_where_the_look_goes_and_what_a_bought_base_costs()
    {
        var spare = Plan(Outfit(Look(Spare)));
        Assert.Equal("plate, on your spare Chocobo Pajama Shirt", FashionOutfitText.Table(spare, _ => null, 50_000).Rows.Single()[2].Text);
        var bought = Plan(Outfit(Look(new PlateBase(Shirt, "Cotton Shirt", PieceSource.Vendor, 50))));
        Assert.Equal(50, FashionOutfitText.PiecesGil(bought));
        var row = FashionOutfitText.Table(bought, _ => null, 50_000).Rows.Single();
        Assert.Equal(["plate, on a Cotton Shirt bought for it", $"50 {Permissions.PromptText.GilIcon}"], row.Skip(2).Take(2).Select(c => c.Text));
    }

    [Fact]
    public void A_spare_ring_is_not_a_plates_base_on_one_hand_and_the_ring_on_the_other()
    {
        const uint SpareRing = 4000, Look = 4100, Bought = 4200;
        var spare = new PlateBase(SpareRing, "spare ring", PieceSource.Carried);
        // Right hand hinted: the look on the spare ring. Left hand empty: the spare ring itself, or one to buy.
        var slots = FashionScore.Judged.Select(slot => slot switch
        {
            GearSlots.RingRight => new FashionSlot(slot, true, null, [new FashionCandidate(Look, "look", PieceSource.Plate, true, 0, 0, Base: spare)]),
            GearSlots.RingLeft => new FashionSlot(slot, false, null,
                [new FashionCandidate(SpareRing, "spare ring", PieceSource.Carried, false, 0, 0), new FashionCandidate(Bought, "bought ring", PieceSource.Vendor, false, 0, 0, 50)]),
            _ => new FashionSlot(slot, false, null, [new FashionCandidate((uint)(100 + slot), "worn", PieceSource.Worn, false, 0, 0)]),
        }).ToList();
        var outfit = FashionPlanner.Plan(slots, 100, _ => FashionPlanner.Buy);
        var right = outfit.Choices.Single(c => c.Slot == GearSlots.RingRight);
        var left = outfit.Choices.Single(c => c.Slot == GearSlots.RingLeft);
        Assert.Equal(PieceSource.Plate, right.Piece!.Source);
        Assert.Equal(Bought, left.Piece!.ItemId);
    }
}

