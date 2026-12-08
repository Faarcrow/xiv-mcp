using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Shops;
using XivMcp.Tools;
using XivMcp.Util;
using static XivMcp.Shopping.ShopUi;

namespace XivMcp.Shopping;

/// <summary>
/// One kind of shop window. Every kind has the same steps: show the page that lists the item (scrip exchange pages, seal exchange
/// tabs), read the live rows and costs where the window has them, buy, close. Supporting another kind of shop means one more class
/// here, listed in <see cref="ShopWindows.All"/>. Framework thread unless async.
/// </summary>
internal interface IShopWindow
{
    /// <summary>The window's (addon's) name.</summary>
    string Name { get; }

    /// <summary>Paid with gil (a merchant's shop).</summary>
    bool PaysGil { get; }

    /// <summary>Shows the page or tab that lists the item; <paramref name="shops"/> are the shops (row ids) chosen to buy it from.</summary>
    Task Show(uint itemId, IReadOnlyList<uint> shops, List<string> steps, CancellationToken ct);

    /// <summary>The rows that give the item, with their live costs where the window shows them (empty when it doesn't).</summary>
    List<ExchangeRow> Rows(uint itemId);

    /// <summary>Asks the window to buy; <paramref name="payWith"/> picks the row paid that way. Returns an error text, or null when sent.</summary>
    string? Buy(uint itemId, int quantity, IReadOnlyCollection<uint>? payWith);

    void Close();
}

internal static class ShopWindows
{
    public static readonly IShopWindow[] All =
    [
        new GilShopWindow(), new ExchangeWindow("ShopExchangeItem"), new ExchangeWindow("ShopExchangeCurrency"), new ScripExchangeWindow(),
        new SealExchangeWindow(), new CreditShopWindow(),
    ];

    /// <summary>The shop window that is open, or null.</summary>
    public static IShopWindow? Open() => All.FirstOrDefault(w => Visible(w.Name));
}

/// <summary>A merchant's gil shop (Shop): its values list the item ids from 441 (count at 2); buying is (0, row, quantity, 0).</summary>
internal sealed class GilShopWindow : IShopWindow
{
    public string Name => "Shop";
    public bool PaysGil => true;

    public Task Show(uint itemId, IReadOnlyList<uint> shops, List<string> steps, CancellationToken ct) => Task.CompletedTask;

    public List<ExchangeRow> Rows(uint itemId) => [];

    public unsafe string? Buy(uint itemId, int quantity, IReadOnlyCollection<uint>? payWith)
    {
        if (!Visible(Name)) return "The shop window closed.";
        var shop = Addon(Name);
        var count = (int)Value(shop, 2);
        for (var i = 0; i < count; i++)
            if (Value(shop, 14 + 427 + i) == itemId)
            {
                Fire(shop, true, 0, i, quantity, 0);
                return null;
            }
        return "The item is not in this gil shop's list (wrong vendor or the item isn't unlocked for you yet).";
    }

    public unsafe void Close() => Fire(Addon(Name), true, -1);
}

/// <summary>
/// The common exchange windows (ShopExchangeItem, ShopExchangeCurrency): rows from the shop agent, which keeps three costs per row with
/// what the player holds; a tomestone window (ShopExchangeCurrency) leaves those empty and shows them itself. Buying is (0, row, quantity, 0).
/// </summary>
internal sealed class ExchangeWindow(string name) : IShopWindow
{
    public string Name => name;
    public bool PaysGil => false;

    public Task Show(uint itemId, IReadOnlyList<uint> shops, List<string> steps, CancellationToken ct) => Task.CompletedTask;

