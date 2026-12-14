using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;
using XivMcp.ItemUses;
using XivMcp.Mcp;
using XivMcp.Permissions;
using XivMcp.Shops;

namespace XivMcp.Util;

/// <summary>
/// What a hand-in does with a currency past its cap (S79), shared by deliver_to_grand_company (seals) and turn_in_collectables
/// (scrips): the items the currency buys now, the question in the hand-in's window with "Next time?", the player's saved answer, and
/// the purchase, made with buy_item inside the hand-in's call under an approval for exactly that.
/// </summary>
internal static class OverflowShop
{
    /// <summary>
    /// What the currency buys the character now, with its price per unit: every way to buy an item it pays (the exchanges and the Grand
    /// Company seal exchange) whose only cost is this currency, open to the character (no quest, achievement or rank missing) and sold by
    /// an NPC the story has put up. Framework thread, logged in.
    /// </summary>
    public static Dictionary<uint, long> Sells(uint currency, ItemUseData.Data data)
    {
        var specialIds = ItemUseData.SpecialCurrencies()?.Where(kv => kv.Value == currency).Select(kv => kv.Key).ToList() ?? [];
        var specials = Svc.Data.GetExcelSheet<SpecialShop>();
        var candidates = new HashSet<uint>();
        foreach (var use in data.Index.For(currency, specialIds))
        {
            if (use.Kind == ItemUseKind.GrandCompanyShop) candidates.Add(use.Other);
            else if (use.Kind == ItemUseKind.Exchange && specials.GetRowOrDefault(use.Source) is { } shop && use.Index < shop.Item.Count)
                foreach (var r in shop.Item[(int)use.Index].ReceiveItems)
                    if (r.Item.RowId != 0) candidates.Add(r.Item.RowId);
        }
        var sells = new Dictionary<uint, long>();
        foreach (var item in candidates)
            foreach (var way in Shopping.ShopOffers.For(item, data))
            {
                if (way.Locked is not null || way.Npcs.Count == 0 || way.Costs.Count != 1 || way.Costs[0].ItemId != currency) continue;
                var price = (long)Math.Ceiling(way.Costs[0].Amount / (double)Math.Max(1u, way.Units));
                sells[item] = Math.Min(sells.GetValueOrDefault(item, long.MaxValue), price);
            }
        return sells;
    }

    /// <summary>
    /// How many the player owns: bags and armoury chest, and the saddlebag and every retainer as last seen (the window's "You have",
    /// so 81 Potash on a retainer no longer read 0). Framework thread.
    /// </summary>
    private static int Owned(uint itemId) =>
        Items.CountReceived(itemId)
        + (StorageTracker.Instance?.Get("saddlebag")?.Items.Where(i => i.ItemId == itemId).Sum(i => i.Quantity) ?? 0)
        + (RetainerTracker.Instance?.Get(Svc.PlayerState.ContentId)?.Retainers.SelectMany(r => r.Items.Concat(r.Crystals))
            .Where(i => i.ItemId == itemId).Sum(i => i.Quantity) ?? 0);

    /// <summary>
    /// The items offered for what is past the cap (<see cref="CurrencyOverflow.Options"/>), of those that fit in the bags: items that
    /// sell priced from the past week on the home world, items that don't when the player keeps some. Also the home world, and why no
    /// market data came (the options then hold only what can't be sold).
    /// </summary>
    public static async Task<(List<OverflowBuy> Options, string World, string? NoPrices)> Options(uint currency, long pastCap, ItemUseData.Data data, CancellationToken ct)
    {
        var (shop, world) = await Game.RunLoggedIn(() =>
        {
            var sheet = Svc.Data.GetExcelSheet<Item>();
            var free = Items.FreeBagSlots();
            var list = Sells(currency, data)
                .Where(kv => Items.SlotsNeeded(kv.Key, CurrencyOverflow.ToBuy(pastCap, kv.Value)) <= free)
                .Select(kv => sheet.GetRowOrDefault(kv.Key) is { } row
                    ? new OverflowBuy(kv.Key, kv.Value, !row.IsUntradable && row.ItemSearchCategory.RowId != 0, Owned(kv.Key), row.StackSize > 1)
                    : null)
                .OfType<OverflowBuy>().ToList();
            return (list, Excel.Name(Svc.PlayerState.HomeWorld) ?? "");
        }).ConfigureAwait(false);
        Dictionary<uint, (double AveragePrice, double SoldADay)> sales;
        string? noPrices = null;
        try { sales = await Universalis.WeekOfSales(shop.Where(s => s.Sellable).Select(s => s.ItemId).ToList(), world, ct).ConfigureAwait(false); }
        catch (ToolException e)
        {
            sales = [];
            noPrices = e.Message;
        }
        var priced = shop.Select(s => sales.TryGetValue(s.ItemId, out var w) ? s with { GilEach = w.AveragePrice, SoldADay = w.SoldADay } : s);
        return (CurrencyOverflow.Options(priced, pastCap), world, noPrices);
    }

    /// <summary>The player's saved answer for the currency, or null (asked).</summary>
    public static OverflowChoice? Saved(uint currency) => OverflowChoice.Parse(Decisions.Get(CurrencyOverflow.Key(currency))?.Answer);

    /// <summary>
    /// Why a saved "buy" can't be followed now (the item isn't sold to the character any more, or the bags have no room for what would
    /// be bought), or null. Framework thread.
    /// </summary>
    public static string? WhyNot(OverflowChoice saved, uint currency, long past, ItemUseData.Data data)
    {
        if (saved.Way != OverflowWay.Buy) return null;
        if (!Sells(currency, data).TryGetValue(saved.ItemId, out var price)) return $"{Items.Name(saved.ItemId)} isn't sold to you for {Items.Name(currency)} now";
        return Items.SlotsNeeded(saved.ItemId, CurrencyOverflow.ToBuy(past, price)) > Items.FreeBagSlots() ? $"the bags have no room for {Items.Name(saved.ItemId)}" : null;
    }

