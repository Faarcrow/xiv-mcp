using XivMcp.CustomDeliveries;

namespace XivMcp.Tests;

public class HandOverPlannerTests
{
    private static readonly DateTime T0 = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    // Ehll Tou's menu as the game shows it once she has deliveries left.
    private static readonly string[] Menu = ["Make a delivery (6 remaining).", "Learn about custom deliveries.", "Nothing."];

    private static HandOverPlanner Planner() => new("Ehll Tou", "Make a delivery");

    private static HandOverLook Free(float? distance = 5f) =>
        new(false, false, false, false, false, -1, false, false, false, null, false, distance);

    [Fact]
    public void Next_to_the_client_it_talks_to_them()
    {
        Assert.Equal(HandOverAction.TalkToClient, Planner().Next(Free(), T0).Action);
    }

    [Fact]
    public void The_client_at_the_reach_the_route_stops_in_is_talked_to()
    {
        // MappingTheRealm stops where the game says the client is in reach: 6.48 yalms across the ground at Baderon.
        Assert.Equal(HandOverAction.TalkToClient, Planner().Next(Free(6.5f), T0).Action);
    }

    [Fact]
    public void A_client_out_of_reach_or_not_loaded_fails_with_why()
    {
        var far = Planner().Next(Free(HandOverPlanner.Reach + 1), T0);
        Assert.Equal(HandOverAction.Failed, far.Action);
        Assert.Contains("not next to Ehll Tou", far.Problem);
        Assert.Contains("not nearby", Planner().Next(Free(null), T0).Problem);
    }

    [Fact]
    public void The_menu_entry_is_picked_by_its_text_wherever_it_stands()
    {
        // Zhloe Aliapoh can also be glamoured: the delivery entry is not always first, and a client's menu may change.
        var step = Planner().Next(Free() with { Menu = ["Cast glamour on Ehll Tou.", .. Menu] }, T0);
        Assert.Equal(HandOverAction.PickMenuEntry, step.Action);
        Assert.Equal(1, step.Index);
    }

    [Fact]
    public void A_menu_without_the_delivery_entry_fails()
    {
        var step = Planner().Next(Free() with { Menu = ["Learn about custom deliveries.", "Nothing."] }, T0);
        Assert.Equal(HandOverAction.Failed, step.Action);
        Assert.Contains("Make a delivery", step.Problem);
    }

    [Fact]
    public void The_entry_text_is_the_game_line_up_to_the_remaining_count()
    {
        // The game's line has the count as a placeholder, which reads as nothing in the data.
        Assert.Equal("Make a delivery", HandOverPlanner.EntryText("Make a delivery ( remaining)."));
        Assert.Equal(0, HandOverPlanner.MenuEntry(Menu, HandOverPlanner.EntryText("Make a delivery ( remaining).")));
        Assert.Equal("\u7D0D\u54C1\u3059\u308B", HandOverPlanner.EntryText("\u7D0D\u54C1\u3059\u308B\uFF08\u6B8B\u308A\u56DE\uFF09"));
    }

    [Fact]
    public void A_window_just_acted_on_gets_time_to_answer()
    {
        var planner = Planner();
        var look = Free() with { Menu = Menu };
        Assert.Equal(HandOverAction.PickMenuEntry, planner.Next(look, T0).Action);
        Assert.Equal(HandOverAction.Wait, planner.Next(look, T0.AddSeconds(1)).Action);
        Assert.Equal(HandOverAction.PickMenuEntry, planner.Next(look, T0 + HandOverPlanner.Settle).Action);
    }

    [Fact]
    public void Each_window_gets_three_tries()
    {
        var planner = Planner();
        var look = Free();
        for (var i = 0; i < HandOverPlanner.MaxTries; i++)
            Assert.Equal(HandOverAction.TalkToClient, planner.Next(look, T0.AddSeconds(2 * i)).Action);
        var last = planner.Next(look, T0.AddSeconds(2 * HandOverPlanner.MaxTries));
        Assert.Equal(HandOverAction.Failed, last.Action);
        Assert.Contains("did not open the delivery window", last.Problem);
    }

    [Fact]
    public void The_delivery_window_picks_the_request_once_no_menu_covers_it()
    {
        var supply = Free() with { SupplyOpen = true, SupplyWindowReady = true };
        Assert.Equal(HandOverAction.PickRequest, Planner().Next(supply, T0).Action);
        Assert.Equal(HandOverAction.Wait, Planner().Next(supply with { Menu = Menu }, T0).Action);
        Assert.Equal(HandOverAction.Wait, Planner().Next(supply with { SupplyWindowReady = false }, T0).Action);
    }

    [Fact]
    public void Dialogue_before_the_delivery_window_is_clicked_through()
    {
        Assert.Equal(HandOverAction.AdvanceTalk, Planner().Next(Free() with { Talk = true, Occupied = true }, T0).Action);
    }

    [Fact]
    public void The_hand_over_window_is_filled_then_handed_over()
    {
        var trade = Free() with { TradeOpen = true, RequestWindowReady = true, RequestIndex = 0, Occupied = true };
        var fill = Planner().Next(trade, T0);
        Assert.Equal(HandOverAction.FillRequest, fill.Action);
        Assert.Equal(0, fill.Index);
        Assert.Equal(HandOverAction.Wait, Planner().Next(trade with { ChoosingItem = true }, T0).Action);
        Assert.Equal(HandOverAction.PressHandOver, Planner().Next(trade with { HandOverEnabled = true }, T0).Action);
    }

    [Fact]
    public void A_hand_over_window_that_does_not_ask_for_the_item_fails()
    {
        var trade = Free() with { TradeOpen = true, RequestWindowReady = true, RequestIndex = -1 };
        Assert.Contains("does not ask for the item", Planner().Next(trade, T0).Problem);
    }

    [Fact]
    public void A_question_is_left_to_the_player()
    {
        var step = Planner().Next(Free() with { Question = true, TradeOpen = true, RequestWindowReady = true, HandOverEnabled = true }, T0);
        Assert.Equal(HandOverAction.Failed, step.Action);
        Assert.Contains("asked a question", step.Problem);
    }

    [Fact]
    public void The_copy_with_the_highest_collectability_goes_in()
    {
        Assert.Equal(1, HandOverPlanner.BestOption([510, 870, 640]));
        Assert.Equal(0, HandOverPlanner.BestOption([870, 870]));
        Assert.Equal(-1, HandOverPlanner.BestOption([]));
    }
}
