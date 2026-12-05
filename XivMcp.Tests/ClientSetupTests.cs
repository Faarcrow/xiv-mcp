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
}