    public unsafe List<ExchangeRow> Rows(uint itemId)
    {
        var result = new List<ExchangeRow>();
        if (!Visible(Name)) return result;
        var agent = (AgentShop*)AgentModule.Instance()->GetAgentByInternalId(AgentId.Shop);
        if (agent == null || agent->ItemReceive == null) return result;
        var rows = agent->ItemReceiveSpan;
        var costs = agent->ItemCostSpan;
        var known = costs.Length >= rows.Length * 3;
        var window = Addon(Name);
        for (var i = 0; i < rows.Length; i++)
        {
            if (rows[i].ItemId != itemId) continue;
            var list = new List<ExchangeCost>();
            for (var c = i * 3; known && c < i * 3 + 3; c++)
                if (costs[c].ItemId != 0) list.Add(ExchangeCost.FromAgent(costs[c].ItemId, costs[c].ItemCount, costs[c].OwnedItemCount));
            if (list.Count == 0 && Name == "ShopExchangeCurrency" && CurrencyWindowCost(window, i, itemId) is { } cost) list.Add(cost);
            result.Add(new ExchangeRow(i, list));
        }
        return result;
    }

    /// <summary>
    /// A currency exchange window (tomestones, Allied Seals) is paid in one currency for every row and does not fill the shop agent's
    /// costs: the window has how much the player holds (value 86), the currency's name (88), each row's name (90 + row) and price
    /// (456 + row), as read 2026-12-03 at Hismena's Poetics exchange and the Hunt Billmaster's Allied Seals (the values before 84 are
    /// its job filter). Null unless the row's name is the item's and the currency's name is an item's, so another layout is not misread.
    /// </summary>
    /// <summary>Where a currency window has the name of its first row (row n at this + n).</summary>
    private const int CurrencyRowNameIndex = 90;

    /// <summary>Currency names already looked up (a scan of every item name), by name.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, uint> CurrencyIds = new(StringComparer.OrdinalIgnoreCase);

    private static unsafe ExchangeCost? CurrencyWindowCost(AtkUnitBase* window, int row, uint itemId)
    {
        const int HeldIndex = 86, CurrencyNameIndex = 88, NameIndex = CurrencyRowNameIndex, PriceIndex = 456;
        if (PriceIndex + row >= window->AtkValuesCount) return null;
        if (Text(window, NameIndex + row) is not { } rowName || !rowName.Equals(Items.Name(itemId), StringComparison.OrdinalIgnoreCase)) return null;
        if (Text(window, CurrencyNameIndex)?.Trim() is not { Length: > 0 } currencyName) return null;
        if (CurrencyIds.GetOrAdd(currencyName, n => Svc.Data.GetExcelSheet<Item>().FirstOrDefault(i => i.Name.ExtractText().Equals(n, StringComparison.OrdinalIgnoreCase)).RowId)
            is var currency && currency == 0) return null;
        return new ExchangeCost(currency, Value(window, PriceIndex + row), Value(window, HeldIndex));
    }

    public unsafe string? Buy(uint itemId, int quantity, IReadOnlyCollection<uint>? payWith)
    {
        if (!Visible(Name)) return "The shop window closed.";
        if (ExchangeRows.Pick(Rows(itemId), payWith) is not { } row) return $"The item is not in this exchange ({Name}), not paid that way.";
        // The currency window lists its rows itself (a job filter can hide some): buy only where its row shows the item.
        if (Name == "ShopExchangeCurrency" && Text(Addon(Name), CurrencyRowNameIndex + row.Index) is { } shown &&
            !shown.Equals(Items.Name(itemId), StringComparison.OrdinalIgnoreCase))
            return $"The exchange shows {shown} where {Items.Name(itemId)} should be (a filter may be set in the window), so nothing was bought.";
        Fire(Addon(Name), true, 0, row.Index, quantity, 0);
        return null;
    }

    public unsafe void Close() => Addon(Name)->Close(true);
}

/// <summary>
/// The scrip exchange with pages and sub-pages (InclusionShop): the item rows are values from 300 in steps of 18 (count at 298); the
/// page dropdown is command 12, a sub-page 13, buying 14 with (row, quantity).
/// </summary>
internal sealed class ScripExchangeWindow : IShopWindow
{
    public string Name => "InclusionShop";
    public bool PaysGil => false;

