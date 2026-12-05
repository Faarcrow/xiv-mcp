using XivMcp.Connect;

namespace XivMcp.Tests;

public class AppHostTests
{
    private static readonly AppHost Win = AppHost.Windows(@"C:\Users\Player");
    private static readonly AppHost Wsl = AppHost.Wsl("Ubuntu-24.04", "/home/player");
    private static readonly AppHost Linux = AppHost.Wine(HostOs.Linux, "/home/player");

    [Fact]
    public void Paths_join_with_the_hosts_own_slash()
    {
        Assert.Equal(@"C:\Users\Player\.claude\skills", Win.Join(Win.Home, ".claude/skills"));
        Assert.Equal("/home/player/.claude/skills", Wsl.Join(Wsl.Home, @".claude\skills"));
        Assert.Equal("/x", Wsl.Join("/", "x"));
        Assert.Equal(@"C:\ffxiv", Win.Join(@"C:\", "ffxiv"));
    }

    [Fact]
    public void The_plugin_opens_wsl_paths_through_wsl_localhost_and_wine_host_paths_through_Z()
    {
        Assert.Equal(@"\\wsl.localhost\Ubuntu-24.04\home\player\ffxiv\.mcp.json", Wsl.Access("/home/player/ffxiv/.mcp.json"));
        Assert.Equal(@"Z:\home\player\.config\opencode", Linux.Access("/home/player/.config/opencode"));
        Assert.Equal(@"C:\Users\Player\ffxiv", Win.Access(@"C:\Users\Player\ffxiv"));
    }

    [Theory]
    [InlineData(@"\\wsl.localhost\Ubuntu-24.04\home\player\ffxiv", "/home/player/ffxiv")]
    [InlineData(@"\\wsl.localhost\Ubuntu-24.04\home\player\ffxiv\", "/home/player/ffxiv")]
    [InlineData(@"\\wsl.localhost\Ubuntu-24.04", "/")]
    [InlineData(@"\\wsl.localhost\Debian\home", null)]
    [InlineData(@"C:\Users", null)]
    public void A_picked_folder_turns_back_into_the_hosts_path(string access, string? native) =>
        Assert.Equal(native, Wsl.FromAccess(access));

    [Fact]
    public void Typed_folders_expand_the_home_folder()
    {
        Assert.Equal("/home/player/ffxiv", Wsl.Expand(" ~/ffxiv/ "));
        Assert.Equal("/home/player", Wsl.Expand("~"));
        Assert.Equal(@"C:\Users\Player\ffxiv", Win.Expand("\"~\\ffxiv\""));
        Assert.Equal("~/ffxiv", Wsl.Display("/home/player/ffxiv"));
        Assert.Equal(@"~\ffxiv", Win.Display(@"c:\users\player\ffxiv"));
        Assert.Equal("/srv/x", Wsl.Display("/srv/x"));
    }

    [Theory]
    [InlineData(@"C:\x", true)]
    [InlineData(@"\\server\share", true)]
    [InlineData("ffxiv", false)]
    [InlineData("/home", false)]
    public void Windows_paths_are_absolute_with_a_drive_or_a_share(string path, bool absolute) => Assert.Equal(absolute, Win.IsAbsolute(path));

    [Fact]
    public void Folder_variables_count_only_as_absolute_paths_of_that_host()
    {
        var host = AppHost.Windows(@"C:\Users\Player", new Dictionary<string, string> { ["CODEX_HOME"] = @"D:\codex", ["GROK_HOME"] = "relative", ["COPILOT_HOME"] = " " });
        Assert.Equal(@"D:\codex", host.EnvPath("CODEX_HOME"));
        Assert.Null(host.EnvPath("GROK_HOME"));
        Assert.Null(host.EnvPath("COPILOT_HOME"));
        Assert.Null(host.EnvPath("CLAUDE_CONFIG_DIR"));
        Assert.Equal(@"C:\Users\Player\.config", host.XdgConfig);
    }

    [Theory]
    [InlineData(@"C:\Program Files\nodejs\node.exe", "/mnt/", "/mnt/c/Program Files/nodejs/node.exe")]
    [InlineData(@"D:\x\bridge.js", "/", "/d/x/bridge.js")]
    public void Windows_paths_as_wsl_sees_them(string windows, string root, string wsl) => Assert.Equal(wsl, AppHost.WslPathOf(windows, root));

    [Theory]
    [InlineData(null, "/mnt/")]
    [InlineData("[boot]\nsystemd=true\n", "/mnt/")]
    [InlineData("[automount]\nenabled = true\nroot = /\n", "/")]
    [InlineData("[automount]\r\nroot = \"/win\" # mounts\r\n", "/win/")]
    [InlineData("[network]\nroot = /x\n", "/mnt/")]
    public void The_mount_root_comes_from_wsl_conf(string? conf, string root) => Assert.Equal(root, AppHost.WslMountRoot(conf));

    [Theory]
    [InlineData("/home/a", "/home/b", @"\??\Z:\home\c", "/home/a")]
    [InlineData(null, "/home/b/", null, "/home/b")]
    [InlineData(null, @"C:\users\b", @"\??\Z:\home\c", "/home/c")]
    [InlineData(null, null, @"\??\Z:\Users\c\", "/Users/c")]
    [InlineData(null, null, @"\??\C:\users\c", null)]
    [InlineData(null, null, null, null)]
    public void The_home_folder_under_wine_comes_from_what_that_wine_passes_on(string? hostHome, string? home, string? homeDir, string? expected) =>
        Assert.Equal(expected, AppHost.WineHome(hostHome, home, homeDir));

    [Fact]
    public void The_wsl_user_and_home_come_from_passwd()
    {
        const string passwd = "root:x:0:0:root:/root:/bin/bash\nplayer:x:1000:1000:,,,:/home/player:/bin/bash\n";
        Assert.Equal(("player", "/home/player"), AppHost.PasswdEntry(passwd, 1000));
        Assert.Null(AppHost.PasswdEntry(passwd, 1001));
    }
}
