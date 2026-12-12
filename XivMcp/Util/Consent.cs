using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Permissions;

namespace XivMcp.Util;

/// <summary>
/// Asks the player in game before something happens that the assistant (or a third-party plugin) should not decide alone: a purchase
/// paid with tomestones, a recalled venture, a plugin tool that wants to spend gil. The question (an <see cref="ApprovalPrompt"/>)
/// shows in a popup window; the call waits until the player answers. Only the player's click can approve — there is no tool argument
/// for it.
/// </summary>
internal static class Consent
{
    /// <summary>A question waiting in the window.</summary>
    public sealed class Request(ApprovalPrompt prompt)
    {
        public Guid Id { get; } = Guid.NewGuid();

        /// <summary>When it was asked: the approve buttons only work after a moment, so a click meant for the game can't approve it.</summary>
        public DateTime AskedUtc { get; } = DateTime.UtcNow;

        public ApprovalPrompt Prompt { get; } = prompt;

        public DateTime Deadline { get; } = DateTime.UtcNow + prompt.Timeout;

        /// <summary>The option picked per choice, -1 while none is.</summary>
        public int[] Chosen { get; } = prompt.Choices.Select(c => c.Default ?? -1).ToArray();

        /// <summary>Every choice has an answer (or there are none).</summary>
        public bool AllChosen => Chosen.All(c => c >= 0);

        /// <summary>The picks as they were when the player answered (the window may still draw a frame after that).</summary>
        internal int[]? Picked { get; set; }

        /// <summary>How a "no" came: the decline button, the window closed, XIV MCP stopping.</summary>
        internal PromptEnd Refused { get; set; } = PromptEnd.Declined;

        internal TaskCompletionSource<ApprovalDecision> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly List<Request> Pending = [];
    private static readonly Lock Sync = new();

    /// <summary>Raised when a new request arrives (the window opens itself).</summary>
    public static event Action? Asked;

    public static IReadOnlyList<Request> Open
    {
        get { lock (Sync) return Pending.ToList(); }
    }

    /// <summary>
    /// Shows the question and waits for the answer; no answer within its timeout counts as declined, and so does an approval with a
    /// choice left open. <see cref="PromptAnswer.OrThrow"/> turns a "no" into the standard error.
    /// </summary>
    public static async Task<PromptAnswer> Ask(ApprovalPrompt prompt, CancellationToken ct)
    {
        prompt.Check();
        var request = new Request(prompt);
        lock (Sync) Pending.Add(request);
        Svc.Log.Information($"[MCP] {(prompt.Preview ? "Showing the player a preview" : "Asking the player")} ({prompt.Asker}): {prompt.Title}");
        Asked?.Invoke();
        Taskbar.Flash(); // the player may be in another window while the game waits for them
        using var waiting = prompt.Preview ? null : XivMcp.Jobs.CallStatus.Push(WaitingText, XivMcp.Jobs.Activities.Wait);
        // A job step asking: the job says it waits for the player, and wait_for_job returns, so the assistant can tell them.
        var onPlayer = prompt.Preview ? null : JobManager.Instance?.WaitOnPlayer("approval", prompt.Title.Plain);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(prompt.Timeout);
            ApprovalDecision decision;
            PromptEnd how;
            try
            {
                decision = await request.Answer.Task.WaitAsync(cts.Token).ConfigureAwait(false);
                how = decision == ApprovalDecision.Denied ? request.Refused : PromptEnd.Approved;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                decision = ApprovalDecision.Denied;
                how = PromptEnd.TimedOut;
            }
            var picks = request.Picked ?? request.Chosen.ToArray();
            if (decision != ApprovalDecision.Denied && picks.Any(p => p < 0)) (decision, how) = (ApprovalDecision.Denied, PromptEnd.Declined);
            if (decision != ApprovalDecision.Denied)
                for (var i = 0; i < prompt.Choices.Count; i++)
                    Svc.Log.Information($"[MCP] Player picked for {prompt.Choices[i].Label}: {prompt.Choices[i].Options[picks[i]]}");
            else Svc.Log.Information($"[MCP] Not approved ({PromptEnds.Words(how, prompt.DeclineText)}): {prompt.Title}");
            onPlayer?.End(PromptEnds.Words(how, prompt.DeclineText));
            return new PromptAnswer(decision, picks, how, prompt);
        }
        finally
        {
            onPlayer?.End();
            lock (Sync) Pending.Remove(request);
        }
    }

    /// <summary>The status of a call while the player has its question: the overlay shows it on that call's row.</summary>
    public const string WaitingText = "Waiting for your approval";

    /// <summary>The permission gate, whose session approvals and audit log the questions during a call share (set at startup).</summary>
    public static ToolGate? Gate { get; set; }

    /// <summary>
    /// Asks during a call of XIV MCP's own <paramref name="tool"/> (see <see cref="ToolGate.AskDuringCallAsync"/>): the assistant is
    /// offered "Approve for this session", which then covers the same <paramref name="scopes"/> until XIV MCP reloads; plugins are
    /// asked every time. <paramref name="prompt"/> builds the question, told whether to offer the session. True when approved.
    /// </summary>
    public static async Task<bool> AskDuringCall(string tool, IReadOnlyList<string> scopes, Caller? caller, Func<bool, ApprovalPrompt> prompt, CancellationToken ct)
    {
        async Task<ApprovalDecision> Show(bool offerSession) => (await Ask(prompt(offerSession), ct).ConfigureAwait(false)).Decision;
        if (Gate is not { } gate) return await Show(false).ConfigureAwait(false) != ApprovalDecision.Denied;
        return await gate.AskDuringCallAsync(tool, scopes, prompt(false).Title.Plain, caller, Show).ConfigureAwait(false);
    }

    public static void Answer(Request request, ApprovalDecision decision)
    {
        Svc.Log.Information($"[MCP] Player answered {decision}: {request.Prompt.Title}");
        request.Picked ??= request.Chosen.ToArray();
        request.Answer.TrySetResult(decision);
    }

    /// <summary>
    /// Ends every open question with a "no": the player closed the window (<see cref="PromptEnd.Closed"/>), or XIV MCP is stopping
    /// (<see cref="PromptEnd.Stopped"/>).
    /// </summary>
    public static void DeclineAll(PromptEnd how)
    {
        foreach (var r in Open)
        {
            r.Refused = how;
            r.Answer.TrySetResult(ApprovalDecision.Denied);
        }
    }
}
