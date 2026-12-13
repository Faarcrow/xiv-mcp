using XivMcp.Ui;

namespace XivMcp.Tests;

/// <summary>
/// Numbers read out of a game message by its template, in every client language: the retainer sale messages (LogMessage 745, 748)
/// and the mannequin's (6081, 6082), templates as the game data writes them (read with Lumina 2026-12-13).
/// </summary>
public class MessageTemplateTests
{
    private static readonly Dictionary<(uint Row, string Language), string> Templates = new()
    {
        [(745, "en")] = @"<head(<if([lnum3==1],<ennoun(Item,2,lnum2,1,1)>,The <kilo(lnum3,\,)> <ennoun(Item,3,lnum2,lnum3,1)>)>)> you put up for sale in the <sheet(Town,lnum1,0)> markets <if([lnum3==1],has,have)> sold for <kilo(lnum5,\,)> gil (after fees).",
        [(745, "de")] = "Dein Gehilfe hat <if([lnum3==1],<denoun(Item,3,lnum2,1,4,1)>,<kilo(lnum3,.)> <denoun(Item,5,lnum2,2,4,1)>)> auf dem Markt von <sheet(Town,lnum1,0)> für <kilo(lnum4,.)> Gil verkauft.",
        [(745, "fr")] = "Un servant a vendu <kilo(lnum3,<nbsp>)> <frnoun(Item,12,lnum2,lnum3,1)> pour <kilo(lnum5,<nbsp>)> gil<if([lnum5<=1],,s)> à <sheet(Town,lnum1,0)>.",
        [(745, "ja")] = @"<sheet(Town,lnum1,0)>マーケットに<kilo(lnum4,\,)>ギルで出品した<sheet(Item,lnum2,0)>×<kilo(lnum3,\,)>が売れ、<kilo(lnum5,\,)>ギルを入手しました。",
        [(748, "en")] = @"<head(<ennoun(Item,2,lnum2,1,1)>)> you put up for sale in the <sheet(Town,lnum1,0)> markets has sold for <kilo(lnum5,\,)> gil (after fees).",
        [(748, "de")] = "Dein Gehilfe hat <denoun(Item,1,lnum2,1,4,1)> auf dem Markt von <sheet(Town,lnum1,0)> verkauft und <kilo(lnum5,.)> Gil erhalten.",
        [(748, "fr")] = "Un servant a vendu <frnoun(Item,1,lnum2,1,1)> pour <kilo(lnum5,<nbsp>)> gil<if([lnum5<=1],,s)> à <sheet(Town,lnum1,0)>.",
        [(748, "ja")] = @"<sheet(Town,lnum1,0)>マーケットに<kilo(lnum4,\,)>ギルで出品した<sheet(Item,lnum2,0)>が売れ、<kilo(lnum5,\,)>ギルを入手しました。",
        [(6081, "en")] = @"<head(<ennoun(Item,2,lnum1,1,1)>)> you put up for sale on your mannequin has sold for <kilo(lnum2,\,)> gil.",
        [(6081, "fr")] = "<head(<frnoun(Item,2,lnum1,1,1)>)> exposé<if(<sheet(Item,lnum1,6)>,e,)> sur votre mannequin a été vendu<if(<sheet(Item,lnum1,6)>,e,)> pour <kilo(lnum2,<nbsp>)> gil<if([lnum2<=1],,s)>.",
        [(6082, "de")] = "Eine Kleiderpuppe hat mehrere Gegenstände für <kilo(lnum1,.)> Gil verkauft.",
    };

    private static IReadOnlyDictionary<int, long>? Read(uint row, string language, string message) =>
        MessageTemplate.Numbers(MessageTemplate.Parts(Templates[(row, language)]), message);

    [Theory]
    [InlineData(748, "en", "The Dark Matter Cluster you put up for sale in the Limsa Lominsa markets has sold for 12,345 gil (after fees).")]
    [InlineData(748, "de", "Dein Gehilfe hat den Dunkelmaterie-Cluster auf dem Markt von Limsa Lominsa verkauft und 12.345 Gil erhalten.")]
    [InlineData(748, "fr", "Un servant a vendu un amas de matière sombre pour 12\u00A0345 gils à Limsa Lominsa.")]
    [InlineData(748, "fr", "Un servant a vendu un amas de matière sombre pour 12\u202F345 gils à Limsa Lominsa.")]
    [InlineData(748, "ja", "リムサ・ロミンサマーケットに12,500ギルで出品したダークマターが売れ、12,345ギルを入手しました。")]
    [InlineData(745, "en", "The Dark Matter Cluster you put up for sale in the Limsa Lominsa markets has sold for 12,345 gil (after fees).")]
    public void The_gil_a_sale_brought_is_read_in_every_language(uint row, string language, string message) =>
        Assert.Equal(12345, Read(row, language, message)![5]);

