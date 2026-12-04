using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using XivMcp.Connect;

namespace XivMcp.Tests;

public class ClientSetupTests
{
    private const string Endpoint = "http://localhost:37521/mcp";
    private const string Token = "abc123";

    private static JsonObject Json(string s) => JsonNode.Parse(s)!.AsObject();

    // ---- Claude Desktop: an .mcpb bundle with a stdio bridge

    [Fact]
    public void Mcpb_manifest_runs_the_bridge_with_node_and_passes_the_address_and_token()
    {
        var m = Json(ClientSetup.McpbManifest("0.2.0", Endpoint, Token));
        Assert.Equal("0.3", m["manifest_version"]!.GetValue<string>());
        Assert.Equal("0.2.0", m["version"]!.GetValue<string>());
        Assert.Equal("node", m["server"]!["type"]!.GetValue<string>());
        Assert.Equal("server/index.js", m["server"]!["entry_point"]!.GetValue<string>());
        var config = m["server"]!["mcp_config"]!;
        Assert.Equal("node", config["command"]!.GetValue<string>());
        Assert.Equal("${__dirname}/server/index.js", config["args"]![0]!.GetValue<string>());
        Assert.Equal(Endpoint, config["env"]!["XIVMCP_URL"]!.GetValue<string>());
        Assert.Equal(Token, config["env"]!["XIVMCP_TOKEN"]!.GetValue<string>());
        Assert.Equal("icon.png", m["icon"]!.GetValue<string>());
        Assert.True(m["tools_generated"]!.GetValue<bool>());
        Assert.NotNull(m["author"]!["name"]);
    }

    [Fact]
    public void Mcpb_manifest_without_a_token_sends_none()
    {
        var env = Json(ClientSetup.McpbManifest("0.2.0", Endpoint, null))["server"]!["mcp_config"]!["env"]!.AsObject();
        Assert.False(env.ContainsKey("XIVMCP_TOKEN"));
    }

    [Fact]
    public void Mcpb_bundle_holds_the_manifest_the_bridge_and_the_icon()
    {
        using var stream = new MemoryStream();
        ClientSetup.WriteMcpb(stream, "0.2.0", Endpoint, Token, [1, 2, 3]);
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        Assert.Equal(["icon.png", "manifest.json", "server/index.js"], zip.Entries.Select(e => e.FullName).Order());
        using var bridge = new StreamReader(zip.GetEntry("server/index.js")!.Open());
        var js = bridge.ReadToEnd();
        Assert.Contains("XIVMCP_URL", js);
        Assert.Contains("XIVMCP_TOKEN", js);
    }

    [Fact]
    public void Mcpb_bundle_skips_the_icon_when_there_is_none()
    {
        using var stream = new MemoryStream();
        ClientSetup.WriteMcpb(stream, "0.2.0", Endpoint, Token, null);
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        Assert.Null(zip.GetEntry("icon.png"));
        using var manifest = new StreamReader(zip.GetEntry("manifest.json")!.Open());
        Assert.False(Json(manifest.ReadToEnd()).ContainsKey("icon"));
    }

    // ---- install links

