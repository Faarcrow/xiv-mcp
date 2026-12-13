using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace XivMcp.Util;

/// <summary>The game's containers by what they are, and the windows that show them.</summary>
internal static class Containers
{
    /// <summary>The four inventory bags.</summary>
    public static readonly InventoryType[] Bags = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    /// <summary>The armoury chest's containers, one per equipment slot (the waist's has been empty since belts went).</summary>
    public static readonly InventoryType[] Armoury =
    [
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody, InventoryType.ArmoryHands,
        InventoryType.ArmoryWaist, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar, InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist, InventoryType.ArmoryRings, InventoryType.ArmorySoulCrystal,
    ];

    /// <summary>
    /// The armoury chest's gear that takes dyes, materia and glamour: without the soul crystals and the waist section (the gear lists
    /// this replaced never read it, and the Fashion planner waits until every container it reads is loaded).
    /// </summary>
    public static readonly InventoryType[] ArmouryGear = [.. Armoury.Where(t => t is not (InventoryType.ArmoryWaist or InventoryType.ArmorySoulCrystal))];

    /// <summary>The saddlebag, and its premium half.</summary>
    public static readonly InventoryType[] Saddlebag =
        [InventoryType.SaddleBag1, InventoryType.SaddleBag2, InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2];

    /// <summary>The open retainer's inventory pages.</summary>
    public static readonly InventoryType[] RetainerPages =
        [InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3, InventoryType.RetainerPage4,
         InventoryType.RetainerPage5, InventoryType.RetainerPage6, InventoryType.RetainerPage7];

    /// <summary>The inventory window, as the player has it set (expanded, large or normal): one of them shows the bags.</summary>
    public static readonly string[] InventoryWindows = ["InventoryExpansion", "InventoryLarge", "Inventory"];

    /// <summary>The open retainer's inventory window (large or normal).</summary>
    public static readonly string[] RetainerInventoryWindows = ["InventoryRetainerLarge", "InventoryRetainer"];
}
