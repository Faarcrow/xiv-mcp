using XivMcp.Deliveries;
using XivMcp.Progress;

namespace XivMcp.Tests;

public class ChallengeLogTests
{
    private static readonly ChallengeReward Seals = new(ChallengeRewardKind.CompanySeals, 1_000, 6);

    private static ChallengeEntry Entry(uint id, int required, int? progress, bool done = false, params ChallengeReward[] rewards) =>
        new(id, $"entry {id}", "", 8, required, progress, done, rewards);

    [Theory]
    [InlineData(5, ChallengeRewardKind.Exp)]
    [InlineData(6, ChallengeRewardKind.CompanySeals)]
    [InlineData(3, ChallengeRewardKind.Gil)]
    [InlineData(9, ChallengeRewardKind.WolfMarks)]
    [InlineData(13, ChallengeRewardKind.Other)]
    public void Reward_codes_read_as_the_sheet_uses_them(int code, ChallengeRewardKind kind) => Assert.Equal(kind, ChallengeLog.Kind(code));

    [Fact]
    public void The_log_tabs_follow_the_categories_sort_key() => Assert.Equal(7, ChallengeLog.Tab(8));

    [Fact]
    public void Mission_bonuses_land_after_what_each_entry_still_needs()
    {
        // Give 'Em What They Want I (14) at 3 of 5, II (13) at 3 of 10; a gil entry and one with unknown progress don't count.
        ChallengeEntry[] log = [Entry(14, 5, 3, rewards: Seals), Entry(13, 10, 3, rewards: Seals), Entry(2, 5, 1, rewards: new ChallengeReward(ChallengeRewardKind.Gil, 2_000, 3))];
        Assert.Equal([(2, 1_000L), (7, 1_000L)], ChallengeLog.Bonuses(log, ChallengeLog.GcMissions, ChallengeRewardKind.CompanySeals));
        Assert.Equal(1_000, ChallengeLog.BonusWithin(ChallengeLog.Bonuses(log, ChallengeLog.GcMissions, ChallengeRewardKind.CompanySeals), 6));
        Assert.Empty(ChallengeLog.Bonuses([Entry(14, 5, 5, done: true, Seals), Entry(13, 10, null, rewards: Seals)], ChallengeLog.GcMissions, ChallengeRewardKind.CompanySeals));
        Assert.Equal([2u], ChallengeLog.CompletedBy(log, ChallengeLog.Dungeons, 4).Select(e => e.Id));
        Assert.Empty(ChallengeLog.CompletedBy(log, ChallengeLog.Dungeons, 3));
    }

    [Fact]
    public void A_mission_whose_bonus_would_pass_the_cap_is_past_it()
    {
        // As on 2026-12-11: 20 Annite for 2,710 seals with Give 'Em What They Want II one mission short (+1,000), near the cap.
        var annite = new Mission(16, 3001, 20, true, 2_710, 7_051_460);
        var bags = new[] { new BagStack(3001, 0, 0, 20, false, false, false) };
        var withoutBonus = GrandCompanyDelivery.Plan([annite], bags, [], new HashSet<uint>(), 87_000, 90_000);
        Assert.Single(withoutBonus.Fits);
        var plan = GrandCompanyDelivery.Plan([annite], bags, [], new HashSet<uint>(), 87_000, 90_000, [(1, 1_000L)]);
        Assert.Empty(plan.Fits);
        Assert.Equal(1_000, plan.PastCap.Single().Bonus);
        Assert.Equal(87_000 + 2_710 + 1_000 - 90_000, plan.SealsLost);

        // Room for both: the bonus lands with it, and the seals after count it.
        var room = GrandCompanyDelivery.Plan([annite], bags, [], new HashSet<uint>(), 80_000, 90_000, [(1, 1_000L)]);
        Assert.Equal(1_000, room.Fits.Single().Bonus);
        Assert.Equal(83_710, room.SealsAfter);
    }

    [Fact]
    public void The_projection_adds_the_bonuses_the_missions_reach()
    {
        var a = new Mission(8, 1, 1, false, 500, 1_000);
        var b = new Mission(9, 2, 1, false, 500, 1_000);
        var p = GrandCompanyDelivery.Project([(a, false), (b, null)], 80_000, 90_000, [(1, 1_000L), (2, 1_000L)]);
        Assert.Equal(80_000 + 500 + 1_000, p.AfterReady);
        Assert.Equal(80_000 + 1_000 + 2_000, p.AfterAllNq);
    }
}
