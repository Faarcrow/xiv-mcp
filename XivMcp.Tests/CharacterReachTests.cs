using XivMcp.Ui;

namespace XivMcp.Tests;

public class CharacterReachTests
{
    private static ReachStep Next(CharacterSituation s, CharacterNeed need, Dictionary<ReachStep, int>? tries = null) =>
        CharacterReach.Next(s, need, tries).Step;

    [Fact]
    public void A_zone_loading_is_waited_out_whatever_the_need()
    {
        foreach (var need in Enum.GetValues<CharacterNeed>().Where(n => n != CharacterNeed.NotInGame))
            Assert.Equal(ReachStep.Wait, Next(new CharacterSituation(Loading: true, AtBell: true), need));
    }

    [Fact]
    public void Logging_back_in_starts_with_nobody_in_game()
    {
        // At the title screen the game reads as loading for as long as nobody logs in.
        Assert.Equal(CharacterNeed.NotInGame, ToolNeeds.Of("log_back_in"));
        Assert.Equal(ReachStep.Done, Next(new CharacterSituation(Loading: true), CharacterNeed.NotInGame));
    }

    [Fact]
    public void Any_takes_the_character_as_it_is()
    {
        Assert.Equal(ReachStep.Done, Next(new CharacterSituation(AtBell: true, Held: true, InCombat: true), CharacterNeed.Any));
    }

    [Fact]
    public void Free_leaves_the_bell_first()
    {
        // 2026-12-11: crafting started at the bell, and the game refused every job change until the bell was left.
        Assert.Equal(ReachStep.LeaveBell, Next(new CharacterSituation(AtBell: true, Held: true), CharacterNeed.Free));
        Assert.Equal(ReachStep.Free, Next(new CharacterSituation(Held: true, HeldBy: "OccupiedInEvent"), CharacterNeed.Free));
        Assert.Equal(ReachStep.Free, Next(new CharacterSituation(SystemMenu: true), CharacterNeed.Free));
        Assert.Equal(ReachStep.Done, Next(new CharacterSituation(BellInReach: true), CharacterNeed.Free));
    }

    [Fact]
    public void Fights_and_cutscenes_pass_before_acting()
    {
        Assert.Equal(ReachStep.Wait, Next(new CharacterSituation(InCombat: true), CharacterNeed.Free));
        Assert.Equal(ReachStep.Wait, Next(new CharacterSituation(Cutscene: true, AtBell: true), CharacterNeed.AtBell));
    }

    [Fact]
    public void At_the_bell_goes_to_one_when_allowed()
    {
        Assert.Equal(ReachStep.Done, Next(new CharacterSituation(AtBell: true), CharacterNeed.AtBell));
        Assert.Equal(ReachStep.Done, Next(new CharacterSituation(BellInReach: true), CharacterNeed.AtBell));
        Assert.Equal(ReachStep.GoToBell, Next(new CharacterSituation(CanTravel: true), CharacterNeed.AtBell));
        // A shop or conversation first: the character can't walk while held.
        Assert.Equal(ReachStep.Free, Next(new CharacterSituation(Held: true, CanTravel: true), CharacterNeed.AtBell));
        var refused = CharacterReach.Next(new CharacterSituation(CanTravel: false), CharacterNeed.AtBell);
        Assert.Equal(ReachStep.Fail, refused.Step);
        Assert.Contains("Game & navigation", refused.Reason);
    }

    [Fact]
    public void A_move_that_doesn_t_work_twice_fails_saying_what_holds()
    {
        var tries = new Dictionary<ReachStep, int> { [ReachStep.Free] = CharacterReach.MaxTries };
        var action = CharacterReach.Next(new CharacterSituation(Held: true, HeldBy: "Occupied39"), CharacterNeed.Free, tries);
        Assert.Equal(ReachStep.Fail, action.Step);
        Assert.Contains("Occupied39", action.Reason);
        Assert.Equal(ReachStep.Fail, Next(new CharacterSituation(CanTravel: true), CharacterNeed.AtBell, new() { [ReachStep.GoToBell] = 2 }));
    }

    [Fact]
    public void Crafting_gets_off_the_mount_and_other_steps_stay_on_it()
    {
        // 2026-12-11: mounted, Artisan got "Unable to execute command while mounted." every 4 s for minutes.
        Assert.Equal(ReachStep.Dismount, Next(new CharacterSituation(Mounted: true), CharacterNeed.OnFoot));
        Assert.Equal(ReachStep.LeaveBell, Next(new CharacterSituation(Mounted: true, AtBell: true), CharacterNeed.OnFoot));
        Assert.Equal(ReachStep.Done, Next(new CharacterSituation(Mounted: true), CharacterNeed.Free));
        Assert.Equal(CharacterNeed.OnFoot, ToolNeeds.Of("run_crafting_list"));
        Assert.Equal(CharacterNeed.OnFoot, ToolNeeds.Of("craft_item"));
        Assert.Equal(CharacterNeed.Free, ToolNeeds.Of("navigate_to"));
    }
}
