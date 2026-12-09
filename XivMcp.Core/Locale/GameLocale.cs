using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace XivMcp.Locale;

/// <summary>
/// How the game writes numbers, dates and times for the player, so XIV MCP writes them the same way in game. The game decides by its
/// client language, its region (Europe writes the day first in English) and its 12-hour clock setting, not by Windows' regional
/// settings. Everything XIV MCP shows the player uses it: <see cref="Current"/> directly (approval prompts, which are built on any
/// thread), and the windows, which draw with <see cref="Culture"/> as the current culture so .NET's own formatting ("N0", "t", "g")
/// follows it too. Text for the assistant follows <see cref="ResultText"/> instead.
/// <para>
/// The conventions are read off text the game writes (<see cref="FromSamples"/>): the plugin has the game's own text rows write known
/// values; before it can (at the title screen), <see cref="For"/> gives the same from the samples the game writes per language.
/// </para>
/// </summary>
public sealed class GameLocale
{
    // The sample values: 1,234,567; 13.2; 15 December; 8:05 and 20:05.
    private const long SampleNumber = 1_234_567;
    private static readonly DateTime SampleAm = new(2001, 12, 15, 8, 5, 0);
    private static readonly DateTime SamplePm = new(2001, 12, 15, 20, 5, 0);

    private GameLocale(string thousands, string @decimal, string dayMonth, string time, string am, string pm, string source)
    {
        Thousands = thousands;
        Decimal = @decimal;
        DayMonthTemplate = dayMonth;
        TimeTemplate = time;
        Am = am;
        Pm = pm;
        Source = source;
        Culture = BuildCulture();
    }

    /// <summary>What the game puts between thousands: "," in English and Japanese, "." in German, a no-break space in French.</summary>
    public string Thousands { get; }

    /// <summary>What the game puts before decimals: "." in English and Japanese, "," in German and French.</summary>
    public string Decimal { get; }

    /// <summary>Day and month, as tokens and text: "{d}/{M}" (English in Europe), "{M}/{d}", "{d}.{M}.".</summary>
    public string DayMonthTemplate { get; }

    /// <summary>The time of day: "{H}:{mm}" (24-hour), or "{h}:{mm} {tt}.m." with <see cref="Am"/> "a" and <see cref="Pm"/> "p".</summary>
    public string TimeTemplate { get; }

    public string Am { get; }
    public string Pm { get; }

    /// <summary>Where the conventions came from, for the log: "the game", or the fallback with what it was chosen by.</summary>
    public string Source { get; }

    /// <summary>
    /// A .NET culture writing as the game does: its separators for numbers ("N0"), its day and month for short dates ("d"), its time
    /// for short and long times ("t", "T"). Read-only.
    /// </summary>
    public CultureInfo Culture { get; }

    private static volatile GameLocale current = For("en", 3, false);

    /// <summary>The game's conventions now; the plugin replaces it once it has read the game's own (at login, when the clock setting changes).</summary>
    public static GameLocale Current
    {
        get => current;
        set => current = value ?? throw new ArgumentNullException(nameof(value));
    }

    public string Number(long n) => n.ToString("N0", Culture);

    public string Number(double value, int decimals) => value.ToString("N" + decimals.ToString(CultureInfo.InvariantCulture), Culture);

    /// <summary>"15/12": the day and month of a local time.</summary>
    public string DayMonth(DateTime local) => Format(DayMonthTemplate, local);

    /// <summary>"20:05", "8:05 p.m.": the time of a local time, with seconds when asked ("20:05:09").</summary>
    public string Time(DateTime local, bool seconds = false) => Format(seconds ? WithSeconds(TimeTemplate) : TimeTemplate, local);

    /// <summary>"15/12 20:05", as the game's timers write a moment.</summary>
    public string DateTime(DateTime local) => $"{DayMonth(local)} {Time(local)}";

    /// <summary>
    /// A moment for a list of past or coming things: its time today ("20:05"), else its day too ("8/12 23:33"), so yesterday's
    /// evening doesn't read as today's. Both local; <paramref name="seconds"/> as for <see cref="Time(System.DateTime, bool)"/>.
    /// </summary>
    public string When(DateTime local, DateTime nowLocal, bool seconds = false) =>
        local.Date == nowLocal.Date ? Time(local, seconds) : $"{DayMonth(local)} {Time(local, seconds)}";

    /// <summary>A UTC moment as <see cref="When(System.DateTime, System.DateTime, bool)"/>, against the clock now.</summary>
    public string When(DateTime utc, bool seconds = false) => When(utc.ToLocalTime(), System.DateTime.Now, seconds);

