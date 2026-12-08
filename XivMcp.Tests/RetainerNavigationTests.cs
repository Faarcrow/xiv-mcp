using System;
using XivMcp.Ui;

namespace XivMcp.Tests;

public class RetainerNavigationTests
{
    private static readonly RetainerScreen Away = new();
    private static readonly RetainerScreen List = new() { AtBell = true, ListOpen = true };

    private static RetainerScreen Menu(string retainer) => new() { AtBell = true, Active = retainer, MenuShown = true };

    private static RetainerScreen Inventory(string retainer, bool loaded = true) =>
        new() { AtBell = true, Active = retainer, InventoryShown = true, InventoryLoaded = loaded };

    // As the game shows them: her inventory beside the list of her items, the player's (not a retainer window) beside the other.
    private static RetainerScreen SellList(string retainer, SellListKind kind) =>
        new() { AtBell = true, Active = retainer, SellListShown = true, SellList = kind, InventoryShown = kind == SellListKind.Retainer, InventoryLoaded = true };

    private static RetainerAction Next(RetainerScreen s, RetainerTarget t) => RetainerNavigation.Next(s, t).Action;

    [Fact]
    public void AwayFromTheBellTheBellIsUsed()
    {
        Assert.Equal(RetainerAction.UseBell, Next(Away, RetainerTarget.List));
        Assert.Equal(RetainerAction.UseBell, Next(Away, RetainerTarget.Menu("Vesper")));
    }

    [Fact]
    public void AwayIsReachedAwayFromTheBell() => Assert.Equal(RetainerAction.Done, Next(Away, RetainerTarget.Away));

    [Fact]
    public void AtTheBellWithoutTheListItsArrivalIsAwaited()
    {
        var opening = new RetainerScreen { AtBell = true };
        Assert.Equal(RetainerAction.Wait, Next(opening, RetainerTarget.List));
        Assert.Equal(RetainerAction.Wait, Next(opening, RetainerTarget.Inventory("Kestrel")));
        Assert.Equal(RetainerAction.Wait, Next(opening, RetainerTarget.Away));
    }

    [Fact]
    public void FromTheListTheRetainerIsPicked() => Assert.Equal(RetainerAction.PickRetainer, Next(List, RetainerTarget.Inventory("Vesper")));

    [Fact]
    public void APickIsRepeatedOnlyWhenTheListStaysUp()
    {
        Assert.Equal(RetainerAction.Wait, Next(List with { SincePick = TimeSpan.FromSeconds(1) }, RetainerTarget.Menu("Vesper")));
        Assert.Equal(RetainerAction.PickRetainer, Next(List with { SincePick = TimeSpan.FromSeconds(3.5) }, RetainerTarget.Menu("Vesper")));
    }

    [Fact]
    public void TheListIsClosedToLeave() => Assert.Equal(RetainerAction.CloseList, Next(List, RetainerTarget.Away));

    [Fact]
    public void TheGreetingIsAdvanced() =>
        Assert.Equal(RetainerAction.AdvanceTalk, Next(new RetainerScreen { AtBell = true, Active = "Vesper", TalkShown = true }, RetainerTarget.Inventory("Vesper")));

    [Fact]
    public void TheMenuOpensTheInventory() => Assert.Equal(RetainerAction.OpenInventory, Next(Menu("Vesper"), RetainerTarget.Inventory("Vesper")));

    [Fact]
    public void AnInventoryStillLoadingIsAwaited() => Assert.Equal(RetainerAction.Wait, Next(Inventory("Vesper", loaded: false), RetainerTarget.Inventory("Vesper")));

    [Fact]
    public void TheOpenInventoryIsReached() => Assert.Equal(RetainerAction.Done, Next(Inventory("Vesper"), RetainerTarget.Inventory("Vesper")));

