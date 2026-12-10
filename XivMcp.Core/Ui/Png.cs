using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace XivMcp.Ui;

/// <summary>
/// Reads a PNG into <see cref="Pixels"/>: 8-bit RGBA or RGB, not interlaced, which is what the plugin's own art is (Lumi's sheet). Enough
/// to scale pixel art block by block without an image library; any other kind of PNG is refused.
/// </summary>
public static class Png
{
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    public static Pixels Decode(byte[] png)
    {
        if (png.Length < 8 || !png.AsSpan(0, 8).SequenceEqual(Signature)) throw new InvalidDataException("Not a PNG image.");
        int width = 0, height = 0, channels = 0;
        using var compressed = new MemoryStream();
        for (var at = 8; at + 8 <= png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            if (length < 0 || at + 12L + length > png.Length) throw new InvalidDataException("The PNG is cut short.");
            var type = png.AsSpan(at + 4, 4);
            var data = png.AsSpan(at + 8, length);
            if (type.SequenceEqual("IHDR"u8))
            {
                width = BinaryPrimitives.ReadInt32BigEndian(data);
                height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                if (data[8] != 8 || data[9] is not (2 or 6) || data[12] != 0)
                    throw new NotSupportedException("Only 8-bit RGB or RGBA PNGs that aren't interlaced can be read.");
                channels = data[9] == 6 ? 4 : 3;
            }
            else if (type.SequenceEqual("IDAT"u8)) compressed.Write(data);
            else if (type.SequenceEqual("IEND"u8)) break;
            at += 12 + length;
        }
        if (channels == 0 || width <= 0 || height <= 0) throw new InvalidDataException("The PNG has no image header.");

        var stride = width * channels;
        var raw = new byte[(stride + 1) * height];
        compressed.Position = 0;
        using (var inflate = new ZLibStream(compressed, CompressionMode.Decompress))
            inflate.ReadExactly(raw);

        var rgba = new byte[width * height * 4];
        var line = new byte[stride];
        var previous = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            Array.Copy(raw, y * (stride + 1) + 1, line, 0, stride);
            Unfilter(raw[y * (stride + 1)], line, previous, channels);
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                rgba[o] = line[x * channels];
                rgba[o + 1] = line[x * channels + 1];
                rgba[o + 2] = line[x * channels + 2];
                rgba[o + 3] = channels == 4 ? line[x * channels + 3] : (byte)255;
            }
            (line, previous) = (previous, line);
        }
        return new Pixels(width, height, rgba);
    }

    /// <summary>Undoes a scanline's filter (PNG spec 9.2) against the line above, <paramref name="bpp"/> bytes per pixel.</summary>
    private static void Unfilter(byte filter, byte[] line, byte[] above, int bpp)
    {
        for (var i = 0; i < line.Length; i++)
        {
            int a = i >= bpp ? line[i - bpp] : 0, b = above[i], c = i >= bpp ? above[i - bpp] : 0;
            line[i] = (byte)(line[i] + filter switch
            {
                0 => 0,
                1 => a,
                2 => b,
                3 => (a + b) / 2,
                4 => Paeth(a, b, c),
                _ => throw new InvalidDataException($"Unknown PNG filter {filter}."),
            });
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