    private static unsafe int Row(uint itemId)
    {
        var addon = Addon("InclusionShop");
        if (addon == null) return -1;
        var count = (int)Value(addon, 298);
        for (var i = 0; i < count; i++)
            if (Value(addon, 300 + i * 18) == itemId) return i;
        return -1;
    }

    private static unsafe string? PageText(int index) => Text(Addon("InclusionShop"), index);

    /// <summary>
    /// Selects the page and sub-page that show the item: the window's categories leading to a shop that sells it first, then the
    /// sub-page named after that shop (the window names its sub-pages after the shops).
    /// </summary>
    public async Task Show(uint itemId, IReadOnlyList<uint> shops, List<string> steps, CancellationToken ct)
    {
        if (await Game.Run(() => Row(itemId) >= 0).ConfigureAwait(false)) return;
        var (names, likely) = await Game.Run(() => ShopNames(shops)).ConfigureAwait(false);
        var categories = await Game.Run(() => ExchangePages.Categories(PageText)).ConfigureAwait(false);
        var order = Enumerable.Range(0, categories.Count).OrderBy(p => likely.Contains(categories[p].Trim()) ? 0 : 1).ToList();
        foreach (var page in order)
        {
            await Game.Run(() => { SelectPage(page); return true; }).ConfigureAwait(false);
            await Task.Delay(700, ct).ConfigureAwait(false);
            if (await Game.Run(() => Row(itemId) >= 0).ConfigureAwait(false))
            {
                steps.Add($"Exchange page \"{categories[page]}\".");
                return;
            }
            var subPages = await Game.Run(() => ExchangePages.SubPages(PageText)).ConfigureAwait(false);
            if (ExchangePages.SubPageOf(subPages, names) is not { } sub) continue;
            await Game.Run(() => { unsafe { FireMixed(Addon(Name), 13, (uint)sub); } return true; }).ConfigureAwait(false);
            await Task.Delay(700, ct).ConfigureAwait(false);
            if (await Game.Run(() => Row(itemId) >= 0).ConfigureAwait(false))
            {
                steps.Add($"Exchange page \"{categories[page]}\", sub-page \"{subPages[sub]}\".");
                return;
            }
        }
        throw new ToolException($"{Items.Name(itemId)} is not offered on any page of this exchange"
            + (names.Count > 0 ? $" (it is sold in: {string.Join(", ", names)})." : "."));
    }

    private static unsafe void SelectPage(int page)
    {
        var a = Addon("InclusionShop");
        if (a == null) throw new ToolException("The exchange window closed.");
        // Keep the page dropdown in step with the selection, like a click on it.
        for (var i = 0; i < a->UldManager.NodeListCount; i++)
        {
            var node = a->UldManager.NodeList[i];
            if (node != null && (int)node->Type == 1015 && node->NodeId == 7 && node->GetAsAtkComponentNode()->Component != null)
                ((AtkComponentDropDownList*)node->GetAsAtkComponentNode()->Component)->SelectItem(page);
        }
        FireMixed(a, 12, (uint)page);
    }

    /// <summary>Names of the shops (SpecialShop) and of the exchange categories that lead to them.</summary>
    private static (HashSet<string> Shops, HashSet<string> Categories) ShopNames(IReadOnlyList<uint> shops)
    {
        var sheet = Svc.Data.GetExcelSheet<SpecialShop>();
        var names = shops.Select(id => sheet.GetRowOrDefault(id)?.Name.ExtractText().Trim() ?? "").Where(n => n.Length > 0)
                         .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = shops.ToHashSet();
        var series = Svc.Data.GetSubrowExcelSheet<InclusionShopSeries>();
        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in Svc.Data.GetExcelSheet<InclusionShopCategory>())
            if (category.InclusionShopSeries.RowId != 0 && series.TryGetRow(category.InclusionShopSeries.RowId, out var subs)
                && subs.Any(s => ids.Contains(s.SpecialShop.RowId)))
                categories.Add(category.Name.ExtractText().Trim());
        return (names, categories);
    }

    public List<ExchangeRow> Rows(uint itemId) => [];

    public unsafe string? Buy(uint itemId, int quantity, IReadOnlyCollection<uint>? payWith)
    {
        if (!Visible(Name)) return "The exchange window closed.";
        var index = Row(itemId);
        if (index < 0) return "The item is not on the exchange page that is shown.";
        FireMixed(Addon(Name), 14, (uint)index, (uint)quantity);
        return null;
    }

    public unsafe void Close() => Addon(Name)->Close(true);
}

