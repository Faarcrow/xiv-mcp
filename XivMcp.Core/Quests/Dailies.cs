using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XivMcp.Quests;

/// <summary>
/// What Questionable's Do dailies would do now for the societies asked (its IPC's PreviewDailies): the unlock, rank-up and story
/// quests it does first, the dailies it would accept, the accepted ones it cannot finish and the ones it will not accept, each with
/// Questionable's reason, why a society is left out, and why the run would stop before any of it. Quest ids are Questionable's.
/// </summary>
public sealed record DailiesPreview(
    string? StopReason,
    IReadOnlyList<ushort> RankUps,
    IReadOnlyList<ushort> Planned,
    IReadOnlyDictionary<ushort, string> Unfinished,
    IReadOnlyDictionary<ushort, string> NotAccepted,
    IReadOnlyDictionary<string, string> Societies)
{
    /// <summary>The preview, or null when Questionable gave none ("": not logged in, or no society it knows).</summary>
    public static DailiesPreview? Parse(string? json) =>
        DailiesJson.Object(json) is not { } o
            ? null
            : new(DailiesJson.Text(o, "StopReason"), DailiesJson.Ids(o, "RankUps"), DailiesJson.Ids(o, "Planned"),
                  DailiesJson.Reasons(o, "Unfinished"), DailiesJson.Reasons(o, "NotAccepted"), DailiesJson.Names(o, "Societies"));
}

/// <summary>
/// How one Do dailies run ended (its IPC's GetDailiesResult, which only covers the last start): finished or stopped, the dailies and
/// the unlock or rank-up quests completed, the accepted ones left unfinished and the ones not accepted, with Questionable's reasons.
/// </summary>
public sealed record DailiesOutcome(
    bool Finished,
    string? StopReason,
    IReadOnlyList<ushort> Done,
    IReadOnlyList<ushort> RankUps,
    IReadOnlyDictionary<ushort, string> Unfinished,
    IReadOnlyDictionary<ushort, string> NotAccepted,
    IReadOnlyDictionary<string, string> Societies)
{
    /// <summary>The result, or null when there is none ("": no run finished since the last start).</summary>
    public static DailiesOutcome? Parse(string? json) =>
        DailiesJson.Object(json) is not { } o
            ? null
            : new(o["Finished"] is JsonValue f && f.TryGetValue<bool>(out var finished) && finished, DailiesJson.Text(o, "StopReason"),
                  DailiesJson.Ids(o, "Done"), DailiesJson.Ids(o, "RankUps"), DailiesJson.Reasons(o, "Unfinished"),
                  DailiesJson.Reasons(o, "NotAccepted"), DailiesJson.Names(o, "Societies"));
}

/// <summary>
/// Every Do dailies run of one job, added up: Questionable's result covers only its last start, and the job starts it again after
/// the player stopped it. A quest done in any run is done; one left unfinished or not accepted stays so until a later run does it;
/// the latest reason wins. Kept in the job step's memory (<see cref="ToJson"/>) so a resumed step goes on counting.
/// </summary>
public sealed class DailiesTally
{
    private readonly List<ushort> done = [];
    private readonly List<ushort> rankUps = [];
    private readonly Dictionary<ushort, string> unfinished = [];
    private readonly Dictionary<ushort, string> notAccepted = [];
    private Dictionary<string, string> societies = [];

    public int Runs { get; private set; }
    public string? LastStopReason { get; private set; }
    public IReadOnlyList<ushort> Done => done;
    public IReadOnlyList<ushort> RankUps => rankUps;
    public IReadOnlyDictionary<ushort, string> Unfinished => unfinished;
    public IReadOnlyDictionary<ushort, string> NotAccepted => notAccepted;
    public IReadOnlyDictionary<string, string> Societies => societies;

