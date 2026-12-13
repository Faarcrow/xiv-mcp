using System.IO.Compression;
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
}
