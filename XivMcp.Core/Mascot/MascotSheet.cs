using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using XivMcp.Jobs;
using XivMcp.Ui;

namespace XivMcp.Mascot;

/// <summary>One frame of the sheet: where it is in the image and how long it shows, in milliseconds.</summary>
public readonly record struct SheetFrame(int X, int Y, int Width, int Height, int Duration);

/// <summary>How an animation plays: over and over, once then holding its last frame, or forth and back.</summary>
public enum PlayMode { Loop, Once, PingPong }

/// <summary>
/// An animation of the sheet: its frames in the order they play (forth and back already spelled out), how it plays, and the highest row
/// any of its frames draws on (where a bubble goes).
/// </summary>
public sealed record SheetAnimation(string Name, IReadOnlyList<int> Order, PlayMode Mode, int Top);

/// <summary>
/// A mascot's sprite sheet: one image and the JSON Aseprite exports with it (array form: frames with their place and duration, frame tags
/// named after activities and poses, <c>direction</c> forward or pingpong, <c>repeat: "1"</c> for an animation played once). Lumi's
/// ships in Core (<see cref="Lumi"/>); the art and the script that builds it are in branding/mascot.
/// </summary>
public sealed class MascotSheet
{
    /// <summary>A body frame's size: her feet stand at (32, 71) in it.</summary>
    public const int Cell = 72;

    private static readonly Lazy<MascotSheet> lumi = new(() => Parse(Resource("mascot/lumi.png"), System.Text.Encoding.UTF8.GetString(Resource("mascot/lumi.json"))));
    private readonly Dictionary<string, SheetAnimation> animations;

    private MascotSheet(Pixels image, List<SheetFrame> frames, Dictionary<string, SheetAnimation> animations)
    {
        Image = image;
        Frames = frames;
        this.animations = animations;
    }

    /// <summary>Lumi's sheet, read once from the plugin.</summary>
    public static MascotSheet Lumi => lumi.Value;

    public Pixels Image { get; }
    public IReadOnlyList<SheetFrame> Frames { get; }
    public IReadOnlyCollection<SheetAnimation> Animations => animations.Values;

    public bool Has(string name) => animations.ContainsKey(name);

    public SheetAnimation this[string name] => animations[name];

    /// <summary>
    /// The animation that plays for an activity or a pose: its own, else its parent's ("gather.mine" → "gather" → "work"), else idle.
    /// </summary>
    public string Resolve(string? id)
    {
        for (var name = id; name is not null; name = Activities.Known(name) ? Activities.Parent(name) : null)
            if (animations.ContainsKey(name)) return name;
        return Poses.Idle;
    }

    /// <summary>
    /// The frame <paramref name="name"/> shows <paramref name="elapsed"/> after it began. <paramref name="still"/>: no motion, the frame
    /// it holds longest (the first of those): a once-only animation's ending pose, a loop's resting one.
    /// </summary>
    public SheetFrame FrameAt(string name, TimeSpan elapsed, bool still = false)
    {
        var a = animations[Resolve(name)];
        if (still) return Frames[a.Order.MaxBy(i => Frames[i].Duration)];
        var total = a.Order.Sum(i => (long)Frames[i].Duration);
        var t = Math.Max(0, (long)elapsed.TotalMilliseconds);
        if (total <= 0) return Frames[a.Order[0]];
        if (a.Mode == PlayMode.Once && t >= total) return Frames[a.Order[^1]];
        t %= total;
        foreach (var i in a.Order)
        {
            if (t < Frames[i].Duration) return Frames[i];
            t -= Frames[i].Duration;
        }
        return Frames[a.Order[^1]];
    }

    public static MascotSheet Parse(byte[] png, string json)
    {
        var image = Png.Decode(png);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.GetProperty("frames").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The sheet's JSON must be Aseprite's array form (Export Sprite Sheet → JSON Data → Array).");
        var frames = doc.RootElement.GetProperty("frames").EnumerateArray().Select(f =>
        {
            var r = f.GetProperty("frame");
            var frame = new SheetFrame(r.GetProperty("x").GetInt32(), r.GetProperty("y").GetInt32(), r.GetProperty("w").GetInt32(),
                                       r.GetProperty("h").GetInt32(), f.GetProperty("duration").GetInt32());
            if (frame.X < 0 || frame.Y < 0 || frame.Width <= 0 || frame.Height <= 0 || frame.X + frame.Width > image.Width || frame.Y + frame.Height > image.Height)
                throw new InvalidDataException($"Frame {f.GetProperty("filename").GetString()} lies outside the image.");
            return frame;
        }).ToList();

        var animations = new Dictionary<string, SheetAnimation>(StringComparer.Ordinal);
        foreach (var tag in doc.RootElement.GetProperty("meta").GetProperty("frameTags").EnumerateArray())
        {
            var name = tag.GetProperty("name").GetString() ?? throw new InvalidDataException("A frame tag has no name.");
            int from = tag.GetProperty("from").GetInt32(), to = tag.GetProperty("to").GetInt32();
            if (from < 0 || to < from || to >= frames.Count) throw new InvalidDataException($"Tag {name} names frames the sheet doesn't have.");
            var direction = tag.TryGetProperty("direction", out var d) ? d.GetString() : "forward";
            var once = tag.TryGetProperty("repeat", out var r) && r.GetString() == "1";
            var order = Enumerable.Range(from, to - from + 1).ToList();
            var mode = once ? PlayMode.Once : PlayMode.Loop;
            if (direction == "pingpong")
            {
                // Forth and back without playing either end twice: 0 1 2 3 2 1, then 0 again.
                order.AddRange(Enumerable.Range(from + 1, Math.Max(0, to - from - 1)).Reverse());
                mode = once ? PlayMode.Once : PlayMode.PingPong;
            }
            else if (direction != "forward") throw new NotSupportedException($"Tag {name} plays {direction}; only forward and pingpong are drawn.");
            animations[name] = new SheetAnimation(name, order, mode, order.Min(i => TopRow(image, frames[i])));
        }
        if (!animations.ContainsKey(Poses.Idle)) throw new InvalidDataException("The sheet has no idle animation.");
        return new MascotSheet(image, frames, animations);
    }

    /// <summary>The first row of the frame with a pixel that isn't transparent; the frame's height when it is empty.</summary>
    private static int TopRow(Pixels image, SheetFrame f)
    {
        for (var y = 0; y < f.Height; y++)
            for (var x = 0; x < f.Width; x++)
                if (image.Rgba[((f.Y + y) * image.Width + f.X + x) * 4 + 3] != 0) return y;
        return f.Height;
    }

    private static byte[] Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"Mascot resource {name} is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
