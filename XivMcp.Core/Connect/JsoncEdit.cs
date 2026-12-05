using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XivMcp.Connect;

/// <summary>
/// Changes one value in a JSON config that may hold comments and trailing commas (opencode.jsonc), editing the text in place:
/// everything else, comments, order and formatting included, stays as the player wrote it. New values follow the file's indent
/// and line endings. A file that isn't a JSON object throws <see cref="FormatException"/>.
/// </summary>
public static class JsoncEdit
{
    private sealed class Obj
    {
        public int Open, Close;
        public readonly List<Member> Members = [];
    }

    private sealed record Member(string Name, int NameStart, int ValueStart, int ValueEnd, Obj? Object);

    private static readonly JsonReaderOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Nothing but whitespace and comments: an empty config.</summary>
    public static bool IsBlank(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) i++;
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/')
                while (i < text.Length && text[i] != '\n') i++;
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? text.Length : close + 2;
            }
            else return false;
        }
        return true;
    }

    /// <summary>The value at <paramref name="path"/> (object keys), or null when there is none.</summary>
    public static JsonNode? Get(string text, IReadOnlyList<string> path)
    {
        if (IsBlank(text)) return null;
        var bytes = Encoding.UTF8.GetBytes(text);
        return Find(Parse(bytes), path) is { } m
            ? JsonNode.Parse(bytes.AsSpan(m.ValueStart, m.ValueEnd - m.ValueStart), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
            : null;
    }

    /// <summary>Whether the value at <paramref name="path"/> is an object with nothing in it, not even a comment.</summary>
    public static bool IsEmptyObject(string text, IReadOnlyList<string> path)
    {
        if (IsBlank(text)) return false;
        var bytes = Encoding.UTF8.GetBytes(text);
        var root = Parse(bytes);
        return (path.Count == 0 ? root : Find(root, path)?.Object) is { Members.Count: 0 } obj &&
               bytes.AsSpan(obj.Open + 1, obj.Close - obj.Open - 1).Trim(" \t\r\n"u8).IsEmpty;
    }

    /// <summary>The text with <paramref name="value"/> at <paramref name="path"/>, adding the objects on the way; unchanged if it is there already.</summary>
    public static string Set(string text, IReadOnlyList<string> path, JsonNode value)
    {
        if (string.IsNullOrWhiteSpace(text)) return Serialize(Nest(path, value), "  ", "\n", "") + "\n";
        // Only comments: they stay above the new object.
        if (IsBlank(text))
        {
            var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            return text.TrimEnd() + nl + Serialize(Nest(path, value), "  ", nl, "") + nl;
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        var root = Parse(bytes);
        var unit = IndentUnit(bytes, root);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var obj = root;
        for (var i = 0; i < path.Count; i++)
        {
            var member = obj.Members.LastOrDefault(m => m.Name == path[i]);
            if (member is null) return Apply(bytes, Insert(bytes, obj, path[i], Nest(path.Skip(i + 1).ToList(), value), unit, newline));
            if (i == path.Count - 1 || member.Object is null)
            {
                var replacement = Nest(path.Skip(i + 1).ToList(), value);
                if (i == path.Count - 1 && JsonNode.DeepEquals(Get(text, path), value)) return text;
                return Apply(bytes, [(member.ValueStart, member.ValueEnd, Serialize(replacement, unit, newline, LineIndent(bytes, member.NameStart)))]);
            }
            obj = member.Object;
        }
        return text;
    }

    /// <summary>The text without the member at <paramref name="path"/>, and the comma that went with it; unchanged when there is none.</summary>
    public static string Remove(string text, IReadOnlyList<string> path)
    {
        if (IsBlank(text)) return text;
        var bytes = Encoding.UTF8.GetBytes(text);
        var obj = Parse(bytes);
        for (var i = 0; i < path.Count - 1; i++)
        {
            if (obj.Members.LastOrDefault(m => m.Name == path[i])?.Object is not { } child) return text;
            obj = child;
        }
        var index = obj.Members.FindLastIndex(m => m.Name == path[^1]);
        if (index < 0) return text;
        var member = obj.Members[index];
        var comma = CommaAfter(bytes, member.ValueEnd);
        // A last member without a comma of its own: the comma before it goes too.
        var before = comma < 0 && index > 0 ? CommaAfter(bytes, obj.Members[index - 1].ValueEnd) : -1;
        var (start, end) = (member.NameStart, comma >= 0 ? comma + 1 : member.ValueEnd);
        if (OwnLine(bytes, member.NameStart))
        {
            // The whole line goes, with its line break, when nothing else follows the member on it.
            start = LineStart(bytes, member.NameStart);
            var j = end;
            while (j < bytes.Length && bytes[j] is (byte)' ' or (byte)'\t') j++;
            if (j < bytes.Length && bytes[j] == '\r') j++;
            if (j < bytes.Length && bytes[j] == '\n') end = j + 1;
            return Apply(bytes, before >= 0 ? [(before, before + 1, ""), (start, end, "")] : [(start, end, "")]);
        }
        // On a line with other members: the space that separated it goes with it.
        if (comma >= 0 && index > 0)
            while (start > 0 && bytes[start - 1] is (byte)' ' or (byte)'\t') start--;
        else if (comma >= 0)
            while (end < bytes.Length && bytes[end] is (byte)' ' or (byte)'\t') end++;
        else if (before >= 0) start = before;
        return Apply(bytes, [(start, end, "")]);
    }

    private static Obj Parse(byte[] bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes, Lenient);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new FormatException("The config is not a JSON object.");
            return ReadObject(ref reader);
        }
        catch (JsonException ex) { throw new FormatException($"The config is not valid JSON: {ex.Message}", ex); }
    }

    private static Obj ReadObject(ref Utf8JsonReader reader)
    {
        var obj = new Obj { Open = (int)reader.TokenStartIndex };
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString()!;
            var nameStart = (int)reader.TokenStartIndex;
            reader.Read();
            var start = (int)reader.TokenStartIndex;
            Obj? child = null;
            int end;
            if (reader.TokenType == JsonTokenType.StartObject) end = (child = ReadObject(ref reader)).Close + 1;
            else if (reader.TokenType == JsonTokenType.StartArray) { reader.Skip(); end = (int)reader.TokenStartIndex + 1; }
            else end = (int)reader.BytesConsumed;
            obj.Members.Add(new Member(name, nameStart, start, end, child));
        }
        obj.Close = (int)reader.TokenStartIndex;
        return obj;
    }

    private static Member? Find(Obj root, IReadOnlyList<string> path)
    {
        Member? member = null;
        var obj = root;
        foreach (var key in path)
        {
            if (obj is null || (member = obj.Members.LastOrDefault(m => m.Name == key)) is null) return null;
            obj = member.Object;
        }
        return member;
    }

    /// <summary>
    /// A new member: on its own line before the closing brace, after a comma for the member before it; in an object written on one
    /// line, on that line.
    /// </summary>
    private static List<(int Start, int End, string Text)> Insert(byte[] bytes, Obj obj, string name, JsonNode value, string unit, string newline)
    {
        var outer = LineIndent(bytes, obj.Open);
        var indent = obj.Members.Count > 0 && OwnLine(bytes, obj.Members[0].NameStart) ? LineIndent(bytes, obj.Members[0].NameStart) : outer + unit;
        var member = $"{JsonValue.Create(name).ToJsonString(Compact)}: {Serialize(value, unit, newline, indent)}";
        if (obj.Members.Count == 0)
        {
            var blank = bytes.AsSpan(obj.Open + 1, obj.Close - obj.Open - 1).Trim(" \t\r\n"u8).IsEmpty;
            return [(blank ? obj.Open + 1 : obj.Close, obj.Close, newline + indent + member + newline + outer)];
        }
        var last = obj.Members[^1];
        var comma = CommaAfter(bytes, last.ValueEnd);
        if (!OwnLine(bytes, obj.Close))
        {
            var inline = $"{JsonValue.Create(name).ToJsonString(Compact)}: {value.ToJsonString(Compact)}";
            return [comma < 0 ? (last.ValueEnd, last.ValueEnd, ", " + inline) : (comma + 1, comma + 1, " " + inline + ",")];
        }
        var at = LineStart(bytes, obj.Close);
        var line = (at, at, indent + member + (comma >= 0 ? "," : "") + newline);
        return comma >= 0 ? [line] : [(last.ValueEnd, last.ValueEnd, ","), line];
    }

    private static JsonNode Nest(IReadOnlyList<string> path, JsonNode value)
    {
        var node = value.DeepClone();
        for (var i = path.Count - 1; i >= 0; i--) node = new JsonObject { [path[i]] = node };
        return node;
    }

    private static string Serialize(JsonNode value, string unit, string newline, string indent) =>
        value.ToJsonString(Options(unit, newline)).Replace(newline, newline + indent);

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonSerializerOptions Options(string unit, string newline) => new()
    {
        WriteIndented = true,
        IndentCharacter = unit[0],
        IndentSize = unit.Length,
        NewLine = newline,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>One level of indent: the first member's, when the file puts members on their own lines; two spaces otherwise.</summary>
    private static string IndentUnit(byte[] bytes, Obj root)
    {
        if (root.Members.Count == 0 || !OwnLine(bytes, root.Members[0].NameStart)) return "  ";
        var indent = LineIndent(bytes, root.Members[0].NameStart)[LineIndent(bytes, root.Open).Length..];
        return indent.Length > 0 && indent.All(c => c == indent[0]) ? indent : "  ";
    }

    /// <summary>Where the comma after a value is (past spaces, line breaks and comments), or -1.</summary>
    private static int CommaAfter(byte[] bytes, int i)
    {
        while (i < bytes.Length)
        {
            if (bytes[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') i++;
            else if (bytes[i] == '/' && i + 1 < bytes.Length && bytes[i + 1] == '/')
                while (i < bytes.Length && bytes[i] != '\n') i++;
            else if (bytes[i] == '/' && i + 1 < bytes.Length && bytes[i + 1] == '*')
            {
                var close = bytes.AsSpan(i + 2).IndexOf("*/"u8);
                i = close < 0 ? bytes.Length : i + 2 + close + 2;
            }
            else return bytes[i] == ',' ? i : -1;
        }
        return -1;
    }

    private static int LineStart(byte[] bytes, int i)
    {
        while (i > 0 && bytes[i - 1] != '\n') i--;
        return i;
    }

    private static bool OwnLine(byte[] bytes, int i) => bytes.AsSpan(LineStart(bytes, i), i - LineStart(bytes, i)).Trim(" \t"u8).IsEmpty;

    /// <summary>The spaces and tabs a line starts with.</summary>
    private static string LineIndent(byte[] bytes, int i)
    {
        var start = LineStart(bytes, i);
        var end = start;
        while (end < bytes.Length && bytes[end] is (byte)' ' or (byte)'\t') end++;
        return Encoding.UTF8.GetString(bytes, start, end - start);
    }

    /// <summary>Applies the edits from the end of the text backwards; edits at the same place keep their order in the result.</summary>
    private static string Apply(byte[] bytes, IEnumerable<(int Start, int End, string Text)> edits)
    {
        var result = new List<byte>(bytes);
        foreach (var (start, end, text) in edits.Select((e, i) => (e, i)).OrderByDescending(x => x.e.Start).ThenByDescending(x => x.i).Select(x => x.e))
        {
            result.RemoveRange(start, end - start);
            result.InsertRange(start, Encoding.UTF8.GetBytes(text));
        }
        return Encoding.UTF8.GetString([.. result]);
    }
}
