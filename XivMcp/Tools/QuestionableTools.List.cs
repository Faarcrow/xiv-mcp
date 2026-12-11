using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using XivMcp.Mcp;
using XivMcp.Quests;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// A list of quests in the player's order (complete_quest, do_quests): each quest with the quests it needs first in front of it,
/// planned from the game data and handed to Questionable as one priority list; and the plan shown before anything starts.
/// </summary>
internal static partial class QuestionableTools
{
    /// <summary>The quests a call names: 'quests' (in order) and 'quest' (one, first).</summary>
    private static List<string> QuestNames(ToolArgs args)
    {
        var names = args.StringList("quests");
        if (args.String("quest") is { Length: > 0 } one) names.Insert(0, one);
        return names;
    }

    /// <summary>
    /// A quest the player names: by id, or by name; of several sharing a name (one per starting city or Grand Company), the one this
    /// character can do. Framework thread.
    /// </summary>
    private static (QuestInfo Target, List<QuestInfo> Alternatives) ResolveQuest(string query)
    {
        var candidates = FindQuests(query);
        if (candidates.Count == 0) throw new ToolException($"No quest named '{query}'.");
        var target = candidates.Where(q => !Done(q.Id)).OrderByDescending(q => IsAccepted(q) || Ready(q)).ThenByDescending(q => KnownToQuestionable(q.Id)).FirstOrDefault()
                     ?? candidates[0];
        return (target, candidates.Where(q => q.Id != target.Id).ToList());
    }

    /// <summary>complete_quest: the plan for the quests named, and a job that does them (none with dry_run).</summary>
    private static async Task<object?> StartQuests(ToolArgs args, JobManager jobs, string? client)
    {
        var names = QuestNames(args);
        if (names.Count == 0) throw new ToolException("Name the quests in 'quests' (or one in 'quest').");
        var (targets, plan, alternatives, watch, view) = await Game.RunLoggedIn(() =>
        {
            RequireLoaded();
            var resolved = names.Select(ResolveQuest).ToList();
            var targets = resolved.Select(r => r.Target).DistinctBy(q => q.Id).ToList();
            var plan = QuestChain.Plan(targets.Select(q => q.Id), Find, Done, KnownToQuestionable);
            var watch = ParseWatch(args);
            return (targets, plan, resolved.SelectMany(r => r.Alternatives).ToList(), watch, PlanView(plan, watch));
        }).ConfigureAwait(false);
        var dryRun = args.Bool("dry_run", false);
        if (plan.Quests.Count == 0) return new { done = true, message = $"{Join(targets.Select(q => q.Name))} {(targets.Count == 1 ? "is" : "are")} already complete." };
        if (dryRun) return new { dryRun = true, plan = view, otherQuestsNamedSo = alternatives.Count > 0 ? alternatives.Select(Describe) : null };
        Refuse(plan.Problems);
        var unknown = await Game.Run(() => Unsupported(plan.Quests)).ConfigureAwait(false);
        if (unknown.Count > 0)
            throw new ToolException($"Questionable has no path for {Join(unknown.Select(q => q.Name))}. Do {(unknown.Count == 1 ? "it" : "them")} yourself first, then try again.");

        var title = targets.Count == 1 ? targets[0].Name : $"{targets[0].Name} and {targets.Count - 1} more";
        var launch = jobs.StartOrInsert("complete_quest", $"Quest: {title}",
            [new JobManager.Step
            {
                Id = "quests", Tool = "do_quests",
                Args = new JsonObject
                {
                    ["quests"] = new JsonArray([.. targets.Select(q => (JsonNode)q.Id.ToString())]),
                    ["timeout_minutes"] = args.Int("timeout_minutes", 240, 5, 1440),
                    ["watch"] = watch.Any ? watch.ToJson() : null,
                },
                Note = plan.Quests.Count == targets.Count ? $"Do {Join(targets.Select(q => q.Name))}"
                                                          : $"Do {title} and the {plan.Quests.Count - targets.Count} quests before them",
            }], client);
        return new
        {
            started = launch.Started,
            added = launch.AddedText,
            plan = view,
            otherQuestsNamedSo = alternatives.Count > 0 ? alternatives.Select(Describe) : null,
            next = launch.Next,
        };
    }

    /// <summary>
    /// The plan as the player sees it before it runs: the quests in order with whether each is watched, accepted or ready (else
    /// Questionable's reason, for one whose quests before it are all done), whether Questionable has a path for it and who gives it;
    /// the quests that share a giver (those ready together are accepted in one visit); duties and level warnings; and why some cannot
    /// be done. Framework thread.
    /// </summary>
    private static object PlanView(QuestPlan plan, WatchList watch)
    {
        var quests = plan.Quests.Select(q =>
        {
            var accepted = IsAccepted(q);
            var ready = !accepted && CanAccept(q);
            var due = !accepted && !ready && q.Previous.Where(p => p != 0).All(IsComplete);
            return new
            {
                questId = q.Id,
                name = q.Name,
                level = q.Level,
                kind = q.Kind is { } k ? QuestKinds.Name(k) : null,
                watched = watch.Watches(q) ? true : (bool?)null,
                state = accepted ? "accepted" : ready ? "ready" : "after the quests before it",
                cannotAcceptYet = due && QuestionableBridge.LockedReason(q.QuestionableId) is { Length: > 0 } why ? why : null,
                noPath = KnownToQuestionable(q.Id) ? (bool?)null : true,
                giver = q.Issuer != 0 ? NpcName(q.Issuer) : null,
            };
        }).ToList();
        var oneVisit = plan.Quests.Where(q => q.Issuer != 0).GroupBy(q => q.Issuer).Where(g => g.Count() >= 2)
                           .Select(g => new { giver = NpcName(g.Key), quests = g.Select(q => q.Name) }).ToList();
        return new
        {
            quests,
            sameGiver = oneVisit.Count > 0 ? oneVisit : null,
            duties = Duties(plan.Quests),
            levelWarning = LevelWarning(plan.Quests) is { Length: > 0 } w ? w.Trim() : null,
            problems = plan.Problems.Count > 0 ? plan.Problems : null,
        };
    }
}
