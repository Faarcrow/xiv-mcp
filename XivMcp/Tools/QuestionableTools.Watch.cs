using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using XivMcp.CustomDeliveries;
using XivMcp.Integrations;
using XivMcp.Mcp;
using XivMcp.Quests;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// Watching the story of the quests the player chose ('watch'), and leaving them the story choices of quests that shut each other
/// out. Questionable does the quests either way; for a watched one it runs with XIV MCP's own settings profile
/// (<see cref="ManagedProfile"/>), so nothing skips its talk or cutscenes and its dialogue choices are the player's.
/// </summary>
internal static partial class QuestionableTools
{
    /// <summary>'watch' from a call: kinds (<see cref="QuestKinds"/>), "all", and quests by name or id. Framework thread.</summary>
    private static WatchList ParseWatch(ToolArgs args)
    {
        var entries = args.StringList("watch");
        if (entries.Count == 0) return WatchList.None;
        var kinds = new HashSet<QuestKind>();
        var quests = new HashSet<uint>();
        var all = false;
        foreach (var entry in entries)
        {
            if (entry.Equals("all", StringComparison.OrdinalIgnoreCase) || entry.Equals("everything", StringComparison.OrdinalIgnoreCase))
                all = true;
            else if (QuestKinds.Parse(entry) is { } kind)
                kinds.Add(kind);
            else if (FindQuests(entry) is var found && found.Where(q => q.Name.Equals(entry.Trim(), StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } exact)
                quests.UnionWith(exact.Select(q => q.Id));
            else if (found.Count == 1)
                quests.Add(found[0].Id);
            else
                throw new ToolException(found.Count == 0
                    ? $"'{entry}' in 'watch' is neither a kind of quest ({string.Join(", ", QuestKinds.Names)}, or all) nor a quest."
                    : $"'{entry}' in 'watch' fits several quests: {Join(found.Take(8).Select(q => q.Name))}. Name one exactly.");
        }
        return new(kinds, quests, all);
    }

    private static StoryWatch? currentStory;

    /// <summary>
    /// Ends watching the story for good: XIV MCP unloads (a running job's own cleanup may not run any more), or loads after a crash
    /// that left its settings profile on. Framework thread.
    /// </summary>
    internal static void EndStory()
    {
        currentStory?.Dispose();
        StoryWatch.EndLeftover();
    }

    /// <summary>
    /// One run's watch over the story (do_quests, also its Do dailies). XIV MCP writes its own Questionable settings profile from the
    /// player's active one with watching's settings over it (<see cref="ManagedProfile"/>), and has it on whenever Questionable is on a
    /// watched quest: switched on Questionable's StepChanged, before the quest's travel or talk, and checked again four times a second
    /// against Questionable's active profile. It stays on while a scene of a watched quest still plays (Questionable can turn to its
    /// next quest during the closing talk), and goes back to the player's once the player is out of it. While the player is in such
    /// a scene and Questionable is stopped, TextAdvance is paused, checked every frame (<see cref="QuestionableWorkarounds.HoldTextAdvance"/>),
    /// and the job runner is told, so a stop or failure does not click through the scene. At the end it lets the player finish the
    /// scene, then puts the player's profile back and removes its own.
    /// </summary>
    private sealed class StoryWatch : IDisposable
    {
        private static readonly TimeSpan CheckEvery = TimeSpan.FromMilliseconds(250);
        private readonly WatchList watch;
        private readonly WorkaroundLog workarounds;
        private readonly Dictionary<string, bool> watched = [];
        private readonly IDisposable steps;
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? story;
        private IDisposable? textAdvance;
        private bool toldRunner;
        private bool ending;

        /// <summary>The run ended without waiting for the watch (it was cancelled): the runner is no longer this watch's to tell.</summary>
        private bool detached;
        private StoryWait? endWait;
        private DateTime nextCheck;
        private volatile bool inStory;
        private bool disposed;

        /// <summary>The player is in a watched quest's conversation or cutscene now: time XIV MCP waits for the player, which no time limit counts.</summary>
        public bool PlayerInStory => inStory;

        /// <summary>Writes XIV MCP's profile and starts watching; null when nothing is watched. Framework thread.</summary>
        public static StoryWatch? Begin(WatchList watch, WorkaroundLog workarounds)
        {
            if (!watch.Any) return null;
            currentStory?.Dispose();
            EndLeftover();
            var player = QuestionableBridge.ActiveProfile();
            var patches = ManagedProfile.Build(player.Length > 0 ? QuestionableBridge.GetProfile(player) : null, ManagedProfile.WatchSettings());
            if (!QuestionableBridge.SetProfile(ManagedProfile.Name, patches))
                throw new ToolException($"Questionable did not take XIV MCP's settings profile for watching the story ({ManagedProfile.Name}, with " +
                                        "DontSkipCutscenes on). A Questionable update may have renamed that setting; nothing was started.");
            Svc.Log.Information($"[MCP] Watching the story: wrote Questionable's profile '{ManagedProfile.Name}' from {(player.Length > 0 ? $"your profile '{player}'" : "your settings")}.");
            return currentStory = new StoryWatch(watch, workarounds);
        }

        private StoryWatch(WatchList watch, WorkaroundLog workarounds)
        {
            this.watch = watch;
            this.workarounds = workarounds;
            steps = QuestionableBridge.OnStepChanged(OnStep);
            Svc.Framework.Update += Tick;
            Reconcile();
        }

        /// <summary>Puts back what a crash or unload left: XIV MCP's session profile on, its profile in the list. Framework thread.</summary>
        public static void EndLeftover()
        {
            try
            {
                if (!QuestionableBridge.Loaded) return;
                if (QuestionableBridge.ActiveProfile() == ManagedProfile.Name) QuestionableBridge.ClearSessionProfile();
                if (QuestionableBridge.GetProfile(ManagedProfile.Name).Length > 0) QuestionableBridge.RemoveProfile(ManagedProfile.Name);
            }
            catch (Exception ex)
            {
                Svc.Log.Debug($"[MCP] Could not check Questionable for XIV MCP's profile: {ex.Message}");
            }
        }

        private bool Watched(string? questId)
        {
            if (string.IsNullOrEmpty(questId)) return false;
            if (!watched.TryGetValue(questId, out var yes))
                watched[questId] = yes = ushort.TryParse(questId, out var n) && n > 0 && QuestByNumber(n) is { } quest && watch.Watches(quest);
            return yes;
        }

        private void OnStep(string questId, byte sequence, int step)
        {
            try { Reconcile(); }
            catch (Exception ex) { Svc.Log.Warning($"[MCP] Watching the story: {ex.Message}"); }
        }

        /// <summary>
        /// The profile follows the story: XIV MCP's while Questionable runs a watched quest, and while a scene of one still plays;
        /// else the player's. Compared with Questionable's active profile, so it is put right after anything switched it (a logout ends
        /// a session profile).
        /// </summary>
        private void Reconcile()
        {
            if (disposed) return;
            var running = QuestionableBridge.Running;
            var questId = QuestionableBridge.CurrentQuestId();
            var scene = StoryLook.InStory();
            if (running && Watched(questId)) story = questId;
            else if (!scene) story = null;
            var want = story is not null && !ending;
            var on = QuestionableBridge.ActiveProfile() == ManagedProfile.Name;
            if (want == on) return;
            var done = want ? QuestionableBridge.SetSessionProfile(ManagedProfile.Name) : QuestionableBridge.ClearSessionProfile();
            Svc.Log.Information(want
                ? $"[MCP] Watching the story of {QuestName(story) ?? story}: Questionable leaves its talk, cutscenes and choices to you{(done ? "" : " (Questionable did not take XIV MCP's profile)")}."
                : "[MCP] Watching the story: Questionable is back on your own settings.");
        }

        /// <summary>Every frame: the TextAdvance hold, at once as Questionable stops (it gives TextAdvance back on that frame).</summary>
        private void Tick(IFramework framework)
        {
            if (disposed) return;
            try
            {
                if (DateTime.UtcNow >= nextCheck)
                {
                    nextCheck = DateTime.UtcNow + CheckEvery;
                    Reconcile();
                    if (ending) FinishWhenOut();
                    if (disposed) return;
                }
                var scene = story is not null && StoryLook.InStory();
                inStory = story is not null && StoryLook.InConversation();
                Hold(scene && !QuestionableBridge.Running);
                if (scene != toldRunner && !ending)
                {
                    JobManager.Instance?.PlayerInConversation(ToolName, scene);
                    toldRunner = scene;
                }
            }
            catch (Exception ex)
            {
                Svc.Log.Debug($"[MCP] Watching the story: {ex.Message}");
            }
        }

        private void Hold(bool hold)
        {
            if (hold && textAdvance is null)
            {
                textAdvance = PluginCompat.PauseTextAdvance("watching the story");
                workarounds.Used(QuestionableWorkarounds.HoldTextAdvance);
            }
            else if (!hold && textAdvance is not null)
            {
                textAdvance.Dispose();
                textAdvance = null;
            }
        }

        /// <summary>Before XIV MCP stops Questionable: holds TextAdvance first when a watched quest's scene plays. Framework thread.</summary>
        public void HoldBeforeStop()
        {
            if (!disposed && story is not null && StoryLook.InStory()) Hold(true);
        }

        /// <summary>
        /// Waits until the player is out of a watched quest's story, with no time limit, before XIV MCP acts in the game (a window to
        /// close at a round's start). Fails when the game holds the character with no window left, which the player cannot end
        /// either. Returns the time waited.
        /// </summary>
        public async Task<TimeSpan> WaitOutAsync(CancellationToken ct)
        {
            if (!await Game.Run(() => story is not null && StoryLook.InStory()).ConfigureAwait(false)) return TimeSpan.Zero;
            var since = DateTime.UtcNow;
            var wait = new StoryWait();
            while (true)
            {
                var (inScene, held) = await Game.Run(() => (story is not null && StoryLook.InStory(), StoryLook.HeldWithoutWindow())).ConfigureAwait(false);
                switch (wait.Poll(DateTime.UtcNow, inScene, held))
                {
                    case StoryEnd.Over:
                        return DateTime.UtcNow - since;
                    case StoryEnd.HeldWithoutWindow:
                        throw new ToolException(HeldWithoutWindowText);
                }
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }

        private const string HeldWithoutWindowText =
            "The game still holds your character after the quest's conversation, with no window left. recover_game_state gets the " +
            "character free; then retry this step.";

        /// <summary>
        /// Ends watching once the player is out of the story: Questionable is back on the player's profile and XIV MCP's is removed. The
        /// run waits for it, with no time limit; a cancelled run does not (the job runner must go on): the watch then finishes by itself,
        /// holding TextAdvance until the player is out of the scene. Ends at once when the game holds the character with no window.
        /// </summary>
        public async Task EndAsync(CancellationToken ct)
        {
            await Game.Run(() =>
            {
                ending = true;
                Reconcile();
                FinishWhenOut();
                return true;
            }).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                await ended.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await Game.Run(() => detached = true).ConfigureAwait(false);
            }
        }

        private void FinishWhenOut()
        {
            endWait ??= new StoryWait();
            var inScene = story is not null && StoryLook.InStory();
            switch (endWait.Poll(DateTime.UtcNow, inScene, inScene && StoryLook.HeldWithoutWindow()))
            {
                case StoryEnd.Over:
                    // The player is out of the story: a failure of the run may recover the game again.
                    if (toldRunner && !detached) JobManager.Instance?.PlayerInConversation(ToolName, false);
                    toldRunner = false;
                    Dispose();
                    break;
                case StoryEnd.HeldWithoutWindow:
                    Svc.Log.Warning("[MCP] Watching the story: the game holds the character with no window left; ending the watch.");
                    Dispose();
                    break;
            }
        }

        /// <summary>Framework thread.</summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            story = null;
            inStory = false;
            Svc.Framework.Update -= Tick;
            steps.Dispose();
            textAdvance?.Dispose();
            textAdvance = null;
            if (toldRunner && !ending) JobManager.Instance?.PlayerInConversation(ToolName, false);
            if (ReferenceEquals(currentStory, this)) currentStory = null;
            EndLeftover();
            ended.TrySetResult();
            Svc.Log.Information("[MCP] Watching the story ended: Questionable is on your own settings, and XIV MCP's profile is removed.");
        }
    }

    /// <summary>
    /// The player's choice between story quests that shut each other out (<see cref="StoryChoice"/>). Questionable stays out of it:
    /// XIV MCP takes the character to each giver in turn (<see cref="ChoiceOffer"/>) and the player talks to them, until they take
    /// one, with no time limit (<see cref="QuestionableWorkarounds.LeaveStoryChoice"/>). Returns the quest taken.
    /// </summary>
    private static async Task<QuestInfo> OfferChoice(IReadOnlyList<QuestInfo> choice, WorkaroundLog workarounds, CancellationToken ct)
    {
        workarounds.Used(QuestionableWorkarounds.LeaveStoryChoice);
        var offer = new ChoiceOffer(choice);
        var names = Join(choice.Select(q => q.Name), "or");
        // The choice is the player's alone: their own TextAdvance (auto-accept, auto-talk) is paused meanwhile, and a stop or failure of
        // the job leaves the conversation alone.
        JobManager.Instance?.PlayerInConversation(ToolName, true);
        var textAdvance = await Game.Run(() => PluginCompat.PauseTextAdvance("a story choice")).ConfigureAwait(false);
        using var choosing = XivMcp.Jobs.CallStatus.Push($"Waiting for your choice: {names}", XivMcp.Jobs.Activities.Think);
        QuestInfo? chosen = null;
        try
        {
            while (true)
            {
                var giver = await Game.Run(() => NpcName(offer.Current.Issuer)).ConfigureAwait(false);
                var tell = $"Your choice: {names}. Taking one shuts the other out for good, so XIV MCP leaves it to you. Talk to {giver} to " +
                           $"take {offer.Current.Name}" + (choice.Count > 1 && offer.Choice.Any(q => q.Issuer != offer.Current.Issuer)
                               ? ", or leave the talk without it to be taken to the next giver."
                               : ".");
                PlayerGuide.Ask(tell);
                XivMcp.Jobs.CallStatus.Milestone(tell);
                await GoToGiver(offer.Current, giver, ct).ConfigureAwait(false);
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    var (taken, talking, inConversation) = await Game.Run(() =>
                        (choice.FirstOrDefault(q => IsAccepted(q) || IsComplete(q.Id)), TalkingTo(offer.Current.Issuer), StoryLook.InConversation())).ConfigureAwait(false);
                    var step = offer.Next(taken is not null, talking, inConversation);
                    if (step == OfferStep.Taken)
                    {
                        XivMcp.Jobs.CallStatus.Milestone($"You took {taken!.Name}.");
                        return chosen = taken!;
                    }
                    if (step == OfferStep.Next) break;
                }
            }
        }
        finally
        {
            await Game.Run(() => { textAdvance.Dispose(); return true; }).ConfigureAwait(false);
            // Stopped or failed while the player may still be at a giver: the runner leaves the game as it is.
            if (chosen is not null) JobManager.Instance?.PlayerInConversation(ToolName, false);
        }
    }

