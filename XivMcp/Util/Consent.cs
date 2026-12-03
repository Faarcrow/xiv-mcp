using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Mcp;
using XivMcp.Permissions;

namespace XivMcp.Util;

/// <summary>
/// Asks the player in game before something happens that the assistant (or a third-party plugin) should not decide alone: a purchase
/// paid with tomestones, a recalled venture, a plugin tool that wants to spend gil. The request shows in a popup window; the call waits
/// until the player answers. Only the player's click can approve — there is no tool argument for it.
/// </summary>
internal static class Consent
{
    public sealed class Request(string title, IReadOnlyList<string> details)
    {
        public Guid Id { get; } = Guid.NewGuid();

        /// <summary>When it was asked: the approve buttons only work after a moment, so a click meant for the game can't approve it.</summary>
        public DateTime AskedUtc { get; } = DateTime.UtcNow;
        public string Title { get; } = title;
        public IReadOnlyList<string> Details { get; } = details;
        public DateTime Asked { get; } = DateTime.UtcNow;
        public DateTime Deadline { get; init; }

        /// <summary>Who asks: "your AI assistant (client)", or a plugin by name.</summary>
        public string Source { get; init; } = "your AI assistant";

        /// <summary>Shown highlighted, e.g. "Can't be undone."</summary>
        public string? Warning { get; init; }

        public RiskLevel Risk { get; init; } = RiskLevel.Medium;

        /// <summary>Offer "Approve for this session" (never for critical capabilities).</summary>
        public bool OfferSession { get; init; }

        /// <summary>Offer "Always allow" (sets the capabilities to Allow for that plugin; critical ones excluded).</summary>
        public bool OfferAlways { get; init; }

        /// <summary>Questions the player answers before approving, one option each (how to pay for each item); empty for a plain yes or no.</summary>
        public IReadOnlyList<Choice> Choices { get; init; } = [];

        /// <summary>The option picked per question, -1 while none is.</summary>
        public int[] Chosen { get; set; } = [];

        /// <summary>Every question has an answer (or there are none).</summary>
        public bool AllChosen => Choices.Count == 0 || (Chosen.Length == Choices.Count && Chosen.All(c => c >= 0));

        internal TaskCompletionSource<ApprovalDecision> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>One question of a request: its label and the options to pick one from.</summary>
    public sealed record Choice(string Label, IReadOnlyList<string> Options);

    private static readonly List<Request> Pending = [];
    private static readonly Lock Sync = new();

    /// <summary>Raised when a new request arrives (the window opens itself).</summary>
    public static event Action? Asked;

    public static IReadOnlyList<Request> Open
    {
        get { lock (Sync) return Pending.ToList(); }
    }

    /// <summary>Shows the request and waits for the answer; no answer within <paramref name="timeout"/> counts as declined.</summary>
    public static async Task<ApprovalDecision> Ask(Request request, TimeSpan timeout, CancellationToken ct)
    {
        lock (Sync) Pending.Add(request);
        Svc.Log.Information($"[MCP] Asking the player ({request.Source}): {request.Title}");
        Asked?.Invoke();
        Taskbar.Flash(); // the player may be in another window while the game waits for them
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try { return await request.Answer.Task.WaitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ApprovalDecision.Denied; }
        }
        finally
        {
            lock (Sync) Pending.Remove(request);
        }
    }

    /// <summary>Shows the request in game and waits for the answer. Throws if the player declines or does not answer in time.</summary>
    /// <param name="source">Who asks (a plugin's name, Caller.Name); the assistant by default.</param>
    public static async Task Require(string title, IReadOnlyList<string> details, TimeSpan timeout, CancellationToken ct, string? source = null)
    {
        var request = new Request(title, details) { Deadline = DateTime.UtcNow + timeout, Source = source ?? "your AI assistant" };
        var answer = await Ask(request, timeout, ct).ConfigureAwait(false);
        if (answer != ApprovalDecision.Denied) return;
        throw new ToolException(DateTime.UtcNow >= request.Deadline
            ? $"No answer in game within {timeout.TotalSeconds:0} s; nothing was done. Ask the player to watch for the XIV MCP approval window."
            : "The player declined in game; nothing was done.");
    }

    /// <summary>
    /// Shows the request with <paramref name="choices"/> in game; the player answers each and approves. Returns the option picked per
    /// question (none for a request without questions). Throws if the player declines or does not answer in time.
    /// </summary>
    public static async Task<int[]> Choose(string title, IReadOnlyList<string> details, IReadOnlyList<Choice> choices, TimeSpan timeout, CancellationToken ct,
                                           string? source = null)
    {
        var request = new Request(title, details)
        {
            Deadline = DateTime.UtcNow + timeout, Choices = choices, Chosen = choices.Select(_ => -1).ToArray(), Source = source ?? "your AI assistant",
        };
        var answer = await Ask(request, timeout, ct).ConfigureAwait(false);
        if (answer != ApprovalDecision.Denied && request.AllChosen)
        {
            for (var i = 0; i < choices.Count; i++) Svc.Log.Information($"[MCP] Player picked for {choices[i].Label}: {choices[i].Options[request.Chosen[i]]}");
            return request.Chosen;
        }
        throw new ToolException(DateTime.UtcNow >= request.Deadline
            ? $"No answer in game within {timeout.TotalSeconds:0} s; nothing was done. Ask the player to watch for the XIV MCP approval window."
            : "The player declined in game; nothing was done.");
    }

    /// <summary>The permission gate, whose session approvals and audit log the questions during a call share (set at startup).</summary>
    public static ToolGate? Gate { get; set; }

    /// <summary>
    /// Asks during a call of XIV MCP's own <paramref name="tool"/> (see <see cref="ToolGate.AskDuringCallAsync"/>): the assistant is
    /// offered "Approve for this session", which then covers the same <paramref name="scopes"/> until XIV MCP reloads; plugins are
    /// asked every time. <paramref name="request"/> builds the question, told whether to offer the session. True when approved.
    /// </summary>
    public static async Task<bool> AskDuringCall(string tool, IReadOnlyList<string> scopes, Caller? caller, Func<bool, Request> request, TimeSpan timeout, CancellationToken ct)
    {
        Task<ApprovalDecision> Show(bool offerSession) => Ask(request(offerSession), timeout, ct);
        if (Gate is not { } gate) return await Show(false).ConfigureAwait(false) != ApprovalDecision.Denied;
        return await gate.AskDuringCallAsync(tool, scopes, request(false).Title, caller, Show).ConfigureAwait(false);
    }

    public static void Answer(Request request, ApprovalDecision decision)
    {
        Svc.Log.Information($"[MCP] Player answered {decision}: {request.Title}");
        request.Answer.TrySetResult(decision);
    }

    public static void Answer(Request request, bool approved) => Answer(request, approved ? ApprovalDecision.ApprovedOnce : ApprovalDecision.Denied);

    public static void DeclineAll()
    {
        foreach (var r in Open) r.Answer.TrySetResult(ApprovalDecision.Denied);
    }
}