    public void Add(DailiesOutcome outcome)
    {
        Runs++;
        LastStopReason = outcome.StopReason;
        foreach (var id in outcome.Done) if (!done.Contains(id)) done.Add(id);
        foreach (var id in outcome.RankUps) if (!rankUps.Contains(id)) rankUps.Add(id);
        foreach (var (id, why) in outcome.Unfinished) unfinished[id] = why;
        foreach (var (id, why) in outcome.NotAccepted) notAccepted[id] = why;
        foreach (var id in done.Concat(rankUps))
        {
            unfinished.Remove(id);
            notAccepted.Remove(id);
        }
        societies = new(outcome.Societies);
    }

    /// <summary>Quests done outside Do dailies (the ones finished after the daily reset): counted as done, no longer as left.</summary>
    public void MarkDone(IEnumerable<ushort> ids)
    {
        foreach (var id in ids)
        {
            if (!done.Contains(id) && !rankUps.Contains(id)) done.Add(id);
            unfinished.Remove(id);
            notAccepted.Remove(id);
        }
    }

    public JsonObject ToJson() => new()
    {
        ["runs"] = Runs,
        ["lastStopReason"] = LastStopReason,
        ["done"] = Ids(done),
        ["rankUps"] = Ids(rankUps),
        ["unfinished"] = Map(unfinished),
        ["notAccepted"] = Map(notAccepted),
        ["societies"] = new JsonObject(societies.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
    };

    /// <summary>The tally a job step kept in its memory, or a new one.</summary>
    public static DailiesTally FromJson(JsonObject? memory)
    {
        var tally = new DailiesTally();
        if (memory is null) return tally;
        tally.Runs = memory["runs"] is JsonValue r && r.TryGetValue<int>(out var runs) ? runs : 0;
        tally.LastStopReason = DailiesJson.Text(memory, "lastStopReason");
        tally.done.AddRange(DailiesJson.Ids(memory, "done"));
        tally.rankUps.AddRange(DailiesJson.Ids(memory, "rankUps"));
        foreach (var (id, why) in DailiesJson.Reasons(memory, "unfinished")) tally.unfinished[id] = why;
        foreach (var (id, why) in DailiesJson.Reasons(memory, "notAccepted")) tally.notAccepted[id] = why;
        tally.societies = new(DailiesJson.Names(memory, "societies"));
        return tally;
    }

    // As strings, the way Questionable writes them: a number set from code keeps its type through the job's memory (DeepClone), and
    // reading a ushort back as an int fails.
    private static JsonArray Ids(IEnumerable<ushort> ids) =>
        new([.. ids.Select(id => (JsonNode)id.ToString(System.Globalization.CultureInfo.InvariantCulture))]);

    private static JsonObject Map(Dictionary<ushort, string> reasons) =>
        new(reasons.Select(p => KeyValuePair.Create(p.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), (JsonNode?)p.Value)));
}

/// <summary>Reading Questionable's dailies JSON: quest ids are strings of the quest number ("3916"), societies their names.</summary>
internal static class DailiesJson
{
    public static JsonObject? Object(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public static string? Text(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    public static IReadOnlyList<ushort> Ids(JsonObject o, string name) =>
        o[name] is JsonArray a ? [.. a.Select(Id).OfType<ushort>().Distinct()] : [];

    public static IReadOnlyDictionary<ushort, string> Reasons(JsonObject o, string name)
    {
        var map = new Dictionary<ushort, string>();
        if (o[name] is JsonObject m)
            foreach (var (key, value) in m)
                if (ushort.TryParse(key, out var id)) map[id] = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        return map;
    }

    public static IReadOnlyDictionary<string, string> Names(JsonObject o, string name)
    {
        var map = new Dictionary<string, string>();
        if (o[name] is JsonObject m)
            foreach (var (key, value) in m)
                map[key] = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        return map;
    }

    private static ushort? Id(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) && ushort.TryParse(s, out var id) => id,
        JsonValue v when v.TryGetValue<ushort>(out var u) && u > 0 => u,
        JsonValue v when v.TryGetValue<int>(out var n) && n is > 0 and <= ushort.MaxValue => (ushort)n,
        JsonValue v when v.TryGetValue<long>(out var l) && l is > 0 and <= ushort.MaxValue => (ushort)l,
        _ => null,
    };
}
