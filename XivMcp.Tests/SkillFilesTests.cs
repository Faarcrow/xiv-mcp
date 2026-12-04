using System.Text.RegularExpressions;
using XivMcp.Guide;

namespace XivMcp.Tests;

public class SkillFilesTests
{
    private static string FrontMatter(string skillMd) => skillMd.Split("\n---\n")[0];

    [Fact]
    public void The_skill_has_a_reference_per_topic_and_links_them()
    {
        var files = SkillFiles.Full("1.2.3.4");
        Assert.All(AssistantGuide.Topics, t =>
        {
            Assert.True(files.ContainsKey($"references/{t.Id}.md"), t.Id);
            Assert.Contains($"(references/{t.Id}.md)", files["SKILL.md"]);
        });
        Assert.Equal(AssistantGuide.Topics.Count + 1, files.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Front_matter_is_what_every_app_accepts(bool full)
    {
        var skill = (full ? SkillFiles.Full("1.2.3.4") : SkillFiles.Thin("1.2.3.4"))["SKILL.md"];
        var front = FrontMatter(skill);
        Assert.StartsWith("---\n", skill);
        Assert.Contains($"\nname: {SkillFiles.Name}\n", front);
        Assert.Matches("^[a-z0-9-]{1,64}$", SkillFiles.Name);
        var description = Regex.Match(front, "\ndescription: (.*)\n").Groups[1].Value;
        Assert.InRange(description.Length, 100, SkillFiles.DescriptionLimit);
        // A plain YAML scalar: ": " or " #" inside it would break the front matter.
        Assert.DoesNotContain(": ", description);
        Assert.DoesNotContain(" #", description);
        // Only the fields every app accepts, metadata as a map of strings.
        Assert.All(front.Split('\n').Skip(1).Where(l => !l.StartsWith("  ")), l => Assert.Matches("^(name|description|metadata):", l));
        Assert.Matches("\n  xivmcp-version: \"1.2.3.4\"", front);
    }

    [Fact]
    public void The_hash_marks_the_folder_as_ours_and_changes_with_the_content()
    {
        var a = SkillFiles.Full("1.0.0.0")["SKILL.md"];
        var b = SkillFiles.Full("1.0.0.1")["SKILL.md"];
        Assert.True(SkillFiles.IsOurs(a));
        Assert.Equal(SkillFiles.HashOf(a), SkillFiles.HashOf(SkillFiles.Full("1.0.0.0")["SKILL.md"]));
        Assert.NotEqual(SkillFiles.HashOf(a), SkillFiles.HashOf(b));
        Assert.False(SkillFiles.IsOurs("---\nname: xiv-mcp\ndescription: someone else's\n---\n"));
    }

    [Fact]
    public void The_skill_names_only_real_tools_and_has_no_app_specific_waiting()
    {
        var skill = SkillFiles.Full("1")["SKILL.md"];
        Assert.DoesNotContain("{", skill.Split("\n---\n", 2)[1]);
        Assert.Contains("`wait_for_job`", skill);
        Assert.DoesNotContain("seconds)", skill); // the per-app limit belongs to the server instructions, not a shared folder
        Assert.Contains("`get_guide`", SkillFiles.Thin("1")["SKILL.md"]);
    }
}
