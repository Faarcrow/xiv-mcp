using XivMcp.Inventory;

namespace XivMcp.Tests;

public class ItemPluralTests
{
    [Theory]
    [InlineData("Black Copper Gil", "black copper gil", "Black Copper Gil")]
    [InlineData("Storm Seal", "Storm Seals", "Storm Seals")]
    [InlineData("Grade 5 Dark Matter", "grade 5 dark matter", "Grade 5 Dark Matter")]
    [InlineData("Maelstrom Aetheryte Ticket", "Maelstrom aetheryte tickets", "Maelstrom Aetheryte Tickets")]
    [InlineData("Pot of Jam", "pots of jam", "Pots of Jam")]
    [InlineData("Wolf Mark", "", "Wolf Mark")]
    public void The_plural_takes_the_names_capitals(string name, string plural, string cased) => Assert.Equal(cased, ItemPlural.Cased(name, plural));
}
