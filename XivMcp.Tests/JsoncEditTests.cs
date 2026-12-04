using System.Text.Json;
using System.Text.Json.Nodes;
using XivMcp.Connect;

namespace XivMcp.Tests;

public class JsoncEditTests
{
    private static readonly string[] Path = ["mcp", "servers", "ffxiv"];
    private static readonly JsonNode Server = JsonNode.Parse("""{ "type": "remote", "url": "http://localhost:37521/mcp" }""")!;

    private static JsonObject Parse(string text) =>
        JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();

    // A config as OpenCode's docs write them: comments, trailing commas, OpenCode 1 entries. (LF even where git checks out CRLF.)
    private static readonly string Commented = """
        {
          "$schema": "https://opencode.ai/config.json",
          // my servers
          "mcp": {
            "exa": {
              "type": "remote",
              "url": "https://mcp.exa.ai/mcp", // search
            },
          },
          /* the model */
          "model": "anthropic/claude-opus-5-5",
        }
        """.Replace("\r\n", "\n");

    [Fact]
    public void An_empty_file_becomes_a_config_with_just_the_value()
    {
        Assert.Equal("{\n  \"mcp\": {\n    \"servers\": {\n      \"ffxiv\": {\n        \"type\": \"remote\",\n        \"url\": \"http://localhost:37521/mcp\"\n      }\n    }\n  }\n}\n",
            JsoncEdit.Set("", Path, Server));
    }

