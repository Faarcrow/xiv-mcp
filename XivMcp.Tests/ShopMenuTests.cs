using System.Collections.Generic;
using XivMcp.Shops;

namespace XivMcp.Tests;

public class ShopMenuTests
{
    // Syneyhil (Limsa Lominsa Lower Decks): a topic menu first, then the shops behind the chosen topic.
    private static readonly List<string> TopLevel =
        ["Purchase Disciple of the Hand Tools", "Purchase Disciple of the Land Tools", "Purchase Items", "Nothing"];

    private static readonly List<string> HandTools =
        ["Purchase Tools (Lv. 1-9)", "Purchase Tools (Lv. 10-19)", "Purchase Tools (Lv. 20-29)", "Cancel"];

    private static readonly List<string> ShopNames = ["Purchase Disciple of the Hand Tools", "Purchase Tools (Lv. 1-9)"];

    [Fact]
    public void APathIsSplitAtTheArrows()
    {
        Assert.Equal(["Purchase Disciple of the Hand Tools", "Purchase Tools (Lv. 1-9)"],
                     ShopMenu.ParsePath(" Purchase Disciple of the Hand Tools > Purchase Tools (Lv. 1-9) "));
        Assert.Equal(["Purchase Items"], ShopMenu.ParsePath("Purchase Items"));
        Assert.Empty(ShopMenu.ParsePath(null));
        Assert.Empty(ShopMenu.ParsePath("  >  "));
    }

    [Fact]
    public void TheShopNamesLeadThroughATopicMenu()
    {
        var used = new List<string>();
        var first = ShopMenu.Pick(TopLevel, [], ShopNames, used);
        Assert.Equal(0, first?.Index);
        used.Add(first!.Matched!);
        var second = ShopMenu.Pick(HandTools, [], ShopNames, used);
        Assert.Equal(0, second?.Index);
    }

    [Fact]
    public void AMenuOptionForTheFirstLevelFallsBackToTheShopNamesBelowIt()
    {
        // menu_option "Purchase Disciple of the Hand Tools" used to be tried again on the shop list, which doesn't have it.
        List<string> path = ["Purchase Disciple of the Hand Tools"];
        var used = new List<string>();
        var first = ShopMenu.Pick(TopLevel, path, ShopNames, used);
        Assert.Equal(0, first?.Index);
        used.Add(first!.Matched!);
        Assert.Equal(0, ShopMenu.Pick(HandTools, path, ShopNames, used)?.Index);
    }

    [Fact]
    public void APathPicksAnEntryAtEachLevel()
    {
        var path = ShopMenu.ParsePath("Purchase Disciple of the Hand Tools > Purchase Tools (Lv. 10-19)");
        var used = new List<string>();
        var first = ShopMenu.Pick(TopLevel, path, [], used);
        Assert.Equal(0, first?.Index);
        used.Add(first!.Matched!);
        Assert.Equal(1, ShopMenu.Pick(HandTools, path, [], used)?.Index);
    }

    [Fact]
    public void ThePathComesBeforeTheShopNames()
    {
        var path = ShopMenu.ParsePath("Purchase Tools (Lv. 20-29)");
        Assert.Equal(2, ShopMenu.Pick(HandTools, path, ShopNames, [])?.Index);
    }

    [Fact]
    public void ASecondLevelNameAloneDoesNotGuessTheFirstLevel()
    {
        // Three entries look like buying: without a matching name, the caller has to say which.
        Assert.Null(ShopMenu.Pick(TopLevel, ShopMenu.ParsePath("Purchase Tools (Lv. 1-9)"), [], []));
    }

    [Fact]
    public void TheOnlyBuyingEntryIsPickedWithoutNames()
    {
        Assert.Equal(1, ShopMenu.Pick(["Ask about the town", "Purchase Items", "Nothing"], [], [], [])?.Index);
    }

    [Fact]
    public void AnEntryNameIsMatchedByPrefixAndIgnoringCase()
    {
        Assert.Equal(0, ShopMenu.Pick(["Purchase Items (Lv. 1-50)", "Nothing"], ["purchase items"], [], [])?.Index);
    }

    [Fact]
    public void AUsedNameIsNotMatchedAgain()
    {
        // The same text on the next level would loop back into the topic.
        List<string> menu = ["Purchase Disciple of the Hand Tools", "Purchase Tools (Lv. 1-9)"];
        Assert.Equal(1, ShopMenu.Pick(menu, [], ShopNames, ["Purchase Disciple of the Hand Tools"])?.Index);
    }