/// <summary>The Grand Company seal exchange (GrandCompanyExchange), as <see cref="GcExchange"/> reads it: rank and category tabs.</summary>
internal sealed class SealExchangeWindow : IShopWindow
{
    public string Name => "GrandCompanyExchange";
    public bool PaysGil => false;

    private static unsafe bool Listed(uint itemId)
    {
        var a = Addon("GrandCompanyExchange");
        return a != null && a->IsVisible && GcExchange.Find(i => Value(a, i), itemId) is not null;
    }

    /// <summary>Clicks through the rank tabs and category tabs (Materials first) until the item list has it, as a player would.</summary>
    public async Task Show(uint itemId, IReadOnlyList<uint> shops, List<string> steps, CancellationToken ct)
    {
        if (await Game.Run(() => Listed(itemId)).ConfigureAwait(false)) return;
        var rankShown = -1;
        foreach (var (rank, category) in GcExchange.Pages())
        {
            if (rank != rankShown)
            {
                if (!await Game.Run(() => ClickTab(GcExchange.RankTabNode + rank)).ConfigureAwait(false))
                    throw new ToolException("The seal exchange's rank tabs could not be clicked (the window may have changed).");
                rankShown = rank;
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            if (!await Game.Run(() => ClickTab(GcExchange.CategoryTabNode + category)).ConfigureAwait(false)) continue;
            await Task.Delay(500, ct).ConfigureAwait(false);
            if (await Game.Run(() => Listed(itemId)).ConfigureAwait(false))
            {
                steps.Add($"Seal exchange: rank tab {rank + 1}, category tab {category + 1}.");
                return;
            }
        }
        throw new ToolException($"{Items.Name(itemId)} is not on any page of this seal exchange.");
    }

    /// <summary>Clicks a rank or category tab (a radio button by node id).</summary>
    private static unsafe bool ClickTab(int nodeId)
    {
        var addon = Addon("GrandCompanyExchange");
        if (addon == null || !addon->IsVisible) throw new ToolException("The seal exchange window closed.");
        var node = addon->GetNodeById((uint)nodeId);
        if (node == null || (int)node->Type < 1000 || !node->IsVisible()) return false;
        var component = ((AtkComponentNode*)node)->Component;
        if (component == null || component->GetComponentType() != ComponentType.RadioButton) return false;
        return VentureTools.Click(addon, (AtkComponentButton*)component);
    }

    public List<ExchangeRow> Rows(uint itemId) => [];

    public unsafe string? Buy(uint itemId, int quantity, IReadOnlyCollection<uint>? payWith)
    {
        if (!Visible(Name)) return "The seal exchange window closed.";
        if (Visible(QuantityDialog))
        {
            pending = null;
            Fire(Addon(QuantityDialog), true, -1);
            return "The seal exchange's quantity window was still open from the try before; it was closed, and nothing more was bought.";
        }
        var gcx = Addon(Name);
        if (GcExchange.Find(i => Value(gcx, i), itemId) is not { } row) return "The item is not on the seal exchange page that is shown.";
        var rank = Svc.PlayerState.GetGrandCompanyRank(Svc.PlayerState.GrandCompany.Value);
        if (rank < row.RankNeeded) return $"Your Grand Company rank ({rank}) is too low for this item (needs rank {row.RankNeeded}).";
        // As AutoRetainer buys: 0, row, amount, then (zero, can buy, opens the currency dialog, zero, zero, zero). A row that opens the
        // quantity window (Ventures) asks for 1 and names the item, its icon and price; the amount goes into that window.
        var atk = stackalloc AtkValue[9];
        for (var i = 0; i < 9; i++) atk[i] = default;
        atk[0].Type = AtkValueType.Int; atk[0].Int = 0;
        atk[1].Type = AtkValueType.Int; atk[1].Int = row.Index;
        atk[2].Type = AtkValueType.Int; atk[2].Int = row.Stackable && !row.CurrencyDialog ? quantity : 1;
        atk[4].Type = AtkValueType.Bool; atk[4].Byte = 1;
        atk[5].Type = AtkValueType.Bool; atk[5].Byte = (byte)(row.CurrencyDialog ? 1 : 0);
        if (row.CurrencyDialog)
        {
            atk[6].Type = AtkValueType.UInt; atk[6].UInt = itemId;
            atk[7].Type = AtkValueType.UInt; atk[7].UInt = row.IconId;
            atk[8].Type = AtkValueType.UInt; atk[8].UInt = row.Seals;
            pending = new Pending(quantity, false, false);
        }
        gcx->FireCallback(9, atk, true);
        return null;
    }

    private const string QuantityDialog = "ShopExchangeCurrencyDialog";

    /// <summary>The Exchange button of the quantity window (component node id), as AutoRetainer presses it.</summary>
    private const uint ExchangeButton = 17;

    /// <summary>The amount <see cref="Buy"/> asked the quantity window for: entered yet, Exchange pressed yet.</summary>
    private sealed record Pending(int Quantity, bool Entered, bool Pressed);

    private static Pending? pending;

    /// <summary>
    /// Fills the quantity window a seal exchange row like Ventures opens: enters the amount <see cref="Buy"/> asked for, then presses
    /// Exchange on a later call; the game's question that follows is <see cref="PurchaseDialogs.Confirm"/>'s. True while that window is
    /// up over the seal exchange (other dialogs are then left alone); a quantity window XIV MCP didn't ask for is closed. Framework thread.
    /// </summary>
    public static unsafe bool FillQuantityDialog()
    {
        var dialog = Addon(QuantityDialog);
        if (dialog == null || !dialog->IsVisible || !Visible("GrandCompanyExchange"))
        {
            if (pending is { Pressed: true }) pending = null;
            return false;
        }
        if (pending is null)
        {
            Fire(dialog, true, -1);
            throw new ToolException("The seal exchange opened its quantity window without buy_item asking for it, so it was closed.");
        }
        if (pending.Pressed) return true;
        var input = NumericInput(dialog);
        if (input == null)
        {
            pending = null;
            Fire(dialog, true, -1);
            throw new ToolException("The seal exchange's quantity window has no amount field where expected (the window may have changed), so it was closed.");
        }
        if (!pending.Entered)
        {
            input->SetValue(pending.Quantity);
            pending = pending with { Entered = true };
            Svc.Log.Information($"[MCP] Seal exchange quantity window: entered {pending.Quantity}, it shows {input->Value} (min {input->Data.Min}, " +
                                $"max {input->Data.Max}).");
            return true;
        }
        if (input->Value < 1 || input->Value > pending.Quantity)
        {
            var (shown, asked) = (input->Value, pending.Quantity);
            pending = null;
            Fire(dialog, true, -1);
            throw new ToolException($"The seal exchange's quantity window shows {shown}, not the {asked} asked for, so it was closed and nothing was bought.");
        }
        var button = dialog->GetComponentButtonById(ExchangeButton);
        if (button != null && VentureTools.Click(dialog, button)) pending = pending with { Pressed = true };
        return true;
    }

    /// <summary>The window's only amount field, or null when it has none or several.</summary>
    private static unsafe AtkComponentNumericInput* NumericInput(AtkUnitBase* addon)
    {
        AtkComponentNumericInput* found = null;
        for (var i = 0; i < addon->UldManager.NodeListCount; i++)
        {
            var node = addon->UldManager.NodeList[i];
            if (node == null || (int)node->Type < 1000) continue;
            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.NumericInput) continue;
            if (found != null) return null;
            found = (AtkComponentNumericInput*)component;
        }
        return found;
    }

