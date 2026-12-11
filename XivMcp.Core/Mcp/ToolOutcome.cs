using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace XivMcp.Mcp;

/// <summary>
/// Why a tool call failed, so the job runner and the assistant can act on it without reading the message: whether a lost connection
/// explains it, whether running it again can help.
/// </summary>
public enum FailureCause
{
    /// <summary>Not said and not recognised (<see cref="FailureCauses.Classify"/>).</summary>
    Unknown,

    /// <summary>Something has to be true first: a window open, a place nearby, an item in the bags, a module on.</summary>
    Precondition,

    /// <summary>The game said no (an error message, a refused action).</summary>
    GameRefused,

    /// <summary>The game didn't answer in time: a window that didn't open, a list that didn't load, a timeout.</summary>
    NoAnswer,

    /// <summary>What the call needs isn't there (materials, listings, stock).</summary>
    Missing,

    /// <summary>The player said no in game, or didn't answer the approval window.</summary>
    Declined,

    /// <summary>A bug: an exception the tool didn't expect.</summary>
    Internal,
}

/// <summary>
/// One piece of what a call was asked to do and didn't: <paramref name="What"/> ("Koromo Octopus, bags to Ada"),
/// <paramref name="Why"/> in words, <paramref name="Code"/> for code (<see cref="LeftOutCodes"/>).
/// </summary>
public sealed record LeftOut(string What, string Why, string Code, int? Quantity = null);

/// <summary>The kinds of <see cref="LeftOut"/>, for the assistant and for planning again from what is left.</summary>
public static class LeftOutCodes
{
    /// <summary>Nothing to do: the item wasn't where the call was to take it from.</summary>
    public const string NotFound = "not_found";

    /// <summary>No room for it (bags, a retainer's inventory).</summary>
    public const string NoRoom = "no_room";

    /// <summary>Not tried: the call stopped before it (an earlier entry failed in a way that leaves the game's state uncertain).</summary>
    public const string NotTried = "not_tried";

    /// <summary>The game refused it or it failed on the way.</summary>
    public const string Failed = "failed";

    /// <summary>Materials or stock still missing.</summary>
    public const string Missing = "missing";

    /// <summary>Not bought: no listing or offer within the limits.</summary>
    public const string NotBought = "not_bought";

    /// <summary>It would pass a currency's cap, and the player chose to leave it out.</summary>
    public const string PastCap = "past_cap";

    /// <summary>The character can't get there (no attuned aetheryte, a zone not unlocked).</summary>
    public const string OutOfReach = "out_of_reach";

    /// <summary>The player declined it in game.</summary>
    public const string Declined = "declined";

    /// <summary>Left alone by a rule (an item in a gear set, with materia, unique): the call doesn't do it for this one.</summary>
    public const string Refused = "refused";
}

/// <summary>
/// A call that did part of what it was asked and returned normally: what is left, and the result of what it did. A job step that
/// falls short waits for the assistant like a failed one (unless the step accepts it), so the steps after it don't go on as if
/// everything was done. Serialized as the result with <c>outcome: "partial"</c>, <c>summary</c> and <c>left</c> first.
/// </summary>
[JsonConverter(typeof(PartialResultConverter))]
public sealed class PartialResult
{
    public PartialResult(string summary, IReadOnlyList<LeftOut> left, object? data)
    {
        if (string.IsNullOrWhiteSpace(summary)) throw new ArgumentException("A partial result needs a summary.", nameof(summary));
        if (left.Count == 0) throw new ArgumentException("A partial result has something left.", nameof(left));
        Summary = summary;
        Left = left;
        Data = data;
    }

    /// <summary>One line: what was done and what wasn't ("Moved 33 of 34: Koromo Octopus is not in your bags.").</summary>
    public string Summary { get; }

    public IReadOnlyList<LeftOut> Left { get; }

    /// <summary>The tool's usual result for what it did.</summary>
    public object? Data { get; }

    /// <summary>The result as one JSON object: outcome, summary and left first, then the fields of <see cref="Data"/>.</summary>
    public JsonObject ToJson(JsonSerializerOptions options)
    {
        var node = new JsonObject
        {
            ["outcome"] = "partial",
            ["summary"] = Summary,
            ["left"] = JsonSerializer.SerializeToNode(Left, options),
        };
        var data = Data is null ? null : JsonSerializer.SerializeToNode(Data, options);
        if (data is JsonObject fields)
        {
            foreach (var (key, value) in fields.ToList())
                if (!node.ContainsKey(key)) node[key] = value?.DeepClone();
        }
        else if (data is not null) node["data"] = data;
        return node;
    }
}

internal sealed class PartialResultConverter : JsonConverter<PartialResult>
{
    public override PartialResult Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("A partial result is only written.");

    public override void Write(Utf8JsonWriter writer, PartialResult value, JsonSerializerOptions options) =>
        value.ToJson(options).WriteTo(writer, options);
}

/// <summary>Builders for <see cref="PartialResult"/>.</summary>
public static class ToolOutcome
{
    /// <summary>
    /// <paramref name="data"/> when nothing is left, otherwise a <see cref="PartialResult"/> with <paramref name="summary"/>: one
    /// place decides, so a tool can't return a shortfall as a plain success.
    /// </summary>
    public static object? Of(object? data, IReadOnlyList<LeftOut> left, Func<string> summary) =>
        left.Count == 0 ? data : new PartialResult(summary(), left, data);

    /// <summary>"Koromo Octopus (not in your bags); White Ash Lumber (Ada has none); and 3 more": the first few, for summaries.</summary>
    public static string List(IReadOnlyList<LeftOut> left, int shown = 4)
    {
        var parts = left.Take(shown).Select(l => $"{l.What} ({l.Why.TrimEnd('.')})").ToList();
        if (left.Count > shown) parts.Add($"and {left.Count - shown} more");
        return string.Join("; ", parts);
    }
}
