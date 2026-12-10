using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using XivMcp.Jobs;
using XivMcp.Mascot;
using XivMcp.Ui;
using Xunit;

namespace XivMcp.Tests;

public class PngTests
{
    /// <summary>A PNG of the pixels, every row with the given filter (0-4), as an encoder would write it.</summary>
    internal static byte[] Encode(int width, int height, byte[] pixels, int channels, int filter)
    {
        var stride = width * channels;
        var raw = new byte[(stride + 1) * height];
        for (var y = 0; y < height; y++)
        {
            raw[y * (stride + 1)] = (byte)filter;
            for (var i = 0; i < stride; i++)
            {
                int x = pixels[y * stride + i], a = i >= channels ? pixels[y * stride + i - channels] : 0;
                int b = y > 0 ? pixels[(y - 1) * stride + i] : 0, c = y > 0 && i >= channels ? pixels[(y - 1) * stride + i - channels] : 0;
                var predicted = filter switch
                {
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => 0,
                };
                raw[y * (stride + 1) + 1 + i] = (byte)(x - predicted);
            }
        }
        using var z = new MemoryStream();
        using (var deflate = new ZLibStream(z, CompressionLevel.Optimal, leaveOpen: true)) deflate.Write(raw);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = (byte)(channels == 4 ? 6 : 2);
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Chunk(png, "IHDR", header);
        // Two IDAT chunks: the data may be split anywhere.
        var data = z.ToArray();
        Chunk(png, "IDAT", data[..(data.Length / 2)]);
        Chunk(png, "IDAT", data[(data.Length / 2)..]);
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        s.Write(length);
        s.Write(Encoding.ASCII.GetBytes(type));
        s.Write(data);
        s.Write(new byte[4]); // the CRC isn't checked
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static byte[] Noise(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Every_filter_decodes_to_the_pixels_it_was_made_from(int filter)
    {
        var rgba = Noise(7 * 5 * 4, filter);
        var image = Png.Decode(Encode(7, 5, rgba, 4, filter));
        Assert.Equal((7, 5), (image.Width, image.Height));
        Assert.Equal(rgba, image.Rgba);
    }

    [Fact]
    public void An_rgb_image_comes_out_opaque()
    {
        var rgb = Noise(3 * 2 * 3, 9);
        var image = Png.Decode(Encode(3, 2, rgb, 3, 4));
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(rgb[(i * 3)..(i * 3 + 3)], image.Rgba[(i * 4)..(i * 4 + 3)]);
            Assert.Equal(255, image.Rgba[i * 4 + 3]);
        }
    }

    [Fact]
    public void Other_kinds_of_png_are_refused()
    {
        var png = Encode(2, 2, new byte[16], 4, 0);
        png[8 + 8 + 8] = 16; // IHDR's bit depth
        Assert.Throws<NotSupportedException>(() => Png.Decode(png));
        Assert.Throws<InvalidDataException>(() => Png.Decode([1, 2, 3]));
    }

    [Fact]
    public void Enlarging_makes_each_pixel_a_block()
    {
        var image = new Pixels(2, 1, [1, 2, 3, 4, 5, 6, 7, 8]).Enlarge(3);
        Assert.Equal((6, 3), (image.Width, image.Height));
        for (var y = 0; y < 3; y++)
            for (var x = 0; x < 6; x++)
                Assert.Equal(x < 3 ? (byte)1 : (byte)5, image.Rgba[(y * 6 + x) * 4]);
        Assert.Same(image, image.Enlarge(1));
    }
}

public class MascotSheetTests
{
    private static readonly MascotSheet Lumi = MascotSheet.Lumi;

    /// <summary>A sheet of three 1×1 frames (100, 200 and 300 ms) and one tag over them.</summary>
    private static MascotSheet Tiny(string direction, bool once = false) => MascotSheet.Parse(
        PngTests.Encode(3, 1, [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255], 4, 0),
        """
        {"frames": [
          {"filename": "a", "frame": {"x": 0, "y": 0, "w": 1, "h": 1}, "duration": 100},
          {"filename": "b", "frame": {"x": 1, "y": 0, "w": 1, "h": 1}, "duration": 200},
          {"filename": "c", "frame": {"x": 2, "y": 0, "w": 1, "h": 1}, "duration": 300}],
         "meta": {"frameTags": [{"name": "idle", "from": 0, "to": 2, "direction": "
        """ + direction + "\"" + (once ? ", \"repeat\": \"1\"" : "") + "}]}}");

    private static int At(MascotSheet sheet, int ms, bool still = false) => sheet.FrameAt("idle", TimeSpan.FromMilliseconds(ms), still).X;

