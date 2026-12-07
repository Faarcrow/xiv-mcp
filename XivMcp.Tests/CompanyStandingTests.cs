using XivMcp.Shops;

namespace XivMcp.Tests;

public class CompanyStandingTests
{
    // Rank permissions read from the client on 2026-12-05: Fashionista (rank 9, whose Authorization window lists Company Credits) and
    // Adventurer, whose Basic Settings have Invitations, Short Message and Executing Actions but not Company Credits.
    private static readonly byte[] Fashionista = [0x60, 0x78, 0x12, 0x20, 0xC1, 0x0C, 0xC4, 0x9F, 0x0F, 0x0B];
    private static readonly byte[] Adventurer = [0x20, 0x28, 0x25, 0x09, 0x00, 0x0E, 0x82, 0x1C, 0x03, 0x08];

    [Fact]
    public void Company_credits_and_estate_hall_access_come_from_the_rank_permissions()
    {
        Assert.Equal(new CompanyRights(true, true, true), CompanyRights.FromPermissions(Fashionista));
        Assert.Equal(new CompanyRights(false, true, true), CompanyRights.FromPermissions(Adventurer));
        Assert.Equal(new CompanyRights(false, false, true), CompanyRights.FromPermissions(new byte[10]));
    }

    [Fact]
    public void The_own_copy_counts_only_when_it_matches_the_rank_table()
    {
        Assert.Equal(new CompanyRights(true, true, true), CompanyRights.Mine(10, Fashionista, Fashionista));
        Assert.Null(CompanyRights.Mine(10, Fashionista, Adventurer));
        Assert.Null(CompanyRights.Mine(10, new byte[10], new byte[10])); // not loaded yet
        Assert.Same(CompanyRights.All, CompanyRights.Mine(0, new byte[10], Adventurer)); // the company master
    }

    [Fact]
    public void Buying_with_credits_needs_a_company_its_rank_and_the_right()
    {
        var ok = new CompanyStanding(192_078_804, 30, new CompanyRights(true, true, true));
        Assert.Null(CompanyStanding.Lock(ok, 6, inHouse: true, hasHouse: true, needCredits: true));
        Assert.Equal("needs a free company", CompanyStanding.Lock(null, 6, false, null, true));
        Assert.Contains("rank 6", CompanyStanding.Lock(ok with { Rank = 5 }, 6, false, null, true));
        Assert.Contains("may not spend company credits", CompanyStanding.Lock(ok with { Rights = new CompanyRights(false, true, true) }, 6, false, null, true));
    }

    [Fact]
    public void The_workshop_mammet_also_needs_the_house()
    {
        var ok = new CompanyStanding(1000, 30, new CompanyRights(true, false, true));
        Assert.Null(CompanyStanding.Lock(ok, 6, inHouse: false, hasHouse: null, needCredits: true));
        Assert.Contains("Estate Hall Access", CompanyStanding.Lock(ok, 6, inHouse: true, hasHouse: true, needCredits: true));
        Assert.Contains("no house", CompanyStanding.Lock(ok with { Rights = CompanyRights.All }, 6, inHouse: true, hasHouse: false, needCredits: true));
    }

    [Fact]
    public void Unknown_rights_leave_it_to_the_shop_but_unknown_credits_lock_a_purchase()
    {
        var unknown = new CompanyStanding(null, null, null);
        Assert.Null(CompanyStanding.Lock(unknown, 6, inHouse: true, hasHouse: null, needCredits: false));
        Assert.Contains("could not be read", CompanyStanding.Lock(unknown, 6, inHouse: true, hasHouse: null, needCredits: true));
    }

    [Fact]
    public void An_oic_quartermaster_serves_only_its_grand_companys_free_companies()
    {
        uint[] npcs = [1002389, 1000165, 1003925, 1005632]; // the three OIC Quartermasters and a resident caretaker
        Assert.Equal([1002389u, 1005632u], CompanyStanding.Serving(npcs, new CompanyStanding(null, 30, null, GrandCompany: 1)));
        Assert.Equal(npcs, CompanyStanding.Serving(npcs, new CompanyStanding(null, 30, null)));
    }

    [Fact]
    public void Chest_access_decodes_to_one_level_per_part()
    {
        // Full, Full, Deposit Only, Deposit Only, Full; crystals Full; gil Deposit Only.
        Assert.Equal([4, 4, 8, 8, 4, 4, 8], CompanyRights.ChestAccess(Fashionista));
        // View Only, then No Access for the other compartments; crystals and gil Deposit Only.
        Assert.Equal([2, 1, 1, 1, 1, 8, 8], CompanyRights.ChestAccess(Adventurer));
    }

    [Fact]
    public void A_rank_with_no_access_anywhere_may_not_use_the_chest()
    {
        byte[] none = [0x00, 0x80, 0x24, 0x49, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00];
        Assert.Equal([1, 1, 1, 1, 1, 1, 1], CompanyRights.ChestAccess(none));
        Assert.False(CompanyRights.FromPermissions(none).Chest);
        Assert.True(CompanyRights.FromPermissions(Adventurer).Chest);
    }
}
