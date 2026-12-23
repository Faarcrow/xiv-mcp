using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using XivMcp.Inventory;
using XivMcp.ItemUses;
using XivMcp.Mcp;
using XivMcp.Util;
using SourceType = XivMcp.Util.Teamcraft.SourceType;

namespace XivMcp.Tools;

/// <summary>What an item is good for: the reverse of get_item_sources, from the client's own game data.</summary>
internal static class ItemUseTools
{
    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "get_item_uses",
            Description = "Shows what an item is for (exchanges, recipes, turn-ins, quests) and if it can be sold, traded or discarded.\n" +
                          "From the game's own data, also logged out (except which scrip an exchange takes, known once a character logged " +
                          "in this session): exchanges that take it as payment (tomestone, scrip, seal and irregular tomestone shops, " +
                          "item-for-item trades), the Grand Company seal exchange, recipes it goes into, Free Company workshop projects, " +
                          "collectable turn-ins, crafting leves, custom deliveries, Skybuilders' deliveries, Grand Company supply and " +
                          "provisioning missions, aquariums and quest hand-ins (read from quest scripts: best effort). With 'Online lookups' " +
                          "also what it desynthesizes or reduces into (Teamcraft). Also its facts: vendor price, tradable, market board, " +
                          "desynthesis, reduction, discardable, and for an unlock item whether it is learned. Uses are grouped by kind with " +
                          "totals; 'more' counts what a later page (offset) holds. 'notChecked' lists what wasn't looked at: no uses here " +
                          "doesn't mean useless. Kinds: " + string.Join(", ", ItemUsePages.AllNames) + ".",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "item": { "type": "string", "description": "Item name or id." },
                    "kinds": { "type": "array", "items": { "type": "string" }, "description": "Only these kinds of use, e.g. [\"exchange\", \"recipe\"] (default: all)." },
                    "limit": { "type": "integer", "description": "Entries per kind (default 10, max 100)." },
                    "offset": { "type": "integer", "description": "Entries of each kind to skip, for the next page (default 0)." }
                  },
                  "required": ["item"]
                }
                """,
            Handler = async (args, ct) =>
            {
                var kinds = new List<ItemUseKind>();
                foreach (var name in args.StringList("kinds"))
                    kinds.Add(ItemUsePages.Parse(name) ?? throw new ToolException($"Unknown kind '{name}'. Kinds: {string.Join(", ", ItemUsePages.AllNames)}."));
                var limit = args.Int("limit", 10, 1, 100);
                var offset = args.Int("offset", 0, 0);
                var online = config.AllowOnlineData;

                var (item, specialIds, scripsKnown) = await Game.Run(() =>
                {
                    var row = Items.Resolve(args.String("item") ?? throw new ToolException("'item' is required."), ItemMatch.Partial);
                    var specials = ItemUseData.SpecialCurrencies();
                    return (row, specials?.Where(kv => kv.Value == row.RowId).Select(kv => kv.Key).ToList() ?? [], specials is not null);
                }).ConfigureAwait(false);
                var data = await ItemUseData.Get(ct).ConfigureAwait(false);
                var uses = data.Index.For(item.RowId, specialIds).ToList();

                string? onlineProblem = null;
                if (online && (kinds.Count == 0 || kinds.Contains(ItemUseKind.Desynthesis) || kinds.Contains(ItemUseKind.Reduction)))
                {
                    try
                    {
                        var results = await Teamcraft.ResultsOf(ct).ConfigureAwait(false);
                        foreach (var (type, result) in results.GetValueOrDefault(item.RowId) ?? [])
                            uses.Add(new ItemUse(type == SourceType.Desynths ? ItemUseKind.Desynthesis : ItemUseKind.Reduction, 0, 0, 0, result));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        onlineProblem = ex.Message;
                    }
                }

                // Exchanges some NPC opens first: those without one are mostly old or unused rows.
                uses = uses.OrderBy(u => u.Kind == ItemUseKind.Exchange && data.Catalog.NpcsOf(u.Source).Count == 0 ? 1 : 0).ToList();
                var groups = ItemUsePages.Page(uses, kinds, limit, offset);
                return await Game.Run(() => (object?)new
                {
                    item = new { id = item.RowId, name = item.Name.ExtractText() },
                    facts = Facts(item),
                    uses = groups.ToDictionary(g => ItemUsePages.Name(g.Kind), g => (object)new
                    {
                        total = g.Total,
                        more = g.More > 0 ? g.More : (int?)null,
                        entries = g.Shown.Select(u => Describe(u, data)).ToList(),
                    }),
                    none = groups.Count == 0
                        ? (offset > 0 ? "Nothing on this page." : "The game data lists no use of this item among the kinds checked; see notChecked before calling it useless.")
                        : null,
                    morePages = groups.Any(g => g.More > 0) ? $"Some kinds have more entries: ask again with offset {offset + limit} (or a higher limit) to see them." : null,
                    @checked = ItemUsePages.Checked(online && onlineProblem is null),
                    notChecked = ItemUsePages.NotChecked(online && onlineProblem is null, scripsKnown),
                    onlineProblem,
                }).ConfigureAwait(false);
            },
        };
    }

    /// <summary>
    /// The item's uses that are still open to this player: without exchanges no NPC opens (mostly old or unused rows) and quests done
    /// for good. Framework thread.
    /// </summary>
    internal static List<ItemUse> Open(uint itemId, ItemUseData.Data data) => data.Index.For(itemId, []).Where(u => u.Kind switch
    {
        ItemUseKind.Exchange => data.Catalog.NpcsOf(u.Source).Count > 0,
        ItemUseKind.Quest => QuestDone(u.Source) != true || Repeatable(u.Source) == true,
        _ => true,
    }).ToList();

    private static object Facts(Item item)
    {
        var loggedIn = Svc.ClientState.IsLoggedIn;
        var unlockable = loggedIn && Svc.Unlocks.IsItemUnlockable(item);
        return new
        {
            vendorPrice = item.PriceLow > 0 ? item.PriceLow : (uint?)null,
            sellsToVendor = item.PriceLow > 0,
            tradable = !item.IsUntradable,
            marketBoard = item.ItemSearchCategory.RowId != 0,
            desynthesizable = item.Desynth > 0,
            reducible = item.AetherialReduce > 0,
            discardable = !item.IsIndisposable,
            unique = item.IsUnique ? true : (bool?)null,
            usable = item.ItemAction.RowId != 0 ? true : (bool?)null,
            learned = unlockable ? Svc.Unlocks.IsItemUnlocked(item) : (bool?)null,
            learnedNote = unlockable && Svc.Unlocks.IsItemUnlocked(item) ? "Already learned: using it again does nothing." : null,
        };
    }

    // ------------------------------------------------------------------ one use, described (framework thread: names and live state)

    private static object Describe(ItemUse u, ItemUseData.Data data) => u.Kind switch
    {
        ItemUseKind.Exchange => Exchange(u, data),
        ItemUseKind.GrandCompanyShop => GcShop(u),
        ItemUseKind.Recipe => Recipe(u),
        ItemUseKind.FcWorkshop => Workshop(u),
        ItemUseKind.Collectable => Collectable(u),
        ItemUseKind.Leve => Leve(u),
        ItemUseKind.CustomDelivery => CustomDelivery(u),
        ItemUseKind.Skybuilders => Skybuilders(u),
        ItemUseKind.GrandCompanySupply => new
        {
            mission = u.Index < 8 ? "supply" : "provisioning",
            level = u.Source,
            amount = u.Amount,
        },
        ItemUseKind.Aquarium => new
        {
            size = u.Amount,
            water = Svc.Data.GetExcelSheet<AquariumWater>().GetRowOrDefault(u.Other)?.Name.ExtractText(),
        },
        ItemUseKind.Quest => QuestHandIn(u),
        ItemUseKind.RelicTrade => new
        {
            gives = new { id = u.Other, name = Items.Name(u.Other), amount = Svc.Data.GetExcelSheet<AnimaWeapon5TradeItem>().GetRowOrDefault(u.Source)?.ReceiveQuantity },
            amount = u.Amount,
            what = "Crystal Sand for the Heavensward relic (Anima) weapons, traded at an NPC",
        },
        _ => new { gives = ItemRef(u.Other) },
    };

    private static object ItemRef(uint id) => new { id, name = Items.Name(id) };

    private static object Exchange(ItemUse u, ItemUseData.Data data)
    {
        var shop = Svc.Data.GetExcelSheet<SpecialShop>().GetRow(u.Source);
        var entry = shop.Item[(int)u.Index];
        var quest = entry.Quest.RowId != 0 ? entry.Quest.RowId : shop.Quest.RowId;
        var all = data.Catalog.NpcsOf(shop.RowId);
        // Logged in, NPCs the story has not put up for the player yet are told apart (logged out, nothing says).
        var loggedIn = Svc.ClientState.IsLoggedIn;
        var npcs = loggedIn ? all.Where(n => Npcs.Live(n, Npcs.Quests)).ToList() : all;
        var notThere = loggedIn ? all.Select(n => Npcs.NotThere(n, Npcs.Quests)).OfType<string>().ToList() : [];
        return new
        {
            shop = shop.Name.ExtractText() is { Length: > 0 } n ? n : null,
            shopId = shop.RowId,
            gives = entry.ReceiveItems.Where(r => r.Item.RowId != 0)
                .Select(r => new { id = r.Item.RowId, name = Items.Name(r.Item.RowId), amount = r.ReceiveCount, hq = r.ReceiveHq ? true : (bool?)null }).ToList(),
            costs = entry.ItemCosts.Where(c => c.ItemCost.RowId != 0 && (c.CurrencyCost > 0 || c.CollectabilityCost > 0)).Select(c =>
            {
                var id = ItemUseData.CostItem(c.CostType, c.ItemCost.RowId, data);
                return new
                {
                    id,
                    name = id != 0 ? Items.Name(id) : "a special currency",
                    amount = c.CurrencyCost,
                    hq = ExchangeCosts.IsHq(c.CostType) ? true : (bool?)null,
                    minCollectability = c.CollectabilityCost > 0 ? c.CollectabilityCost : (ushort?)null,
                };
            }).ToList(),
            npcs = npcs.Count > 0 ? npcs.Take(3).Select(id => new { npc = Npcs.Name(id), npcId = id }).ToList() : null,
            npcsLeftOut = npcs.Count > 3 ? npcs.Count - 3 : (int?)null,
            notThere = notThere.Count > 0 ? notThere : null,
            npcNote = all.Count == 0 ? "No NPC that opens this exchange was found in the game data." : null,
            needsQuest = quest != 0 ? new { id = quest, name = QuestName(quest), done = QuestDone(quest), repeatable = Repeatable(quest) } : null,
            needsAchievement = entry.AchievementUnlock.RowId != 0 ? Excel.Ref(entry.AchievementUnlock) : null,
        };
    }

    private static object GcShop(ItemUse u)
    {
        var category = Svc.Data.GetExcelSheet<GCScripShopCategory>().GetRowOrDefault(u.Source);
        var row = Svc.Data.GetSubrowExcelSheet<GCScripShopItem>().TryGetRow(u.Source, out var rows) && u.Index < rows.Count ? rows[(int)u.Index] : (GCScripShopItem?)null;
        return new
        {
            gives = ItemRef(u.Other),
            seals = u.Amount,
            grandCompany = category is { } c ? Excel.Name(c.GrandCompany) : null,
            rank = row?.RequiredGrandCompanyRank.RowId,
        };
    }

    private static object Recipe(ItemUse u)
    {
        var recipe = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Recipe>().GetRowOrDefault(u.Source);
        var job = recipe is { } r ? Svc.Data.GetExcelSheet<ClassJob>().GetRowOrDefault(r.CraftType.RowId + 8) : null;
        return new
        {
            makes = ItemRef(u.Other),
            amount = u.Amount,
            job = job?.Abbreviation.ExtractText(),
            level = recipe?.RecipeLevelTable.ValueNullable?.ClassJobLevel,
            recipeId = u.Source,
        };
    }

    private static object Workshop(ItemUse u) => u.Flags.HasFlag(ItemUseFlags.Draft)
        ? new { draft = Svc.Data.GetExcelSheet<CompanyCraftDraft>().GetRowOrDefault(u.Source)?.Name.ExtractText(), project = (object?)null, amount = u.Amount }
        : new { draft = (string?)null, project = (object?)ItemRef(u.Other), amount = u.Amount };

    private static object Collectable(ItemUse u)
    {
        var shop = Svc.Data.GetExcelSheet<CollectablesShop>().GetRowOrDefault(u.Source);
        var row = Svc.Data.GetSubrowExcelSheet<CollectablesShopItem>().TryGetRow(u.Index, out var rows) && u.Other < rows.Count ? rows[(int)u.Other] : (CollectablesShopItem?)null;
        var rewardRow = row?.CollectablesShopRewardScrip.RowId ?? 0;
        object? reward = null;
        if (shop?.RewardType == 2 && Svc.Data.GetExcelSheet<CollectablesShopRewardItem>().GetRowOrDefault(rewardRow) is { } item)
            reward = new { item = ItemRef(item.Item.RowId), low = item.RewardLow, mid = item.RewardMid, high = item.RewardHigh };
        else if (Svc.Data.GetExcelSheet<CollectablesShopRewardScrip>().GetRowOrDefault(rewardRow) is { } scrip)
            reward = new { item = ItemRef(ItemUseData.ItemOfSpecialId(scrip.Currency)), low = scrip.LowReward, mid = scrip.MidReward, high = scrip.HighReward };
        return new
        {
            // The appraisers' shops are only named in Japanese in the game data.
            turnIn = shop?.RewardType == 1 ? "Collectable Appraiser" : shop?.Name.ExtractText(),
            levels = row is { } r ? $"{r.LevelMin}-{r.LevelMax}" : null,
            reward,
            needsQuest = shop?.Quest.RowId is { } q and not 0 ? new { id = q, name = QuestName(q), done = QuestDone(q) } : null,
        };
    }

    private static object Leve(ItemUse u)
    {
        var leve = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Leve>().GetRowOrDefault(u.Source);
        return new
        {
            leve = leve?.Name.ExtractText(),
            level = leve?.ClassJobLevel,
            job = leve is { } l ? Excel.Name(l.ClassJobCategory) : null,
            amount = u.Amount,
        };
    }

    private static object CustomDelivery(ItemUse u)
    {
        var client = Svc.Data.GetExcelSheet<SatisfactionNpc>().GetRowOrDefault(u.Source);
        var name = client?.Npc.ValueNullable?.Singular.ExtractText();
        return new
        {
            client = name is { Length: > 0 } ? Game.TitleCase(name) : null,
            rank = u.Index,
            bonus = u.Flags.HasFlag(ItemUseFlags.Bonus) ? true : (bool?)null,
        };
    }

    private static object Skybuilders(ItemUse u)
    {
        var row = Svc.Data.GetExcelSheet<HWDCrafterSupply>().GetRowOrDefault(u.Source);
        var param = row is { } r && u.Index < r.HWDCrafterSupplyParams.Count ? r.HWDCrafterSupplyParams[(int)u.Index] : (HWDCrafterSupply.HWDCrafterSupplyParamsStruct?)null;
        return new
        {
            // One row per crafter, Carpenter first.
            job = Svc.Data.GetExcelSheet<ClassJob>().GetRowOrDefault(7 + u.Source)?.Abbreviation.ExtractText(),
            level = param is { } p ? $"{p.Level}-{p.LevelMax}" : null,
            phase = param?.TermName.ValueNullable?.Name.ExtractText(),
        };
    }

    private static object QuestHandIn(ItemUse u)
    {
        var repeatable = Repeatable(u.Source);
        return new
        {
            quest = QuestName(u.Source),
            questId = u.Source,
            done = QuestDone(u.Source),
            accepted = QuestAccepted(u.Source),
            repeatable,
            note = "Read from the quest's script: the quest asks for it at some step (best effort)." +
                   (repeatable == true ? " The quest can be taken again after it is done (relic weapon steps: once per weapon), so done does not mean the item is no longer needed." : ""),
        };
    }

    private static bool? Repeatable(uint quest) => Svc.Data.GetExcelSheet<Quest>().GetRowOrDefault(quest)?.IsRepeatable == true ? true : null;

    private static string? QuestName(uint quest) => Excel.QuestName(quest);

    private static bool? QuestDone(uint quest) => Svc.ClientState.IsLoggedIn ? QuestManager.IsQuestComplete(quest) : null;

    private static unsafe bool? QuestAccepted(uint quest) =>
        Svc.ClientState.IsLoggedIn && QuestManager.Instance() != null ? QuestManager.Instance()->IsQuestAccepted((ushort)(quest & 0xFFFF)) : null;
}
