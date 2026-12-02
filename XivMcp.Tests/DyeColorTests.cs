using XivMcp.Gear;

namespace XivMcp.Tests;

public class DyeColorTests
{
    // A German client's colors, with their English names (as fashion report guides name them), from the game's Stain sheet.
    private static readonly DyeColor[] German =
    [
        new(6, "Rußschwarz", "Soot Black"),
        new(29, "Kastanienbraun", "Chestnut Brown"),
        new(58, "Türkis", "Turquoise Green"),
        new(102, "Rabenschwarz", "Jet Black"),
    ];

    [Fact]
    public void A_color_is_found_by_its_name_in_the_clients_language()
    {
        Assert.Equal(29u, DyeColors.Find(German, "Kastanienbraun").Id);
        Assert.Equal(29u, DyeColors.Find(German, "kastanien").Id);
    }

    [Fact]
    public void A_color_is_found_by_its_english_name_on_any_client()
    {
        Assert.Equal(58u, DyeColors.Find(German, "Turquoise Green").Id);
        Assert.Equal(6u, DyeColors.Find(German, "soot black").Id);
        Assert.Equal(29u, DyeColors.Find(German, "Chestnut").Id);
    }

    [Fact]
    public void A_part_matching_several_colors_asks_for_the_full_name()
    {
        Assert.Throws<ArgumentException>(() => DyeColors.Find(German, "schwarz"));
        Assert.Throws<ArgumentException>(() => DyeColors.Find(German, "Black"));
        Assert.Throws<ArgumentException>(() => DyeColors.Find(German, "Mauve"));
    }

    [Fact]
    public void On_an_english_client_both_names_are_the_same()
    {
        DyeColor[] english = [new(6, "Soot Black", "Soot Black"), new(102, "Jet Black", "Jet Black")];
        Assert.Equal(102u, DyeColors.Find(english, "Jet Black").Id);
    }
}
