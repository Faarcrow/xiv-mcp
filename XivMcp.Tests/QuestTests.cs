using System.Collections.Generic;
using System.Linq;
using XivMcp.Quests;

namespace XivMcp.Tests;

public class QuestChainTests
{
    private static readonly Dictionary<uint, QuestInfo> Quests = new QuestInfo[]
    {
        new(65536 + 1, "Start"),
        new(65536 + 2, "Middle") { Previous = [65536 + 1] },
        new(65536 + 3, "Side") { Previous = [65536 + 1] },
        new(65536 + 4, "Goal") { Previous = [65536 + 2, 65536 + 3] },
        new(65536 + 5, "Gridania path") { Previous = [65536 + 1] },
        new(65536 + 6, "Limsa path") { Previous = [65536 + 1] },
        new(65536 + 7, "Either") { Previous = [65536 + 5, 65536 + 6], PreviousJoin = QuestJoin.Any },
        new(65536 + 8, "Rival") { Previous = [65536 + 1] },
        new(65536 + 9, "Locked out") { Previous = [65536 + 1], Locks = [65536 + 8] },
        new(65536 + 10, "Loop A") { Previous = [65536 + 11] },
        new(65536 + 11, "Loop B") { Previous = [65536 + 10] },
    }.ToDictionary(q => q.Id);

    private static QuestPlan Plan(uint target, params uint[] complete) =>
        QuestChain.Plan(65536 + target, id => Quests.GetValueOrDefault(id), id => complete.Contains(id - 65536));

    private static string[] Names(QuestPlan plan) => plan.Quests.Select(q => q.Name).ToArray();

    [Fact]
    public void A_list_puts_each_quests_prerequisites_in_front_of_it_once()
    {
        // Quest 3 needs 1, quest 4 needs 1 and 2: 1 comes before 3, 2 before 4, nothing twice.
        var quests = new Dictionary<uint, QuestInfo>
        {
            [1] = new(1, "One"), [2] = new(2, "Two"),
            [3] = new(3, "Three") { Previous = [1] }, [4] = new(4, "Four") { Previous = [1, 2] },
        };
        var plan = QuestChain.Plan([3u, 4u], id => quests.GetValueOrDefault(id), _ => false);
        Assert.Equal(["One", "Three", "Two", "Four"], plan.Quests.Select(q => q.Name));
        Assert.Equal(["Two", "Four"], QuestChain.Plan([3u, 4u], id => quests.GetValueOrDefault(id), id => id is 1 or 3).Quests.Select(q => q.Name));
    }

    [Fact]
    public void Prerequisites_come_first_and_each_only_once()
    {
        var plan = Plan(4);
        Assert.Equal(["Start", "Middle", "Side", "Goal"], Names(plan));
        Assert.Empty(plan.Problems);
    }

    [Fact]
    public void Completed_quests_are_left_out()
    {
        Assert.Equal(["Side", "Goal"], Names(Plan(4, 1, 2)));
        Assert.Empty(Plan(4, 1, 2, 3, 4).Quests);
    }

    [Fact]
    public void One_of_several_is_enough_when_any_will_do()
    {
        Assert.Equal(["Either"], Names(Plan(7, 1, 6)));
        Assert.Equal(["Start", "Gridania path", "Either"], Names(Plan(7)));
        var preferLimsa = QuestChain.Plan(65536 + 7, id => Quests.GetValueOrDefault(id), _ => false, preferred: id => id == 65536 + 6);
        Assert.Equal(["Start", "Limsa path", "Either"], Names(preferLimsa));
    }

    [Fact]
    public void A_quest_locked_out_by_another_is_a_problem()
    {
        Assert.Contains(Plan(9, 1, 8).Problems, p => p.Contains("Locked out") && p.Contains("Rival"));
        Assert.Empty(Plan(9, 1).Problems);
    }

    [Fact]
    public void Unknown_quests_and_loops_do_not_hang()
    {
        Assert.Contains(QuestChain.Plan(99, _ => null, _ => false).Problems, p => p.Contains("99"));
        Assert.Equal(2, Plan(10).Quests.Count);
    }

    [Fact]
    public void Questionable_uses_the_quest_number_without_the_sheet_offset()
    {
        Assert.Equal("4522", new QuestInfo(70058, "The Ultimate Weapon").QuestionableId);
    }
}

public class QuestionablePriorityTests
{
    [Fact]
    public void Round_trips_the_priority_export()
    {
        var text = QuestionablePriority.Encode(["1219", "A1x2", "4522"]);
        Assert.StartsWith("qst:priority:", text);
        Assert.Equal(["1219", "A1x2", "4522"], QuestionablePriority.Decode(text));
    }

