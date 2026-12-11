using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Dalamud.Game.Chat;
using XivMcp.Crafting;
using XivMcp.Jobs;
using XivMcp.Ui;

namespace XivMcp.Util;

/// <summary>
/// While it lives, Artisan's lines in chat (<see cref="CraftStopCause.ArtisanLine"/>: why it skips a recipe, which it says nowhere
/// else) and the game's own red error text ("Unable to display. You have not unlocked this recipe."), the last few of each. Each also
/// shows as a warning on the status of the call that opened it.
/// </summary>
internal sealed class ArtisanChat : IDisposable
{
    private const int Kept = 20;
    private readonly ConcurrentQueue<string> lines = new();
    private readonly ConcurrentQueue<string> game = new();

    // Chat arrives on the framework thread, outside the call: its status is taken now.
    private readonly StatusSink? status = CallStatus.Current;

    public ArtisanChat()
    {
        Svc.Chat.ChatMessage += OnChat;
        Svc.Chat.LogMessage += OnLog;
    }

    /// <summary>
    /// How often Artisan paused its list by itself ("paused due to too many errors in succession": the game refused its commands, a
    /// job change at the bell on 2026-12-11), as opposed to the player pausing it.
    /// </summary>
    public int SelfPauses => selfPauses;

    private int selfPauses;

    /// <summary>The game refusing the same way again and again (<see cref="RepeatedRefusal"/>); lock it to use it.</summary>
    public RepeatedRefusal Refusals { get; } = new();

    /// <summary>Artisan's lines, oldest first.</summary>
    public IReadOnlyList<string> Lines => [.. lines];

    /// <summary>The game's error text, oldest first.</summary>
    public IReadOnlyList<string> GameSaid => [.. game];

    private void OnChat(IChatMessage m)
    {
        if (((int)m.LogKind & 0x7F) == GameFeedback.ErrorMessage && GameFeedback.Clean(m.Message.TextValue) is { } error)
        {
            GameError(error);
            return;
        }
        // Artisan prints without a sender; a player typing "[Artisan] …" has one.
        if (m.Sender.TextValue.Trim().Length > 0 || CraftStopCause.ArtisanLine(m.Message.TextValue) is not { } line) return;
        if (line.Contains("paused due to too many errors", StringComparison.OrdinalIgnoreCase)) System.Threading.Interlocked.Increment(ref selfPauses);
        Keep(lines, line, $"Artisan: {line}");
    }

    private void OnLog(ILogMessage m)
    {
        if (m.GameData.ValueNullable is { } row && (int)row.LogKind.RowId == GameFeedback.ErrorMessage &&
            GameFeedback.Clean(row.Text.ExtractText()) is { } error)
            GameError(error);
    }

    private string? lastError;
    private DateTime lastErrorAt;

    /// <summary>
    /// One red error line: the game shows it in chat and as a log message, and both events come for the same line, so the second one
    /// (the same text within a moment) is not counted again (two refusals counted as four on 2026-12-11).
    /// </summary>
    private void GameError(string error)
    {
        var now = DateTime.UtcNow;
        lock (Refusals)
        {
            if (error == lastError && now - lastErrorAt < TimeSpan.FromMilliseconds(500)) return;
            (lastError, lastErrorAt) = (error, now);
            Refusals.Saw(error);
        }
        Keep(game, error, $"The game: {error}");
    }

    private void Keep(ConcurrentQueue<string> queue, string line, string warning)
    {
        // The latest lines matter most (the stop's reason comes last).
        queue.Enqueue(line);
        while (queue.Count > Kept) queue.TryDequeue(out _);
        // A job step's warning writes its log and saves the jobs: not on the game's thread.
        if (status is { } s) _ = System.Threading.Tasks.Task.Run(() => s.Warn(warning));
    }

    public void Dispose()
    {
        Svc.Chat.ChatMessage -= OnChat;
        Svc.Chat.LogMessage -= OnLog;
    }
}
