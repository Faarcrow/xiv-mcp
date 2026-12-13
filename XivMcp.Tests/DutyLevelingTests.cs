using XivMcp.Duties;

namespace XivMcp.Tests;

public class DutyLevelingTests
{
    [Theory]
    [InlineData("Trust_Group", 2)]
    [InlineData("trust group", 2)]
    [InlineData("TrustSolo", 3)]
    [InlineData("support", 1)]
    public void A_mode_is_found_by_its_name_in_any_spelling(string name, int value)
    {
        Assert.Equal(value, DutyLeveling.Find(name)!.Value);
    }

    [Fact]
    public void An_unknown_mode_is_not_found()
    {
        Assert.Null(DutyLeveling.Find("Squadron"));
    }

    [Fact]
    public void Trust_modes_run_in_trust_and_support_in_duty_support()
    {
        Assert.All(DutyLeveling.All, m => Assert.Equal(m.Trust ? "Trust" : "Support", m.DutyMode));
        Assert.Equal(["Support", "Trust_Group", "Trust_Solo"], DutyLeveling.All.Select(m => m.Name));
    }
}