    public string DayMonth(DateTimeOffset t) => DayMonth(t.ToLocalTime().DateTime);
    public string Time(DateTimeOffset t, bool seconds = false) => Time(t.ToLocalTime().DateTime, seconds);
    public string DateTime(DateTimeOffset t) => DateTime(t.ToLocalTime().DateTime);

    /// <summary>
    /// The conventions read off what the game writes for the sample values: <paramref name="number"/> for 1,234,567 (text may come
    /// around it: the game's row writes its gil symbol after), <paramref name="decimalNumber"/> for 13.2 (anything may follow, "13,2 %"), <paramref name="dayMonth"/> for 15 December, and
    /// <paramref name="am"/> and <paramref name="pm"/> for 8:05 and 20:05. Throws <see cref="FormatException"/> when a sample doesn't
    /// read as one, so the caller can fall back.
    /// </summary>
    public static GameLocale FromSamples(string number, string decimalNumber, string dayMonth, string am, string pm, string source = "the game")
    {
        var thousands = Regex.Match(number, @"^\D*1(\D+)234(\D+)567\D*$") is { Success: true } n && n.Groups[1].Value == n.Groups[2].Value
            ? n.Groups[1].Value : throw new FormatException($"The game wrote 1,234,567 as \"{Shown(number)}\".");
        var @decimal = Regex.Match(decimalNumber, @"^13(\D+?)2(\D*)$") is { Success: true } d
            ? d.Groups[1].Value : throw new FormatException($"The game wrote 13.2 as \"{Shown(decimalNumber)}\".");
        var date = dayMonth.Replace("15", "{d}", StringComparison.Ordinal).Replace("12", "{M}", StringComparison.Ordinal);
        if (Count(date, "{d}") != 1 || Count(date, "{M}") != 1 || Regex.IsMatch(date, @"\d"))
            throw new FormatException($"The game wrote 15 December as \"{Shown(dayMonth)}\".");

        string time;
        string amText = "", pmText = "";
        if (pm.Contains("20", StringComparison.Ordinal))
            time = Hours(am, twelve: false);
        else
        {
            // 12-hour: what am and pm share around the part that differs is the template; the parts that differ are the designators.
            var prefix = 0;
            while (prefix < am.Length && prefix < pm.Length && am[prefix] == pm[prefix]) prefix++;
            var suffix = 0;
            while (suffix < am.Length - prefix && suffix < pm.Length - prefix && am[^(suffix + 1)] == pm[^(suffix + 1)]) suffix++;
            amText = am[prefix..^suffix];
            pmText = pm[prefix..^suffix];
            if (amText.Length == 0 || pmText.Length == 0) throw new FormatException($"The game wrote 8:05 and 20:05 as \"{Shown(am)}\" and \"{Shown(pm)}\".");
            time = Hours(am[..prefix], twelve: true) + "{tt}" + Hours(am[^suffix..], twelve: true);
        }

        var locale = new GameLocale(thousands, @decimal, date, time, amText, pmText, source);
        // What it writes must be what the game wrote.
        if (!number.Contains(locale.Number(SampleNumber), StringComparison.Ordinal) || locale.DayMonth(SampleAm) != dayMonth ||
            locale.Time(SampleAm) != am || locale.Time(SamplePm) != pm)
            throw new FormatException($"The game's samples don't read as one convention: \"{Shown(number)}\", \"{Shown(dayMonth)}\", \"{Shown(am)}\", \"{Shown(pm)}\".");
        return locale;
    }

    /// <summary>
    /// The conventions for a client language ("en", "de", "fr", "ja"), region (1 Japan, 2 North America, 3 Europe) and clock, from
    /// what the game writes for the samples in that language (Addon rows 17, 5509, 25, and 28 or 33): for before the game can be asked,
    /// or when asking fails.
    /// </summary>
    public static GameLocale For(string language, int region, bool clock12)
    {
        var (number, @decimal, dayMonth, am, pm) = language switch
        {
            "de" => ("1.234.567", "13,2 %", "15.12.", "8:05", "20:05"),
            "fr" => ("1\u00A0234\u00A0567", "13,2%", "15.12", "8:05", "20:05"),
            "ja" => ("1,234,567", "13.2%", "12/15", "8:05", "20:05"),
            _ => ("1,234,567", "13.2%", region == 3 ? "15/12" : "12/15", clock12 ? "8:05 a.m." : "8:05", clock12 ? "8:05 p.m." : "20:05"),
        };
        return FromSamples(number, @decimal, dayMonth, am, pm, $"fallback for {language}, region {region}, {(clock12 ? "12" : "24")}-hour clock");
    }

