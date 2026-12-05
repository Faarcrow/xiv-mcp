using XivMcp.Connect;

namespace XivMcp.Tests;

public class ClientPlaceTests
{
    [Theory]
    [InlineData("wsl%3AUbuntu-24.04", "%2Fhome%2Fplayer%2Fffxiv", "wsl:Ubuntu-24.04", "/home/player/ffxiv")]
    [InlineData("wsl:Debian", "%2F", "wsl:Debian", "/")]
    [InlineData("wsl:Debian", "%2Fhome%2Fplayer%2F", "wsl:Debian", "/home/player")]
    [InlineData("wsl:Debian", "relative", "wsl:Debian", null)]
    [InlineData("wsl:Debian", null, "wsl:Debian", null)]
    [InlineData("wsl:Debian", "%2Fa%0Ab", "wsl:Debian", null)]
    public void The_bridges_headers_say_the_distro_and_folder(string host, string? folder, string expectedHost, string? expectedFolder)
    {
        var place = ClientPlace.FromHeaders(host, folder)!;
        Assert.Equal(expectedHost, place.Host);
        Assert.Equal(expectedFolder, place.Folder);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("windows")]
    [InlineData("wsl:")]
    [InlineData("wsl:a;b")]
    [InlineData("%E0%A4%A")]
    public void Anything_else_is_no_place(string? host) => Assert.Null(ClientPlace.FromHeaders(host, "%2Fhome"));

    private static AppSetupRecord Setup(string app, string host, string? folder) =>
        new() { App = app, Host = host, Global = folder is null, Folder = folder, ConfigFile = "x" };

    private static readonly AppSetupRecord OpenCodeTest = Setup("opencode", "wsl:Ubuntu", "/home/p/test");
    private static readonly AppSetupRecord OpenCodeNested = Setup("opencode", "wsl:Ubuntu", "/home/p/test/inner");
    private static readonly AppSetupRecord OpenCodeAll = Setup("opencode", "wsl:Ubuntu", null);
    private static readonly AppSetupRecord ClaudeWindows = Setup("claude", "windows", @"C:\ffxiv");
    private static readonly AppSetupRecord ClaudeWindows2 = Setup("claude", "windows", @"D:\other");

    [Fact]
    public void A_session_with_its_folder_belongs_to_the_deepest_project_it_runs_in()
    {
        var setups = new[] { OpenCodeTest, OpenCodeNested, OpenCodeAll, ClaudeWindows };
        Assert.Same(OpenCodeNested, Assert.Single(ClientPlace.SetupsOf("opencode", new("wsl:Ubuntu", "/home/p/test/inner/src"), setups, "windows")));
        Assert.Same(OpenCodeTest, Assert.Single(ClientPlace.SetupsOf("opencode", new("wsl:Ubuntu", "/home/p/test"), setups, "windows")));
        Assert.Same(OpenCodeTest, Assert.Single(ClientPlace.SetupsOf("opencode", new("wsl:Ubuntu", "/home/p/test/x"), setups, "windows")));
    }

    [Fact]
    public void Outside_every_project_it_is_the_all_projects_setup_or_set_up_elsewhere()
    {
        Assert.Same(OpenCodeAll, Assert.Single(ClientPlace.SetupsOf("opencode", new("wsl:Ubuntu", "/home/p/testing"), [OpenCodeTest, OpenCodeAll], "windows")));
        // OpenCode in WSL in an ffxiv folder, set up by hand: no setup of XIV MCP's.
        Assert.Empty(ClientPlace.SetupsOf("opencode", new("wsl:Ubuntu", "/home/p/projects/ffxiv"), [OpenCodeTest], "windows"));
        Assert.Empty(ClientPlace.SetupsOf("opencode", new("wsl:Debian", "/home/p/test"), [OpenCodeTest], "windows"));
    }

    [Fact]
    public void Without_a_folder_every_setup_it_could_be_counts()
    {
        Assert.Equal([ClaudeWindows, ClaudeWindows2], ClientPlace.SetupsOf("claude", null, [ClaudeWindows, ClaudeWindows2, OpenCodeTest], "windows"));
        Assert.Empty(ClientPlace.SetupsOf("claude", null, [ClaudeWindows], "wine"));
        Assert.Same(OpenCodeAll, Assert.Single(ClientPlace.SetupsOf("opencode", new("wsl:Ubuntu", null), [OpenCodeTest, OpenCodeAll], "windows")));
    }
}