    [Fact]
    public void VsCode_link_carries_the_server_as_url_encoded_json()
    {
        var link = ClientSetup.VsCodeLink(Endpoint, Token);
        Assert.StartsWith("vscode:mcp/install?", link);
        var config = Json(Uri.UnescapeDataString(link["vscode:mcp/install?".Length..]));
        Assert.Equal("ffxiv", config["name"]!.GetValue<string>());
        Assert.Equal("http", config["type"]!.GetValue<string>());
        Assert.Equal(Endpoint, config["url"]!.GetValue<string>());
        Assert.Equal($"Bearer {Token}", config["headers"]!["Authorization"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("cursor://anysphere.cursor-deeplink/mcp/install?")]
    [InlineData("lmstudio://add_mcp?")]
    public void Cursor_and_LM_Studio_links_carry_a_base64_config(string prefix)
    {
        var link = prefix.StartsWith("cursor") ? ClientSetup.CursorLink(Endpoint, Token) : ClientSetup.LmStudioLink(Endpoint, Token);
        Assert.StartsWith(prefix, link);
        var query = System.Web.HttpUtility.ParseQueryString(link[prefix.Length..]);
        Assert.Equal("ffxiv", query["name"]);
        var config = Json(Encoding.UTF8.GetString(Convert.FromBase64String(query["config"]!)));
        Assert.Equal(Endpoint, config["url"]!.GetValue<string>());
        Assert.Equal($"Bearer {Token}", config["headers"]!["Authorization"]!.GetValue<string>());
    }

    [Fact]
    public void Links_without_a_token_send_no_headers()
    {
        var config = Json(Uri.UnescapeDataString(ClientSetup.VsCodeLink(Endpoint, null)["vscode:mcp/install?".Length..]));
        Assert.False(config.ContainsKey("headers"));
    }

    // ---- Claude Code: the claude CLI

    [Fact]
    public void Claude_Code_adds_the_server_for_all_projects_with_the_token_header()
    {
        var args = ClientSetup.ClaudeCodeAddArgs(Endpoint, Token);
        Assert.Equal(["mcp", "add-json", "--scope", "user", "ffxiv"], args[..^1]);
        var entry = JsonNode.Parse(args[^1])!.AsObject();
        Assert.Equal("http", entry["type"]!.GetValue<string>());
        Assert.Equal(Endpoint, entry["url"]!.GetValue<string>());
        Assert.Equal($"Bearer {Token}", entry["headers"]!["Authorization"]!.GetValue<string>());
        Assert.False(JsonNode.Parse(ClientSetup.ClaudeCodeAddArgs(Endpoint, null)[^1])!.AsObject().ContainsKey("headers"));
    }

    [Fact]
    public void Claude_Code_waits_for_tools_that_take_minutes()
    {
        // Without a timeout of its own, Claude Code gives an HTTP server's calls 60 seconds; logins, walks and the bell take longer.
        var entry = JsonNode.Parse(ClientSetup.ClaudeCodeAddArgs(Endpoint, Token)[^1])!;
        Assert.Equal(30 * 60 * 1000, entry["timeout"]!.GetValue<int>());
    }

    [Fact]
    public void Claude_Code_removes_only_the_user_entry_before_adding_again() =>
        Assert.Equal(["mcp", "remove", "--scope", "user", "ffxiv"], ClientSetup.ClaudeCodeRemoveArgs());

    // ---- JSON configs (LM Studio's ~/.lmstudio/mcp.json)

    [Fact]
    public void A_json_entry_is_added_to_an_empty_or_missing_config()
    {
        foreach (var existing in new[] { "", "{}" })
        {
            var server = Json(ClientSetup.MergeJsonServer(existing, "mcpServers", Endpoint, Token))["mcpServers"]!["ffxiv"]!;
            Assert.Equal(Endpoint, server["url"]!.GetValue<string>());
            Assert.Equal($"Bearer {Token}", server["headers"]!["Authorization"]!.GetValue<string>());
        }
    }

    [Fact]
    public void A_json_entry_keeps_the_other_servers_and_settings_and_replaces_an_older_one()
    {
        const string existing = """{ "mcpServers": { "other": { "command": "npx" }, "ffxiv": { "url": "http://localhost:1/mcp" } }, "keep": true }""";
        var json = Json(ClientSetup.MergeJsonServer(existing, "mcpServers", Endpoint, null));
        Assert.Equal("npx", json["mcpServers"]!["other"]!["command"]!.GetValue<string>());
        Assert.Equal(Endpoint, json["mcpServers"]!["ffxiv"]!["url"]!.GetValue<string>());
        Assert.False(json["mcpServers"]!["ffxiv"]!.AsObject().ContainsKey("headers"));
        Assert.True(json["keep"]!.GetValue<bool>());
    }

    [Fact]
    public void Removing_a_json_entry_keeps_everything_else()
    {
        const string existing = """{ "mcpServers": { "other": {}, "ffxiv": { "url": "x" } } }""";
        var json = Json(ClientSetup.RemoveJsonServer(existing, "mcpServers"));
        Assert.True(json["mcpServers"]!.AsObject().ContainsKey("other"));
        Assert.False(json["mcpServers"]!.AsObject().ContainsKey("ffxiv"));
        Assert.Equal("{}", ClientSetup.RemoveJsonServer("{}", "mcpServers"));
    }

    [Fact]
    public void A_json_config_that_cannot_be_read_is_not_overwritten() =>
        Assert.Throws<FormatException>(() => ClientSetup.MergeJsonServer("{ not json", "mcpServers", Endpoint, Token));

    // ---- LM Studio's Bionic app: ~/.lmstudio/apps/bionic/.internal/ng-mcp.json

    private const string BionicWithOther = """
        { "servers": [ { "id": "aa61372b-407d-457a-b936-1453c4f28676", "name": "Ex", "enabled": true,
                         "connection": { "type": "stdio", "command": "ex-mcp", "args": [], "env": {} } } ] }
        """;

    [Fact]
    public void Bionic_gets_a_streamable_http_server_with_a_bearer_token()
    {
        var json = Json(ClientSetup.MergeBionicConfig(BionicWithOther, Endpoint, Token, "11111111-2222-3333-4444-555555555555"));
        var servers = json["servers"]!.AsArray();
        Assert.Equal(2, servers.Count);
        Assert.Equal("Ex", servers[0]!["name"]!.GetValue<string>());
        var mine = servers[1]!;
        Assert.Equal("11111111-2222-3333-4444-555555555555", mine["id"]!.GetValue<string>());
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
    public void Bionic_updates_its_entry_in_place_keeping_the_id()
    {
        var once = ClientSetup.MergeBionicConfig(BionicWithOther, Endpoint, Token, "11111111-2222-3333-4444-555555555555");
        var json = Json(ClientSetup.MergeBionicConfig(once, "http://localhost:1/mcp", null, "99999999-2222-3333-4444-555555555555"));
        var servers = json["servers"]!.AsArray();
        Assert.Equal(2, servers.Count);
        Assert.Equal("11111111-2222-3333-4444-555555555555", servers[1]!["id"]!.GetValue<string>());
        Assert.Equal("none", servers[1]!["connection"]!["auth"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Bionic_entries_are_found_and_removed_by_name_leaving_the_others()
    {
        var added = ClientSetup.MergeBionicConfig("", Endpoint, Token, "11111111-2222-3333-4444-555555555555");
        Assert.True(XivMcp.Connect.SetupStatus.BionicHasServer(added));
        Assert.False(XivMcp.Connect.SetupStatus.BionicHasServer(BionicWithOther));
        var removed = Json(ClientSetup.RemoveBionicServer(ClientSetup.MergeBionicConfig(BionicWithOther, Endpoint, Token, "11111111-2222-3333-4444-555555555555")));
        Assert.Equal("Ex", Assert.Single(removed["servers"]!.AsArray())!["name"]!.GetValue<string>());
    }

    // ---- GitHub Copilot: ~/.copilot/mcp-config.json

    [Fact]
    public void Copilot_entries_are_http_servers_with_all_tools()
    {
        var server = Json(ClientSetup.MergeCopilotConfig("""{ "mcpServers": { "other": {} } }""", Endpoint, Token))["mcpServers"]!;
        Assert.NotNull(server["other"]);
        Assert.Equal("http", server["ffxiv"]!["type"]!.GetValue<string>());
        Assert.Equal(Endpoint, server["ffxiv"]!["url"]!.GetValue<string>());
        Assert.Equal($"Bearer {Token}", server["ffxiv"]!["headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal("*", Assert.Single(server["ffxiv"]!["tools"]!.AsArray())!.GetValue<string>());
    }

    // ---- OpenCode 2: ~/.config/opencode/opencode.json(c), edited in place

    [Fact]
    public void OpenCode_entries_are_remote_servers_under_mcp_servers()
    {
        var config = Json(ClientSetup.MergeOpencodeConfig("", Endpoint, Token));
        var server = config["mcp"]!["servers"]!["ffxiv"]!;
        Assert.Equal("remote", server["type"]!.GetValue<string>());
        Assert.Equal(Endpoint, server["url"]!.GetValue<string>());
        Assert.Equal($"Bearer {Token}", server["headers"]!["Authorization"]!.GetValue<string>());
        Assert.Null(server["timeout"]); // OpenCode 2 gives a tool call 12 hours
        Assert.Null(Json(ClientSetup.MergeOpencodeConfig("", Endpoint, null))["mcp"]!["servers"]!["ffxiv"]!["headers"]);
        Assert.True(SetupStatus.OpencodeHasServer(config.ToJsonString()));
    }

    [Fact]
    public void OpenCode_keeps_the_players_comments_and_takes_over_an_entry_in_OpenCode_1s_shape()
    {
        const string mine = "{\n  // my setup\n  \"mcp\": {\n    \"exa\": { \"type\": \"remote\", \"url\": \"https://mcp.exa.ai/mcp\" },\n" +
                            "    \"ffxiv\": { \"type\": \"remote\", \"url\": \"http://localhost:1/mcp\" },\n  },\n}\n";
        var merged = ClientSetup.MergeOpencodeConfig(mine, Endpoint, Token);
        Assert.Contains("// my setup", merged);
        Assert.Contains("\"exa\": { \"type\": \"remote\", \"url\": \"https://mcp.exa.ai/mcp\" },", merged);
        Assert.DoesNotContain("localhost:1/", merged);
        Assert.Contains(Endpoint, merged);
        Assert.Same(merged, ClientSetup.MergeOpencodeConfig(merged, Endpoint, Token));
        var removed = ClientSetup.RemoveOpencodeServer(merged);
        Assert.False(SetupStatus.OpencodeHasServer(removed));
        Assert.Contains("\"exa\"", removed);
        Assert.False(SetupStatus.OpencodeHasServer(ClientSetup.RemoveOpencodeServer(mine)));
        Assert.Throws<FormatException>(() => ClientSetup.MergeOpencodeConfig("[]", Endpoint, Token));
    }

    [Theory]
    [InlineData("{\n  \"model\": \"x\"\n}\n")]
    [InlineData("{\n  \"mcp\": {\n    \"exa\": { \"type\": \"remote\", \"url\": \"u\" }, // search\n  },\n}\n")]
    [InlineData("{\r\n\t\"mcp\": {\r\n\t\t\"servers\": {\r\n\t\t\t\"exa\": {}\r\n\t\t}\r\n\t}\r\n}")]
    public void Taking_OpenCode_out_again_gives_back_the_file(string mine)
    {
        Assert.Equal(mine, ClientSetup.RemoveOpencodeServer(ClientSetup.MergeOpencodeConfig(mine, Endpoint, Token)));
        // Files that started empty keep the braces.
        Assert.Equal("{\n}\n", ClientSetup.RemoveOpencodeServer(ClientSetup.MergeOpencodeConfig("", Endpoint, Token)));
        Assert.Equal("{\n}", ClientSetup.RemoveOpencodeServer(ClientSetup.MergeOpencodeConfig("{}", Endpoint, Token)));
    }

    [Theory]
    [InlineData("opencode v2.4.4", 2)]
    [InlineData("2.4.3", 2)]
    [InlineData("1.14.33\n", 1)]
    [InlineData("opencode 2.5.0-beta.3", 2)]
    [InlineData("'opencode' is not recognized", null)]
    public void OpenCode_versions_come_from_its_version_output(string output, int? major) =>
        Assert.Equal(major, ClientSetup.OpencodeMajorVersion(output));

    // ---- Grok Build: ~/.grok/config.toml (Codex's format, with "headers")

    [Fact]
    public void Grok_entries_use_the_headers_key()
    {
        var toml = ClientSetup.MergeGrokConfig("", Endpoint, Token);
        Assert.Equal($"[mcp_servers.ffxiv]\nurl = \"{Endpoint}\"\nheaders = {{ \"Authorization\" = \"Bearer {Token}\" }}\n", toml);
        Assert.True(ClientSetup.HasCodexEntry(toml));
        Assert.Equal("", ClientSetup.RemoveCodexEntry(toml));
    }

    // ---- Codex: ~/.codex/config.toml

    [Fact]
    public void Codex_entry_is_added_to_an_empty_config()
    {
        var toml = ClientSetup.MergeCodexConfig("", Endpoint, Token);
        Assert.Equal($"[mcp_servers.ffxiv]\nurl = \"{Endpoint}\"\nhttp_headers = {{ \"Authorization\" = \"Bearer {Token}\" }}\n", toml);
    }

    [Fact]
    public void Codex_entry_keeps_everything_else_in_the_config()
    {
        const string existing = "model = \"gpt-5\"\n\n[mcp_servers.other]\ncommand = \"npx\"\n";
        var toml = ClientSetup.MergeCodexConfig(existing, Endpoint, Token);
        Assert.StartsWith(existing, toml);
        Assert.Contains("[mcp_servers.ffxiv]", toml);
    }

    [Fact]
    public void Codex_entry_replaces_an_older_one_with_its_sub_tables_in_place()
    {
        const string existing = "model = \"gpt-5\"\n\n[mcp_servers.ffxiv]\nurl = \"http://localhost:1/mcp\"\nbearer_token_env_var = \"XIVMCP_TOKEN\"\n\n" +
                                "[mcp_servers.ffxiv.env]\nA = \"b\"\n\n[profiles.work]\nmodel = \"o3\"\n";
        var toml = ClientSetup.MergeCodexConfig(existing, Endpoint, Token);
        Assert.Equal(1, toml.Split("[mcp_servers.ffxiv]").Length - 1);
        Assert.DoesNotContain("localhost:1", toml);
        Assert.DoesNotContain("mcp_servers.ffxiv.env", toml);
        Assert.DoesNotContain("bearer_token_env_var", toml);
        Assert.Contains("[profiles.work]\nmodel = \"o3\"", toml);
        Assert.True(toml.IndexOf("[mcp_servers.ffxiv]", StringComparison.Ordinal) < toml.IndexOf("[profiles.work]", StringComparison.Ordinal));
    }

    [Fact]
    public void Codex_merge_is_idempotent_and_keeps_windows_line_endings()
    {
        const string existing = "model = \"gpt-5\"\r\n";
        var once = ClientSetup.MergeCodexConfig(existing, Endpoint, Token);
        Assert.Equal(once, ClientSetup.MergeCodexConfig(once, Endpoint, Token));
        Assert.DoesNotContain("\n", once.Replace("\r\n", ""));
    }

    [Fact]
    public void Codex_entry_without_a_token_has_no_headers()
    {
        Assert.DoesNotContain("http_headers", ClientSetup.MergeCodexConfig("", Endpoint, null));
    }

    [Fact]
    public void Removing_the_Codex_entry_takes_its_sub_tables_and_keeps_the_rest()
    {
        const string existing = "model = \"gpt-5\"\n\n[mcp_servers.ffxiv]\nurl = \"x\"\n\n[mcp_servers.ffxiv.env]\nA = \"b\"\n\n[profiles.work]\nmodel = \"o3\"\n";
        var toml = ClientSetup.RemoveCodexEntry(existing);
        Assert.False(ClientSetup.HasCodexEntry(toml));
        Assert.Equal("model = \"gpt-5\"\n\n[profiles.work]\nmodel = \"o3\"\n", toml);
    }

    [Fact]
    public void Removing_an_added_entry_gives_back_the_original_config()
    {
        const string existing = "model = \"gpt-5\"\r\n";
        Assert.Equal(existing, ClientSetup.RemoveCodexEntry(ClientSetup.MergeCodexConfig(existing, Endpoint, Token)));
        Assert.Equal("", ClientSetup.RemoveCodexEntry(ClientSetup.MergeCodexConfig("", Endpoint, Token)));
    }

    [Fact]
    public void Removing_from_a_config_without_the_entry_changes_nothing() =>
        Assert.Equal("model = \"gpt-5\"\n", ClientSetup.RemoveCodexEntry("model = \"gpt-5\"\n"));

    [Fact]
    public void Claude_Code_removes_project_entries_with_the_local_scope() =>
        Assert.Equal(["mcp", "remove", "--scope", "local", "ffxiv"], ClientSetup.ClaudeCodeRemoveArgs("local"));

    [Fact]
    public void Codex_config_reports_whether_the_entry_is_there() =>
        Assert.True(ClientSetup.HasCodexEntry(ClientSetup.MergeCodexConfig("", Endpoint, Token)));
}
