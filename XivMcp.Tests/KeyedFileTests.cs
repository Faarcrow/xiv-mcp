using System.Text.Json.Nodes;
using XivMcp.Caching;

namespace XivMcp.Tests;

/// <summary>Two game clients sharing one snapshot file: each writes the characters it changed and keeps the other's as written.</summary>
public class KeyedFileTests
{
    private static List<(string, string)> Mine(params (ulong Id, string Name)[] entries) =>
        entries.Select(e => (e.Id.ToString(), new JsonObject { ["ContentId"] = e.Id, ["Character"] = e.Name }.ToJsonString())).ToList();

    private static List<string> Names(string text) => JsonNode.Parse(text)!.AsArray().Select(n => n!["Character"]!.GetValue<string>()).ToList();

    [Fact]
    public void A_client_writes_its_changes_and_keeps_the_other_clients_entries()
    {
        var onDisk = """[{"ContentId":1,"Character":"Alpha (other client, newer)"},{"ContentId":2,"Character":"Beta (old)"}]""";
        var composed = KeyedFile.Compose(Mine((2, "Beta (new)")), onDisk, "ContentId");
        Assert.Equal(["Alpha (other client, newer)", "Beta (new)"], Names(composed.Text));
        Assert.Equal(("1", """{"ContentId":1,"Character":"Alpha (other client, newer)"}"""), Assert.Single(composed.Others));
    }

    [Fact]
    public void A_new_entry_goes_last() =>
        Assert.Equal(["Alpha", "Gamma"], Names(KeyedFile.Compose(Mine((3, "Gamma")), """[{"ContentId":1,"Character":"Alpha"}]""", "ContentId").Text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"ContentId":1}""")]
    public void A_missing_or_unreadable_file_counts_as_empty(string? onDisk)
    {
        var composed = KeyedFile.Compose(Mine((5, "Epsilon")), onDisk, "ContentId");
        Assert.Equal(["Epsilon"], Names(composed.Text));
        Assert.Empty(composed.Others);
    }

    [Fact]
    public void A_repeated_key_in_the_file_is_written_once() =>
        Assert.Equal(["Beta (new)"], Names(KeyedFile.Compose(Mine((2, "Beta (new)")),
            """[{"ContentId":2,"Character":"Beta"},{"ContentId":2,"Character":"Beta again"}]""", "ContentId").Text));

    [Fact]
    public void Removed_entries_go_and_the_rest_stay() =>
        Assert.Equal(["Alpha", "Gamma"], Names(KeyedFile.Compose([], """[{"ContentId":1,"Character":"Alpha"},{"ContentId":2,"Character":"Beta"},{"ContentId":3,"Character":"Gamma"}]""",
                                                                  "ContentId", ["2"]).Text));

    [Fact]
    public void String_keys_work_too() =>
        Assert.Equal("""[{"Key":"spend:5","Answer":"no"}]""",
            KeyedFile.Compose([("spend:5", """{"Key":"spend:5","Answer":"no"}""")], """[{"Key":"spend:5","Answer":"yes"}]""", "Key").Text);

    [Fact]
    public void A_key_given_twice_is_written_once_the_last() =>
        Assert.Equal(["Beta (last)"], Names(KeyedFile.Compose(Mine((2, "Beta (first)"), (2, "Beta (last)")), null, "ContentId").Text));

    [Theory]
    [InlineData(null, true)]
    [InlineData("  ", true)]
    [InlineData("[]", true)]
    [InlineData("[{\"ContentId\":1}", false)]
    [InlineData("{\"ContentId\":1}", false)]
    public void An_unreadable_file_is_told_apart_from_an_empty_one(string? onDisk, bool readable) => Assert.Equal(readable, KeyedFile.Readable(onDisk));

    [Fact]
    public void Big_content_ids_keep_every_digit()
    {
        var composed = KeyedFile.Compose([], """[{"ContentId":18014449510994370,"Character":"Big"}]""", "ContentId");
        Assert.Equal("18014449510994370", composed.Others[0].Key);
    }
}
