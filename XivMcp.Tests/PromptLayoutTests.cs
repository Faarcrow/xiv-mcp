using System.Linq;
using XivMcp.Permissions;
using Xunit;

namespace XivMcp.Tests;

public class PromptLayoutTests
{
    private static void Near(float expected, float actual) => Assert.InRange(actual, expected - 0.5f, expected + 0.5f);

    [Fact]
    public void Text_that_fits_shares_the_room_left_equally()
    {
        var fit = PromptLayout.Columns([200, 30, 120], [80, 30, 60], room: 500);
        Assert.False(fit.TooWide);
        Assert.Equal([250f, 80f, 170f], fit.Widths);
    }

    [Fact]
    public void Too_wide_text_shrinks_the_widest_text_columns_first_and_numbers_never()
    {
        // A shop list: Item and Pay with wrap; Qty, Cost and You have are numbers (their minimum is their width).
        float[] natural = [420, 30, 300, 40, 60];
        var fit = PromptLayout.Columns(natural, [140, 30, 160, 40, 60], room: 700);
        Assert.False(fit.TooWide);
        Near(700, fit.Widths.Sum());
        Near(285, fit.Widths[0]);
        Near(285, fit.Widths[2]);
        Assert.Equal([30f, 40f, 60f], new[] { fit.Widths[1], fit.Widths[3], fit.Widths[4] });
    }

    [Fact]
    public void A_narrow_text_column_keeps_its_width_while_a_wide_one_shrinks()
    {
        var fit = PromptLayout.Columns([500, 100, 50], [80, 60, 50], room: 400);
        Near(250, fit.Widths[0]);
        Assert.Equal(100f, fit.Widths[1]);
    }

    [Fact]
    public void No_column_shrinks_below_its_longest_word()
    {
        var fit = PromptLayout.Columns([400, 400, 50], [300, 120, 50], room: 500);
        Assert.False(fit.TooWide);
        Assert.Equal(300f, fit.Widths[0]);
        Near(150, fit.Widths[1]);
    }

    [Fact]
    public void A_long_number_cell_squeezes_nothing_to_nothing()
    {
        // What broke a 29-item shop list: a total spelling out twelve currencies in the Cost column, wider than the window. The text
        // columns keep their longest word instead of collapsing, and the table says it is too wide (it scrolls sideways).
        var fit = PromptLayout.Columns([260, 30, 220, 1600, 60], [150, 30, 140, 1600, 60], room: 760);
        Assert.True(fit.TooWide);
        Assert.Equal([150f, 30f, 140f, 1600f, 60f], fit.Widths);
    }

    [Fact]
    public void No_columns_no_widths() => Assert.Empty(PromptLayout.Columns([], [], 100).Widths);
}
