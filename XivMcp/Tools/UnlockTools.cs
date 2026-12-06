using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

internal static class UnlockTools
{
    /// <summary>The game command the journal's Abandon button sends, with the quest number.</summary>
    private const int AbandonQuestCommand = 800;

    private sealed record Category(string Name, Type RowType, MethodInfo Check);

    /// <summary>Rows that are real, player-facing entries of a category.</summary>
    private static bool Include(Category c, object row) => row switch
    {
        Emote e => e.TextCommand.RowId != 0, // internal emotes have no /command
        _ => true,
    };

    /// <summary>
    /// The game's unlock check, plus entries everyone has by default: emotes without an unlock (Bow, Cheer, ...) are reported as
    /// "not unlocked" by the game's check although every character can use them.
    /// </summary>
    private static bool IsUnlocked(Category c, object row) =>
        row is Emote { UnlockLink: 0 } || (bool)c.Check.Invoke(Svc.Unlocks, [row])!;

    /// <summary>
    /// Every IUnlockState.IsXxxUnlocked/IsXxxComplete(d)(Row) method becomes a category, so new Dalamud unlock checks show up automatically.
    /// </summary>
    private static readonly Lazy<Dictionary<string, Category>> Categories = new(() =>
        typeof(IUnlockState).GetMethods()
            .Where(m => m.ReturnType == typeof(bool) && !m.IsGenericMethod && m.Name.StartsWith("Is", StringComparison.Ordinal))
            .Where(m => m.Name != nameof(IUnlockState.IsItemUnlockable))
            .Select(m => (Method: m, Params: m.GetParameters()))
            .Where(x => x.Params.Length == 1 && x.Params[0].ParameterType.Namespace == "Lumina.Excel.Sheets")
            .Select(x => new Category(Excel.SnakeCase(x.Params[0].ParameterType.Name), x.Params[0].ParameterType, x.Method))
            .GroupBy(c => c.Name)
            .ToDictionary(g => g.Key, g => g.First()));

    internal sealed record UnlockRow(uint Id, string? Name, bool Unlocked);

    /// <summary>Unlock state of every named row of a category (e.g. "mount"), optionally filtered by name.</summary>
    internal static async Task<List<UnlockRow>> Evaluate(string categoryName, string? query = null)
    {
        if (!Categories.Value.TryGetValue(categoryName, out var category)) throw new ToolException($"Unknown category '{categoryName}'.");
        var rows = new List<(object Row, uint Id, string? Name)>();
        foreach (var row in Excel.GetSheet(category.RowType))
        {
            var name = Excel.DisplayName(row);
            if (string.IsNullOrWhiteSpace(name) || (query is not null && !Game.Matches(name, query)) || !Include(category, row)) continue;
            rows.Add((row, Excel.RowId(row), name));
        }
        return await Game.RunLoggedIn(() =>
        {
            var fallback = SnapshotFallback(category);
            return rows.Select(r =>
            {
                bool unlocked;
                try { unlocked = fallback is { } f ? f.Ids.Contains(r.Id) : IsUnlocked(category, r.Row); }
                catch { unlocked = false; }
                return new UnlockRow(r.Id, r.Name, unlocked);
            }).ToList();
        }).ConfigureAwait(false);
    }

    /// <summary>For achievements/titles while the game hasn't loaded them: the last snapshot (call on the framework thread).</summary>
    private static (HashSet<uint> Ids, DateTime Captured, string Hint)? SnapshotFallback(Category c)
    {
        var loaded = c.Name switch
        {
            "achievement" => Svc.Unlocks.IsAchievementListLoaded,
            "title" => Svc.Unlocks.IsTitleListLoaded,
            _ => true,
        };
        return loaded ? null : ProgressTracker.Instance?.Cached(c.Name);
    }

