using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace XivMcp.Ui;

/// <summary>A piece of a game message's template (a LogMessage row): fixed text, a number the game fills in, or anything else it fills in.</summary>
public abstract record TemplatePart;

public sealed record TextPart(string Text) : TemplatePart;

/// <param name="Param">The template's number parameter (lnum5 is 5).</param>
/// <param name="Separator">The thousands separator the template writes it with ("," in English, "." in German, a no-break space in French).</param>
public sealed record NumberPart(int Param, string Separator) : TemplatePart;

/// <summary>An item or place name, a plural ending: text the game fills in that is read as anything.</summary>
public sealed record AnyPart : TemplatePart;

/// <summary>Text the game writes one of two ways by a condition (an if macro, e.g. one item or several): either reads.</summary>
public sealed record ChoicePart(IReadOnlyList<TemplatePart> One, IReadOnlyList<TemplatePart> Other) : TemplatePart;

/// <summary>Parts a macro wraps that only changes how they look (head capitalises them).</summary>
public sealed record GroupPart(IReadOnlyList<TemplatePart> Parts) : TemplatePart;

/// <summary>
/// Reads the numbers out of a game message by its template in the client's language: each language orders the words its own way and
/// writes numbers its own way, but the template says where each number goes and how it is written. So nothing depends on an English
/// word or a number format.
/// </summary>
public static class MessageTemplate
{
    private const char NoBreakSpace = '\u00A0';

    /// <summary>
    /// The part a template's macro stands for, from its expression as Lumina writes it: "&lt;kilo(lnum5,\,)&gt;" is number 5 written with
    /// "," between thousands, an if macro is a <see cref="ChoicePart"/> of its two texts, head a <see cref="GroupPart"/> of its text;
    /// any other macro is <see cref="AnyPart"/>.
    /// </summary>
    public static TemplatePart Macro(string expression)
    {
        if (!Split(expression, out var name, out var args)) return new AnyPart();
        switch (name)
        {
            case "kilo" when args.Count == 2 && args[0].StartsWith("lnum", StringComparison.Ordinal) &&
                             int.TryParse(args[0][4..], NumberStyles.None, CultureInfo.InvariantCulture, out var param):
                return new NumberPart(param, string.Concat(Parts(args[1]).OfType<TextPart>().Select(t => t.Text)));
            case "if" when args.Count == 3:
                return new ChoicePart(Parts(args[1]), Parts(args[2]));
            case "head" when args.Count == 1:
                return new GroupPart(Parts(args[0]));
            default:
                return new AnyPart();
        }
    }

