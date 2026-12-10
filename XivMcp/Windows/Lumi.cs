using System;
using System.Collections.Generic;
using System.Numerics;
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
/// sheet is made k times bigger pixel by pixel first and drawn at its own size. Made when first drawn at a size; gone with the plugin.
/// When the sheet can't be read she isn't drawn and the overlay shows as it would without her.
/// </summary>
internal static class LumiArt
{
    /// <summary>The largest size made: the sheet at 4× is 2304 × 3528 pixels (32 MB of video memory).</summary>
    public const int MaxScale = 4;

    private static readonly Dictionary<int, IDalamudTextureWrap> textures = [];
    private static bool failed;

    public static bool Available => !failed;

    /// <summary>Her size for a setting of <paramref name="size"/> (1 to 3) at the current UI scale: a whole number of screen pixels per pixel.</summary>
    public static int Scale(int size) => Math.Clamp((int)MathF.Round(size * Ui.Scale), 1, MaxScale);

    public static IDalamudTextureWrap? Texture(int k)
    {
        if (failed) return null;
        if (textures.TryGetValue(k, out var texture)) return texture;
        try
        {
            var image = MascotSheet.Lumi.Image.Enlarge(k);
            texture = Svc.Textures.CreateFromRaw(RawImageSpecification.Rgba32(image.Width, image.Height), image.Rgba, $"XivMcp Lumi x{k}");
            textures[k] = texture;
            return texture;
        }
        catch (Exception ex)
        {
            failed = true;
            Svc.Log.Warning(ex, "[MCP] Lumi's sheet could not be read; the overlay shows without her.");
            return null;
        }
    }

    public static void Dispose()
    {
        foreach (var texture in textures.Values) texture.Dispose();
        textures.Clear();
    }
}

/// <summary>
/// Lumi in one place (the overlay, the Jobs tab): she plays a pose (<see cref="MascotPose"/>) from when it began, with its bubble above her
/// head. She takes <see cref="Size"/>: her 72 × 72 cell with room above for a bubble.
/// </summary>
internal sealed class LumiView
{
    /// <summary>Room above her cell for a bubble, in her pixels.</summary>
    public const int Headroom = 12;

    /// <summary>Where a bubble's left edge sits in her cell: above her head on the right.</summary>
    private const int BubbleX = 50;

    private readonly MascotClock clock = new();

    public static Vector2 Size(int k) => new(MascotSheet.Cell * k, (MascotSheet.Cell + Headroom) * k);

    /// <summary>Where her cell's top-left is drawn, for an area whose top-left is <paramref name="at"/>.</summary>
    public static Vector2 CellAt(Vector2 at, int k) => Snap(at) + new Vector2(0, Headroom * k);

    /// <summary>Draws the pose in the area at <paramref name="at"/> (screen pixels, <see cref="Size"/>); false when she can't be drawn.</summary>
    public bool Draw(ImDrawListPtr drawList, Vector2 at, int k, MascotPose pose, bool still)
    {
        if (LumiArt.Texture(k) is not { } texture) return false;
        var sheet = MascotSheet.Lumi;
        var elapsed = clock.Elapsed(pose, DateTime.UtcNow);
        var body = sheet.Resolve(pose.Body);
        var cell = CellAt(at, k);
        Blit(drawList, texture, sheet, sheet.FrameAt(body, elapsed, still), cell, k);
        if (pose.Bubble is { } bubble && sheet.Has(bubble))
        {
            // Its bottom a few pixels below the top of what she draws (her antennae, or her head when she sits), on the right.
            var frame = sheet.FrameAt(bubble, elapsed, still);
            Blit(drawList, texture, sheet, frame, cell + new Vector2(BubbleX, sheet[body].Top + 6 - frame.Height) * k, k);
        }
        return true;
    }

    private static Vector2 Snap(Vector2 v) => new(MathF.Round(v.X), MathF.Round(v.Y));

    private static void Blit(ImDrawListPtr drawList, IDalamudTextureWrap texture, MascotSheet sheet, SheetFrame f, Vector2 at, int k)
    {
        var size = new Vector2(sheet.Image.Width, sheet.Image.Height);
        drawList.AddImage(texture.Handle, at, at + new Vector2(f.Width, f.Height) * k,
                          new Vector2(f.X, f.Y) / size, new Vector2(f.X + f.Width, f.Y + f.Height) / size);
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
