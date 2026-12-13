using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace XivMcp.Util;

/// <summary>
/// Answers the player said to keep (S79, S81): a question in an approval window with "every time" is not asked again, and its answer is
/// used instead (what to do with seals past the cap, say). Nothing is decided here by default: a question nobody answered is asked.
/// Kept in pluginConfigs/XivMcp/decisions.json; listed in /xivmcp → Jobs, where forgetting one makes it ask again.
/// </summary>
internal static class Decisions
{
    public sealed class Saved
    {
        /// <summary>What it is about, e.g. "overflow:20" (Storm Seals past the cap).</summary>
        public string Key { get; set; } = "";

        /// <summary>The answer as the tool that asked reads it, e.g. "buy:21069".</summary>
        public string Answer { get; set; } = "";

        /// <summary>The question and answer as the player reads them in /xivmcp.</summary>
        public string Shown { get; set; } = "";

        public DateTime SavedUtc { get; set; }
    }

    private static readonly Lock Sync = new();
    private static List<Saved>? saved;
    private static readonly SharedJsonList<Saved> Stored = new("decisions.json", nameof(Saved.Key));

    public static IReadOnlyList<Saved> All()
    {
        lock (Sync) return Load().OrderBy(d => d.Shown).Select(Clone).ToList();
    }

    public static Saved? Get(string key)
    {
        lock (Sync) return Load().FirstOrDefault(d => d.Key == key) is { } d ? Clone(d) : null;
    }

    public static void Keep(string key, string answer, string shown)
    {
        lock (Sync)
        {
            var all = Load();
            all.RemoveAll(d => d.Key == key);
            all.Add(new Saved { Key = key, Answer = answer, Shown = shown, SavedUtc = DateTime.UtcNow });
            Save();
        }
        Svc.Log.Information($"[MCP] Kept the player's decision: {shown}");
    }

    public static void Forget(string key)
    {
        lock (Sync)
        {
            if (Load().RemoveAll(d => d.Key == key) > 0) Save();
        }
    }

    private static List<Saved> Load()
    {
        // Read again when another game client on this PC saved a decision since.
        try
        {
            if (saved is null) saved = Stored.Load();
            else if (Stored.LoadIfChanged() is { } fresh) saved = fresh;
        }
        catch { saved ??= []; }
        return saved;
    }

    private static void Save()
    {
        try { saved = Stored.Save(saved!); }
        catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not save decisions: {ex.Message}"); }
    }

    private static Saved Clone(Saved d) => new() { Key = d.Key, Answer = d.Answer, Shown = d.Shown, SavedUtc = d.SavedUtc };
}