    [Fact]
    public void AskingForTheMenuWithTheInventoryOpenClosesTheInventory()
    {
        // The bug this replaces: the old opener took "her inventory is open" for "her menu is shown".
        Assert.Equal(RetainerAction.CloseInventory, Next(Inventory("Vesper"), RetainerTarget.Menu("Vesper")));
        Assert.Equal(RetainerAction.CloseInventory, Next(Inventory("Vesper"), RetainerTarget.SellList("Vesper", SellListKind.Bags)));
    }

    [Fact]
    public void TheMenuOpensTheSellListWithTheAskedEntry()
    {
        var step = RetainerNavigation.Next(Menu("Kestrel"), RetainerTarget.SellList("Kestrel", SellListKind.Retainer));
        Assert.Equal(RetainerAction.OpenSellList, step.Action);
        Assert.Equal(SellListKind.Retainer, step.Kind);
    }

    [Fact]
    public void TheSellListIsKeptWhenItIsTheOneAskedFor() =>
        Assert.Equal(RetainerAction.Done, Next(SellList("Kestrel", SellListKind.Bags), RetainerTarget.SellList("Kestrel", SellListKind.Bags)));

    [Fact]
    public void AnotherSellListIsClosedFirst()
    {
        Assert.Equal(RetainerAction.CloseSellList, Next(SellList("Kestrel", SellListKind.Retainer), RetainerTarget.SellList("Kestrel", SellListKind.Bags)));
        Assert.Equal(RetainerAction.CloseSellList, Next(SellList("Kestrel", SellListKind.Bags), RetainerTarget.Menu("Kestrel")));
        Assert.Equal(RetainerAction.CloseSellList, Next(SellList("Kestrel", SellListKind.Bags), RetainerTarget.Inventory("Kestrel")));
    }

    [Fact]
    public void AWindowInFrontIsClosedFirst()
    {
        var pricing = SellList("Vesper", SellListKind.Bags) with { Covering = "RetainerSell" };
        var step = RetainerNavigation.Next(pricing, RetainerTarget.SellList("Vesper", SellListKind.Bags));
        Assert.Equal(RetainerAction.CloseWindow, step.Action);
        Assert.Equal("RetainerSell", step.Window);
    }

    [Fact]
    public void AnotherRetainerIsDismissedOnTheWay()
    {
        var target = RetainerTarget.Inventory("Kestrel");
        Assert.Equal(RetainerAction.CloseSellList, Next(SellList("Vesper", SellListKind.Bags), target));
        Assert.Equal(RetainerAction.CloseInventory, Next(Inventory("Vesper"), target));
        Assert.Equal(RetainerAction.Quit, Next(Menu("Vesper"), target));
        Assert.Equal(RetainerAction.AdvanceTalk, Next(new RetainerScreen { AtBell = true, Active = "Vesper", TalkShown = true }, target));
        Assert.Equal(RetainerAction.PickRetainer, Next(List, target));
    }

    [Fact]
    public void LeavingTheBellDismissesTheRetainerFirst()
    {
        Assert.Equal(RetainerAction.CloseInventory, Next(Inventory("Vesper"), RetainerTarget.Away));
        Assert.Equal(RetainerAction.Quit, Next(Menu("Vesper"), RetainerTarget.List));
    }

    [Fact]
    public void RetainerNamesMatchWhateverTheCase() => Assert.Equal(RetainerAction.Done, Next(Menu("Vesper"), RetainerTarget.Menu("vesper")));

    [Fact]
    public void AQuestionIsAnsweredBeforeAnythingElse() =>
        Assert.Equal(RetainerAction.AnswerYesNo, Next(Menu("Vesper") with { YesNoShown = true, MenuShown = false }, RetainerTarget.List));

    [Fact]
    public void NothingIsDoneFasterThanAPlayer()
    {
        var justActed = Menu("Vesper") with { SinceAction = TimeSpan.FromMilliseconds(300) };
        Assert.Equal(RetainerAction.Wait, Next(justActed, RetainerTarget.Inventory("Vesper")));
        Assert.Equal(RetainerAction.Done, Next(justActed, RetainerTarget.Menu("Vesper")));
    }

