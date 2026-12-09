using System;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Integrations;
using XivMcp.Mcp;
using XivMcp.Quests;
using XivMcp.Util;

namespace XivMcp.Tools;

internal static partial class QuestionableTools
{
    /// <summary>Questionable and the character at one look during a run. Framework thread (<see cref="ReadLook"/>).</summary>
    /// <summary>
    /// One look at Questionable and the character. <see cref="Interaction"/>: its current step's kind (Interact, Combat…), for what the
    /// status shows the character doing.
    /// </summary>
    private sealed record Look(bool Running, bool Busy, System.Numerics.Vector3 Position, bool Waiting, string? StopKind, string? Current,
                               string? Interaction = null, bool Mounted = false, bool InCombat = false);

    private static Look ReadLook()
    {
        var running = IsRunning();
        var c = Svc.Condition;
        return new(running, Busy(), Svc.Objects.LocalPlayer?.Position ?? default, running && QuestionableBridge.WaitingOnPlayer(),
                   running ? null : QuestionableBridge.StopKind(), QuestionableBridge.CurrentQuestId(),
                   running ? CurrentStep()?.InteractionType : null,
                   c[Dalamud.Game.ClientState.Conditions.ConditionFlag.Mounted] || c[Dalamud.Game.ClientState.Conditions.ConditionFlag.InFlight],
                   c[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat]);
    }

    /// <summary>What the character is doing on a quest, from this look and the one before (moved more than a yalm: travelling).</summary>
    private static string QuestActivity(Look now, System.Numerics.Vector3? before) =>
        XivMcp.Jobs.ToolActivities.ForQuestStep(now.Interaction, before is { } b && System.Numerics.Vector3.Distance(b, now.Position) > 1f,
                                                now.Mounted, now.InCombat);

    /// <summary>
    /// What every look at Questionable during one of XIV MCP's runs does, for quest rounds and Do dailies alike: presses Skip at a
    /// meld step that is already done (<see cref="QuestionableWorkarounds.SkipMeldedStep"/>), fails the run at a step Questionable
    /// leaves to the player, notes in the job's log when the character stands still, and judges a stop (<see cref="QuestionableStop"/>).
    /// </summary>
    private sealed class RunLook(WorkaroundLog workarounds)
    {
        private readonly StepSkips skips = new();
        // A step Questionable waits at for the player, on two looks in a row.
        private readonly SteadyReading<string> waiting = new(2);
        private QuestionableStop stopped = new();
        private StallWatch stall = new(StallLimit);

        /// <summary>A new round of quests: the stop and stall counts start over. Steps skipped stay counted for the whole run.</summary>
        public void NewRound()
        {
            stopped = new();
            stall = new(StallLimit);
        }

        /// <summary>
        /// Acts on one look and returns what to do about a stop (<see cref="QuestionableStopAction.Wait"/>: carry on). Throws when
        /// Questionable leaves its step to the player. <paramref name="on"/> names the quest the run is on.
        /// </summary>
        public async Task<QuestionableStopAction> Judge(Look look, string on)
        {
            if (look.Waiting)
            {
                // "Meld any materia on X": Questionable waits for a click on Skip even when X already carries materia.
                if (await Game.Run(() => SkipDoneMeld(skips)).ConfigureAwait(false) is { } skipped)
                {
                    Svc.Log.Information($"[MCP] {skipped}");
                    workarounds.Used(QuestionableWorkarounds.SkipMeldedStep);
                    stall = new(StallLimit);
                    return QuestionableStopAction.Wait;
                }
                if (waiting.Confirm(await Game.Run(() => CurrentStep()?.Key ?? "").ConfigureAwait(false)) is not null)
                    throw new ToolException(await Game.Run(() => WaitsForYou(on)).ConfigureAwait(false));
            }
            else waiting.Confirm(null);
            if (look.Running && stall.Stalled(DateTime.UtcNow, look.Position, look.Busy))
            {
                var (forPlayer, task) = await Game.Run(() => (QuestionableWait.ForPlayer(false, CurrentStep()?.InteractionType, stalled: true), OnTask())).ConfigureAwait(false);
                if (forPlayer) throw new ToolException(await Game.Run(() => WaitsForYou(on)).ConfigureAwait(false));
                var note = $"Questionable hasn't moved on {on}.{task}";
                Svc.Log.Information($"[MCP] {note}");
                // Shown until the character moves or gets busy; the overlay counts how long, from when it stopped.
                XivMcp.Jobs.CallStatus.Warn(note, DateTime.UtcNow - StallLimit);
                return QuestionableStopAction.Wait;
            }
            if (!stall.StillStalled) XivMcp.Jobs.CallStatus.ClearWarning();
            return stopped.Next(look.Running, look.Busy, look.StopKind);
        }
    }

    /// <summary>
    /// The player stopped Questionable: the job is paused (the game left as they have it) and its step ends cancelled. Outside a job
    /// the call fails saying so.
    /// </summary>
    private static Exception PlayerStopped(string on, CancellationToken ct)
    {
        if (JobManager.Instance?.PauseRunning(ToolName, "You stopped Questionable, so the job is paused; resume_job carries on.") == true)
            ct.ThrowIfCancellationRequested();
        return new ToolException($"You stopped Questionable while it was on {on}.");
    }

    /// <summary>Questionable stopped by itself before the run was done: what it said, as the run's error. Framework thread.</summary>
    private static string StoppedOnItsOwn(string on, string? kind)
    {
        var why = QuestionableBridge.StopReason();
        return $"Questionable stopped on its own while on {on}" +
               (why is { Length: > 0 } ? $": \"{why}\"" + (kind is { Length: > 0 } k && k != "Finished" ? $" ({k})." : ".")
                                       : ". Its window says why (a duty, a level, a step it cannot do).");
    }
}
