using System;
using System.Collections.Generic;
using System.Linq;
using XivMcp.Mcp;
using XivMcp.Progress;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>get_challenge_log (S84): the week's Challenge Log, with how far each entry is and the XIV MCP tools that count toward it.</summary>
internal static class ChallengeLogTools
{
    public static IEnumerable<McpTool> Create()
    {
        yield return new McpTool
        {
            Name = "get_challenge_log",
            Description = "Shows this week's Challenge Log: per entry how far you are (e.g. 1 of 5 dungeons), done or not, and its rewards.\n" +
                          "The game sends an entry's progress only for the category its log shows, so this opens the Challenge Log for a " +
                          "moment, shows each category asked for ('categories', default all open to you) and puts the log back as it was; " +
                          "not in a duty (then only what is done this week is known). Per entry: name, description, required, progress, " +
                          "left, done, rewards (EXP shown as the most it gives; gil, Grand Company seals, MGP, Wolf Marks), and 'countedBy': " +
                          "the XIV MCP tools that do what it counts (run_duty for dungeons, deliver_to_grand_company for supply and " +
                          "provisioning missions, and more). Categories not open to you yet are left out. When the log resets: get_timers.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "categories": { "type": "array", "items": { "type": "string" }, "description": "Only these categories, e.g. [\"Battles\", \"Grand Company\"] (default all)." },
                    "include_done": { "type": "boolean", "description": "Also list the entries done this week (default true)." }
                  }
                }
                """,
            ReadOnly = true,
            Handler = async (args, ct) =>
            {
                var asked = args.StringList("categories");
                var categories = asked.Count == 0 ? null : await Game.Run(() => Categories(asked)).ConfigureAwait(false);
                var (entries, read, problem) = await ChallengeLogReader.Read(categories, ct).ConfigureAwait(false);
                // A category the log showed lists only the entries open to the character.
                entries = entries.Where(e => !read.Contains(e.Category) || e.Progress is not null || e.Complete).ToList();
                var includeDone = args.Bool("include_done", true);
                return await Game.Run<object?>(() => new
                {
                    categories = entries.Where(e => (categories is null || categories.Contains(e.Category)) && (includeDone || !e.Complete))
                        .GroupBy(e => e.Category).Where(g => categories is not null || g.Any(e => e.Progress is not null || e.Complete))
                        .Select(g => new
                        {
                            category = ChallengeLogReader.CategoryName(g.Key),
                            entries = g.Select(e => new
                            {
                                id = e.Id,
                                name = e.Name,
                                description = e.Description,
                                required = e.Required,
                                progress = e.Complete ? e.Required : e.Progress,
                                left = e.Left,
                                done = e.Complete ? true : (bool?)null,
                                rewards = e.Rewards.Select(r => Reward(r)).ToList(),
                                countedBy = ChallengeLog.CountedBy.TryGetValue(e.Id, out var a) ? a.Tools : null,
                            }).ToList(),
                        }).ToList(),
                    problem,
                }).ConfigureAwait(false);
            },
        };
    }

    /// <summary>The categories (ContentsNoteCategory rows) by their names. Framework thread.</summary>
    private static HashSet<uint> Categories(IReadOnlyList<string> names)
    {
        var sheet = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.ContentsNoteCategory>();
        var found = new HashSet<uint>();
        foreach (var name in names)
        {
            var row = sheet.FirstOrDefault(c => !c.Name.IsEmpty && c.Name.ExtractText().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (row.RowId == 0)
                throw new ToolException($"No Challenge Log category \"{name}\". Categories: {string.Join(", ", sheet.Where(c => !c.Name.IsEmpty).Select(c => c.Name.ExtractText()))}.");
            found.Add(row.RowId);
        }
        return found;
    }

    /// <summary>A reward as the assistant reads it: "EXP up to 1,625,700", "1,000 Storm Seals". Framework thread.</summary>
    private static string Reward(ChallengeReward r) => r.Kind switch
    {
        ChallengeRewardKind.Exp => $"EXP up to {r.Amount:N0}",
        ChallengeRewardKind.CompanionExp => $"companion EXP up to {r.Amount:N0}",
        ChallengeRewardKind.ElementalExp => $"elemental EXP up to {r.Amount:N0}",
        ChallengeRewardKind.Gil => $"{r.Amount:N0} gil",
        ChallengeRewardKind.CompanySeals => $"{r.Amount:N0} {CompanySeals()}",
        ChallengeRewardKind.Mgp => $"{r.Amount:N0} MGP",
        ChallengeRewardKind.WolfMarks => $"{r.Amount:N0} Wolf Marks",
        _ => $"{r.Amount:N0} (reward kind {r.Code})",
    };

    private static string CompanySeals() => Svc.PlayerState.GrandCompany.RowId is var gc and >= 1 and <= 3 ? Items.NameFor(19 + gc, 2) : "Grand Company seals";
}