    // The Itinerant Moogle's talk menu, then his exchanges, as the game data has them in each language (custom/005/
    // CtsEtcVoyagerMoogle_00566 rows A1/A2 and SpecialShop 1769929-1769931).
    public static TheoryData<string, string[], string[]> Moogle => new()
    {
        { "en", ["Exchange irregular tomestones.", "Consult the Mogpendium.", "Cancel"],
                ["Newest Irregular Tomestone Exchange", "Previous Irregular Tomestone Exchange", "Past Irregular Tomestone Exchange", "Cancel"] },
        { "de", ["Ungewöhnliche Allagische Steine tauschen", "Das Mogpendium öffnen", "Abbrechen"],
                ["Ungewöhnliche Allagische Steine (neu)", "Ungewöhnliche Allagische Steine (vorherig)", "Ungewöhnliche Allagische Steine (alt)", "Abbrechen"] },
        { "fr", ["Échanger des mémoquartz inhabituels", "Ouvrir le Guide Mog Mog (objets précieux)", "Annuler"],
                ["Récents mémoquartz inhabituels", "Précédents mémoquartz inhabituels", "Anciens mémoquartz inhabituels", "Annuler"] },
        { "ja", ["希少トームストーンの取引", "だいじなもの「モグモグガイドブック」を開く", "キャンセル"],
                ["最新の希少トームストーンの取引", "前回の希少トームストーンの取引", "以前の希少トームストーンの取引", "キャンセル"] },
    };

    private static readonly string?[] TalkInEnglish = ["Exchange irregular tomestones.", "Consult the Mogpendium.", null];

    private static readonly string?[] ShopsInEnglish =
        ["Newest Irregular Tomestone Exchange", "Previous Irregular Tomestone Exchange", "Past Irregular Tomestone Exchange", null];

    [Theory]
    [MemberData(nameof(Moogle))]
    public void The_talk_menu_is_judged_on_its_English_text_in_every_language(string language, string[] talk, string[] shops)
    {
        var past = shops[2]; // the shop chosen to pay with Mendacity, by its name in the game's language
        var used = new List<string>();
        var first = ShopMenu.Pick(talk, [], [past], used, TalkInEnglish);
        Assert.True(first?.Index == 0, language);
        used.Add(talk[0]);
        Assert.Equal(2, ShopMenu.Pick(shops, [], [past], used, ShopsInEnglish)?.Index);
    }

    [Theory]
    [MemberData(nameof(Moogle))]
    public void Without_English_texts_only_the_English_game_finds_the_talk_entry(string language, string[] talk, string[] shops)
    {
        _ = shops;
        Assert.Equal(language == "en", ShopMenu.Pick(talk, [], [], []) is not null);
    }

    [Theory]
    [MemberData(nameof(Moogle))]
    public void An_English_menu_option_works_in_every_language(string language, string[] talk, string[] shops)
    {
        _ = talk;
        Assert.True(ShopMenu.Pick(shops, ["Past Irregular Tomestone Exchange"], [], [], ShopsInEnglish)?.Index == 2, language);
    }

    [Fact]
    public void A_menu_option_fitting_several_entries_is_not_guessed()
    {
        // German: every exchange starts with the same words.
        string[] shops = ["Ungewöhnliche Allagische Steine (neu)", "Ungewöhnliche Allagische Steine (vorherig)", "Ungewöhnliche Allagische Steine (alt)", "Abbrechen"];
        Assert.Null(ShopMenu.Pick(shops, ["Ungewöhnliche Allagische Steine"], [], []));
        Assert.Equal(2, ShopMenu.Pick(shops, ["Ungewöhnliche Allagische Steine (alt)"], [], [])?.Index);
    }

    [Theory]
    [InlineData(3, 1, 1)]     // gear doesn't stack: one at a time
    [InlineData(150, 99, 99)] // stackable: up to 99 per batch
    [InlineData(20, 999, 20)]
    [InlineData(0, 99, 0)]
    public void BatchSizeDependsOnStacking(int remaining, int stackSize, int expected) =>
        Assert.Equal(expected, ShopMenu.BatchSize(remaining, stackSize, 99));
}
