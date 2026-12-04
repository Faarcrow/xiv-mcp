using System.Text.Json.Nodes;
using XivMcp.Mcp;

namespace XivMcp.Tests;

public class ModernProtocolTests
{
    private static JsonObject Message(string method, JsonObject? extra = null, string version = ModernProtocol.Version, bool capabilities = true, JsonNode? id = null)
    {
        var meta = new JsonObject { [ModernProtocol.MetaVersion] = version, [ModernProtocol.MetaClientInfo] = new JsonObject { ["name"] = "claude-code", ["version"] = "2.1.337" } };
        if (capabilities) meta[ModernProtocol.MetaCapabilities] = new JsonObject { ["extensions"] = new JsonObject { [ModernProtocol.TasksExtension] = new JsonObject() } };
        var p = extra ?? new JsonObject();
        p["_meta"] = meta;
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id ?? 1, ["method"] = method, ["params"] = p };
    }

    private static Func<string, string?> Headers(params (string Name, string Value)[] h) =>
        name => h.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    [Fact]
    public void A_request_with_the_modern_meta_or_a_modern_version_header_takes_the_modern_path()
    {
        Assert.True(ModernProtocol.IsModern(Message("tools/list"), null));
        Assert.True(ModernProtocol.IsModern(new JsonObject { ["method"] = "tools/list" }, "2026-07-28"));
        Assert.True(ModernProtocol.IsModern(new JsonObject { ["method"] = "tools/list" }, "2027-01-01"));
        Assert.False(ModernProtocol.IsModern(new JsonObject { ["method"] = "initialize", ["params"] = new JsonObject() }, null));
        Assert.False(ModernProtocol.IsModern(new JsonObject { ["method"] = "tools/list" }, "2025-11-25"));
    }

    [Fact]
    public void A_good_request_is_read_with_its_client_and_extensions()
    {
        var (r, f) = ModernProtocol.Parse(Message("tools/call", new JsonObject { ["name"] = "get_game_status" }),
            Headers(("MCP-Protocol-Version", "2026-07-28"), ("Mcp-Method", "tools/call"), ("Mcp-Name", "get_game_status")));
        Assert.Null(f);
        Assert.Equal("claude-code 2.1.337", r!.Client);
        Assert.True(r.Has(ModernProtocol.TasksExtension));
        Assert.False(r.Has(ModernProtocol.SkillsExtension));
        Assert.False(r.IsNotification);
    }

    [Fact]
    public void Missing_meta_fields_are_invalid_params_with_status_400()
    {
        var (_, f) = ModernProtocol.Parse(Message("tools/list", capabilities: false), null);
        Assert.Equal(ModernProtocol.InvalidParams, f!.Code);
        Assert.Equal(400, f.HttpStatus);
        var (_, g) = ModernProtocol.Parse(new JsonObject { ["id"] = 1, ["method"] = "tools/list", ["params"] = new JsonObject() }, null);
        Assert.Equal(ModernProtocol.InvalidParams, g!.Code);
    }

    [Fact]
    public void An_unknown_version_names_the_supported_ones()
    {
        var (_, f) = ModernProtocol.Parse(Message("server/discover", version: "2027-03-01"), null);
        Assert.Equal(ModernProtocol.UnsupportedVersion, f!.Code);
        Assert.Equal("2026-07-28", f.Data!["supported"]![0]!.GetValue<string>());
        Assert.Equal("2027-03-01", f.Data["requested"]!.GetValue<string>());
        Assert.Equal(400, f.HttpStatus);
    }

    [Theory]
    [InlineData(null, "tools/call", "buy_item")]                  // version header missing
    [InlineData("2026-07-28", "tools/list", "buy_item")]          // method differs
    [InlineData("2026-07-28", "tools/call", "sell_item")]         // name differs
    [InlineData("2026-07-28", "tools/call", null)]                // name missing
    public void Headers_must_repeat_the_body(string? version, string? method, string? name)
    {
        var headers = new List<(string, string)>();
        if (version is not null) headers.Add(("MCP-Protocol-Version", version));
        if (method is not null) headers.Add(("Mcp-Method", method));
        if (name is not null) headers.Add(("Mcp-Name", name));
        var (_, f) = ModernProtocol.Parse(Message("tools/call", new JsonObject { ["name"] = "buy_item" }), Headers([.. headers]));
        Assert.Equal(ModernProtocol.HeaderMismatch, f!.Code);
        Assert.Equal(400, f.HttpStatus);
    }

    [Fact]
    public void Header_values_can_come_base64_encoded()
    {
        Assert.Equal("Café", ModernProtocol.DecodeHeader("=?base64?" + Convert.ToBase64String("Café"u8.ToArray()) + "?="));
        var uri = "xiv://cache/retainers";
        var (_, f) = ModernProtocol.Parse(Message("resources/read", new JsonObject { ["uri"] = uri }),
            Headers(("MCP-Protocol-Version", "2026-07-28"), ("Mcp-Method", "resources/read"),
                    ("Mcp-Name", "=?base64?" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(uri)) + "?=")));
        Assert.Null(f);
    }

    [Fact]
    public void Methods_without_a_target_need_no_name_header()
    {
        var (_, f) = ModernProtocol.Parse(Message("tools/list"), Headers(("MCP-Protocol-Version", "2026-07-28"), ("Mcp-Method", "tools/list")));
        Assert.Null(f);
        Assert.Equal("t1", ModernProtocol.NameOf("tasks/get", new JsonObject { ["taskId"] = "t1" }));
    }

    [Fact]
    public void A_complete_result_carries_its_type_server_and_cache_hints()
    {
        var info = new JsonObject { ["name"] = "xiv-mcp", ["version"] = "0.3.0" };
        var r = ModernProtocol.Complete(new JsonObject { ["tools"] = new JsonArray() }, info, 60_000, "private");
        Assert.Equal("complete", r["resultType"]!.GetValue<string>());
        Assert.Equal("xiv-mcp", r["_meta"]![ModernProtocol.MetaServerInfo]!["name"]!.GetValue<string>());
        Assert.Equal(60_000, r["ttlMs"]!.GetValue<int>());
        Assert.Equal("private", r["cacheScope"]!.GetValue<string>());
        Assert.Null(ModernProtocol.Complete(new JsonObject(), info)["ttlMs"]);
    }

    [Fact]
    public void Unknown_methods_are_404_and_other_errors_200() =>
        Assert.Equal((404, 200), (ModernProtocol.HttpStatusFor(ModernProtocol.MethodNotFound), ModernProtocol.HttpStatusFor(-32603)));

    [Fact]
    public void A_listen_filter_keeps_what_the_server_sends()
    {
        var (r, _) = ModernProtocol.Parse(Message("subscriptions/listen", new JsonObject
        {
            ["notifications"] = new JsonObject
            {
                ["toolsListChanged"] = true, ["promptsListChanged"] = true,
                ["resourceSubscriptions"] = new JsonArray("xiv://cache/retainers", "xiv://cache/nope"),
                ["taskIds"] = new JsonArray("t1", "t9"),
            },
        }), null);
        var (filter, f) = ModernProtocol.ParseListen(r!, u => u == "xiv://cache/retainers" ? u : null, t => t == "t1");
        Assert.Null(f);
        var ack = filter!.Honoured();
        Assert.True(ack["toolsListChanged"]!.GetValue<bool>());
        Assert.Null(ack["promptsListChanged"]);
        Assert.Equal(["xiv://cache/retainers"], filter.ResourceSubscriptions);
        Assert.Equal(["t1"], filter.TaskIds);
    }

    [Fact]
    public void Task_ids_on_a_listen_need_the_tasks_extension()
    {
        var m = Message("subscriptions/listen", new JsonObject { ["notifications"] = new JsonObject { ["taskIds"] = new JsonArray("t1") } }, capabilities: false);
        m["params"]!["_meta"]![ModernProtocol.MetaCapabilities] = new JsonObject();
        var (r, _) = ModernProtocol.Parse(m, null);
        var (_, f) = ModernProtocol.ParseListen(r!, u => u, _ => true);
        Assert.Equal(ModernProtocol.MissingCapability, f!.Code);
    }

    [Fact]
    public void Listen_notifications_carry_the_subscription_id()
    {
        var n = ModernProtocol.Tagged("notifications/tools/list_changed", JsonValue.Create("listen-1"));
        Assert.Equal("listen-1", n["params"]!["_meta"]![ModernProtocol.MetaSubscription]!.GetValue<string>());
    }
}