    [Fact]
    public void Reads_the_older_format_and_nothing()
    {
        Assert.Equal(["5"], QuestionablePriority.Decode("qst:v1:" + System.Convert.ToBase64String("5"u8.ToArray())));
        Assert.Empty(QuestionablePriority.Decode(""));
        Assert.Empty(QuestionablePriority.Decode(null));
        Assert.Empty(QuestionablePriority.Decode("qst:priority:"));
        Assert.Empty(QuestionablePriority.Decode("garbage"));
    }
}

public class AcceptedQuestMatchTests
{
    private static readonly QuestInfo[] Journal = [new(70800, "Toil for the Soil"), new(71051, "A Familiar Issue"), new(69637, "Irresistible"), new(69576, "A New Path of Resistance")];

    [Fact]
    public void Finds_an_accepted_quest_by_name_or_id()
    {
        Assert.Equal(70800u, QuestMatch.Accepted("toil for the soil", Journal).Id);
        Assert.Equal(70800u, QuestMatch.Accepted("Toil", Journal).Id);
        Assert.Equal(70800u, QuestMatch.Accepted("70800", Journal).Id);
        Assert.Equal(70800u, QuestMatch.Accepted("5264", Journal).Id);
        Assert.Equal(69637u, QuestMatch.Accepted("Irresistible", Journal).Id);
    }

    [Fact]
    public void Refuses_what_is_not_accepted_or_not_clear()
    {
        Assert.Contains("not in your journal", Assert.Throws<System.ArgumentException>(() => QuestMatch.Accepted("Rival", Journal)).Message);
        Assert.Contains("Irresistible", Assert.Throws<System.ArgumentException>(() => QuestMatch.Accepted("resist", Journal)).Message);
    }
}

public class StallWatchTests
{
    private static readonly System.DateTime T0 = new(2026, 10, 5, 19, 0, 0, System.DateTimeKind.Utc);
    private static readonly System.Numerics.Vector3 Here = new(10, 0, 10);

    [Fact]
    public void Standing_still_for_too_long_is_a_stall()
    {
        var watch = new StallWatch(System.TimeSpan.FromMinutes(2));
        Assert.False(watch.Stalled(T0, Here, busy: false));
        Assert.False(watch.Stalled(T0.AddSeconds(90), Here + new System.Numerics.Vector3(0.5f, 0, 0), busy: false));
        Assert.True(watch.Stalled(T0.AddSeconds(121), Here, busy: false));
    }

    [Fact]
    public void Moving_or_being_busy_is_progress()
    {
        var watch = new StallWatch(System.TimeSpan.FromMinutes(2));
        watch.Stalled(T0, Here, busy: false);
        Assert.False(watch.Stalled(T0.AddSeconds(100), Here + new System.Numerics.Vector3(5, 0, 0), busy: false));
        Assert.False(watch.Stalled(T0.AddSeconds(200), Here + new System.Numerics.Vector3(5, 0, 0), busy: false));
        Assert.False(watch.Stalled(T0.AddSeconds(300), Here + new System.Numerics.Vector3(5, 0, 0), busy: true));
        Assert.False(watch.Stalled(T0.AddSeconds(400), Here + new System.Numerics.Vector3(5, 0, 0), busy: false));
        Assert.True(watch.Stalled(T0.AddSeconds(521), Here + new System.Numerics.Vector3(5, 0, 0), busy: false));
    }

    [Fact]
    public void After_a_stall_it_starts_over()
    {
        var watch = new StallWatch(System.TimeSpan.FromMinutes(2));
        watch.Stalled(T0, Here, busy: false);
        Assert.True(watch.Stalled(T0.AddSeconds(130), Here, busy: false));
        Assert.False(watch.Stalled(T0.AddSeconds(140), Here, busy: false));
    }
}

public class QuestionableStopTests
{
    [Fact]
    public void Running_or_busy_is_no_stop()
    {
        var stop = new QuestionableStop(looks: 3);
        Assert.Equal(QuestionableStopAction.Wait, stop.Next(running: true, busy: false, kind: ""));
        Assert.Equal(QuestionableStopAction.Wait, stop.Next(running: false, busy: true, kind: "Stuck"));
        Assert.Equal(QuestionableStopAction.Wait, stop.Next(running: false, busy: true, kind: "Stuck"));
        Assert.Equal(QuestionableStopAction.Wait, stop.Next(running: false, busy: true, kind: "Stuck"));
    }

    [Fact]
    public void Stopped_for_a_few_looks_with_the_character_free_counts()
    {
        var stop = new QuestionableStop(looks: 3);
        Assert.Equal(QuestionableStopAction.Wait, stop.Next(running: false, busy: false, kind: "Stuck"));
        Assert.Equal(QuestionableStopAction.Wait, stop.Next(running: false, busy: false, kind: "Stuck"));
        Assert.Equal(QuestionableStopAction.Fail, stop.Next(running: false, busy: false, kind: "Stuck"));
    }

