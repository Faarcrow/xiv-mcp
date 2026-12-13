using System.Text.Json;
using System.Text.Json.Nodes;
using XivMcp.Connect;

namespace XivMcp.Tests;

public class AppSetupsTests
{
    private const string Endpoint = "http://localhost:37521/mcp";
    private const string Token = "abc123";
    private static readonly HttpEntry Http = new(Endpoint, Token);
    private static readonly CommandEntry Bridge = new("/mnt/c/Program Files/nodejs/node.exe",
        [@"C:\Users\Player\AppData\Roaming\XIVLauncher\pluginConfigs\XivMcp\bridge\bridge.js", "--url", Endpoint, "--settings", @"C:\Users\Player\AppData\Roaming\XIVLauncher\pluginConfigs\XivMcp.json"]);

    private static readonly AppHost Win = AppHost.Windows(@"C:\Users\Player");
    private static readonly AppHost Wsl = AppHost.Wsl("Ubuntu-24.04", "/home/player");
    private static readonly AppHost Mac = AppHost.Wine(HostOs.MacOs, "/Users/player");

    private static readonly string[] ConfigApps = ["claude", "codex", "copilot", "cursor", "grok", "opencode", "vscode"];

    private static JsonObject Parse(string text) =>
        JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();

    private static bool None(string _) => false;

    // ---- where

    [Theory]
    [InlineData("claude", "/home/player/ffxiv/.mcp.json", "/home/player/.claude.json")]
    [InlineData("opencode", "/home/player/ffxiv/opencode.json", "/home/player/.config/opencode/opencode.json")]
    [InlineData("codex", "/home/player/ffxiv/.codex/config.toml", "/home/player/.codex/config.toml")]
    [InlineData("vscode", "/home/player/ffxiv/.vscode/mcp.json", "/home/player/.config/Code/User/mcp.json")]
    [InlineData("copilot", "/home/player/ffxiv/.mcp.json", "/home/player/.copilot/mcp-config.json")]
    [InlineData("cursor", "/home/player/ffxiv/.cursor/mcp.json", "/home/player/.cursor/mcp.json")]
    [InlineData("grok", "/home/player/ffxiv/.grok/config.toml", "/home/player/.grok/config.toml")]
    public void Each_app_keeps_its_servers_in_its_own_files(string app, string project, string global)
    {
        Assert.Equal(project, AppSetups.ConfigFile(app, AppScope.Project, Wsl, "/home/player/ffxiv", None));
        Assert.Equal(global, AppSetups.ConfigFile(app, AppScope.Global, Wsl, null, None));
    }

    [Fact]
    public void Windows_and_mac_paths_follow_the_host()
    {
        Assert.Equal(@"C:\Users\Player\AppData\Roaming\Code\User\mcp.json", AppSetups.ConfigFile("vscode", AppScope.Global, Win, null, None));
        Assert.Equal("/Users/player/Library/Application Support/Code/User/mcp.json", AppSetups.ConfigFile("vscode", AppScope.Global, Mac, null, None));
        Assert.Equal(@"C:\Users\Player\.config\opencode\opencode.json", AppSetups.ConfigFile("opencode", AppScope.Global, Win, null, None));
        Assert.Equal(@"D:\games\ffxiv\.mcp.json", AppSetups.ConfigFile("claude", AppScope.Project, Win, @"D:\games\ffxiv", None));
    }

