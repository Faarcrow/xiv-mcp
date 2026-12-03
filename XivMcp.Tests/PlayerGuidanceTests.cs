using XivMcp.Maps;

namespace XivMcp.Tests;

public class PlayerGuidanceTests
{
    [Fact]
    public void Walking_names_the_spot_the_zone_and_the_coordinates()
    {
        var text = PlayerGuidance.WalkTo("Summoning Bell", "Limsa Lominsa Lower Decks", 9.04, 11.46);
        Assert.Contains("Summoning Bell", text);
        Assert.Contains("Limsa Lominsa Lower Decks", text);
        Assert.Contains("(9.0, 11.5)", text);
        Assert.Contains("flag", text);
    }

    [Theory]
    [InlineData("inn", "inn room")]
    [InlineData("lifestream", "inn room")]
    [InlineData("fc", "free company house")]
    [InlineData("workshop", "workshop")]
    [InlineData("home", "house")]
    [InlineData("apartment", "apartment")]
    public void Places_are_named(string destination, string expected) => Assert.Contains(expected, PlayerGuidance.GoTo(destination));

    [Fact]
    public void Unknown_places_are_refused() => Assert.Throws<ArgumentException>(() => PlayerGuidance.GoTo("moon"));

    [Theory]
    [InlineData("inn", PlayerGuidance.InnUse, true)]
    [InlineData("inn", PlayerGuidance.HousingInteriorUse, false)]
    [InlineData("lifestream", PlayerGuidance.InnUse, true)]
    [InlineData("fc", PlayerGuidance.HousingInteriorUse, true)]
    [InlineData("home", PlayerGuidance.HousingInteriorUse, true)]
    [InlineData("apartment", PlayerGuidance.HousingInteriorUse, true)]
    [InlineData("workshop", PlayerGuidance.HousingInteriorUse, true)]
    [InlineData("fc", 0u, false)]
    public void A_place_is_reached_by_the_kind_of_area(string destination, uint intendedUse, bool reached) =>
        Assert.Equal(reached, PlayerGuidance.Reached(destination, intendedUse));

    [Fact]
    public void Messages_use_no_contractions()
    {
        var texts = new[]
        {
            PlayerGuidance.WalkTo("Summoning Bell", "Mist", 10, 10),
            PlayerGuidance.OpenShop("Grade 8 Tincture of Strength"),
            PlayerGuidance.FindAppraiser,
            PlayerGuidance.VisitWorld("Exampleworld", "Exampledc", true, true),
            PlayerGuidance.VisitWorld("Nearworld", "Neardc", false, true),
            PlayerGuidance.VisitWorld("Farworld", "Fardc", false, false),
            PlayerGuidance.GoToZone("The Fringes"),
            PlayerGuidance.GoToFlag,
        }.Concat(new[] { "inn", "fc", "workshop", "home", "apartment" }.Select(PlayerGuidance.GoTo));
        // 'd only as a whole ending (you'd), so Ul'dah passes.
        Assert.All(texts, t => Assert.DoesNotMatch(@"(n't|'re|'ve|'ll|'d\b|(it|that|there|what)'s|I'm)", t));
    }

    [Fact]
    public void World_travel_names_the_world_and_how_to_get_there()
    {
        var visit = PlayerGuidance.VisitWorld("Exampleworld", "Exampledc", sameDataCenter: true, sameRegion: true);
        Assert.Contains("Exampleworld", visit);
        Assert.Contains("World Visit", visit);
        // Since patch 7.58 another data center of the region is a World Visit too, picked in its window.
        var near = PlayerGuidance.VisitWorld("Nearworld", "Neardc", sameDataCenter: false, sameRegion: true);
        Assert.Contains("World Visit", near);
        Assert.Contains("Neardc", near);
        Assert.DoesNotContain("Data Center Travel", near);
        var travel = PlayerGuidance.VisitWorld("Farworld", "Fardc", sameDataCenter: false, sameRegion: false);
        Assert.Contains("Farworld", travel);
        Assert.Contains("Fardc", travel);
        Assert.Contains("Data Center Travel", travel);
    }

    [Fact]
    public void The_shop_request_names_the_item() => Assert.Contains("Hi-Potion", PlayerGuidance.OpenShop("Hi-Potion"));

    [Theory]
    [InlineData(131u, 0u, 131u, true)]                                // still in Ul'dah: the plugin ignored the request
    [InlineData(131u, 0u, 979u, false)]                               // reached Empyreum
    [InlineData(979u, PlayerGuidance.HousingAreaUse, 979u, false)]    // already in the district
    [InlineData(980u, PlayerGuidance.HousingInteriorUse, 980u, false)] // already inside the house
    public void A_property_trip_failed_only_when_it_never_left_a_non_housing_zone(uint start, uint use, uint now, bool failed) =>
        Assert.Equal(failed, PlayerGuidance.PropertyTripFailed(start, use, now));
}
