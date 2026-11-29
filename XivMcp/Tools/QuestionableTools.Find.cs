using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Quests;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>find_quests: quests by what the Quest sheet says of them (<see cref="QuestFilter"/>), to hand to complete_quest.</summary>
internal static partial class QuestionableTools
{
    /// <summary>At most this many quests are asked of Questionable (available now, has a path) per call.</summary>
    private const int QuestionableChecks = 400;

    private static async Task<object?> FindQuestsBy(ToolArgs args)
    {
        var kind = args.String("kind") is { } k ? QuestKinds.Parse(k) ?? throw new ToolException($"'kind' is one of {string.Join(", ", QuestKinds.Names)}.") : (QuestKind?)null;
        var state = args.String("state")?.Trim().ToLowerInvariant();
        if (state is not null && !QuestFilter.States.Contains(state)) throw new ToolException($"'state' is one of {string.Join(", ", QuestFilter.States)}.");
        var filter = new QuestFilter
        {
            Name = args.String("name"), Kind = kind, Expansion = args.String("expansion"), Zone = args.String("zone"),
            MinLevel = args.Node("min_level") is null ? null : args.Int("min_level", 0, 0, 200),
            MaxLevel = args.Node("max_level") is null ? null : args.Int("max_level", 200, 0, 200),
            State = state, Unlocks = args.String("unlocks"), Reward = args.String("reward"),
        };
        var hasPath = args.Node("has_path") is null ? (bool?)null : args.Bool("has_path", true);
        var limit = args.Int("limit", 25, 1, 100);
        var offset = args.Int("offset", 0, 0, 100000);

        // The sheet's filters off the framework thread (every quest row); the character's state and Questionable only for what is left.
        var fromSheet = await Task.Run(() => Svc.Data.GetExcelSheet<Quest>().Where(q => q.RowId != 0 && q.Name.ExtractText().Length > 0)
                                                .Select(Facts).Where(filter.MatchesData).ToList()).ConfigureAwait(false);
        return await Game.RunLoggedIn<object?>(() =>
        {
            if ((state == "available" || hasPath is not null) && !Loaded) throw new ToolException("'available' and 'has_path' need Questionable, which is not loaded.");
            var asked = 0;
            var cut = false;
            // Questionable is asked last, only about what the other filters leave, and at most QuestionableChecks times.
            bool AskQuestionable(QuestFacts f)
            {
                if (state != "available" && hasPath is null) return true;
                if (++asked > QuestionableChecks) { cut = true; return false; }
                return (state != "available" || CanAccept(f.Quest)) && (hasPath is not { } wanted || KnownToQuestionable(f.Quest.Id) == wanted);
            }
            var found = fromSheet.Select(f => f with { Complete = IsComplete(f.Quest.Id), Accepted = IsAccepted(f.Quest) })
                                 .Where(filter.MatchesState).Where(AskQuestionable).Skip(offset).Take(limit + 1).ToList();
            return new
            {
                quests = found.Take(limit).Select(f => new
                {
                    questId = f.Quest.Id,
                    name = f.Quest.Name,
                    kind = f.Quest.Kind is { } qk ? QuestKinds.Name(qk) : null,
                    expansion = f.Expansion,
                    level = f.Quest.Level,
                    area = f.Area,
                    zone = f.Zone.Length > 0 && f.Zone != f.Area ? f.Zone : null,
                    giver = f.Giver.Length > 0 ? f.Giver : null,
                    state = f.Complete ? "complete" : f.Accepted ? "accepted" : null,
                    daily = f.Quest.Repeatable ? true : (bool?)null,
                    unlocks = f.Unlocks.Count > 0 ? f.Unlocks.Select(u => $"{u.Kind}: {u.Name}").ToList() : null,
                    gil = f.Gil > 0 ? f.Gil : (int?)null,
                    items = f.Items.Count > 0 ? f.Items : null,
                    hasPath = hasPath is not null ? KnownToQuestionable(f.Quest.Id) : (bool?)null,
                }).ToList(),
                more = found.Count > limit ? $"More match: call again with offset {offset + limit}." : null,
                note = cut ? $"Stopped asking Questionable after {QuestionableChecks} quests; narrow the other filters to see the rest." : null,
            };
        }).ConfigureAwait(false);
    }

    /// <summary>A quest's facts from the Quest sheet (the character's state of it is filled in on the framework thread).</summary>
    private static QuestFacts Facts(Quest q)
    {
        var info = ToInfo(q);
        var items = new List<string>();
        // The fixed rewards are items when ItemRewardType is 1 (each with a count); other types point elsewhere (class gear sets).
        if (q.ItemRewardType == 1)
            for (var i = 0; i < q.Reward.Count && i < q.ItemCountReward.Count; i++)
                if (q.Reward[i].RowId != 0 && q.ItemCountReward[i] > 0) items.Add(Items.Name(q.Reward[i].RowId));
        foreach (var choice in q.OptionalItemReward)
            if (choice.RowId != 0) items.Add(Items.Name(choice.RowId));
        var level = q.IssuerLocation.ValueNullable;
        return new QuestFacts(info)
        {
            Expansion = q.Expansion.ValueNullable?.Name.ExtractText() ?? "",
            Area = q.PlaceName.ValueNullable?.Name.ExtractText() ?? "",
            Zone = level?.Territory.ValueNullable?.PlaceName.ValueNullable?.Name.ExtractText() ?? "",
            Giver = q.IssuerStart.RowId != 0 ? NpcName(q.IssuerStart.RowId) : "",
            Gil = (int)q.GilReward,
            Items = items,
            Unlocks = Unlocks(q),
        };
    }

    /// <summary>What a quest unlocks, from its Quest sheet row: a duty, an action, an emote, general actions, a class, other.</summary>
    private static List<QuestUnlock> Unlocks(Quest q)
    {
        var unlocks = new List<QuestUnlock>();
        if (q.InstanceContentUnlock.RowId != 0) unlocks.Add(new("duty", DutyName(q.InstanceContentUnlock.RowId) ?? $"duty {q.InstanceContentUnlock.RowId}"));
        if (q.ActionReward.ValueNullable is { RowId: not 0 } action) unlocks.Add(new("action", action.Name.ExtractText()));
        if (q.EmoteReward.ValueNullable is { RowId: not 0 } emote) unlocks.Add(new("emote", emote.Name.ExtractText()));
        foreach (var general in q.GeneralActionReward)
            if (general.ValueNullable is { RowId: not 0 } g) unlocks.Add(new("general_action", g.Name.ExtractText()));
        if (q.ClassJobUnlock.ValueNullable is { RowId: not 0 } job) unlocks.Add(new("class_job", Game.TitleCase(job.Name.ExtractText())));
        if (q.OtherReward.ValueNullable is { RowId: not 0 } other && other.Name.ExtractText() is { Length: > 0 } name) unlocks.Add(new("other", name));
        return unlocks;
    }
}