    [Fact]
    public void A_loop_plays_each_frame_for_its_time_then_starts_over()
    {
        var sheet = Tiny("forward");
        Assert.Equal([0, 0, 1, 2, 0], new[] { 0, 99, 100, 300, 600 }.Select(ms => At(sheet, ms)));
    }

    [Fact]
    public void A_once_only_animation_holds_its_last_frame()
    {
        var sheet = Tiny("forward", once: true);
        Assert.Equal([0, 1, 2, 2], new[] { 0, 150, 300, 5000 }.Select(ms => At(sheet, ms)));
    }

    [Fact]
    public void Pingpong_goes_forth_and_back_without_playing_the_ends_twice()
    {
        var sheet = Tiny("pingpong");
        Assert.Equal([0, 1, 2], sheet["idle"].Order.Take(3));
        Assert.Equal([0, 1, 2, 1], sheet["idle"].Order);
        Assert.Equal([0, 1, 2, 1, 0], new[] { 0, 100, 300, 600, 800 }.Select(ms => At(sheet, ms)));
    }

    [Fact]
    public void A_still_image_is_the_frame_held_longest()
    {
        Assert.Equal(2, At(Tiny("forward"), 0, still: true));
        // Lumi's cheer ends on her arms up, held longest; idle rests on its first frame.
        Assert.Equal(Lumi.Frames[Lumi[Poses.Cheer].Order[^1]], Lumi.FrameAt(Poses.Cheer, TimeSpan.Zero, still: true));
        Assert.Equal(Lumi.Frames[Lumi[Poses.Idle].Order[0]], Lumi.FrameAt(Poses.Idle, TimeSpan.FromSeconds(3), still: true));
    }

    [Fact]
    public void Broken_sheets_are_refused()
    {
        var png = PngTests.Encode(1, 1, [0, 0, 0, 0], 4, 0);
        Assert.Throws<InvalidDataException>(() => MascotSheet.Parse(png,
            """{"frames": [{"filename": "a", "frame": {"x": 0, "y": 0, "w": 1, "h": 1}, "duration": 1}], "meta": {"frameTags": [{"name": "idle", "from": 0, "to": 3}]}}"""));
        Assert.Throws<InvalidDataException>(() => MascotSheet.Parse(png,
            """{"frames": [{"filename": "a", "frame": {"x": 0, "y": 0, "w": 2, "h": 1}, "duration": 1}], "meta": {"frameTags": [{"name": "idle", "from": 0, "to": 0}]}}"""));
        Assert.Throws<InvalidDataException>(() => MascotSheet.Parse(png, """{"frames": {"a": {}}, "meta": {"frameTags": []}}"""));
    }

    [Fact]
    public void Lumi_has_every_pose_and_bubble()
    {
        foreach (var name in new[] { Poses.Idle, Poses.Nap, Poses.WaitTurn, Poses.Puzzled, Poses.Approval, Poses.Cheer, Poses.Shrug })
            Assert.True(Lumi.Has(name), name);
        foreach (var name in new[] { Poses.BubbleApproval, Poses.BubblePuzzled, Poses.BubbleWaitTurn, Poses.BubbleNap, Poses.BubbleWarning, Poses.BubbleDone })
        {
            Assert.True(Lumi.Has(name), name);
            Assert.All(Lumi[name].Order, i => Assert.Equal((16, 18), (Lumi.Frames[i].Width, Lumi.Frames[i].Height)));
        }
    }

    [Fact]
    public void Every_activity_has_frames_of_its_own()
    {
        foreach (var id in Activities.All) Assert.Equal(id, Lumi.Resolve(id));
        // Generic travel and gathering share walking's and mining's frames.
        Assert.Equal(Lumi["travel.walk"].Order, Lumi["travel"].Order);
        Assert.Equal(Lumi["gather.mine"].Order, Lumi["gather"].Order);
    }

    [Fact]
    public void Unknown_names_fall_back_to_idle()
    {
        Assert.Equal(Poses.Idle, Lumi.Resolve("dance"));
        Assert.Equal(Poses.Idle, Lumi.Resolve(null));
    }

    [Fact]
    public void Every_body_animation_stands_on_the_ground_within_her_stage()
    {
        var stage = Lumi.Stage;
        // Framing her by her stage leaves out columns no animation uses.
        Assert.True(stage.Width < MascotSheet.Cell);
        foreach (var a in Lumi.Animations.Where(a => !a.Name.StartsWith("bubble.", StringComparison.Ordinal)))
        {
            Assert.Equal(MascotSheet.Cell - 1, a.Bounds.Bottom + a.Drop);
            Assert.True(a.Bounds.Left >= stage.Left && a.Bounds.Right <= stage.Right && a.Top >= stage.Top, a.Name);
        }
        // The nap's frames sit a few pixels above the ground: it is dropped onto it. Bubbles float.
        Assert.True(Lumi[Poses.Nap].Drop > 0);
        Assert.Equal(0, Lumi[Poses.BubbleNap].Drop);
    }

