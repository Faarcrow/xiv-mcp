using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using XivMcp.Jobs;
using XivMcp.Mascot;
using XivMcp.Ui;
using XivMcp.Util;
using JobState = XivMcp.Util.JobManager.JobState;

namespace XivMcp.Windows;

/// <summary>
/// Lumi's sheet as textures, one per size: Dalamud draws textures with linear filtering, which would blur her pixels drawn bigger, so the
/// sheet is made k times bigger pixel by pixel first and drawn at its own size. Made in the background when first asked for at a size
/// (reading the sheet and enlarging it took 100 ms or more on the draw thread, a hitch at the first tool call); gone with the plugin.
/// When the sheet can't be read she isn't drawn and the overlay shows as it would without her.
/// </summary>
internal static class LumiArt
{
    /// <summary>The largest size made: the sheet at 4× is 2304 × 3528 pixels (32 MB of video memory).</summary>
    public const int MaxScale = 4;

    private static readonly Lock gate = new();
    private static readonly Dictionary<int, Task<IDalamudTextureWrap>> textures = [];
    private static bool failed;

    public static bool Available => !failed;

    /// <summary>Her size for a setting of <paramref name="size"/> (1 to 3) at the current UI scale: a whole number of screen pixels per pixel.</summary>
    public static int Scale(int size) => Math.Clamp((int)MathF.Round(size * Ui.Scale), 1, MaxScale);

    /// <summary>Her sheet <paramref name="k"/> times bigger; null while it is still being made (asking starts it) or when it can't be.</summary>
    public static IDalamudTextureWrap? Texture(int k)
    {
        lock (gate)
        {
            if (failed) return null;
            if (!textures.TryGetValue(k, out var making))
                textures[k] = making = Task.Run(() =>
                {
                    var image = MascotSheet.Lumi.Image.Enlarge(k);
                    return Svc.Textures.CreateFromRawAsync(RawImageSpecification.Rgba32(image.Width, image.Height), image.Rgba, $"XivMcp Lumi x{k}");
                });
            if (!making.IsCompleted) return null;
            if (making.IsCompletedSuccessfully) return making.Result;
            failed = true;
            Svc.Log.Warning(making.Exception?.GetBaseException(), "[MCP] Lumi's sheet could not be read; the overlay shows without her.");
            return null;
        }
    }

    public static void Dispose()
    {
        lock (gate)
        {
            // One still being made is let go of when it is done.
            foreach (var making in textures.Values)
                making.ContinueWith(t => t.Result.Dispose(), CancellationToken.None,
                                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            textures.Clear();
        }
    }
}

/// <summary>
/// Lumi in one place (the overlay, the Jobs tab): she plays a pose (<see cref="MascotPose"/>) from when it began, standing on the ground,
/// with its bubble beside her head. On the overlay she is framed by her stage (<see cref="StageSize"/>) and may draw outside the window
/// (her head above a short card, her bubble); in the Jobs tab she takes <see cref="Size"/>, with room above her cell for the bubble.
/// </summary>
internal sealed class LumiView
{
    /// <summary>Room above her cell for a bubble, in her pixels (the Jobs tab, where nothing may draw outside its box).</summary>
    public const int Headroom = 12;

    /// <summary>Where a bubble's left edge sits in her cell: above her head on the right.</summary>
    private const int BubbleX = 50;

    private readonly MascotClock clock = new();

    private static SheetBounds Stage => MascotSheet.Lumi.Stage;

    public static Vector2 Size(int k) => new(MascotSheet.Cell * k, (MascotSheet.Cell + Headroom) * k);

    /// <summary>The part of her cell any animation draws on, in screen pixels.</summary>
    public static Vector2 StageSize(int k) => new(Stage.Width * k, Stage.Height * k);

    /// <summary>Her cell's top-left for a <see cref="Size"/> area at <paramref name="at"/>.</summary>
    public static Vector2 CellAt(Vector2 at, int k) => Snap(at) + new Vector2(0, Headroom * k);

    /// <summary>Her cell's top-left for her stage's top-left at <paramref name="at"/>.</summary>
    public static Vector2 CellForStage(Vector2 at, int k) => Snap(at) - new Vector2(Stage.Left, Stage.Top) * k;

