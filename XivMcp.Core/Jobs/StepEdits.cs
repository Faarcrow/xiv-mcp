using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using XivMcp.Mcp;

namespace XivMcp.Jobs;

/// <summary>
/// The rules of update_job's edits to single steps: only steps still to come (queued, failed, or stopped by a pause) change, and
/// new steps go only among them, never between steps that have run.
/// </summary>
public static class StepEdits
{
    /// <summary>
    /// Where new steps go: before or after the step <paramref name="before"/> / <paramref name="after"/> names. <paramref name="open"/>
    /// says, per step, whether it is still to come.
    /// </summary>
    public static int InsertAt(IReadOnlyList<string> ids, IReadOnlyList<bool> open, string? before, string? after)
    {
        if (string.IsNullOrWhiteSpace(before) == string.IsNullOrWhiteSpace(after))
            throw new ToolException("insert needs 'before' or 'after' (a step id), one of them.");
        var anchor = (before ?? after)!;
        var i = Index(ids, anchor);
        var at = !string.IsNullOrWhiteSpace(before) ? i : i + 1;
        for (var k = at; k < ids.Count; k++)
            if (!open[k])
                throw new ToolException($"New steps go only among the steps still to come, and step '{ids[k]}' has run already. " +
                                        $"Insert after the last step that ran, or append.");
        return at;
    }

    /// <summary>The step's index, for an edit or a removal: it must exist and still be to come (<paramref name="running"/>: the step running now).</summary>
    public static int Changeable(IReadOnlyList<string> ids, IReadOnlyList<bool> open, string? step, string action, string? running = null)
    {
        if (string.IsNullOrWhiteSpace(step)) throw new ToolException($"{action} needs 'step' (the step's id).");
        var i = Index(ids, step);
        if (step == running) throw new ToolException($"Step '{step}' is running now; pause_job first to change it.");
        if (!open[i]) throw new ToolException($"Step '{step}' has run already; only steps still to come (queued, failed or paused) can be changed.");
        return i;
    }

    /// <summary>
    /// The id a step replace_remaining keeps as history gets (it failed or was stopped, and a new step of its tool may pick up where it
    /// stopped): "id-replaced", numbered when taken, so the new steps can use the old id.
    /// </summary>
    public static string HistoryId(string id, ISet<string> taken)
    {
        var candidate = $"{id}-replaced";
        for (var n = 2; taken.Contains(candidate); n++) candidate = $"{id}-replaced{n}";
        return candidate;
    }

    /// <summary>The arguments with <paramref name="changes"/> applied: a value replaces the argument, null removes it.</summary>
    public static JsonObject Merge(JsonObject args, JsonObject changes)
    {
        var merged = (JsonObject)args.DeepClone();
        foreach (var (key, value) in changes)
        {
            if (value is null) merged.Remove(key);
            else merged[key] = value.DeepClone();
        }
        return merged;
    }

    private static int Index(IReadOnlyList<string> ids, string id)
    {
        for (var i = 0; i < ids.Count; i++)
            if (ids[i] == id) return i;
        throw new ToolException($"No step '{id}' in this job. Its steps: {string.Join(", ", ids.Select(s => $"'{s}'"))}.");
    }
}