    [Fact]
    public void Body_frames_are_cells_she_stands_in()
    {
        foreach (var a in Lumi.Animations.Where(a => !a.Name.StartsWith("bubble.", StringComparison.Ordinal)))
        {
            Assert.All(a.Order, i => Assert.Equal((MascotSheet.Cell, MascotSheet.Cell), (Lumi.Frames[i].Width, Lumi.Frames[i].Height)));
            // Something is drawn, from near the top (antennae) to her feet on the cell's last row.
            Assert.InRange(a.Top, 0, 30);
        }
        // Her boots stand on the last row, either side of the feet anchor (32, 71).
        var idle = Lumi.Frames[Lumi[Poses.Idle].Order[0]];
        Assert.Contains(Enumerable.Range(24, 17), x => Lumi.Image.Rgba[((idle.Y + 71) * Lumi.Image.Width + idle.X + x) * 4 + 3] != 0);
    }
}

public class MascotPoseTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void An_approval_window_comes_before_anything()
    {
        var pose = MascotPose.Choose([new MascotItem(MascotState.Acting, Activities.Craft)], approvalOpen: true);
        Assert.Equal(new MascotPose(Poses.Approval, Poses.BubbleApproval), pose);
    }

    [Fact]
    public void She_acts_out_the_first_acting_item_with_a_sweat_drop_for_its_warning()
    {
        var items = new[]
        {
            new MascotItem(MascotState.Paused),
            new MascotItem(MascotState.Acting, Activities.Talk, Warning: true),
            new MascotItem(MascotState.Acting, Activities.Craft),
        };
        Assert.Equal(new MascotPose(Activities.Talk, Poses.BubbleWarning), MascotPose.Choose(items, false));
        Assert.Equal(new MascotPose(Activities.Work), MascotPose.Choose([new MascotItem(MascotState.Acting)], false));
    }

    [Fact]
    public void Without_anything_acting_a_stopped_job_sets_her_pose()
    {
        Assert.Equal(new MascotPose(Poses.WaitTurn, Poses.BubbleWaitTurn),
                     MascotPose.Choose([new MascotItem(MascotState.Paused), new MascotItem(MascotState.Pending), new MascotItem(MascotState.Queued)], false));
        Assert.Equal(new MascotPose(Poses.Puzzled, Poses.BubblePuzzled),
                     MascotPose.Choose([new MascotItem(MascotState.Paused), new MascotItem(MascotState.Pending)], false));
        Assert.Equal(new MascotPose(Poses.Nap, Poses.BubbleNap), MascotPose.Choose([new MascotItem(MascotState.Paused)], false));
    }

    [Fact]
    public void When_everything_ended_the_last_ending_decides()
    {
        var done = new MascotItem(MascotState.Done, Ended: T0);
        var stopped = new MascotItem(MascotState.Stopped, Ended: T0.AddSeconds(1));
        Assert.Equal(new MascotPose(Poses.Shrug), MascotPose.Choose([done, stopped], false));
        Assert.Equal(new MascotPose(Poses.Cheer, Poses.BubbleDone), MascotPose.Choose([done with { Ended = T0.AddSeconds(2) }, stopped], false));
        Assert.Equal(new MascotPose(Poses.Idle), MascotPose.Choose([], false));
    }

    [Fact]
    public void The_clock_starts_over_when_the_pose_changes()
    {
        var clock = new MascotClock();
        var craft = new MascotPose(Activities.Craft);
        Assert.Equal(TimeSpan.Zero, clock.Elapsed(craft, T0));
        Assert.Equal(TimeSpan.FromSeconds(5), clock.Elapsed(craft with { }, T0.AddSeconds(5)));
        Assert.Equal(TimeSpan.Zero, clock.Elapsed(new MascotPose(Poses.Cheer, Poses.BubbleDone), T0.AddSeconds(6)));
    }

    [Fact]
    public void A_calls_activity_is_its_lines_then_its_tools_then_the_tables()
    {
        Assert.Equal(Activities.Ride, ToolActivities.Now("craft_item", Activities.Fish, new StatusLine("Flying", Activity: Activities.Ride)));
        Assert.Equal(Activities.Fish, ToolActivities.Now("myplugin_go", Activities.Fish, new StatusLine("Going")));
        Assert.Equal(Activities.Craft, ToolActivities.Now("craft_item", null, null));
        Assert.Equal(Activities.Work, ToolActivities.Now("get_inventory", "dance", null));
    }
}
