using System.Collections.Generic;
using System.Linq;
using XivMcp.Connect;
using Xunit;

namespace XivMcp.Tests;

public class PortPlanTests
{
    private static bool AllFree(int _) => true;

    [Fact]
    public void A_known_account_keeps_its_port()
    {
        var ports = new Dictionary<string, int> { ["a"] = 37521, ["b"] = 37522 };
        Assert.Equal(37522, PortPlan.ForAccount("b", ports, 37521, AllFree));
    }

    [Fact]
    public void The_first_account_gets_the_configured_port()
    {
        Assert.Equal(37521, PortPlan.ForAccount("a", new Dictionary<string, int>(), 37521, AllFree));
    }

    [Fact]
    public void A_new_account_gets_the_lowest_port_no_other_account_has()
    {
        var ports = new Dictionary<string, int> { ["a"] = 37521, ["c"] = 37523 };
        Assert.Equal(37522, PortPlan.ForAccount("b", ports, 37521, AllFree));
    }

    [Fact]
    public void A_new_account_skips_ports_another_program_holds()
    {
        var ports = new Dictionary<string, int> { ["a"] = 37521 };
        Assert.Equal(37523, PortPlan.ForAccount("b", ports, 37521, p => p != 37522));
    }

    [Fact]
    public void Before_login_the_lowest_free_port_is_taken()
    {
        Assert.Equal(37521, PortPlan.BeforeLogin(37521, AllFree));
        Assert.Equal(37522, PortPlan.BeforeLogin(37521, p => p != 37521));
    }

    [Fact]
    public void Merged_accounts_keep_one_port()
    {
        var ports = new Dictionary<string, int> { ["old"] = 37522 };
        PortPlan.Rename(ports, "old", "new");
        Assert.Equal(new Dictionary<string, int> { ["new"] = 37522 }, ports);

        var both = new Dictionary<string, int> { ["old"] = 37522, ["new"] = 37521 };
        PortPlan.Rename(both, "old", "new");
        Assert.Equal(new Dictionary<string, int> { ["new"] = 37521 }, both);
    }
}
