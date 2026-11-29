using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XivMcp.Quests;

/// <summary>The kinds of quests, as the game's journal sorts them (the JournalSection a quest's JournalGenre belongs to).</summary>
public enum QuestKind { MainScenario, Chronicles, Sidequests, AlliedSociety, ClassJob, Other }

public static class QuestKinds
{
    /// <summary>The kind of a JournalSection row; null for levequests, duties and quests with none.</summary>
    public static QuestKind? OfSection(uint section) => section switch
    {
        0 or 1 => QuestKind.MainScenario,
        2 => QuestKind.Chronicles,
        3 => QuestKind.Sidequests,
        4 or 5 => QuestKind.AlliedSociety,
        6 => QuestKind.ClassJob,
        7 => QuestKind.Other,
        _ => null,
    };

    public static string Name(QuestKind kind) => kind switch
    {
        QuestKind.MainScenario => "main_scenario",
        QuestKind.Chronicles => "chronicles",
        QuestKind.Sidequests => "sidequests",
        QuestKind.AlliedSociety => "allied_society",
        QuestKind.ClassJob => "class_job",
        _ => "other",
    };

    public static IReadOnlyList<string> Names { get; } = [.. Enum.GetValues<QuestKind>().Select(Name)];

    /// <summary>A kind by its name ("main_scenario") or a common way of saying it ("MSQ", "side quests", "beast tribe"); null otherwise.</summary>
    public static QuestKind? Parse(string text)
    {
        var key = new string([.. text.ToLowerInvariant().Where(char.IsLetter)]);
        return key switch
        {
            "mainscenario" or "msq" or "mainscenarioquests" or "mainstory" => QuestKind.MainScenario,
            "chronicles" or "chroniclesofaneweera" => QuestKind.Chronicles,
            "sidequests" or "sidequest" or "side" => QuestKind.Sidequests,
            "alliedsociety" or "alliedsocieties" or "beasttribe" or "beasttribes" or "tribe" or "tribes" => QuestKind.AlliedSociety,
            "classjob" or "class" or "job" or "classandjob" or "jobquests" => QuestKind.ClassJob,
            "other" => QuestKind.Other,
            _ => null,
        };
    }
}

/// <summary>
/// The quests whose story the player watches ('watch'): whole kinds, every story quest (<see cref="All"/>), and quests named. A kind
/// covers its story quests, not dailies: a repeatable quest is only watched when named.
/// </summary>
public sealed record WatchList(IReadOnlySet<QuestKind> Kinds, IReadOnlySet<uint> Quests, bool All)
{
    public static WatchList None { get; } = new(new HashSet<QuestKind>(), new HashSet<uint>(), false);

    public bool Any => All || Kinds.Count > 0 || Quests.Count > 0;

    public bool Watches(QuestInfo quest) =>
        Quests.Contains(quest.Id) || (!quest.Repeatable && (All || quest.Kind is { } kind && Kinds.Contains(kind)));

    /// <summary>For a job step's arguments: kinds by name, quests by sheet row, "all".</summary>
    public JsonArray ToJson()
    {
        var names = All ? new List<string> { "all" } : Kinds.Select(QuestKinds.Name).ToList();
        names.AddRange(Quests.Select(q => q.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return new JsonArray([.. names.Select(n => (JsonNode)n)]);
    }
}

/// <summary>
/// XIV MCP's own Questionable settings profile for watching the story. Questionable's profiles are patches over its base settings,
/// and only one is active, so XIV MCP's starts from the player's active profile (its patches as GetProfile hands them) and changes
/// only what watching needs: cutscenes and talk are not skipped, and Questionable leaves scripted dialogue choices to the player.
/// </summary>
public static class ManagedProfile
{
    public const string Name = "XIV MCP (managed)";

    /// <summary>
    /// What watching changes, as Questionable's profile patches: General.DontSkipCutscenes. Questionable refuses a patch naming a setting
    /// it does not have (DontShowAnswerSuggestions went in 16.0.0.6), so only what it still has goes in.
    /// </summary>
    public static JsonObject WatchSettings() => new()
    {
        ["General"] = new JsonObject { ["DontSkipCutscenes"] = true },
    };

    /// <summary>
    /// The profile's patches as JSON: the player's (null or "" without a profile; sections that are not objects are dropped) with
    /// <paramref name="settings"/> over them, section by section.
    /// </summary>
    public static string Build(string? playerPatches, JsonObject settings)
    {
        var merged = new JsonObject();
        if (!string.IsNullOrWhiteSpace(playerPatches))
        {
            try
            {
                if (JsonNode.Parse(playerPatches) is JsonObject player)
                    foreach (var (section, patch) in player)
                        if (patch is JsonObject p) merged[section] = p.DeepClone();
            }
            catch (JsonException) { }
        }
        foreach (var (section, patch) in settings)
        {
            if (patch is not JsonObject p) continue;
            if (merged[section] is not JsonObject target) merged[section] = target = new JsonObject();
            foreach (var (key, value) in p) target[key] = value?.DeepClone();
        }
        return merged.ToJsonString();
    }
}

public enum OfferStep { Wait, Next, Taken }

/// <summary>
/// Taking the player to the givers of a <see cref="StoryChoice"/> in turn, one look per poll: the first giver; once the player talked
/// to the current giver and the conversation ended without either quest taken (two looks out of it), the next, round and round,
/// until one is taken. With one giver for all of them, the player stays there. No time limit: the choice is the player's.
/// </summary>
public sealed class ChoiceOffer(IReadOnlyList<QuestInfo> choice)
{
    private int index;
    private bool talked;
    private int outLooks;

    public IReadOnlyList<QuestInfo> Choice => choice;

    public QuestInfo Current => choice[index];

    private bool OneGiver => choice.All(q => q.Issuer == choice[0].Issuer);

    /// <param name="taken">One of the quests is accepted or done.</param>
    /// <param name="talkingToGiver">The player is in a conversation with the current giver.</param>
    /// <param name="inConversation">The player is in any conversation.</param>
    public OfferStep Next(bool taken, bool talkingToGiver, bool inConversation)
    {
        if (taken) return OfferStep.Taken;
        if (talkingToGiver)
        {
            talked = true;
            outLooks = 0;
            return OfferStep.Wait;
        }
        if (!talked) return OfferStep.Wait;
        if (inConversation)
        {
            outLooks = 0;
            return OfferStep.Wait;
        }
        if (++outLooks < 2) return OfferStep.Wait;
        talked = false;
        outLooks = 0;
        if (OneGiver) return OfferStep.Wait;
        index = (index + 1) % choice.Count;
        return OfferStep.Next;
    }
}