    [Fact]
    public void A_look_while_running_or_busy_starts_the_count_again()
    {
        var stop = new QuestionableStop(looks: 2);
        stop.Next(running: false, busy: false, kind: "");
        stop.Next(running: false, busy: true, kind: "");
        Assert.Equal(QuestionableStopAction.Wait, stop.Next(running: false, busy: false, kind: ""));
        Assert.Equal(QuestionableStopAction.Fail, stop.Next(running: false, busy: false, kind: ""));
    }

    [Fact]
    public void The_player_stopping_Questionable_pauses_anything_else_fails()
    {
        QuestionableStopAction After(string kind)
        {
            var stop = new QuestionableStop(looks: 1);
            return stop.Next(running: false, busy: false, kind: kind);
        }
        Assert.Equal(QuestionableStopAction.Pause, After("PlayerStopped"));
        Assert.Equal(QuestionableStopAction.Fail, After("Finished"));
        Assert.Equal(QuestionableStopAction.Fail, After("MissingPath"));
        Assert.Equal(QuestionableStopAction.Fail, After(""));
    }
}

public class QuestionableWaitTests
{
    [Fact]
    public void A_step_Questionable_waits_on_the_player_for_is_theirs()
    {
        Assert.True(QuestionableWait.ForPlayer(waitingOnPlayer: true, "WaitForManualProgress", stalled: false));
        Assert.False(QuestionableWait.ForPlayer(waitingOnPlayer: false, "WaitForManualProgress", stalled: false));
    }

    [Fact]
    public void A_duty_or_quest_battle_is_theirs_once_Questionable_stands_still_at_it()
    {
        Assert.True(QuestionableWait.ForPlayer(waitingOnPlayer: false, "Duty", stalled: true));
        Assert.True(QuestionableWait.ForPlayer(waitingOnPlayer: false, "SinglePlayerDuty", stalled: true));
        Assert.False(QuestionableWait.ForPlayer(waitingOnPlayer: false, "Duty", stalled: false));
        Assert.False(QuestionableWait.ForPlayer(waitingOnPlayer: false, "Interact", stalled: true));
        Assert.False(QuestionableWait.ForPlayer(waitingOnPlayer: false, null, stalled: true));
    }
}

public class QuestionableVersionTests
{
    [Fact]
    public void Questionable_16_and_newer_is_driven()
    {
        Assert.True(QuestionableVersion.Supported("16.0.0.8"));
        Assert.True(QuestionableVersion.Supported("16.0.0.5"));
        Assert.False(QuestionableVersion.Supported("16.0.0.4"));
        Assert.True(QuestionableVersion.Supported("17.0.0.0"));
        Assert.False(QuestionableVersion.Supported("15.756.3.64"));
        Assert.False(QuestionableVersion.Supported(null));
        Assert.False(QuestionableVersion.Supported(""));
    }
}

public class QuestBatchTests
{
    private static QuestInfo Q(uint id, uint giver = 1000) => new(65536 + id, $"Quest {id}") { Repeatable = true, Society = 1, Issuer = giver };

    [Fact]
    public void Quests_ready_together_are_accepted_first()
    {
        var batch = new[] { Q(1), Q(2), Q(3), Q(4) };
        var ready = new HashSet<uint> { 65536 + 2, 65536 + 3, 65536 + 4 };
        Assert.Equal([65536 + 2u, 65536 + 3, 65536 + 4], QuestBatch.AcceptTogether(batch, q => ready.Contains(q.Id)).Select(q => q.Id));
    }

    [Fact]
    public void One_giver_at_a_time()
    {
        // Two side quests in one hub, one elsewhere: only the first giver's are flagged now.
        var batch = new[] { Q(1, 10), Q(2, 20), Q(3, 10) };
        Assert.Equal([65537u, 65539u], QuestBatch.AcceptTogether(batch, _ => true).Select(q => q.Id));
        Assert.Empty(QuestBatch.AcceptTogether([Q(1, 10), Q(2, 20)], _ => true));
    }

    [Fact]
    public void One_quest_alone_or_without_a_known_giver_is_just_done()
    {
        Assert.Empty(QuestBatch.AcceptTogether([Q(1), Q(2)], q => q.Id == 65536 + 2));
        Assert.Empty(QuestBatch.AcceptTogether([], _ => true));
        Assert.Empty(QuestBatch.AcceptTogether([Q(1, 0), Q(2, 0)], _ => true));
    }
}