    public static IEnumerable<McpTool> Create()
    {
        yield return new McpTool
        {
            Name = "list_unlock_categories",
            Description = "Lists the unlock categories check_unlocks can check, e.g. mount, companion (minion), emote, title, achievement.\n" +
                          "Also quest, orchestrion, triple_triad_card, recipe, leve, aether_current, ornament (fashion accessory), glasses, " +
                          "instance_content, action, trait, item, ...",
            Handler = (_, _) => System.Threading.Tasks.Task.FromResult<object?>(
                Categories.Value.Values.OrderBy(c => c.Name).Select(c => new { category = c.Name, sheet = c.RowType.Name }).ToList()),
        };

        yield return new McpTool
        {
            Name = "check_unlocks",
            Description = "Checks which mounts, minions, emotes, achievements or other unlocks the character has, one category at a time.\n" +
                          "Categories as in list_unlock_categories. Without ids or query: unlocked/total only. 'ids' or a name 'query' lists " +
                          "rows; filter='locked' shows what's missing, 'unlocked' what the player has. Achievements and titles load only on " +
                          "request (load_game_data, or the in-game window); until then they come from the last snapshot, with its age.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "category": { "type": "string", "description": "e.g. achievement, quest, mount, companion, emote, orchestrion, triple_triad_card, title, recipe, ornament" },
                    "ids": { "type": "array", "items": { "type": "integer" }, "description": "Specific row ids to check." },
                    "query": { "type": "string", "description": "Case-insensitive part of the row name." },
                    "filter": { "type": "string", "enum": ["all", "unlocked", "locked"], "description": "Which rows to list (default all)." },
                    "list": { "type": "boolean", "description": "List rows even without ids/query (respecting filter, limit and offset). Default false = summary only." },
                    "limit": { "type": "integer", "description": "Max rows to return (default 100, max 1000)." },
                    "offset": { "type": "integer", "description": "Rows to skip (for paging)." }
                  },
                  "required": ["category"]
                }
                """,
            Handler = async (args, _) =>
            {
                var categoryName = args.String("category") ?? throw new ToolException("'category' is required.");
                if (!Categories.Value.TryGetValue(Excel.SnakeCase(categoryName.Replace(" ", "")).Replace("__", "_"), out var category) &&
                    !Categories.Value.TryGetValue(categoryName.ToLowerInvariant(), out category))
                    throw new ToolException($"Unknown category '{categoryName}'. Valid: {string.Join(", ", Categories.Value.Keys.OrderBy(k => k))}");

                var ids = args.UIntList("ids").ToHashSet();
                var query = args.String("query");
                var filter = args.String("filter")?.ToLowerInvariant() ?? "all";
                var listRows = args.Bool("list", false) || ids.Count > 0 || query is not null;
                var limit = args.Int("limit", 100, 1, 1000);
                var offset = args.Int("offset", 0, 0);

                // Collect candidate rows off the framework thread (pure sheet data).
                var rows = new List<(object Row, uint Id, string? Name)>();
                foreach (var row in Excel.GetSheet(category.RowType))
                {
                    var id = Excel.RowId(row);
                    if (ids.Count > 0 && !ids.Contains(id)) continue;
                    var name = Excel.DisplayName(row);
                    if (ids.Count == 0 && (string.IsNullOrWhiteSpace(name) || !Include(category, row))) continue; // skip unused/placeholder rows
                    if (query is not null && !Game.Matches(name, query)) continue;
                    rows.Add((row, id, name));
                }

                // Unlock checks read game memory: do them on the framework thread in one go.
                var states = await Game.RunLoggedIn(() =>
                {
                    var notes = new List<string>();
                    // Achievements / titles need the game's list to be loaded; if it isn't, use the last snapshot (with its age).
                    var fallback = SnapshotFallback(category);
                    if (fallback is { } fb)
                        notes.Add($"The game has not loaded this list right now; showing the snapshot from {CacheFreshness.FormatAge(DateTime.UtcNow - fb.Captured)} ago. To refresh: {fb.Hint}");
                    else if (category.Name == "achievement" && !Svc.Unlocks.IsAchievementListLoaded)
                        notes.Add("Achievement data is not loaded yet: use load_game_data with data=\"achievements\" (or open the Achievements window), then retry.");
                    else if (category.Name == "title" && !Svc.Unlocks.IsTitleListLoaded)
                        notes.Add("Title data is not loaded yet: use load_game_data with data=\"titles\" (or open_window \"Titles\"), then retry.");
                    if (category.Name == "xbm_pet" && !Svc.Unlocks.IsXBMPetListLoaded)
                        notes.Add("This list is not loaded yet; open the matching in-game window once.");

                    var unlocked = new bool[rows.Count];
                    for (var i = 0; i < rows.Count; i++)
                    {
                        try { unlocked[i] = fallback is { } f ? f.Ids.Contains(rows[i].Id) : IsUnlocked(category, rows[i].Row); }
                        catch { unlocked[i] = false; }
                    }
                    return (unlocked, notes);
                }).ConfigureAwait(false);

                var unlockedCount = states.unlocked.Count(u => u);
                object? listed = null;
                if (listRows)
                {
                    listed = rows.Select((r, i) => (r, unlocked: states.unlocked[i]))
                        .Where(x => filter switch { "unlocked" => x.unlocked, "locked" => !x.unlocked, _ => true })
                        .Skip(offset).Take(limit)
                        .Select(x => new { id = x.r.Id, name = x.r.Name, unlocked = x.unlocked })
                        .ToList();
                }

                return new
                {
                    category = category.Name,
                    sheet = category.RowType.Name,
                    total = rows.Count,
                    unlocked = unlockedCount,
                    locked = rows.Count - unlockedCount,
                    notes = states.notes.Count > 0 ? states.notes : null,
                    rows = listed,
                    hint = listRows ? null : "Pass list=true (with filter/limit/offset), ids or query to see individual rows.",
                };
            },
        };

        yield return new McpTool
        {
            Name = "get_quests",
            Description = "Lists the quests in your journal with their step, or checks whether given quests are done or accepted.\n" +
                          "Read live from the game. Without 'query' or 'ids': the journal: accepted quests with their current step, accepted " +
                          "allied society (beast tribe) daily quests and active levequests. onFinalStep (step 255) only means the last talk " +
                          "to the quest NPC is left, not that the quest's items are in the bags (class quests hand them in at that talk). " +
                          "With 'query' (part of a quest name) or 'ids': whether each is completed, or accepted and on which step; a turn-in " +
                          "shows at once. 'ids' answers every quest asked (at most 500) and names ids that are no quest; 'query' answers up " +
                          "to 'limit' with how many matched in all. For main scenario and unlock progress (e.g. \"have I unlocked Eureka?\").",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Case-insensitive part of the quest name." },
                    "ids": { "type": "array", "items": { "type": "integer" }, "description": "Quest row ids (65536+), at most 500." },
                    "limit": { "type": "integer", "description": "With 'query': max quests (default 50, max 500)." }
                  }
                }
                """,
            Handler = (args, _) => args.String("query") is null && !args.UIntList("ids").Any() ? Journal() : CheckQuests(args),
        };

        yield return new McpTool
        {
            Name = "get_allied_societies",
            Description = "Lists your allied society (beast tribe) ranks and reputation, and the daily quest allowances left today.\n" +
                          "Read live from the game. Per society you have unlocked: its rank, the reputation toward the next rank and how " +
                          "much that rank needs, and today's accepted daily quests with whether each is done.",
            Handler = (_, _) => Game.RunLoggedIn<object?>(AlliedSocieties),
        };

        yield return new McpTool
        {
            Name = "abandon_quest",
            Description = "Abandons an accepted quest in the journal, as its Abandon button does, losing the quest's progress.\n" +
                          "A daily (allied society) quest's allowance is not given back. Some quests (most main scenario quests) can't be " +
                          "abandoned. Not in combat, a duty, a cutscene or a zone change. Needs 'Game & navigation' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "quest": { "type": "string", "description": "The accepted quest's name (or part of it) or id, see get_quests." }
                  },
                  "required": ["quest"]
                }
                """,
            ReadOnly = false,
            Destructive = true,
            Handler = async (args, ct) =>
            {
                var query = args.String("quest") ?? throw new ToolException("'quest' is required.");
                var quest = await Game.RunLoggedIn(() =>
                {
                    var c = Svc.Condition;
                    if (c[ConditionFlag.InCombat] || c[ConditionFlag.BoundByDuty] || c[ConditionFlag.OccupiedInCutSceneEvent] || c[ConditionFlag.BetweenAreas])
                        throw new ToolException("Quests cannot be abandoned in combat, in a duty, in a cutscene or during a zone change.");
                    var sheet = Svc.Data.GetExcelSheet<Quest>();
                    var accepted = new List<XivMcp.Quests.QuestInfo>();
                    unsafe
                    {
                        foreach (ref var q in QuestManager.Instance()->NormalQuests)
                            if (q.QuestId != 0)
                                accepted.Add(new(q.QuestId + 65536u, Game.Clean(sheet.GetRowOrDefault(q.QuestId + 65536u)?.Name.ExtractText()) ?? $"Quest {q.QuestId}"));
                    }
                    XivMcp.Quests.QuestInfo match;
                    try { match = XivMcp.Quests.QuestMatch.Accepted(query, accepted); }
                    catch (ArgumentException e) { throw new ToolException(e.Message); }
                    if (sheet.GetRowOrDefault(match.Id) is { CanCancel: false })
                        throw new ToolException($"{match.Name} cannot be abandoned.");
                    unsafe { GameMain.ExecuteCommand(AbandonQuestCommand, (int)(match.Id & 0xFFFF)); }
                    return match;
                }).ConfigureAwait(false);
                for (var i = 0; i < 20; i++)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    if (!await Game.Run(() => { unsafe { return QuestManager.Instance()->IsQuestAccepted((ushort)(quest.Id & 0xFFFF)); } }).ConfigureAwait(false))
                        return new { abandoned = quest.Name, questId = quest.Id };
                }
                throw new ToolException($"The game did not abandon {quest.Name}.");
            },
        };
    }

    /// <summary>get_quests without arguments: the journal's accepted quests, accepted allied society dailies and active levequests.</summary>
    private static Task<object?> Journal() => Game.RunLoggedIn<object?>(() =>
    {
        unsafe
        {
            var qm = QuestManager.Instance();
            var questSheet = Svc.Data.GetExcelSheet<Quest>();

            var normal = new List<object>();
            foreach (ref var q in qm->NormalQuests)
            {
                if (q.QuestId == 0) continue;
                var row = questSheet.GetRowOrDefault(q.QuestId + 65536u);
                normal.Add(new
                {
                    questId = q.QuestId + 65536u,
                    name = Game.Clean(row?.Name.ExtractText()),
                    sequence = q.Sequence,
                    // Not "readyToTurnIn": the final step says nothing about the items a class quest wants handed in.
                    onFinalStep = XivMcp.Quests.QuestStep.IsFinal(q.Sequence),
                    journalGenre = row is { } r ? Excel.Name(r.JournalGenre) : null,
                    classJobLevel = row?.ClassJobLevel[0],
                    hidden = q.IsHidden,
                    priority = q.IsPriority,
                });
            }

            var dailies = new List<object>();
            foreach (ref var d in qm->DailyQuests)
            {
                if (d.QuestId == 0) continue;
                dailies.Add(new { questId = d.QuestId + 65536u, name = Game.Clean(questSheet.GetRowOrDefault(d.QuestId + 65536u)?.Name.ExtractText()), completed = d.IsCompleted });
            }

            var leves = new List<object>();
            foreach (ref var l in qm->LeveQuests)
            {
                if (l.LeveId == 0) continue;
                leves.Add(new { leveId = l.LeveId, name = Svc.Data.GetExcelSheet<Leve>().GetRowOrDefault(l.LeveId)?.Name.ExtractText(), sequence = l.Sequence });
            }

            return new
            {
                acceptedQuests = normal,
                finalStep = XivMcp.Quests.QuestStep.FinalStepMeaning,
                dailyQuests = dailies,
                levequests = leves,
            };
        }
    });

    private const int MaxQuests = 500;

    /// <summary>
    /// get_quests with 'query' or 'ids': whether each quest is completed, or accepted and on which step. Every id asked is answered (or
    /// named as no quest); a query answers up to 'limit' and says how many matched.
    /// </summary>
    private static Task<object?> CheckQuests(ToolArgs args)
    {
        var query = args.String("query");
        var ids = args.UIntList("ids").Distinct().ToList();
        if (ids.Count > MaxQuests) throw new ToolException($"'ids' takes at most {MaxQuests} quests at a time; ask in parts.");
        var limit = args.Int("limit", 50, 1, MaxQuests);
        var sheet = Svc.Data.GetExcelSheet<Quest>();
        List<Quest> matches;
        List<uint> notQuests = [];
        int total;
        if (ids.Count > 0)
        {
            matches = ids.Select(id => sheet.GetRowOrDefault(id)).OfType<Quest>().Where(q => !q.Name.IsEmpty).ToList();
            notQuests = ids.Except(matches.Select(q => q.RowId)).ToList();
            total = matches.Count;
        }
        else
        {
            var all = sheet.Where(q => !q.Name.IsEmpty && Game.Matches(q.Name.ExtractText(), query)).ToList();
            total = all.Count;
            matches = all.Take(limit).ToList();
        }

        return Game.RunLoggedIn<object?>(() =>
        {
            unsafe
            {
                var qm = QuestManager.Instance();
                var quests = matches.Select(q =>
                {
                    var id = (ushort)(q.RowId - 65536);
                    var accepted = qm->IsQuestAccepted(id);
                    return new
                    {
                        questId = q.RowId,
                        name = Game.Clean(q.Name.ExtractText()),
                        journalGenre = Excel.Name(q.JournalGenre),
                        level = q.ClassJobLevel[0],
                        place = Excel.Name(q.PlaceName),
                        // The game's own quest state, as do_quests reads it: Dalamud's unlock state is a cache that was
                        // seen trailing a turn-in by minutes.
                        completed = QuestManager.IsQuestComplete(id),
                        accepted,
                        currentSequence = accepted ? QuestManager.GetQuestSequence(id) : (byte?)null,
                    };
                }).ToList();
                return new
                {
                    quests,
                    total,
                    leftOut = total > quests.Count ? total - quests.Count : (int?)null,
                    notQuests = notQuests.Count > 0 ? notQuests : null,
                };
            }
        });
    }

    /// <summary>get_allied_societies: rank and reputation per unlocked society, today's accepted dailies per society, allowances left. Framework thread.</summary>
    private static unsafe object AlliedSocieties()
    {
        var quests = QuestManager.Instance();
        var sheet = Svc.Data.GetExcelSheet<Quest>();
        var dailies = new List<(uint Society, string Name, bool Done)>();
        foreach (ref var d in quests->DailyQuests)
        {
            if (d.QuestId == 0) continue;
            var row = sheet.GetRowOrDefault(d.QuestId + 65536u);
            dailies.Add((row?.BeastTribe.RowId ?? 0, Game.Clean(row?.Name.ExtractText()) ?? $"Quest {d.QuestId}", d.IsCompleted));
        }
        var societies = Svc.Data.GetExcelSheet<BeastTribe>().Where(t => t.RowId != 0)
            .Select(t => (Id: t.RowId, Name: Game.TitleCase(t.Name.ExtractText()), Rep: QuestionableTools.TribeRank((byte)t.RowId)))
            .Where(t => t.Rep.Rank > 0)
            .Select(t => new
            {
                society = t.Name,
                rank = t.Rep.RankName,
                reputation = t.Rep.Value,
                needed = t.Rep.Needed,
                dailiesToday = dailies.Where(d => d.Society == t.Id).Select(d => new { quest = d.Name, done = d.Done }).ToList() is { Count: > 0 } today ? today : null,
            })
            .ToList();
        return new { dailyAllowancesLeft = quests->GetBeastTribeAllowance(), societies };
    }
}