    /// <summary>
    /// The two questions about a currency past its cap, in this order: what to use it for (an item each to buy, then lose it, then leave
    /// the items out) and "Next time?" (ask again, picked to start with, or do the same every time). <paramref name="verb"/> is how the
    /// items go: "hand" (in) or "turn" (in). Framework thread.
    /// </summary>
    public static PromptChoice[] Questions(uint currency, long past, List<OverflowBuy> options, string world, string verb)
    {
        var name = Items.Name(currency);
        var rows = options.Select(o =>
        {
            var count = CurrencyOverflow.ToBuy(past, o.Price);
            var item = Items.Name(o.ItemId);
            return ($"Buy {count}x {item}", (IReadOnlyList<PromptCell>)
            [
                new PromptCell(item, o.ItemId, Count: count), PromptText.Number(count * o.Price),
                o.Sellable ? PromptText.Gil((long)Math.Round(o.GilEach ?? 0)) : "can't be sold",
                o.Sellable ? PromptText.Number((long)Math.Round(o.SoldADay ?? 0)) : "", PromptText.Number(o.Held),
            ]);
        }).ToList();
        var many = Items.NameFor(currency, past);
        rows.Add(($"{char.ToUpperInvariant(verb[0])}{verb[1..]} them in, lose {PromptText.Number(past)} {many}", [$"Nothing: {verb} the items in, lose them", PromptText.Number(past), "", "", ""]));
        rows.Add(("Leave them out", ["Nothing: leave those items out for now", "", "", "", ""]));
        return
        [
            new PromptChoice($"What about the {PromptText.Number(past)} {many} past the cap?", rows.Select(r => r.Item1).ToList())
            {
                Columns = [new("Use them for"), new(name, PromptAlign.Right), new($"Sells on {world}", PromptAlign.Right), new("Sold a day", PromptAlign.Right),
                           new("You have", PromptAlign.Right)],
                Rows = rows.Select(r => r.Item2).ToList(),
            },
            new PromptChoice("Next time?", ["Ask me again", "Do the same every time"]) { Default = 0 },
        ];
    }

    /// <summary>The answer to <see cref="Questions"/>' first question.</summary>
    public static OverflowChoice Picked(int pick, List<OverflowBuy> options) =>
        pick < options.Count ? new OverflowChoice(OverflowWay.Buy, options[pick].ItemId)
        : pick == options.Count ? new OverflowChoice(OverflowWay.Lose)
        : new OverflowChoice(OverflowWay.Leave);

    /// <summary>
    /// The answer in words; with <paramref name="past"/> and the item's <paramref name="price"/>, how many to buy. Framework thread.
    /// </summary>
    public static string Describe(OverflowChoice choice, string verb, long? past = null, long price = 0) => choice.Way switch
    {
        OverflowWay.Buy when past is { } p && price > 0 => $"buy {CurrencyOverflow.ToBuy(p, price)} {Items.Name(choice.ItemId)} with them first",
        OverflowWay.Buy => $"buy {Items.Name(choice.ItemId)} with them first",
        OverflowWay.Lose => $"{verb} the items in anyway and lose them",
        _ => "leave those items out",
    };

    /// <summary>Keeps the answer for every time (listed in /xivmcp → Jobs). Framework thread.</summary>
    public static void Keep(uint currency, OverflowChoice choice, string verb) =>
        Decisions.Keep(CurrencyOverflow.Key(currency), choice.Saved, $"{Items.Name(currency)} past the cap: {Describe(choice, verb)}");

    /// <summary>What was bought with the overflow, and how much of the currency it took (measured).</summary>
    public sealed record Spend(string Item, int Quantity, long Spent);

    /// <summary>
    /// Buys <paramref name="count"/> of the item with the currency through buy_item, called inside the hand-in's own call (its permission
    /// applies: Deny refuses) under a spending approval for exactly that, which the hand-in's window gave: it answers buy_item's Ask.
    /// What it took, measured with <paramref name="held"/> (the currency held; framework thread).
    /// </summary>
    public static async Task<Spend> Buy(uint item, int count, long price, uint currency, Func<long> held, ToolArgs args, Func<JobManager> jobs, List<string> steps,
                                        CancellationToken ct)
    {
        var (name, currencyName, before) = await Game.Run(() => (Items.Name(item), Items.Name(currency), held())).ConfigureAwait(false);
        if (count <= 0) return new Spend(name, 0, 0);
        var validFor = TimeSpan.FromHours(1);
        var approval = Approvals.Add($"{currencyName} past the cap: {name}", currency, count * price, [item], validFor, args.Caller?.ApprovalOwner ?? "assistant");
        Approvals.SetAnswer(approval.Id, ApprovalAnswer.Approved, validFor);
        steps.Add($"Buying {count} {name} with {count * price:N0} {currencyName}, so the items past the cap fit.");
        try
        {
            await jobs().CallInside("buy_item", new ToolArgs(new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject { ["item"] = item.ToString(CultureInfo.InvariantCulture), ["quantity"] = count }),
                ["approval"] = approval.Id,
            }) { ApprovedIn = approval.Id }, args, ct).ConfigureAwait(false);
        }
        finally
        {
            Approvals.Revoke(approval.Id);
        }
        var took = before - await Game.Run(held).ConfigureAwait(false);
        steps.Add($"Bought {took / price} {name} for {took:N0} {currencyName}.");
        return new Spend(name, (int)(took / price), took);
    }
}
