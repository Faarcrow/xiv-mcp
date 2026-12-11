using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using XivMcp.Mcp;
using XivMcp.Ui;

namespace XivMcp.Util;

/// <summary>
/// The character state broker: reads what holds the character (<see cref="CharacterSituation"/>) and gets it into the state a tool needs
/// (<see cref="ToolNeeds"/>, <see cref="CharacterReach"/>) before a job step runs: waits out a zone loading, a fight or a cutscene, leaves
/// the summoning bell, frees the character from a conversation or menu (recovery), goes to the nearest bell. Each tool checking for itself
/// missed cases (2026-12-11: crafting started at the bell; 2026-12-08: an item used right after a retainer transfer).
/// </summary>
internal sealed class CharacterState(Configuration config, PluginCompat compat)
{
    /// <summary>The broker of the running plugin, for tools outside the job runner (a retainer tool called directly goes to a bell).</summary>
    public static CharacterState? Instance { get; set; }

    /// <summary>How long what passes by itself (a zone loading, a fight, a cutscene) is waited for before the step fails.</summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Gets the character into the state <paramref name="need"/> asks for, asking (where it must) in <paramref name="caller"/>'s name.
    /// Returns what it did, for the job's log; throws (cause precondition) when it can't, saying what holds the character.
    /// </summary>
    public async Task<List<string>> Reach(CharacterNeed need, Permissions.Caller? caller, CancellationToken ct)
    {
        // What it reports reads the same on every machine, as a tool call's does ("1.4 yalms", not Windows' "1,4").
        XivMcp.Locale.ResultText.Use();
        var done = new List<string>();
        var tries = new Dictionary<ReachStep, int>();
        var since = DateTime.UtcNow;
        string? waitingFor = null;
        XivMcp.Jobs.StatusHandle? status = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var situation = await Game.Run(Read).ConfigureAwait(false);
                var action = CharacterReach.Next(situation, need, tries);
                if (action.Step != ReachStep.Wait) waitingFor = null;
                switch (action.Step)
                {
                    case ReachStep.Done:
                        return done;
                    case ReachStep.Fail:
                        throw new ToolException(action.Reason ?? "The character can't get ready for this step.") { Cause = FailureCause.Precondition };
                    case ReachStep.Wait:
                        if (waitingFor != action.Reason)
                        {
                            waitingFor = action.Reason;
                            since = DateTime.UtcNow;
                            status?.Dispose();
                            status = XivMcp.Jobs.CallStatus.Push($"Waiting: the character is {action.Reason}", action.Reason == "loading a zone" ? XivMcp.Jobs.Activities.Zone : XivMcp.Jobs.Activities.Wait);
                        }
                        else if (DateTime.UtcNow - since > WaitLimit)
                            throw new ToolException($"The character was still {action.Reason} after {WaitLimit.TotalSeconds:0} seconds.") { Cause = FailureCause.Precondition };
                        await Task.Delay(500, ct).ConfigureAwait(false);
                        continue;
                }

                tries[action.Step] = tries.GetValueOrDefault(action.Step) + 1;
                switch (action.Step)
                {
                    case ReachStep.LeaveBell:
                        // Retainer tools wait for this: none can open a retainer while the bell is being left.
                        await Tools.InventoryActionTools.Gate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            using (XivMcp.Jobs.CallStatus.Push("Leaving the summoning bell", XivMcp.Jobs.Activities.Work))
                                if (await RetainerUi.GoTo(RetainerTarget.Away, compat, caller, ct).ConfigureAwait(false)) done.Add("Left the summoning bell.");
                        }
                        finally { Tools.InventoryActionTools.Gate.Release(); }
                        break;
                    case ReachStep.Free:
                        var freed = await Recovery.Run(ct, caller: caller).ConfigureAwait(false);
                        done.AddRange(freed.Actions);
                        if (!freed.Recovered && !freed.Blocked)
                            throw new ToolException($"The character isn't free: {freed.Problem}") { Cause = FailureCause.Precondition };
                        break;
                    case ReachStep.GoToBell:
                        using (XivMcp.Jobs.CallStatus.Push("Going to the nearest summoning bell", XivMcp.Jobs.Activities.Ride))
                            done.AddRange(await Tools.NavigationTools.GoToSummoningBell(config, ct).ConfigureAwait(false));
                        break;
                    case ReachStep.Dismount:
                        using (XivMcp.Jobs.CallStatus.Push("Getting off the mount", XivMcp.Jobs.Activities.Ride))
                        {
                            await Game.Run(Dismount).ConfigureAwait(false);
                            // Flying, the mount lands first.
                            if (await GameWindows.WaitFor(() => !Mounted(), TimeSpan.FromSeconds(10), ct).ConfigureAwait(false)) done.Add("Got off the mount.");
                        }
                        break;
                }
            }
        }
        finally { status?.Dispose(); }
    }

    /// <summary>What holds the character now. Framework thread.</summary>
    private CharacterSituation Read()
    {
        // The idle camera's WatchingCutscene is no cutscene; it ends now, like on a key press.
        IdleCamera.Leave();
        var chest = RetainerUi.Ready("FreeCompanyChest");
        // The game's "at the bell" state is set at the company chest too: there it is a window to close, not a bell.
        var atBell = RetainerUi.AtBellAtAll && !chest;
        return new CharacterSituation(
            Loading: !Svc.ClientState.IsLoggedIn || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51],
            InCombat: Svc.Condition[ConditionFlag.InCombat],
            Cutscene: Svc.Condition[ConditionFlag.WatchingCutscene] || Svc.Condition[ConditionFlag.WatchingCutscene78] ||
                      Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent],
            AtBell: atBell,
            Held: !atBell && Recovery.Occupied,
            HeldBy: Recovery.HeldBy,
            SystemMenu: RetainerUi.Ready("SystemMenu"),
            BellInReach: RetainerUi.BellWithinReach(),
            CanTravel: config.AllowGameNavigation,
            Mounted: Mounted());
    }

    private static bool Mounted() => Svc.Condition[ConditionFlag.Mounted] || Svc.Condition[ConditionFlag.RidingPillion];

    /// <summary>The game's Dismount (general action 23), as its hotbar button. Framework thread.</summary>
    private static unsafe bool Dismount() =>
        FFXIVClientStructs.FFXIV.Client.Game.ActionManager.Instance()->UseAction(FFXIVClientStructs.FFXIV.Client.Game.ActionType.GeneralAction, DismountAction);

    private const uint DismountAction = 23;
}