    /// <summary>Closes the quantity window first when it is up (the caller closes again until no shop window is left).</summary>
    public unsafe void Close()
    {
        pending = null;
        if (Visible(QuantityDialog)) Fire(Addon(QuantityDialog), true, -1);
        else Fire(Addon(Name), true, -1);
    }
}

/// <summary>
/// A free company credit exchange (FreeCompanyCreditShop), as <see cref="CreditShop"/> reads it: one list, the quantity in the row's
/// number field. The first row is bought like the mouse does (the field, then a click on the row: checked in game for Ceruleum Tanks);
/// other rows take the window's own purchase command [0, row, quantity]. The game then asks "Purchase X for Y?" (Addon 3473).
/// </summary>
internal sealed class CreditShopWindow : IShopWindow
{
    public string Name => "FreeCompanyCreditShop";
    public bool PaysGil => false;

    public Task Show(uint itemId, IReadOnlyList<uint> shops, List<string> steps, CancellationToken ct) => Task.CompletedTask;

    /// <summary>The window as <see cref="CreditShop"/> reads it; null when it isn't open.</summary>
    private static unsafe CreditShop? Read()
    {
        var addon = Addon("FreeCompanyCreditShop");
        if (addon == null || !addon->IsVisible) return null;
        return CreditShop.Read(i => Value(addon, i), i => Value(addon, i) != 0, i => Text(addon, i));
    }

