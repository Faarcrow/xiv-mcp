using System;
using Dalamud.Interface.ImGuiNotification;
using XivMcp.Jobs;

namespace XivMcp.Util;

/// <summary>
/// Asks the player to do something XIV MCP can't do without a plugin (walk to a flag, teleport, open a shop): a chat line, a
/// notification and the flashing taskbar button, so they notice it even in another window. The asking tool then waits for them.
/// </summary>
internal static class PlayerGuide
{
    private static IActiveNotification? current;

    /// <summary>The call's status while it waits for the player (one asking tool at a time: tools that act take turns).</summary>
    private static StatusHandle? waiting;

    /// <summary>The running job step's wait on the player, while it asks (<see cref="JobManager.WaitOnPlayer"/>).</summary>
    private static JobManager.PlayerWait? onPlayer;

    /// <summary>
    /// Asks the player. <paramref name="status"/>: the asking call's status until <see cref="Done"/> ("Waiting for you to walk to …");
    /// none for a question the call doesn't wait on.
    /// </summary>
    public static void Ask(string text, string? status = null)
    {
        waiting?.Dispose();
        waiting = status is null ? null : CallStatus.Push(status, Activities.Wait);
        onPlayer?.End();
        onPlayer = status is null ? null : JobManager.Instance?.WaitOnPlayer("player", text);
        Notify(text);
    }

    private static void Notify(string text) => Svc.Framework.RunOnFrameworkThread(() =>
    {
        Svc.Chat.Print($"[XIV MCP] {text}");
        current?.DismissNow();
        current = Svc.Notifications.AddNotification(new Notification
        {
            Title = "XIV MCP needs you",
            Content = text,
            MinimizedText = "XIV MCP needs you",
            Type = NotificationType.Info,
            InitialDuration = TimeSpan.FromSeconds(20),
            UserDismissable = true,
        });
        Taskbar.Flash();
    });

    /// <summary>Removes the notification once the player has done it (or the tool stopped waiting).</summary>
    public static void Done()
    {
        waiting?.Dispose();
        waiting = null;
        onPlayer?.End();
        onPlayer = null;
        Svc.Framework.RunOnFrameworkThread(() =>
        {
            current?.DismissNow();
            current = null;
        });
    }
}