    [Fact]
    public void Folder_variables_move_the_files_like_the_apps_do()
    {
        var host = AppHost.Windows(@"C:\Users\Player", new Dictionary<string, string>
        {
            ["CLAUDE_CONFIG_DIR"] = @"D:\claude", ["CODEX_HOME"] = @"D:\codex", ["COPILOT_HOME"] = @"D:\copilot",
            ["GROK_HOME"] = @"D:\grok", ["OPENCODE_CONFIG_DIR"] = @"D:\oc", ["APPDATA"] = @"E:\Roaming",
        });
        Assert.Equal(@"D:\claude\.claude.json", AppSetups.ConfigFile("claude", AppScope.Global, host, null, None));
        Assert.Equal(@"D:\codex\config.toml", AppSetups.ConfigFile("codex", AppScope.Global, host, null, None));
        Assert.Equal(@"D:\copilot\mcp-config.json", AppSetups.ConfigFile("copilot", AppScope.Global, host, null, None));
        Assert.Equal(@"D:\grok\config.toml", AppSetups.ConfigFile("grok", AppScope.Global, host, null, None));
        Assert.Equal(@"D:\oc\opencode.json", AppSetups.ConfigFile("opencode", AppScope.Global, host, null, None));
        Assert.Equal(@"E:\Roaming\Code\User\mcp.json", AppSetups.ConfigFile("vscode", AppScope.Global, host, null, None));
        Assert.Equal(@"D:\claude\skills\xiv-mcp", AppSetups.SkillFolder("claude", AppScope.Global, host, null));
        Assert.Equal(@"D:\copilot\skills\xiv-mcp", AppSetups.SkillFolder("copilot", AppScope.Global, host, null));
        Assert.Equal(@"D:\oc\skills\xiv-mcp", AppSetups.SkillFolder("opencode", AppScope.Global, host, null));
    }

    [Fact]
    public void OpenCode_uses_the_settings_file_already_there()
    {
        Assert.Equal("/p/opencode.jsonc", AppSetups.ConfigFile("opencode", AppScope.Project, Wsl, "/p", p => p == "/p/opencode.jsonc"));
        Assert.Equal("/p/.opencode/opencode.json", AppSetups.ConfigFile("opencode", AppScope.Project, Wsl, "/p", p => p == "/p/.opencode/opencode.json"));
        Assert.Equal("/p/opencode.json", AppSetups.ConfigFile("opencode", AppScope.Project, Wsl, "/p", p => p is "/p/opencode.json" or "/p/opencode.jsonc"));
        Assert.Equal("/home/player/.config/opencode/opencode.jsonc",
            AppSetups.ConfigFile("opencode", AppScope.Global, Wsl, null, p => p.EndsWith("opencode.jsonc")));
    }

    [Fact]
    public void Copilot_keeps_using_an_existing_github_mcp_json()
    {
        Assert.Equal("/p/.github/mcp.json", AppSetups.ConfigFile("copilot", AppScope.Project, Wsl, "/p", p => p == "/p/.github/mcp.json"));
        Assert.Equal("/p/.mcp.json", AppSetups.ConfigFile("copilot", AppScope.Project, Wsl, "/p", p => p is "/p/.github/mcp.json" or "/p/.mcp.json"));
    }

    [Theory]
    [InlineData("claude", "/p/.claude/skills/xiv-mcp", "/home/player/.claude/skills/xiv-mcp")]
    [InlineData("opencode", "/p/.agents/skills/xiv-mcp", "/home/player/.config/opencode/skills/xiv-mcp")]
    [InlineData("codex", "/p/.agents/skills/xiv-mcp", "/home/player/.agents/skills/xiv-mcp")]
    [InlineData("vscode", "/p/.github/skills/xiv-mcp", "/home/player/.copilot/skills/xiv-mcp")]
    [InlineData("copilot", "/p/.agents/skills/xiv-mcp", "/home/player/.copilot/skills/xiv-mcp")]
    [InlineData("cursor", "/p/.agents/skills/xiv-mcp", "/home/player/.cursor/skills/xiv-mcp")]
    [InlineData("grok", "/p/.grok/skills/xiv-mcp", "/home/player/.grok/skills/xiv-mcp")]
    public void Each_app_reads_the_skill_from_its_own_folder(string app, string project, string global)
    {
        Assert.Equal(project, AppSetups.SkillFolder(app, AppScope.Project, Wsl, "/p"));
        Assert.Equal(global, AppSetups.SkillFolder(app, AppScope.Global, Wsl, null));
    }