    /// <summary>The company's credits an open credit exchange shows; null when none is open.</summary>
    public static long? Credits() => Read()?.Credits;

    public List<ExchangeRow> Rows(uint itemId) =>
        Read() is { } shop
            ? shop.Rows.Where(r => r.ItemId == itemId)
                  .Select(r => new ExchangeRow(r.Index, [new ExchangeCost(PaymentOption.CompanyCredits, (uint)r.Price, (uint)Math.Min(uint.MaxValue, shop.Credits))])).ToList()
            : [];

    public unsafe string? Buy(uint itemId, int quantity, IReadOnlyCollection<uint>? payWith)
    {
        if (Read() is not { } shop) return "The credit exchange window closed.";
        if (!shop.MaySpend) return "This character is not allowed to spend company credits (the free company's rank authorizations).";
        if (shop.Find(itemId) is not { } row) return $"This credit exchange doesn't list {Items.Name(itemId)}: it sells {string.Join(", ", shop.Rows.Select(r => r.Name))}.";
        var amount = Math.Min(quantity, Math.Max(1, row.PerPurchase));
        if (row.Index == 0) return ClickFirstRow(amount);
        Fire(Addon(Name), true, CreditShop.BuyCommand(row.Index, amount));
        return null;
    }

    /// <summary>Sets the first row's number field and clicks the row (event 35), as the mouse does.</summary>
    private static unsafe string? ClickFirstRow(int quantity)
    {
        var addon = Addon("FreeCompanyCreditShop");
        var list = addon->GetComponentNodeById(27);
        var row = list == null || list->Component == null ? null : list->Component->GetNodeById(5);
        var renderer = row == null ? null : row->GetAsAtkComponentListItemRenderer();
        var field = renderer == null ? null : renderer->GetNodeById(5);
        var input = field == null ? null : field->GetAsAtkComponentNumericInput();
        if (input == null) return "The credit exchange's quantity field was not found (the window may have changed).";
        input->SetValue(quantity);
        var evt = new AtkEvent { Listener = (AtkEventListener*)addon, Target = &AtkStage.Instance()->AtkEventTarget };
        var data = new AtkEventData();
        addon->ReceiveEvent((AtkEventType)35, 0, &evt, &data);
        return null;
    }

    public unsafe void Close() => Fire(Addon(Name), true, -1);
}