    /// <summary>
    /// Takes the character to a quest's giver, once the player is out of any conversation. When XIV MCP cannot, the player is asked
    /// to walk there: the choice waits for them either way.
    /// </summary>
    private static async Task GoToGiver(QuestInfo quest, string giver, CancellationToken ct)
    {
        while (await Game.Run(StoryLook.InStory).ConfigureAwait(false))
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        var spot = await Game.Run(() => GiverSpot(quest, giver)).ConfigureAwait(false);
        if (spot is null)
        {
            PlayerGuide.Ask($"XIV MCP does not know where {giver} stands. Go to them for {quest.Name}.");
            return;
        }
        try
        {
            await NavigationTools.GoToNpc(spot, [], ct).ConfigureAwait(false);
        }
        catch (ToolException ex)
        {
            PlayerGuide.Ask($"XIV MCP could not take you to {giver} ({ex.Message}). Walk there yourself and talk to them for {quest.Name}.");
        }
    }

    /// <summary>Where a quest's giver stands: its Level row (IssuerLocation). Framework thread.</summary>
    private static NavigationTools.NpcSpot? GiverSpot(QuestInfo quest, string giver) =>
        quest.IssuerLevel != 0 && Svc.Data.GetExcelSheet<Level>().GetRowOrDefault(quest.IssuerLevel) is { } level && level.Territory.RowId != 0
            ? new(quest.Issuer, giver, level.Territory.RowId, level.Map.RowId, new Vector3(level.X, level.Y, level.Z), true)
            : null;

    /// <summary>The player is in a conversation with this NPC (their target, while the game holds them in an event). Framework thread.</summary>
    private static bool TalkingTo(uint npc) =>
        Svc.Targets.Target is { } target && target.BaseId == npc &&
        (Svc.Condition[ConditionFlag.OccupiedInQuestEvent] || Svc.Condition[ConditionFlag.OccupiedInEvent] || StoryLook.InConversation());

    private static string NpcName(uint npc) => npc == 0 ? "the quest giver" : Npcs.Name(npc);
}