    public override string ToString() =>
        $"{Number(SampleNumber)} · {Number(13.2, 1)} · {DateTime(SamplePm)} ({Source})";

    /// <summary>A sample for an error message: characters other than printable ASCII written as \uXXXX, so invisible ones show.</summary>
    private static string Shown(string text) =>
        string.Concat(text.Select(c => c is >= ' ' and <= '~' ? c.ToString() : $"\\u{(int)c:X4}"));

    private static int Count(string text, string token)
    {
        var n = 0;
        for (var i = text.IndexOf(token, StringComparison.Ordinal); i >= 0; i = text.IndexOf(token, i + token.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    /// <summary>A sample's time part as tokens: the minutes ("05"), then the hour 8, padded ("08") or not.</summary>
    private static string Hours(string text, bool twelve)
    {
        var tokens = text.Replace("05", "{mm}", StringComparison.Ordinal);
        tokens = tokens.Contains("08", StringComparison.Ordinal)
            ? tokens.Replace("08", twelve ? "{hh}" : "{HH}", StringComparison.Ordinal)
            : tokens.Replace("8", twelve ? "{h}" : "{H}", StringComparison.Ordinal);
        return tokens;
    }

    /// <summary>The time template with seconds after the minutes, with what the game puts between hours and minutes.</summary>
    private static string WithSeconds(string template)
    {
        var minutes = template.IndexOf("{mm}", StringComparison.Ordinal);
        var hour = template.LastIndexOf('}', Math.Max(0, minutes - 1));
        var separator = minutes > 0 && hour >= 0 && hour < minutes ? template[(hour + 1)..minutes] : ":";
        return template.Replace("{mm}", "{mm}" + separator + "{ss}", StringComparison.Ordinal);
    }

    private string Format(string template, DateTime t)
    {
        var hour12 = t.Hour % 12 == 0 ? 12 : t.Hour % 12;
        return new StringBuilder(template)
            .Replace("{d}", t.Day.ToString(CultureInfo.InvariantCulture))
            .Replace("{M}", t.Month.ToString(CultureInfo.InvariantCulture))
            .Replace("{HH}", t.Hour.ToString("00", CultureInfo.InvariantCulture))
            .Replace("{H}", t.Hour.ToString(CultureInfo.InvariantCulture))
            .Replace("{hh}", hour12.ToString("00", CultureInfo.InvariantCulture))
            .Replace("{h}", hour12.ToString(CultureInfo.InvariantCulture))
            .Replace("{mm}", t.Minute.ToString("00", CultureInfo.InvariantCulture))
            .Replace("{ss}", t.Second.ToString("00", CultureInfo.InvariantCulture))
            .Replace("{tt}", t.Hour < 12 ? Am : Pm)
            .ToString();
    }

    private CultureInfo BuildCulture()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        var numbers = culture.NumberFormat;
        numbers.NumberGroupSeparator = numbers.CurrencyGroupSeparator = numbers.PercentGroupSeparator = Thousands;
        numbers.NumberDecimalSeparator = numbers.CurrencyDecimalSeparator = numbers.PercentDecimalSeparator = Decimal;
        var dates = culture.DateTimeFormat;
        dates.ShortDatePattern = Pattern(DayMonthTemplate);
        dates.ShortTimePattern = Pattern(TimeTemplate);
        dates.LongTimePattern = Pattern(WithSeconds(TimeTemplate));
        dates.AMDesignator = Am;
        dates.PMDesignator = Pm;
        return CultureInfo.ReadOnly(culture);
    }

    /// <summary>A template as a .NET custom pattern: tokens become pattern letters, everything else is quoted literal text.</summary>
    private static string Pattern(string template)
    {
        var pattern = new StringBuilder();
        var literal = new StringBuilder();
        void Flush()
        {
            if (literal.Length == 0) return;
            pattern.Append('\'').Append(literal.Replace("'", "''")).Append('\'');
            literal.Clear();
        }
        for (var i = 0; i < template.Length;)
        {
            var close = template[i] == '{' ? template.IndexOf('}', i) : -1;
            var token = close > i ? template[(i + 1)..close] : null;
            if (token is "d" or "M" or "H" or "HH" or "h" or "hh" or "mm" or "ss" or "tt")
            {
                Flush();
                pattern.Append(token);
                i = close + 1;
            }
            else literal.Append(template[i++]);
        }
        Flush();
        return pattern.ToString();
    }
}