    [Fact]
    public void ARetainerPlaceNeedsARetainer() =>
        Assert.Throws<ArgumentException>(() => RetainerNavigation.Next(List, new RetainerTarget(RetainerPlace.Menu)));

    [Fact]
    public void AGoodbyeWithoutARetainerIsAdvanced() =>
        Assert.Equal(RetainerAction.AdvanceTalk, Next(new RetainerScreen { AtBell = true, TalkShown = true }, RetainerTarget.List));

    private static readonly RetainerScreen AtChest = new() { AtBell = true, ChestShown = true };

    [Fact]
    public void TheChestIsClosedOnlyWithABellWithinReach()
    {
        Assert.Equal(RetainerAction.CloseChest, Next(AtChest with { BellInReach = true }, RetainerTarget.Menu("Vesper")));
        var step = RetainerNavigation.Next(AtChest, RetainerTarget.Menu("Vesper"));
        Assert.Equal(RetainerAction.Stop, step.Action);
        Assert.Contains("left open", step.Reason);
        Assert.Equal(RetainerAction.Stop, Next(AtChest, RetainerTarget.List));
    }

    [Fact]
    public void LeavingTheBellLeavesTheChestAlone()
    {
        Assert.Equal(RetainerAction.Done, Next(AtChest, RetainerTarget.Away));
        Assert.Equal(RetainerAction.Done, Next(AtChest with { Covering = "ContextMenu", BellInReach = true }, RetainerTarget.Away));
    }

    [Fact]
    public void ABellWithoutAWindowIsGivenAMomentThenGivenUp()
    {
        var bare = new RetainerScreen { AtBell = true, BareFor = TimeSpan.FromSeconds(2) };
        Assert.Equal(RetainerAction.Wait, Next(bare, RetainerTarget.Menu("Vesper")));
        Assert.Equal(RetainerAction.Stop, Next(bare with { BareFor = TimeSpan.FromSeconds(6) }, RetainerTarget.Menu("Vesper")));
        // Leaving waits as long for the game to let go, then leaves the rest to recovery.
        Assert.Equal(RetainerAction.Wait, Next(bare, RetainerTarget.Away));
        Assert.Equal(RetainerAction.Stop, Next(bare with { BareFor = TimeSpan.FromSeconds(6) }, RetainerTarget.Away));
    }

    [Fact]
    public void ADialogueAwayFromTheBellIsNeverClickedThrough()
    {
        var story = new RetainerScreen { TalkShown = true };
        Assert.Equal(RetainerAction.UseBell, Next(story, RetainerTarget.List));
        Assert.Equal(RetainerAction.Done, Next(story, RetainerTarget.Away));
    }

    [Fact]
    public void AMarketListJustOpenedWaitsForTheWindowBesideIt()
    {
        // "Sell items in your retainer's inventory" picked; her inventory not shown yet, so it reads as the bags' list.
        var justOpened = SellList("Kestrel", SellListKind.Bags) with { SinceAction = TimeSpan.FromSeconds(1) };
        Assert.Equal(RetainerAction.Wait, Next(justOpened, RetainerTarget.SellList("Kestrel", SellListKind.Retainer)));
        Assert.Equal(RetainerAction.CloseSellList, Next(justOpened with { SinceAction = TimeSpan.FromSeconds(3) }, RetainerTarget.SellList("Kestrel", SellListKind.Retainer)));
    }

    [Fact]
    public void OnAnotherWorldTheBellIsNotUsed()
    {
        var visiting = new RetainerScreen { VisitingWorld = "Twintania", HomeWorld = "Odin" };
        var step = RetainerNavigation.Next(visiting, RetainerTarget.Menu("Vesper"));
        Assert.Equal(RetainerAction.Stop, step.Action);
        Assert.Contains("home world (Odin)", step.Reason);
        Assert.Contains("visiting Twintania", step.Reason);
        Assert.Equal(RetainerAction.Done, Next(visiting, RetainerTarget.Away));
    }
}
