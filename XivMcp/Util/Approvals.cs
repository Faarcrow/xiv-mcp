using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using XivMcp.Mcp;
using XivMcp.Shops;

namespace XivMcp.Util;

/// <summary>
/// Standing approvals: the player approves once in game that up to an amount of one currency may be spent (optionally only on given
/// items, until a time), e.g. for a farming job, instead of approving every purchase. Purchases draw down the remaining amount by what
/// they actually cost. Kept in pluginConfigs/XivMcp/approvals.json; the player can revoke them in /xivmcp → Jobs.
/// </summary>
internal static class Approvals
{
    public sealed class Approval
    {
        public string Id { get; set; } = "";
        public string Purpose { get; set; } = "";
        public uint CurrencyId { get; set; }
        public long MaxAmount { get; set; }
        public long Spent { get; set; }
        public List<uint> Items { get; set; } = [];

        /// <summary>The approval may be spent on the item (no item list, or the item is on it).</summary>
        public bool Covers(uint itemId) => Items.Count == 0 || Items.Contains(itemId);

        public DateTime ExpiresUtc { get; set; }
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public bool Revoked { get; set; }

        /// <summary>Who may use it: "assistant" or "plugin:&lt;id&gt;" (see Caller.ApprovalOwner). Older approvals (null) are the assistant's.</summary>
        public string? Owner { get; set; }

        /// <summary>The player's answer; a request starts out waiting (older approvals have none and count as approved).</summary>
        public ApprovalAnswer Answer { get; set; }

        /// <summary>The game process whose window asks it (<see cref="GameProcess.Session"/>): only that one, or none, can still answer it.</summary>
        public string? Process { get; set; }

        /// <summary>
        /// The job it was approved for in that job's start window (S81), or null for a standing approval. It ends with the job, and the
        /// job's steps spend within it without asking again, also when the player set the buying tools to Ask: the purchases were in
        /// the window they approved.
        /// </summary>
        public string? JobId { get; set; }

        // Worked out from the rest (Status from the clock), so not stored: a stored copy would differ from the file's by itself.
        [System.Text.Json.Serialization.JsonIgnore] public long Remaining => Math.Max(0, MaxAmount - Spent);
        [System.Text.Json.Serialization.JsonIgnore] public ApprovalStatus Status => ApprovalState.Of(Answer, Revoked, ExpiresUtc, Remaining, DateTime.UtcNow);
        [System.Text.Json.Serialization.JsonIgnore] public bool Active => Status == ApprovalStatus.Active;
    }

    /// <summary>
    /// How long the player's window asks a request (request_spending_approval; the call that asks returns long before) before it closes
    /// unanswered. Upstream's builds use the same, so a request older than this (and a little) can't be answered by any client any more.
    /// </summary>
    public static readonly TimeSpan QuestionTimeout = TimeSpan.FromMinutes(5);

    private static readonly Lock Sync = new();
    private static List<Approval>? approvals;
    private static readonly SharedJsonList<Approval> Stored = new("approvals.json", nameof(Approval.Id));

    /// <summary>The approvals, read again when another game client on this PC changed the file (a revoke there counts here at once).</summary>
    private static List<Approval> Load()
    {
        try
        {
            if (approvals is null) approvals = Stored.Load();
            else if (Stored.Refresh(approvals) is { } fresh) approvals = fresh;
        }
        catch { approvals ??= []; }
        return approvals;
    }

    private static void Save()
    {
        try
        {
            // Keep a week of history.
            approvals!.RemoveAll(a => !a.Active && DateTime.UtcNow - a.ExpiresUtc > TimeSpan.FromDays(7) && DateTime.UtcNow - a.CreatedUtc > TimeSpan.FromDays(7));
            approvals = Stored.Save(approvals); // with what other game clients on this PC changed
        }
        catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not save approvals: {ex.Message}"); }
    }

    public static List<Approval> All()
    {
        lock (Sync) return Load().OrderByDescending(a => a.CreatedUtc).Select(Clone).ToList();
    }

    /// <summary>Adds an approval request, waiting for the player's answer (<see cref="SetAnswer"/>).</summary>
    /// <param name="jobId">The job whose start window asks it (<see cref="Approval.JobId"/>).</param>
    public static Approval Add(string purpose, uint currency, long max, List<uint> items, TimeSpan validFor, string owner = "assistant", string? jobId = null)
    {
        var a = new Approval
        {
            Id = Convert.ToHexString(Guid.NewGuid().ToByteArray())[..8].ToLowerInvariant(), Purpose = purpose, CurrencyId = currency, MaxAmount = max,
            Items = items, ExpiresUtc = DateTime.UtcNow + validFor, Owner = owner, Answer = ApprovalAnswer.Waiting, JobId = jobId, Process = GameProcess.Session,
        };
        lock (Sync) { Load().Add(a); Save(); }
        return Clone(a);
    }

    /// <summary>Records the player's answer. An approval's time starts when it is approved, not when it was asked.</summary>
    public static Approval? SetAnswer(string id, ApprovalAnswer answer, TimeSpan validFor)
    {
        lock (Sync)
        {
            if (Load().FirstOrDefault(x => x.Id == id) is not { Answer: ApprovalAnswer.Waiting } a) return null;
            a.Answer = answer;
            if (answer == ApprovalAnswer.Approved) a.ExpiresUtc = DateTime.UtcNow + validFor;
            Save();
            return Clone(a);
        }
    }