    /// <summary>Her cell's top-left with her stage's left edge at <paramref name="left"/> and her feet on the line <paramref name="floor"/>.</summary>
    public static Vector2 CellOnFloor(float left, float floor, int k) => Snap(new Vector2(left, floor)) - new Vector2(Stage.Left, Stage.Bottom + 1) * k;

    /// <summary>Draws the pose in a <see cref="Size"/> area at <paramref name="at"/> (screen pixels); false when she can't be drawn.</summary>
    public bool Draw(ImDrawListPtr drawList, Vector2 at, int k, MascotPose pose, bool still) => DrawCell(drawList, CellAt(at, k), k, pose, still, false);

    /// <summary>
    /// Draws the pose with her cell's top-left at <paramref name="cell"/>. <paramref name="free"/>: she may draw outside the window (that
    /// part shows, but takes no clicks).
    /// </summary>
    public bool DrawCell(ImDrawListPtr drawList, Vector2 cell, int k, MascotPose pose, bool still, bool free)
    {
        if (LumiArt.Texture(k) is not { } texture) return false;
        var sheet = MascotSheet.Lumi;
        var elapsed = clock.Elapsed(pose, DateTime.UtcNow);
        var body = sheet[sheet.Resolve(pose.Body)];
        cell = Snap(cell);
        if (free)
        {
            var screen = ImGui.GetMainViewport();
            drawList.PushClipRect(screen.Pos, screen.Pos + screen.Size, false);
        }
        Blit(drawList, texture, sheet, sheet.FrameAt(body.Name, elapsed, still), cell + new Vector2(0, body.Drop * k), k);
        if (pose.Bubble is { } bubble && sheet.Has(bubble))
        {
            // Its bottom a few pixels below the top of what she draws (her antennae, or her head when she sits), on the right.
            var frame = sheet.FrameAt(bubble, elapsed, still);
            Blit(drawList, texture, sheet, frame, cell + new Vector2(BubbleX, body.Top + 6 - frame.Height) * k, k);
        }
        if (free) drawList.PopClipRect();
        return true;
    }

    private static Vector2 Snap(Vector2 v) => new(MathF.Round(v.X), MathF.Round(v.Y));

    private static void Blit(ImDrawListPtr drawList, IDalamudTextureWrap texture, MascotSheet sheet, SheetFrame f, Vector2 at, int k)
    {
        var size = new Vector2(sheet.Image.Width, sheet.Image.Height);
        // Opaque white: the style's alpha doesn't touch her (the overlay's unseen layout frame draws only her).
        drawList.AddImage(texture.Handle, at, at + new Vector2(f.Width, f.Height) * k,
                          new Vector2(f.X, f.Y) / size, new Vector2(f.X + f.Width, f.Y + f.Height) / size, 0xFFFFFFFF);
    }
}

/// <summary>Jobs and calls as Lumi sees them (<see cref="MascotItem"/>).</summary>
internal static class LumiItems
{
    /// <summary>
    /// A job: a running one acts out its current step (its status's activity, else its tool's), with a warning if its status has one.
    /// </summary>
    public static MascotItem Of(JobManager.Job job, StatusSnapshot? status, Func<string, string?> toolActivity) => job.State switch
    {
        JobState.Running => new(MascotState.Acting,
                                job.Current is { } step ? ToolActivities.Now(step.Tool, toolActivity(step.Tool), status?.Line) : Activities.Work,
                                status?.Warning is not null),
        JobState.Queued => new(MascotState.Queued),
        JobState.Pending => new(MascotState.Pending),
        JobState.Paused => new(MascotState.Paused),
        JobState.Completed => new(MascotState.Done, Ended: job.UpdatedUtc),
        _ => new(MascotState.Stopped, Ended: job.UpdatedUtc),
    };

    public static MascotItem Of(CallActivity call, Func<string, string?> toolActivity) => call.Running
        ? new(MascotState.Acting, ToolActivities.Now(call.Tool, toolActivity(call.Tool), call.Status?.Snapshot.Line), call.Status?.Snapshot.Warning is not null)
        : new(call.Failed ? MascotState.Stopped : MascotState.Done, Ended: call.Finished);
}
