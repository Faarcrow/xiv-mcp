using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XivMcp.Mcp;

/// <summary>
/// Lenient number reading from JSON that XIV MCP doesn't control (Teamcraft data, plugin configs, the assistant's arguments) and from
/// JSON it built itself (job memory, steps' arguments). <c>GetValue&lt;int&gt;</c> throws on 1.5, 12.0 or 3000000000, and a value set
/// from code reads back only as its own type (a uint is no int); these helpers read any of them, round and clamp, and return null for
/// anything that isn't a number.
/// </summary>
public static class JsonNumber
{
    public static int? Int(JsonNode? node) => Long(node) is { } l ? (int)Math.Clamp(l, int.MinValue, int.MaxValue) : null;

    /// <summary>A non-negative whole number (ids, counts), or null for a negative one, a fraction (12.7 is no item id) or no number.</summary>
    public static uint? UInt(JsonNode? node) => WholeLong(node) is { } l && l >= 0 ? (uint)Math.Min(l, uint.MaxValue) : null;

    /// <summary>A whole number, as <see cref="Long"/> reads it, or null for a fraction or no number.</summary>
    public static long? WholeLong(JsonNode? node) => Double(node) is { } d && d == Math.Floor(d) ? Long(node) : null;

    public static long? Long(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        // Whole numbers set from code keep their own type.
        if (v.TryGetValue<uint>(out var u)) return u;
        if (v.TryGetValue<ulong>(out var ul)) return ul > long.MaxValue ? long.MaxValue : (long)ul;
        if (v.TryGetValue<ushort>(out var us)) return us;
        if (v.TryGetValue<short>(out var sh)) return sh;
        if (v.TryGetValue<byte>(out var b)) return b;
        if (v.TryGetValue<sbyte>(out var sb)) return sb;
        if (v.TryGetValue<string>(out var s) && long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) return p;
        return Double(v) is { } d ? Whole(d) : null;
    }

    public static double? Double(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return Real(d);
        // Text says a finite number or none ("Infinity" and "NaN" are no quantity).
        if (v.TryGetValue<string>(out var s)) return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) && double.IsFinite(p) ? p : null;
        // A float or Half NaN or infinity has no JSON text, so those are read before the text.
        if (v.TryGetValue<float>(out var f)) return Real(f);
        if (v.TryGetValue<Half>(out var h)) return Real((double)h);
        if (v.GetValueKind() == JsonValueKind.Number && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            return Real(n);
        return null;
    }

    private static double? Real(double d) => double.IsNaN(d) ? null : d;

    private static long Whole(double d) =>
        d >= long.MaxValue ? long.MaxValue : d <= long.MinValue ? long.MinValue : (long)Math.Round(d, MidpointRounding.AwayFromZero);
}