    [Theory]
    [InlineData("en", "The 5 Dark Matter Clusters you put up for sale in the Limsa Lominsa markets have sold for 61,725 gil (after fees).", 5)]
    [InlineData("de", "Dein Gehilfe hat 5 Dunkelmaterie-Cluster auf dem Markt von Limsa Lominsa für 61.725 Gil verkauft.", 4)]
    [InlineData("fr", "Un servant a vendu 5 amas de matière sombre pour 61\u00A0725 gils à Limsa Lominsa.", 5)]
    [InlineData("ja", "リムサ・ロミンサマーケットに12,345ギルで出品したダークマター×5が売れ、61,725ギルを入手しました。", 5)]
    public void A_sale_of_several_says_how_many(string language, string message, int gilParam)
    {
        var numbers = Read(745, language, message)!;
        Assert.Equal(5, numbers[3]);
        Assert.Equal(61725, numbers[gilParam]);
    }

    [Fact]
    public void Thousands_of_an_item_are_read_with_their_separator() =>
        Assert.Equal(1200, Read(745, "en", "The 1,200 Bronze Ingots you put up for sale in the Gridania markets have sold for 950,000 gil (after fees).")![3]);

    [Fact]
    public void One_item_of_the_several_message_has_no_quantity() =>
        Assert.False(Read(745, "en", "The Dark Matter Cluster you put up for sale in the Limsa Lominsa markets has sold for 12,345 gil (after fees).")!.ContainsKey(3));

    [Theory]
    [InlineData(6081, "en", "The Dark Matter Cluster you put up for sale on your mannequin has sold for 1,200 gil.", 2)]
    [InlineData(6081, "fr", "L'amas de matière sombre exposé sur votre mannequin a été vendu pour 1\u00A0200 gils.", 2)]
    [InlineData(6082, "de", "Eine Kleiderpuppe hat mehrere Gegenstände für 1.200 Gil verkauft.", 1)]
    public void A_mannequin_sale_is_read(uint row, string language, string message, int gilParam) =>
        Assert.Equal(1200, Read(row, language, message)![gilParam]);

    [Fact]
    public void Small_numbers_have_no_separator() =>
        Assert.Equal(950, Read(748, "en", "The Bronze Ingot you put up for sale in the Gridania markets has sold for 950 gil (after fees).")![5]);

    [Fact]
    public void Another_message_is_not_the_templates()
    {
        Assert.Null(Read(748, "en", "You obtain 12,345 gil."));
        Assert.Null(Read(745, "de", "Dein Gehilfe hat den Dunkelmaterie-Cluster auf dem Markt von Limsa Lominsa verkauft und 12.345 Gil erhalten."));
        Assert.Null(Read(745, "ja", "リムサ・ロミンサマーケットに12,500ギルで出品したダークマターが売れ、12,345ギルを入手しました。"));
    }

    [Fact]
    public void A_template_read_payload_by_payload_reads_the_same()
    {
        // The plugin reads a LogMessage row payload by payload: text as text, each macro through Macro.
        TemplatePart[] parts = [new TextPart("Un servant a vendu "), MessageTemplate.Macro("<kilo(lnum3,<nbsp>)>"), new TextPart(" "),
                                MessageTemplate.Macro("<frnoun(Item,12,lnum2,lnum3,1)>"), new TextPart(" pour "), MessageTemplate.Macro("<kilo(lnum5,<nbsp>)>"),
                                new TextPart(" gil"), MessageTemplate.Macro("<if([lnum5<=1],,s)>"), new TextPart(" à "), MessageTemplate.Macro("<sheet(Town,lnum1,0)>"), new TextPart(".")];
        var numbers = MessageTemplate.Numbers(parts, "Un servant a vendu 5 amas de matière sombre pour 61\u00A0725 gils à Limsa Lominsa.")!;
        Assert.Equal(5, numbers[3]);
        Assert.Equal(61725, numbers[5]);
    }

    [Theory]
    [InlineData(@"<kilo(lnum5,\,)>", 5, ",")]
    [InlineData("<kilo(lnum4,.)>", 4, ".")]
    [InlineData("<kilo(lnum5,<nbsp>)>", 5, "\u00A0")]
    public void Kilo_macros_say_which_number_and_its_separator(string macro, int param, string separator) =>
        Assert.Equal(new NumberPart(param, separator), MessageTemplate.Macro(macro));

    [Fact]
    public void An_if_macro_is_a_choice_of_its_two_texts()
    {
        var choice = Assert.IsType<ChoicePart>(MessageTemplate.Macro("<if([lnum5<=1],,s)>"));
        Assert.Empty(choice.One);
        Assert.Equal(new TextPart("s"), Assert.Single(choice.Other));
    }

    [Theory]
    [InlineData("<sheet(Town,lnum1,0)>")]
    [InlineData("<ennoun(Item,2,lnum2,1,1)>")]
    [InlineData("<kilo(lnum5)>")]
    [InlineData("not a macro")]
    public void Other_macros_read_as_anything(string macro) => Assert.IsType<AnyPart>(MessageTemplate.Macro(macro));
}