    [Fact]
    public void Comments_trailing_commas_and_the_other_entries_stay_as_written()
    {
        var edited = JsoncEdit.Set(Commented, Path, Server);
        Assert.Contains("// my servers", edited);
        Assert.Contains("\"url\": \"https://mcp.exa.ai/mcp\", // search", edited);
        Assert.Contains("/* the model */", edited);
        var mcp = Parse(edited)["mcp"]!;
        Assert.Equal("https://mcp.exa.ai/mcp", mcp["exa"]!["url"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(Server, mcp["servers"]!["ffxiv"]));
        // Only lines were added: every original line is still there, in order.
        var lines = edited.Split('\n').ToList();
        var at = 0;
        foreach (var line in Commented.Split('\n')) at = lines.IndexOf(line, at) + 1;
        Assert.True(at > 0);
        // Added after "exa" in the file's own style: trailing comma, two-space indent.
        Assert.Contains("    },\n    \"servers\": {\n      \"ffxiv\": {\n        \"type\": \"remote\",", edited);
        Assert.Contains("      }\n    },\n  },\n  /* the model */", edited);
    }

    [Theory]
    [InlineData("{\n\t\"mcp\": {\n\t\t\"servers\": {\n\t\t\t\"other\": { \"type\": \"local\", \"command\": [\"x\"] }\n\t\t}\n\t}\n}\n")]
    [InlineData("{\r\n  \"mcp\": {\r\n    \"servers\": {\r\n      \"a\": {}, // first\r\n      \"b\": {}\r\n    }\r\n  }\r\n}")]
    [InlineData("{ \"mcp\": { \"servers\": { \"a\": 1 } } }")]
    [InlineData("{\"mcp\":{\"servers\":{\"a\":1,}}}")]
    [InlineData("")]
    public void Removing_what_was_added_gives_the_file_back(string text)
    {
        if (text.Length == 0) text = Commented + "\n";
        var withServers = Parse(text)["mcp"]?["servers"] is null ? JsoncEdit.Set(text, ["mcp", "servers"], new JsonObject { ["a"] = 1 }) : text;
        var edited = JsoncEdit.Set(withServers, Path, Server);
        Assert.True(JsonNode.DeepEquals(Server, Parse(edited)["mcp"]!["servers"]!["ffxiv"]));
        Assert.Equal(withServers, JsoncEdit.Remove(edited, Path));
    }

    [Fact]
    public void New_lines_follow_the_files_indent_and_line_endings()
    {
        var tabs = JsoncEdit.Set("{\n\t\"a\": 1\n}\n", Path, Server);
        Assert.StartsWith("{\n\t\"a\": 1,\n\t\"mcp\": {\n\t\t\"servers\": {\n\t\t\t\"ffxiv\": {\n\t\t\t\t\"type\"", tabs);
        Assert.EndsWith("\t\t\t}\n\t\t}\n\t}\n}\n", tabs);
        var crlf = JsoncEdit.Set("{\r\n    \"a\": 1\r\n}", Path, Server);
        Assert.DoesNotContain("\n", crlf.Replace("\r\n", ""));
        Assert.Contains("\r\n    \"mcp\": {\r\n        \"servers\": {", crlf);
    }

    [Fact]
    public void One_line_and_empty_objects_still_come_out_valid()
    {
        Assert.True(JsonNode.DeepEquals(Server, Parse(JsoncEdit.Set("{\"a\":1}", Path, Server))["mcp"]!["servers"]!["ffxiv"]));
        Assert.True(JsonNode.DeepEquals(Server, Parse(JsoncEdit.Set("{}", Path, Server))["mcp"]!["servers"]!["ffxiv"]));
        Assert.True(JsonNode.DeepEquals(Server, Parse(JsoncEdit.Set("{ /* nothing yet */ }", Path, Server))["mcp"]!["servers"]!["ffxiv"]));
        Assert.Equal("{\n  \"mcp\": {\n    \"servers\": {\n      \"ffxiv\": {\n        \"type\": \"remote\",\n        \"url\": \"http://localhost:37521/mcp\"\n      }\n    }\n  }\n}",
            JsoncEdit.Set("{}", Path, Server));
    }

    [Fact]
    public void An_existing_value_is_replaced_or_left_alone_when_it_is_the_same()
    {
        var once = JsoncEdit.Set(Commented, Path, Server);
        Assert.Same(once, JsoncEdit.Set(once, Path, Server.DeepClone()));
        var moved = JsoncEdit.Set(once, Path, JsonNode.Parse("""{ "type": "remote", "url": "http://localhost:37522/mcp" }""")!);
        Assert.Equal("http://localhost:37522/mcp", Parse(moved)["mcp"]!["servers"]!["ffxiv"]!["url"]!.GetValue<string>());
        Assert.Equal(once.Split('\n').Length, moved.Split('\n').Length);
        // A value in the way that isn't an object is replaced by the objects the path needs.
        Assert.True(JsonNode.DeepEquals(Server, Parse(JsoncEdit.Set("{ \"mcp\": null }", Path, Server))["mcp"]!["servers"]!["ffxiv"]));
    }

    [Fact]
    public void Removing_the_last_member_takes_the_comma_before_it()
    {
        Assert.Equal("{\n  \"a\": 1\n}", JsoncEdit.Remove("{\n  \"a\": 1,\n  \"ffxiv\": {\n    \"x\": [1, 2]\n  }\n}", ["ffxiv"]));
        Assert.Equal("{\n  \"a\": 1,\n}", JsoncEdit.Remove("{\n  \"a\": 1,\n  \"ffxiv\": 2,\n}", ["ffxiv"]));
        Assert.Equal("{\n}", JsoncEdit.Remove("{\n  \"ffxiv\": 2\n}", ["ffxiv"]));
        Assert.Equal("{ \"b\": 2 }", JsoncEdit.Remove("{ \"ffxiv\": 1, \"b\": 2 }", ["ffxiv"]));
        Assert.Equal("{\"a\":1}", JsoncEdit.Remove("{\"a\":1,\"ffxiv\":true}", ["ffxiv"]));
    }

    [Fact]
    public void Nothing_to_remove_leaves_the_text_as_it_is()
    {
        Assert.Same(Commented, JsoncEdit.Remove(Commented, Path));
        Assert.Same(Commented, JsoncEdit.Remove(Commented, ["model", "x"]));
        Assert.Equal("", JsoncEdit.Remove("", Path));
    }

    [Theory]
    [InlineData("[1, 2]")]
    [InlineData("{ \"a\": }")]
    [InlineData("not json")]
    public void A_file_that_is_not_a_json_object_is_refused(string text)
    {
        Assert.Throws<FormatException>(() => JsoncEdit.Set(text, Path, Server));
        Assert.Throws<FormatException>(() => JsoncEdit.Remove(text, Path));
    }

    [Fact]
    public void Get_reads_a_value_with_comments_in_it()
    {
        Assert.Equal("https://mcp.exa.ai/mcp", JsoncEdit.Get(Commented, ["mcp", "exa", "url"])!.GetValue<string>());
        Assert.Equal("remote", JsoncEdit.Get(Commented, ["mcp", "exa"])!["type"]!.GetValue<string>());
        Assert.Null(JsoncEdit.Get(Commented, Path));
    }
}
