using System.Text.Json.Nodes;
using XivMcp.Jobs;

namespace XivMcp.Tests;

/// <summary>jobs.json shared by several game clients: each writes its own jobs and keeps the others' entries as the file has them.</summary>
public class JobFileTests
{
    private const string Me = "acct-a";
    private static bool IsMine(string? owner) => owner is null || owner == Me;

    private static List<string> Ids(string text) => JsonNode.Parse(text)!.AsArray().Select(j => j!["id"]!.GetValue<string>()).ToList();

    [Fact]
    public void Other_clients_entries_stay_as_written_and_mine_come_after()
    {
        const string disk = """[{"id":"o1","owner":"acct-b","log":["x"],"extra":{"keep":true}},{"id":"m1","owner":"acct-a","state":"running"}]""";
        var composed = JobFile.Compose([("m1", """{"id":"m1","owner":"acct-a","state":"paused"}""")], disk, IsMine);
        Assert.Equal(["o1", "m1"], Ids(composed.Text));
        Assert.Equal("""{"id":"o1","owner":"acct-b","log":["x"],"extra":{"keep":true}}""", Assert.Single(composed.Others));
        Assert.Contains("\"state\":\"paused\"", composed.Text);
        Assert.DoesNotContain("running", composed.Text);
    }

    [Fact]
    public void A_job_this_client_deleted_goes_and_one_without_an_owner_is_mine()
    {
        const string disk = """[{"id":"gone","owner":"acct-a"},{"id":"any"},{"id":"o1","owner":"acct-b"}]""";
        var composed = JobFile.Compose([], disk, IsMine);
        Assert.Equal(["o1"], Ids(composed.Text));
    }

    [Fact]
    public void My_job_wins_over_an_entry_with_its_id_whoever_the_file_says_owns_it()
    {
        // A job whose account key was renamed (two keys turned out to be one account): the file still names the old owner.
        const string disk = """[{"id":"j1","owner":"old-key"}]""";
        var composed = JobFile.Compose([("j1", """{"id":"j1","owner":"acct-a"}""")], disk, IsMine);
        Assert.Equal(["j1"], Ids(composed.Text));
        Assert.Empty(composed.Others);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("""{"id":"x"}""")]
    public void A_missing_or_unreadable_file_holds_only_mine(string? disk)
    {
        var composed = JobFile.Compose([("m1", """{"id":"m1"}"""), ("m2", """{"id":"m2"}""")], disk, IsMine);
        Assert.Equal("""[{"id":"m1"},{"id":"m2"}]""", composed.Text);
        Assert.Empty(composed.Others);
    }

    [Fact]
    public void No_jobs_at_all_is_an_empty_list() =>
        Assert.Equal("[]", JobFile.Compose([], null, IsMine).Text);
}