    /// <summary>Text with macros in it as Lumina writes it ("The &lt;kilo(lnum3,\,)&gt; &lt;ennoun(Item,3,lnum2,lnum3,1)&gt;"), as parts.</summary>
    public static IReadOnlyList<TemplatePart> Parts(string text)
    {
        var parts = new List<TemplatePart>();
        var plain = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length) { plain.Append(text[++i]); continue; }
            if (c == '<' && MacroEnd(text, i) is var end and > 0)
            {
                var macro = text[i..(end + 1)];
                i = end;
                if (macro == "<nbsp>") { plain.Append(NoBreakSpace); continue; }
                if (plain.Length > 0) { parts.Add(new TextPart(plain.ToString())); plain.Clear(); }
                parts.Add(Macro(macro));
                continue;
            }
            plain.Append(c);
        }
        if (plain.Length > 0) parts.Add(new TextPart(plain.ToString()));
        return parts;
    }

    /// <summary>The numbers in <paramref name="message"/> by their parameter, or null when the message is not this template's.</summary>
    public static IReadOnlyDictionary<int, long>? Numbers(IReadOnlyList<TemplatePart> parts, string message)
    {
        var groups = new List<(string Group, int Param)>();
        var match = Regex.Match(message, Pattern(parts, groups), RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        var numbers = new Dictionary<int, long>();
        foreach (var (group, param) in groups)
            if (match.Groups[group].Success &&
                long.TryParse(new string(match.Groups[group].Value.Where(char.IsAsciiDigit).ToArray()), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                numbers[param] = value;
        return numbers;
    }

    private static string Pattern(IReadOnlyList<TemplatePart> parts, List<(string Group, int Param)> groups)
    {
        var pattern = new StringBuilder();
        TemplatePart? previous = null;
        foreach (var part in parts)
        {
            // Two wildcards side by side read as one; they would only slow the match.
            if (part is AnyPart && previous is AnyPart || part is TextPart { Text.Length: 0 }) continue;
            switch (part)
            {
                case TextPart t: pattern.Append(Text(t.Text)); break;
                case NumberPart n:
                    var group = $"n{groups.Count}";
                    groups.Add((group, n.Param));
                    pattern.Append($"(?<{group}>\\d+{(n.Separator.Length > 0 ? $"(?:{Text(n.Separator)}\\d{{3}})*" : "")})");
                    break;
                case GroupPart g: pattern.Append(Pattern(g.Parts, groups)); break;
                case ChoicePart c:
                    // The text with a number first: the other is often a wildcard that would take the message before it is tried.
                    var (first, second) = HasNumber(c.Other) && !HasNumber(c.One) ? (c.Other, c.One) : (c.One, c.Other);
                    pattern.Append($"(?:{Pattern(first, groups)}|{Pattern(second, groups)})");
                    break;
                default: pattern.Append(".*?"); break;
            }
            previous = part;
        }
        return pattern.ToString();
    }

    private static bool HasNumber(IReadOnlyList<TemplatePart> parts) => parts.Any(p => p switch
    {
        NumberPart => true,
        GroupPart g => HasNumber(g.Parts),
        ChoicePart c => HasNumber(c.One) || HasNumber(c.Other),
        _ => false,
    });

    /// <summary>Fixed text as a pattern; a no-break space also reads as a narrow one or a plain one, as text copied from chat may have it.</summary>
    private static string Text(string text) =>
        string.Concat(text.Select(c => c is NoBreakSpace or '\u202F' ? @"[\u00A0\u202F ]" : Regex.Escape(c.ToString())));

    /// <summary>
    /// Where the macro starting at <paramref name="start"/> ends (its closing '&gt;'), or -1. Comparisons in square brackets
    /// ("[lnum5&lt;=1]") and escaped characters ("\,") don't count.
    /// </summary>
    private static int MacroEnd(string text, int start)
    {
        int angle = 0, paren = 0, bracket = 0;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\') { i++; continue; }
            if (bracket > 0)
            {
                if (c == '[') bracket++;
                else if (c == ']') bracket--;
                continue;
            }
            switch (c)
            {
                case '[': bracket++; break;
                case '(': paren++; break;
                case ')': paren--; break;
                case '<': angle++; break;
                case '>' when --angle == 0: return paren == 0 ? i : -1;
            }
        }
        return -1;
    }

    /// <summary>A macro's name and its arguments, split at the commas between them (not those inside a nested macro or escaped).</summary>
    private static bool Split(string expression, out string name, out List<string> args)
    {
        name = "";
        args = [];
        if (expression.Length < 3 || expression[0] != '<' || expression[^1] != '>') return false;
        var inner = expression[1..^1];
        var open = inner.IndexOf('(');
        if (open < 0) { name = inner; return true; }
        if (inner[^1] != ')') return false;
        name = inner[..open];
        var body = inner[(open + 1)..^1];
        int angle = 0, paren = 0, bracket = 0, from = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '\\') { i++; continue; }
            if (bracket > 0)
            {
                if (c == '[') bracket++;
                else if (c == ']') bracket--;
                continue;
            }
            switch (c)
            {
                case '[': bracket++; break;
                case '(': paren++; break;
                case ')': paren--; break;
                case '<': angle++; break;
                case '>': angle--; break;
                case ',' when angle == 0 && paren == 0:
                    args.Add(body[from..i]);
                    from = i + 1;
                    break;
            }
        }
        args.Add(body[from..]);
        return true;
    }
}
