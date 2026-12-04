using System.Security.Cryptography;
using System.Text;
using XivMcp.Guide;

namespace XivMcp.Tests;

public class SkillCatalogTests
{
    private static readonly SkillCatalog Catalog = SkillCatalog.Current;

    [Fact]
    public void The_skill_sits_at_a_uri_ending_in_its_name()
    {
        Assert.Equal("skill://xiv-mcp/SKILL.md", Catalog.SkillUri);
        Assert.Equal(SkillFiles.Name, Catalog.Frontmatter()["name"]!.GetValue<string>());
    }

    [Fact]
    public void Every_file_is_listed_once_with_its_digest_and_size()
    {
        var resources = Catalog.Skill()["resources"]!.AsArray();
        Assert.Equal(AssistantGuide.Topics.Count + 1, resources.Count);
        Assert.Equal("skill://xiv-mcp/SKILL.md", resources[0]!["uri"]!.GetValue<string>());
        Assert.Equal(resources.Count, resources.Select(r => r!["uri"]!.GetValue<string>()).Distinct().Count());
        Assert.All(resources, r =>
        {
            var text = Catalog.Read(r!["uri"]!.GetValue<string>())!;
            var bytes = Encoding.UTF8.GetBytes(text);
            Assert.Equal("sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), r["digest"]!.GetValue<string>());
            Assert.Equal(bytes.Length, r["size"]!.GetValue<int>());
            Assert.True(bytes.Length < 100_000, "Claude Code takes text files up to 100 KB");
        });
        Assert.True(resources.Sum(r => r!["size"]!.GetValue<int>()) < 400_000, "and skills up to 400 KB");
    }

    [Fact]
    public void The_front_matter_is_the_files_own()
    {
        var front = Catalog.Frontmatter();
        Assert.Equal(SkillFiles.Description, front["description"]!.GetValue<string>());
        Assert.Matches("^[0-9a-f]{16}$", front["metadata"]!["xivmcp-hash"]!.GetValue<string>());
        Assert.Null(front["metadata"]!["xivmcp-version"]); // served bytes don't change per release
    }

    [Fact]
    public void Unknown_files_and_other_schemes_are_not_found()
    {
        Assert.Null(Catalog.Read("skill://xiv-mcp/nope.md"));
        Assert.Null(Catalog.Read("skill://other/SKILL.md"));
        Assert.Null(Catalog.Resource("xiv://cache/jobs"));
        Assert.Equal("text/markdown", Catalog.Resource("skill://xiv-mcp/references/jobs.md")!["mimeType"]!.GetValue<string>());
        Assert.Equal(SkillFiles.Name, Catalog.Resource(Catalog.SkillUri)!["name"]!.GetValue<string>());
    }
}
