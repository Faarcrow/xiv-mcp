using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Dalamud.Game.Chat;
using XivMcp.Crafting;
using XivMcp.Jobs;

namespace XivMcp.Util;

/// <summary>
/// Artisan's lines in chat while it lives (<see cref="CraftStopCause.ArtisanLine"/>): why it skips a recipe, which it says nowhere
/// else. Each also shows as a warning on the status of the call that opened it.
/// </summary>
internal sealed class ArtisanChat : IDisposable
{
    private readonly ConcurrentQueue<string> lines = new();

    // Chat arrives on the framework thread, outside the call: its status is taken now.
    private readonly StatusSink? status = CallStatus.Current;

    public ArtisanChat() => Svc.Chat.ChatMessage += OnChat;

    public IReadOnlyList<string> Lines => [.. lines];

    private void OnChat(IChatMessage m)
    {
        // Artisan prints without a sender; a player typing "[Artisan] …" has one.
        if (m.Sender.TextValue.Trim().Length > 0 || CraftStopCause.ArtisanLine(m.Message.TextValue) is not { } line) return;
        // The latest lines matter most (the stop's reason comes last).
        lines.Enqueue(line);
        while (lines.Count > 20) lines.TryDequeue(out _);
        // A job step's warning writes its log and saves the jobs: not on the game's thread.
        if (status is { } s) _ = System.Threading.Tasks.Task.Run(() => s.Warn($"Artisan: {line}"));
    }

    public void Dispose() => Svc.Chat.ChatMessage -= OnChat;
}
