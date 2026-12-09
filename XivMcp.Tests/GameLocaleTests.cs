using System;
using XivMcp.Locale;
using Xunit;

namespace XivMcp.Tests;

public class GameLocaleTests
{
    private static readonly DateTime Morning = new(2026, 12, 15, 8, 0, 0);
    private static readonly DateTime Evening = new(2026, 12, 8, 20, 5, 9);

    [Fact]
    public void The_english_client_in_europe_writes_as_the_games_own_windows()
    {
        // As the game shows them: gil "192,169,141", coordinates "13.2", the timers "(15/12 8:00)" and "(8/12 20:00)".
        var en = GameLocale.For("en", region: 3, clock12: false);
        Assert.Equal("192,169,141", en.Number(192_169_141));
        Assert.Equal("13.2", en.Number(13.2, 1));
        Assert.Equal("15/12 8:00", en.DateTime(Morning));
        Assert.Equal("8/12 20:05", en.DateTime(Evening));
        Assert.Equal("20:05:09", en.Time(Evening, seconds: true));
    }

    [Fact]
    public void Elsewhere_english_puts_the_month_first_and_the_12_hour_clock_says_am_or_pm()
    {
        var en = GameLocale.For("en", region: 2, clock12: true);
        Assert.Equal("12/15 8:00 a.m.", en.DateTime(Morning));
        Assert.Equal("8:05 p.m.", en.Time(Evening));
        Assert.Equal("8:05:09 p.m.", en.Time(Evening, seconds: true));
        Assert.Equal("12:30 a.m.", en.Time(new DateTime(2026, 1, 1, 0, 30, 0)));
        Assert.Equal("12:30 p.m.", en.Time(new DateTime(2026, 1, 1, 12, 30, 0)));
    }

    [Theory]
    [InlineData("de", "1.234.567", "13,2", "15.12. 8:00")]
    [InlineData("fr", "1\u00A0234\u00A0567", "13,2", "15.12 8:00")]
    [InlineData("ja", "1,234,567", "13.2", "12/15 8:00")]
    public void Each_client_language_writes_its_own_way(string language, string number, string @decimal, string moment)
    {
        // The region and clock don't change these languages' text: the game has one way for each.
        var locale = GameLocale.For(language, region: 3, clock12: true);
        Assert.Equal(number, locale.Number(1_234_567));
        Assert.Equal(@decimal, locale.Number(13.2, 1));
        Assert.Equal(moment, locale.DateTime(Morning));
    }

    [Theory]
    [InlineData("en", 3, false)]
    [InlineData("en", 2, true)]
    [InlineData("de", 3, false)]
    [InlineData("fr", 3, false)]
    [InlineData("ja", 1, false)]
    public void Its_culture_writes_the_same_through_dotnets_own_formats(string language, int region, bool clock12)
    {
        // The windows draw with it as the current culture, so "N0", "d", "t", "T" and "g" there follow the game too.
        var locale = GameLocale.For(language, region, clock12);
        Assert.Equal(locale.Number(1_234_567), 1_234_567.ToString("N0", locale.Culture));
        Assert.Equal(locale.Number(13.25, 2), 13.25.ToString("N2", locale.Culture));
        Assert.Equal(locale.DayMonth(Evening), Evening.ToString("d", locale.Culture));
        Assert.Equal(locale.Time(Evening), Evening.ToString("t", locale.Culture));
        Assert.Equal(locale.Time(Evening, seconds: true), Evening.ToString("T", locale.Culture));
        Assert.Equal(locale.DateTime(Evening), Evening.ToString("g", locale.Culture));
    }

    [Fact]
    public void A_number_may_come_with_text_around_it()
    {
        // The game's own row for a bare number is a gil amount: its gil symbol follows.
        var locale = GameLocale.FromSamples("1.234.567\uE049", "13,2 %", "15.12.", "8:05", "20:05");
        Assert.Equal("1.234.567", locale.Number(1_234_567));
    }

    [Fact]
    public void A_moment_of_another_day_says_its_day()
    {
        var en = GameLocale.For("en", region: 3, clock12: false);
        var now = new DateTime(2026, 12, 9, 13, 50, 0);
        Assert.Equal("13:41", en.When(new DateTime(2026, 12, 9, 13, 41, 44), now));
        Assert.Equal("8/12 23:33", en.When(new DateTime(2026, 12, 8, 23, 33, 0), now));
        Assert.Equal("10/12 8:00:05", en.When(new DateTime(2026, 12, 10, 8, 0, 5), now, seconds: true));
    }

    [Fact]
    public void Padded_hours_stay_padded()
    {
        var locale = GameLocale.FromSamples("1,234,567", "13.2", "15/12", "08:05", "20:05");
        Assert.Equal("07:03", locale.Time(new DateTime(2026, 1, 1, 7, 3, 0)));
    }

    [Theory]
    [InlineData("1234567", "13.2", "15/12", "8:05", "20:05")]
    [InlineData("1,234,567", "13", "15/12", "8:05", "20:05")]
    [InlineData("1,234,567", "13.2", "Dec 15", "8:05", "20:05")]
    [InlineData("1,234,567", "13.2", "15/12", "8:05", "8:05")]
    public void Samples_that_dont_read_as_a_convention_are_refused(string number, string @decimal, string dayMonth, string am, string pm) =>
        Assert.Throws<FormatException>(() => GameLocale.FromSamples(number, @decimal, dayMonth, am, pm));

    [Fact]
    public void Text_for_the_assistant_writes_moments_as_iso_8601_with_their_offset()
    {
        var moment = new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);
        var text = ResultText.Time(moment);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d[+-]\d\d:\d\d$", text);
        Assert.Equal(moment, DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
        // A DateTime without a kind is UTC.
        Assert.Equal(moment, DateTimeOffset.Parse(ResultText.Time(new DateTime(2026, 12, 11, 8, 0, 0)), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("1,234,567", ResultText.Number(1_234_567));
    }
}