    public static Approval? Find(string id)
    {
        lock (Sync) return Load().FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } a ? Clone(a) : null;
    }

    /// <summary>
    /// Requests still waiting when the plugin stops can't be answered any more (their popup is gone): this game's, those of a game
    /// client that isn't running any more, and any whose question has run out of time. Another running client's stay waiting for its
    /// player, and so do requests that name no game process (made by an older build, such as the release in a second client) while
    /// their question may still be up: whose they are can't be told, and their own client closes them.
    /// </summary>
    public static void AbandonWaiting()
    {
        lock (Sync)
        {
            var timedOut = DateTime.UtcNow - QuestionTimeout - TimeSpan.FromMinutes(1); // a minute for the window to open after the request
            var waiting = Load().Where(a => a.Answer == ApprovalAnswer.Waiting &&
                                            (a.CreatedUtc < timedOut || a.Process == GameProcess.Session ||
                                             a.Process is not null && !GameProcess.Running(a.Process))).ToList();
            foreach (var a in waiting) a.Answer = ApprovalAnswer.Unanswered;
            if (waiting.Count > 0) Save();
        }
    }

    /// <summary>The active approval with that id, if it covers the item. Throws with a reason otherwise.</summary>
    /// <param name="owner">Who wants to use it (Caller.ApprovalOwner): an approval only works for whoever it was made for.</param>
    /// <param name="anyItem">Only check that the approval can be used at all; which items it covers is checked per item (<see cref="Approval.Covers"/>).</param>
    public static Approval Get(string id, uint itemId, string owner = "assistant", bool anyItem = false)
    {
        lock (Sync)
        {
            var a = Load().FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? throw new ToolException($"No approval '{id}'.");
            if (!(a.Owner ?? "assistant").Equals(owner, StringComparison.OrdinalIgnoreCase)) throw new ToolException($"Approval {a.Id} was given to someone else.");
            if (a.Revoked) throw new ToolException($"Approval {a.Id} was revoked in game.");
            if (a.Answer == ApprovalAnswer.Waiting) throw new ToolException($"Approval {a.Id} is still waiting for the player's answer in game; check list_approvals.");
            if (a.Answer == ApprovalAnswer.Declined) throw new ToolException($"The player declined approval {a.Id}.");
            if (a.Answer == ApprovalAnswer.Unanswered) throw new ToolException($"Approval {a.Id} was not answered in time; ask again.");
            if (DateTime.UtcNow >= a.ExpiresUtc) throw new ToolException($"Approval {a.Id} has expired.");
            if (a.Remaining <= 0) throw new ToolException($"Approval {a.Id} is used up ({a.Spent:N0}/{a.MaxAmount:N0} {Items.Name(a.CurrencyId)}).");
            if (!anyItem && !a.Covers(itemId)) throw new ToolException($"Approval {a.Id} doesn't cover {XivMcp.Util.Items.Name(itemId)}.");
            return Clone(a);
        }
    }

    /// <summary>Records what a purchase actually cost under an approval.</summary>
    public static void Spend(string id, long amount)
    {
        lock (Sync)
        {
            var a = Load().FirstOrDefault(x => x.Id == id);
            if (a is null) return;
            a.Spent += Math.Max(0, amount);
            Save();
        }
    }

    public static void Revoke(string id)
    {
        lock (Sync)
        {
            if (Load().FirstOrDefault(x => x.Id == id) is { } a) { a.Revoked = true; Save(); }
        }
    }

    /// <summary>A job ended: the approvals of its start window end with it.</summary>
    public static void EndJob(string jobId)
    {
        lock (Sync)
        {
            var ended = Load().Where(a => a.JobId == jobId && !a.Revoked).ToList();
            foreach (var a in ended) a.Revoked = true;
            if (ended.Count > 0) Save();
        }
    }

    /// <summary>
    /// Whether this approval stands in for the in-game question of a tool set to Ask: one approved in the start window of the job whose
    /// step is calling, and not of another job; or in the window of the tool that makes this call inside its own (<see cref="ToolArgs.ApprovedIn"/>).
    /// </summary>
    public static bool AnswersAsk(Approval? approval, ToolArgs args) =>
        approval is not null && (args.ApprovedIn == approval.Id || args.InJob && approval.JobId is { } job && JobManager.Instance?.RunningJobId == job);

    private static Approval Clone(Approval a) => new()
    {
        Id = a.Id, Purpose = a.Purpose, CurrencyId = a.CurrencyId, MaxAmount = a.MaxAmount, Spent = a.Spent, Items = [.. a.Items],
        ExpiresUtc = a.ExpiresUtc, CreatedUtc = a.CreatedUtc, Revoked = a.Revoked, Owner = a.Owner, Answer = a.Answer, JobId = a.JobId, Process = a.Process,
    };

    public static object Describe(Approval a) => new
    {
        id = a.Id,
        purpose = a.Purpose,
        currency = Items.Name(a.CurrencyId),
        max = a.MaxAmount,
        spent = a.Spent,
        remaining = a.Remaining,
        items = a.Items.Count == 0 ? null : a.Items.Select(Items.Name).ToList(),
        expires = a.ExpiresUtc,
        job = a.JobId,
        state = ApprovalState.Name(a.Status),
    };
}
