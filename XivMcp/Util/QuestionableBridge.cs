using System;
using System.Collections.Generic;

namespace XivMcp.Util;

/// <summary>
/// Questionable 16 and newer, only through its IPC ("Questionable.*"): the one place XIV MCP talks to Questionable. Quest ids are
/// Questionable's (the quest number without the Quest sheet's offset, as a string). Framework thread.
/// </summary>
internal static class QuestionableBridge
{
    public const string PluginId = "Questionable";

    public static bool Loaded => PluginCompat.IsLoaded(PluginId);

    /// <summary>The loaded version ("16.0.0.8"), or null when not loaded.</summary>
    public static string? Version => PluginCompat.Version(PluginId);

    // ---- Running ----

    public static bool IsRunning() => Func<bool>("IsRunning");

    /// <summary>Whether Questionable is loaded and running; false while its IPC is not registered yet (still loading).</summary>
    public static bool Running
    {
        get
        {
            try { return Loaded && IsRunning(); }
            catch (Exception) { return false; }
        }
    }

    public static string? CurrentQuestId() => Func<string?>("GetCurrentQuestId");

    /// <summary>Starts Questionable on a quest; false when it has no path for it.</summary>
    public static bool StartQuest(string questId) => Func<string, bool>("StartQuest", questId);

    public static void Stop() => Func<string, bool>("Stop", "XIV MCP");

    /// <summary>
    /// Why Questionable last stopped, as a kind: "PlayerStopped" (Esc, its Stop button, the player moved), "Finished", a problem
    /// ("Stuck", "Deaths", "QuestBattle", "MissingPath", "WrongTarget", "Other"), or "" while running or after a stop that is none
    /// of these.
    /// </summary>
    public static string StopKind() => Func<string>("GetStopKind");

    public static string StopReason() => Func<string>("GetStopReason");

    /// <summary>Questionable waits at a step for the player (something to do by hand).</summary>
    public static bool WaitingOnPlayer() => Func<bool>("IsWaitingOnPlayer");

    /// <summary>
    /// The step Questionable is on, or null without one. Its IPC hands its own class over; Dalamud converts it to this one by the
    /// names.
    /// </summary>
    public static StepData? CurrentStep() => Func<StepData?>("GetCurrentStepData");

    /// <summary>Presses Questionable's Skip on the current step; false when there is no step to skip.</summary>
    public static bool SkipStep() => Func<bool>("SkipStep");

    /// <summary>Questionable's "stop after the current quest" flag (the flag button in its quest window). Any stop clears it.</summary>
    public static void StopAfterCurrentQuest(bool on) => Func<bool, bool>("SetStopAfterCurrentQuest", on);

    public static string CurrentTask() => Func<string>("GetCurrentTask");

    public static List<string> RemainingTasks() => Func<List<string>>("GetRemainingTasks");

    // ---- Quests ----

    public static bool HasQuestPath(string questId) => Func<string, bool>("HasQuestPath", questId);

    public static bool IsReadyToAccept(string questId) => Func<string, bool>("IsReadyToAcceptQuest", questId);

    /// <summary>
    /// Whether a quest is locked (a quest before it, a Grand Company, a rank; not the level), and Questionable's reasons ("" when it
    /// names none). A quest Questionable does not know counts as locked.
    /// </summary>
    public static (bool Locked, string Reason) Locked(string questId) => Func<string, (bool, string)>("IsQuestLockedReason", questId);

    /// <summary>Why a quest cannot be accepted, or "" when Questionable names no reason.</summary>
    public static string LockedReason(string questId) => Locked(questId).Reason;

    /// <summary>A quest that can no longer be done (a seasonal event that ended, one another quest shut out).</summary>
    public static bool IsUnobtainable(string questId) => Func<string, bool>("IsQuestUnobtainable", questId);

    // ---- Priority list ----

    public static string ExportPriority() => Func<string>("ExportQuestPriority");

    public static void ImportPriority(string exported) => Func<string, bool>("ImportQuestPriority", exported);

    /// <summary>Empties the priority list, accept-only flags included.</summary>
    public static void ClearPriority() => Func<bool>("ClearQuestPriority");

    public static bool AddPriority(string questId) => Func<string, bool>("AddQuestPriority", questId);

    /// <summary>
    /// Flags a quest "accept only", as the journal's "Accept all quests" does: Questionable accepts every flagged quest (nearest zone
    /// first) before doing any other work. Adds it to the priority list too; false for a quest Questionable does not know.
    /// </summary>
    public static bool MarkAcceptOnly(string questId) => Func<string, bool>("MarkAcceptOnly", questId);

    // ---- Do dailies ----

    /// <summary>
    /// Starts Do dailies for these allied societies (BeastTribe rows, which are Questionable's society numbers; its IPC reads them
    /// by number), whatever the player ticked in its journal. False when it does not start (Questionable runs already, a society it
    /// does not know). It does the unlock and rank-up quests first, accepts a society's dailies in one visit, spreads the day's
    /// allowances over the societies in the order given, and stops with "Dailies finished".
    /// </summary>
    public static bool StartDailies(IEnumerable<byte> societies) => Func<List<string>, bool>("StartDailies", Ids(societies));

    /// <summary>What Do dailies would do now for these societies, as JSON (<see cref="XivMcp.Quests.DailiesPreview"/>); "" when logged out.</summary>
    public static string PreviewDailies(IEnumerable<byte> societies) => Func<List<string>, string>("PreviewDailies", Ids(societies));

    /// <summary>How the last Do dailies run ended, as JSON (<see cref="XivMcp.Quests.DailiesOutcome"/>); "" until one ended.</summary>
    public static string DailiesResult() => Func<string>("GetDailiesResult");

    private static List<string> Ids(IEnumerable<byte> societies) =>
        [.. System.Linq.Enumerable.Select(societies, s => s.ToString(System.Globalization.CultureInfo.InvariantCulture))];

    /// <summary>The step data GetCurrentStepData hands over (the fields XIV MCP reads).</summary>
    internal sealed class StepData
    {
        public string QuestId { get; set; } = "";
        public byte Sequence { get; set; }
        public int Step { get; set; }
        public string InteractionType { get; set; } = "";
        public string? Comment { get; set; }

        public string Key => $"{QuestId}/{Sequence}/{Step}";
    }

    private static T Func<T>(string name) => Svc.PluginInterface.GetIpcSubscriber<T>($"Questionable.{name}").InvokeFunc();

    private static TResult Func<TArg, TResult>(string name, TArg arg) =>
        Svc.PluginInterface.GetIpcSubscriber<TArg, TResult>($"Questionable.{name}").InvokeFunc(arg);
}