    [Fact]
    public void Apps_set_up_their_own_way_have_no_skill_folder_and_no_project()
    {
        Assert.Null(AppSetups.SkillFolder("lmstudio", AppScope.Global, Win, null));
        Assert.False(AppSetups.App("claude-desktop").Project);
        Assert.False(AppSetups.App("claude-desktop").RunsOn(AppHost.Wine(HostOs.Linux, "/home/p")));
        Assert.True(AppSetups.App("claude-desktop").RunsOn(Mac));
        Assert.False(AppSetups.App("vscode").RunsOn(Wsl));
        Assert.True(AppSetups.App("claude").RunsOn(Wsl));
        Assert.Equal([AppScope.Project, AppScope.Global], AppSetups.App("opencode").Scopes);
    }

    // ---- what each app's entry looks like

    [Fact]
    public void Claude_Code_gets_an_http_server_that_waits_for_long_tools()
    {
        var e = Parse(AppSetups.Merge("claude", AppScope.Project, "", Http))["mcpServers"]!["ffxiv"]!;
        Assert.Equal("http", e["type"]!.GetValue<string>());
        Assert.Equal(Endpoint, e["url"]!.GetValue<string>());
        Assert.Equal($"Bearer {Token}", e["headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal(AppSetups.ClaudeCodeTimeoutMs, e["timeout"]!.GetValue<int>());
        var b = Parse(AppSetups.Merge("claude", AppScope.Project, "", Bridge))["mcpServers"]!["ffxiv"]!;
        Assert.Equal("stdio", b["type"]!.GetValue<string>());
        Assert.Equal(Bridge.Command, b["command"]!.GetValue<string>());
        Assert.Equal(Bridge.Args, b["args"]!.AsArray().Select(a => a!.GetValue<string>()));
    }

    [Fact]
    public void OpenCode_gets_a_remote_or_local_server_under_mcp_servers()
    {
        var e = Parse(AppSetups.Merge("opencode", AppScope.Project, "", Http))["mcp"]!["servers"]!["ffxiv"]!;
        Assert.Equal("remote", e["type"]!.GetValue<string>());
        Assert.Equal($"Bearer {Token}", e["headers"]!["Authorization"]!.GetValue<string>());
        var b = Parse(AppSetups.Merge("opencode", AppScope.Project, "", Bridge))["mcp"]!["servers"]!["ffxiv"]!;
        Assert.Equal("local", b["type"]!.GetValue<string>());
        Assert.Equal([Bridge.Command, .. Bridge.Args], b["command"]!.AsArray().Select(a => a!.GetValue<string>()));
    }

    [Fact]
    public void VS_Code_keeps_servers_under_servers_and_Cursor_without_a_type()
    {
        var v = Parse(AppSetups.Merge("vscode", AppScope.Project, "", Http))["servers"]!["ffxiv"]!;
        Assert.Equal("http", v["type"]!.GetValue<string>());
        var c = Parse(AppSetups.Merge("cursor", AppScope.Project, "", Http))["mcpServers"]!["ffxiv"]!.AsObject();
        Assert.False(c.ContainsKey("type"));
        Assert.Equal(Endpoint, c["url"]!.GetValue<string>());
        var cb = Parse(AppSetups.Merge("cursor", AppScope.Project, "", Bridge))["mcpServers"]!["ffxiv"]!.AsObject();
        Assert.False(cb.ContainsKey("type"));
        Assert.Equal(Bridge.Command, cb["command"]!.GetValue<string>());
    }

    [Fact]
    public void Copilot_lists_the_tools_only_in_its_own_file_and_writes_plain_json()
    {
        var global = AppSetups.Merge("copilot", AppScope.Global, "{\n  // mine\n  \"mcpServers\": { \"other\": {}, },\n}\n", Http);
        Assert.DoesNotContain("// mine", global);
        var g = Parse(global)["mcpServers"]!;
        Assert.NotNull(g["other"]);
        Assert.Equal("*", g["ffxiv"]!["tools"]![0]!.GetValue<string>());
        Assert.Equal("http", g["ffxiv"]!["type"]!.GetValue<string>());
        JsonDocument.Parse(global); // strict
        var project = Parse(AppSetups.Merge("copilot", AppScope.Project, "", Http))["mcpServers"]!["ffxiv"]!.AsObject();
        Assert.False(project.ContainsKey("tools"));
        Assert.Equal(AppSetups.ClaudeCodeTimeoutMs, project["timeout"]!.GetValue<int>()); // Copilot gives 30 seconds otherwise
        Assert.Equal("stdio", Parse(AppSetups.Merge("copilot", AppScope.Global, "", Bridge))["mcpServers"]!["ffxiv"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Codex_and_Grok_get_toml_with_their_own_header_key()
    {
        Assert.Equal($"[mcp_servers.ffxiv]\nurl = \"{Endpoint}\"\nhttp_headers = {{ \"Authorization\" = \"Bearer {Token}\" }}\ntool_timeout_sec = 1800\n",
            AppSetups.Merge("codex", AppScope.Global, "", Http));
        Assert.Equal($"[mcp_servers.ffxiv]\nurl = \"{Endpoint}\"\nheaders = {{ \"Authorization\" = \"Bearer {Token}\" }}\n",
            AppSetups.Merge("grok", AppScope.Global, "", Http));
        Assert.DoesNotContain("headers", AppSetups.Merge("codex", AppScope.Global, "", new HttpEntry(Endpoint, null)));
        var bridge = AppSetups.Merge("codex", AppScope.Project, "", Bridge);
        Assert.Contains("command = \"/mnt/c/Program Files/nodejs/node.exe\"\n", bridge);
        Assert.Contains("args = [\"C:\\\\Users\\\\Player\\\\AppData", bridge);
        Assert.Equal(EntryState.Current, AppSetups.StateOf("codex", bridge, Bridge));
    }

    // ---- editing the files

    public static TheoryData<string, string> Configs => new()
    {
        { "claude", "{\n  \"numStartups\": 3,\n  \"mcpServers\": {\n    \"other\": { \"type\": \"http\", \"url\": \"https://x\" }\n  }\n}\n" },
        { "opencode", "{\n  \"$schema\": \"https://opencode.ai/config.json\",\n  // my servers\n  \"mcp\": {\n    \"exa\": { \"type\": \"remote\", \"url\": \"u\" }, // search\n  },\n}\n" },
        { "vscode", "{\r\n\t\"servers\": {\r\n\t\t\"other\": { \"type\": \"stdio\", \"command\": \"x\" }\r\n\t},\r\n\t\"inputs\": []\r\n}" },
        { "cursor", "{\n  \"mcpServers\": {\n    \"other\": { \"command\": \"x\" }\n  }\n}\n" },
        { "copilot", "{\n  \"mcpServers\": {\n    \"other\": {\n      \"type\": \"http\",\n      \"url\": \"https://x\"\n    }\n  }\n}\n" },
        { "codex", "model = \"gpt-5\"\n\n[mcp_servers.other]\ncommand = \"npx\"\n" },
        { "grok", "model = \"grok-5\"\r\n" },
    };

    [Theory]
    [MemberData(nameof(Configs))]
    public void Taking_the_entry_out_again_gives_back_the_file(string app, string mine)
    {
        foreach (var entry in new ServerEntry[] { Http, Bridge })
            foreach (var scope in new[] { AppScope.Project, AppScope.Global })
            {
                var merged = AppSetups.Merge(app, scope, mine, entry);
                Assert.Equal(EntryState.Current, AppSetups.StateOf(app, merged, entry));
                Assert.Same(merged, AppSetups.Merge(app, scope, merged, entry));
                Assert.Equal(mine, AppSetups.Remove(app, scope, merged));
            }
    }

    [Theory]
    [MemberData(nameof(Configs))]
    public void The_players_comments_and_other_entries_stay(string app, string mine)
    {
        var merged = AppSetups.Merge(app, AppScope.Project, mine, Http);
        if (app != "copilot") foreach (var line in mine.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 1)) Assert.Contains(line, merged);
        if (app is "codex" or "grok") return;
        var other = mine.Contains("\"other\"") ? "other" : mine.Contains("\"exa\"") ? "exa" : null;
        if (other is not null) Assert.Contains($"\"{other}\"", merged);
    }

    [Fact]
    public void Files_xiv_mcp_made_are_empty_again_after_removal()
    {
        foreach (var app in ConfigApps)
        {
            var removed = AppSetups.Remove(app, AppScope.Project, AppSetups.Merge(app, AppScope.Project, "", Http));
            Assert.True(AppSetups.IsEmptyConfig(app, removed), app);
        }
        Assert.False(AppSetups.IsEmptyConfig("claude", "{ \"numStartups\": 1 }"));
        Assert.True(AppSetups.IsEmptyConfig("codex", "# nothing\n\n"));
        Assert.True(AppSetups.IsEmptyConfig("opencode", "// only a comment\n"));
    }

    [Fact]
    public void OpenCode_takes_over_an_entry_in_OpenCode_1s_shape()
    {
        const string v1 = "{\n  \"mcp\": {\n    \"exa\": { \"type\": \"remote\", \"url\": \"u\" },\n    \"ffxiv\": { \"type\": \"remote\", \"url\": \"http://localhost:1/mcp\" },\n  },\n}\n";
        Assert.Equal(EntryState.Outdated, AppSetups.StateOf("opencode", v1, Http));
        var merged = AppSetups.Merge("opencode", AppScope.Project, v1, Http);
        Assert.DoesNotContain("localhost:1/", merged);
        Assert.Equal(EntryState.Current, AppSetups.StateOf("opencode", merged, Http));
        var removed = AppSetups.Remove("opencode", AppScope.Project, merged);
        Assert.Equal(EntryState.None, AppSetups.StateOf("opencode", removed, Http));
        Assert.Contains("\"exa\"", removed);
        Assert.Equal(EntryState.None, AppSetups.StateOf("opencode", AppSetups.Remove("opencode", AppScope.Project, v1), Http));
    }

    [Fact]
    public void OpenCode_1s_server_named_servers_is_not_mistaken_for_the_list()
    {
        const string v1 = "{ \"mcp\": { \"servers\": { \"type\": \"local\", \"command\": [\"x\"] } } }";
        var merged = AppSetups.Merge("opencode", AppScope.Project, v1, Http);
        var mcp = Parse(merged)["mcp"]!;
        Assert.Equal("local", mcp["servers"]!["type"]!.GetValue<string>());
        Assert.Equal(Endpoint, mcp["ffxiv"]!["url"]!.GetValue<string>());
        Assert.Equal(EntryState.Current, AppSetups.StateOf("opencode", merged, Http));
    }

    [Fact]
    public void A_byte_order_mark_stays_and_a_comment_only_file_counts_as_empty()
    {
        var withBom = "\uFEFF{\n  \"mcpServers\": {\n    \"other\": {}\n  }\n}\n";
        var merged = AppSetups.Merge("cursor", AppScope.Project, withBom, Http);
        Assert.StartsWith("\uFEFF{", merged);
        Assert.Equal(withBom, AppSetups.Remove("cursor", AppScope.Project, merged));
        var commented = AppSetups.Merge("vscode", AppScope.Project, "// my servers\n", Http);
        Assert.StartsWith("// my servers\n{", commented);
        Assert.Equal(EntryState.Current, AppSetups.StateOf("vscode", commented, Http));
    }

    [Fact]
    public void A_name_written_twice_is_removed_entirely()
    {
        const string twice = "{\n  \"mcpServers\": {\n    \"ffxiv\": { \"url\": \"http://localhost:1/mcp\" },\n    \"ffxiv\": { \"url\": \"http://localhost:2/mcp\" }\n  }\n}\n";
        Assert.Equal(EntryState.None, AppSetups.StateOf("cursor", AppSetups.Remove("cursor", AppScope.Project, twice), Http));
    }

    [Fact]
    public void Codex_replaces_an_older_entry_with_its_sub_tables_in_place()
    {
        const string existing = "model = \"gpt-5\"\n\n[mcp_servers.ffxiv]\nurl = \"http://localhost:1/mcp\"\nbearer_token_env_var = \"XIVMCP_TOKEN\"\n\n" +
                                "[mcp_servers.ffxiv.env]\nA = \"b\"\n\n[profiles.work]\nmodel = \"o3\"\n";
        Assert.Equal(EntryState.Outdated, AppSetups.StateOf("codex", existing, Http));
        var toml = AppSetups.Merge("codex", AppScope.Global, existing, Http);
        Assert.Equal(1, toml.Split("[mcp_servers.ffxiv]").Length - 1);
        Assert.DoesNotContain("localhost:1", toml);
        Assert.DoesNotContain("mcp_servers.ffxiv.env", toml);
        Assert.Contains("[profiles.work]\nmodel = \"o3\"", toml);
        Assert.True(toml.IndexOf("[mcp_servers.ffxiv]", StringComparison.Ordinal) < toml.IndexOf("[profiles.work]", StringComparison.Ordinal));
        Assert.Equal("model = \"gpt-5\"\n\n[profiles.work]\nmodel = \"o3\"\n", AppSetups.Remove("codex", AppScope.Global, existing));
        Assert.Equal("model = \"gpt-5\"\n", AppSetups.Remove("codex", AppScope.Global, "model = \"gpt-5\"\n"));
    }

    // ---- reading an entry back

    [Fact]
    public void Entries_are_compared_with_what_xiv_mcp_would_write()
    {
        var current = AppSetups.Merge("claude", AppScope.Project, "", Http);
        Assert.Equal(EntryState.Current, AppSetups.StateOf("claude", current, Http));
        Assert.Equal(EntryState.Outdated, AppSetups.StateOf("claude", current, new HttpEntry(Endpoint, "new-token")));
        Assert.Equal(EntryState.Outdated, AppSetups.StateOf("claude", current, new HttpEntry("http://localhost:37522/mcp", Token)));
        Assert.Equal(EntryState.Outdated, AppSetups.StateOf("claude", current, Bridge)); // switched to WSL's bridge
        Assert.Equal(EntryState.None, AppSetups.StateOf("claude", "{ \"mcpServers\": { \"other\": {} } }", Http));
        Assert.Equal(EntryState.None, AppSetups.StateOf("claude", "", Http));
    }

    [Fact]
    public void An_entry_made_by_hand_is_recognised_as_not_xiv_mcps()
    {
        // A setup made by hand: OpenCode in WSL starting the player's own bridge script.
        const string byHand = "{\n\t\"mcp\": {\n\t\t\"servers\": {\n\t\t\t\"ffxiv\": {\n\t\t\t\t\"type\": \"local\",\n\t\t\t\t\"command\": [\"/home/player/ffxiv/tools/xivmcp-bridge.sh\"]\n\t\t\t}\n\t\t}\n\t}\n}\n";
        Assert.Equal(EntryState.ByHand, AppSetups.StateOf("opencode", byHand, Bridge));
        Assert.Equal(EntryState.ByHand, AppSetups.StateOf("cursor", "{ \"mcpServers\": { \"ffxiv\": { \"url\": \"https://example.com/mcp\" } } }", Http));
        Assert.Equal(EntryState.ByHand, AppSetups.StateOf("cursor", "{ \"mcpServers\": { \"ffxiv\": 3 } }", Http));
        Assert.Equal(EntryState.ByHand, AppSetups.StateOf("cursor", "{ not json", Http));
        Assert.Equal(EntryState.ByHand, AppSetups.StateOf("codex", "[mcp_servers.ffxiv]\nenabled = true\n", Http));
        Assert.True(AppSetups.IsOurs(Bridge));
        Assert.False(AppSetups.IsOurs(new CommandEntry("npx", ["-y", "some-bridge.js"])));
    }

    [Fact]
    public void The_entry_alone_shows_what_goes_into_the_file()
    {
        var json = Parse(AppSetups.EntryText("vscode", AppScope.Global, new HttpEntry(Endpoint, "<token>")));
        Assert.Equal("Bearer <token>", json["servers"]!["ffxiv"]!["headers"]!["Authorization"]!.GetValue<string>());
        Assert.StartsWith("[mcp_servers.ffxiv]\n", AppSetups.EntryText("grok", AppScope.Global, Http));
    }

    // ---- LM Studio: Bionic's server list, or the older app's mcp.json

    private const string BionicFile = @"C:\Users\Player\.lmstudio\apps\bionic\.internal\ng-mcp.json";
    private const string OlderFile = @"C:\Users\Player\.lmstudio\mcp.json";

    private const string BionicWithOther = """
        { "servers": [ { "id": "aa61372b-407d-457a-b936-1453c4f28676", "name": "Ex", "enabled": true,
                         "connection": { "type": "stdio", "command": "ex-mcp", "args": [], "env": {} } } ] }
        """;

    [Fact]
    public void LM_Studio_writes_Bionics_list_unless_only_the_older_apps_file_is_there()
    {
        Assert.Equal(BionicFile, AppSetups.ConfigFile("lmstudio", AppScope.Global, Win, null, None));
        Assert.Equal(BionicFile, AppSetups.ConfigFile("lmstudio", AppScope.Global, Win, null, p => p.EndsWith(@"apps\bionic") || p == OlderFile));
        Assert.Equal(OlderFile, AppSetups.ConfigFile("lmstudio", AppScope.Global, Win, null, p => p == OlderFile));
        Assert.Throws<ArgumentException>(() => AppSetups.ConfigFile("lmstudio", AppScope.Project, Win, @"C:\p", None));
        Assert.False(AppSetups.App("lmstudio").Project);
        Assert.Equal(AppKind.ConfigFile, AppSetups.App("lmstudio").Kind);
    }

    [Fact]
    public void Bionic_gets_a_streamable_http_server_with_a_bearer_token_beside_the_others()
    {
        var json = Parse(AppSetups.Merge("lmstudio", AppScope.Global, BionicWithOther, Http, BionicFile));
        var servers = json["servers"]!.AsArray();
        Assert.Equal(2, servers.Count);
        Assert.Equal("Ex", servers[0]!["name"]!.GetValue<string>());
        var mine = servers[1]!;
        Assert.True(Guid.TryParse(mine["id"]!.GetValue<string>(), out _));
        Assert.Equal("ffxiv", mine["name"]!.GetValue<string>());
        Assert.True(mine["enabled"]!.GetValue<bool>());
        var connection = mine["connection"]!;
        Assert.Equal("streamableHttp", connection["type"]!.GetValue<string>());
        Assert.Equal(Endpoint, connection["url"]!.GetValue<string>());
        Assert.Empty(connection["headers"]!.AsObject());
        Assert.Equal("bearerToken", connection["auth"]!["type"]!.GetValue<string>());
        Assert.Equal(Token, connection["auth"]!["token"]!.GetValue<string>());
    }

    [Fact]
    public void Bionic_updates_its_entry_in_place_keeping_its_id_and_the_players_switch()
    {
        var once = AppSetups.Merge("lmstudio", AppScope.Global, BionicWithOther, Http, BionicFile);
        var id = Parse(once)["servers"]![1]!["id"]!.GetValue<string>();
        Assert.Same(once, AppSetups.Merge("lmstudio", AppScope.Global, once, Http, BionicFile));
        var doc = Parse(once);
        doc["servers"]![1]!["enabled"] = false; // switched off in Bionic's settings
        var switchedOff = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var newToken = new HttpEntry(Endpoint, null);
        Assert.Equal(EntryState.Outdated, AppSetups.StateOf("lmstudio", switchedOff, newToken, BionicFile));
        var updated = Parse(AppSetups.Merge("lmstudio", AppScope.Global, switchedOff, newToken, BionicFile))["servers"]!.AsArray();
        Assert.Equal(2, updated.Count);
        Assert.Equal(id, updated[1]!["id"]!.GetValue<string>());
        Assert.False(updated[1]!["enabled"]!.GetValue<bool>());
        Assert.Equal("none", updated[1]!["connection"]!["auth"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Bionic_entries_are_read_back_and_removed_by_name_leaving_the_others()
    {
        var added = AppSetups.Merge("lmstudio", AppScope.Global, "", Http, BionicFile);
        Assert.Equal(EntryState.Current, AppSetups.StateOf("lmstudio", added, Http, BionicFile));
        Assert.Equal(EntryState.None, AppSetups.StateOf("lmstudio", BionicWithOther, Http, BionicFile));
        var removed = AppSetups.Remove("lmstudio", AppScope.Global, AppSetups.Merge("lmstudio", AppScope.Global, BionicWithOther, Http, BionicFile), BionicFile);
        Assert.Equal("Ex", Assert.Single(Parse(removed)["servers"]!.AsArray())!["name"]!.GetValue<string>());
        Assert.Same(BionicWithOther, AppSetups.Remove("lmstudio", AppScope.Global, BionicWithOther, BionicFile));
        Assert.True(AppSetups.IsEmptyConfig("lmstudio", AppSetups.Remove("lmstudio", AppScope.Global, added, BionicFile), BionicFile));
        Assert.False(AppSetups.IsEmptyConfig("lmstudio", removed, BionicFile));
        Assert.Equal(EntryState.ByHand, AppSetups.StateOf("lmstudio", """{ "servers": [ { "name": "ffxiv", "connection": { "type": "stdio" } } ] }""", Http, BionicFile));
        Assert.Equal(EntryState.ByHand, AppSetups.StateOf("lmstudio", "{ not json", Http, BionicFile));
    }

    [Fact]
    public void The_older_LM_Studio_app_gets_cursors_shape_in_place()
    {
        const string mine = "{\n  // my servers\n  \"mcpServers\": {\n    \"other\": { \"command\": \"npx\" }\n  }\n}\n";
        var merged = AppSetups.Merge("lmstudio", AppScope.Global, mine, Http, OlderFile);
        Assert.Contains("// my servers", merged);
        var entry = Parse(merged)["mcpServers"]!["ffxiv"]!.AsObject();
        Assert.False(entry.ContainsKey("type"));
        Assert.Equal(Endpoint, entry["url"]!.GetValue<string>());
        Assert.Equal($"Bearer {Token}", entry["headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal(mine, AppSetups.Remove("lmstudio", AppScope.Global, merged, OlderFile));
    }

    [Theory]
    [InlineData("opencode v2.4.4", 2)]
    [InlineData("2.4.3", 2)]
    [InlineData("1.14.33\n", 1)]
    [InlineData("'opencode' is not recognized", null)]
    public void OpenCode_versions_come_from_its_version_output(string output, int? major) =>
        Assert.Equal(major, AppSetups.OpencodeMajorVersion(output));
}
