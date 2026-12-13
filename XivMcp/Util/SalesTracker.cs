using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace XivMcp.Util;

/// <summary>
/// Records the game's "The ... you put up for sale ... has sold" messages (retainer sale notices, also the ones shown at login) per
/// character, so sales can be reported even without visiting a summoning bell. Kept in pluginConfigs/XivMcp/sales.json.
/// </summary>
internal sealed class SalesTracker : IDisposable
{
    public sealed record SaleNotice(DateTime Utc, ulong ContentId, uint ItemId, string Item, bool Hq, int Quantity, long? Gil, string Text);

    private readonly List<SaleNotice> notices;
    private readonly string file = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "sales.json");
    private readonly object sync = new();

    public SalesTracker()
    {
        try { notices = File.Exists(file) ? JsonSerializer.Deserialize<List<SaleNotice>>(File.ReadAllText(file)) ?? [] : []; }
        catch { notices = []; }
        Svc.Chat.ChatMessage += OnChat;
    }

    public void Dispose() => Svc.Chat.ChatMessage -= OnChat;

    /// <summary>A sale message (LogMessage row) and its number parameters: the gil (the first it has: German's 745 only says the listing price), the quantity.</summary>
    private sealed record SaleMessage(uint Row, int[] Gil, int Quantity = 0);

    /// <summary>The sale messages: retainers' several of an item (745) and one (748), the mannequin's one item (6081) and several (6082).</summary>
    private static readonly SaleMessage[] SaleMessages = [new(745, [5, 4], 3), new(748, [5]), new(6081, [2]), new(6082, [1])];

    /// <summary>The sale messages' templates in the client's language.</summary>
    private static readonly Lazy<List<(SaleMessage Message, List<Ui.TemplatePart> Parts)>> SaleTemplates = new(() =>
        SaleMessages
            .Select(m => (m, Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.LogMessage>().GetRowOrDefault(m.Row)?.Text is { } text
                ? text.Select(p => p.Type == Lumina.Text.ReadOnly.ReadOnlySePayloadType.Text
                    ? new Ui.TextPart(System.Text.Encoding.UTF8.GetString(p.Body.Span))
                    : Ui.MessageTemplate.Macro(p.ToString())).ToList()
                : []))
            .Where(t => t.Item2.Count > 0).ToList());

    public List<SaleNotice> For(ulong contentId, DateTime? since)
    {
        lock (sync) return notices.Where(n => n.ContentId == contentId && (since is null || n.Utc >= since)).OrderByDescending(n => n.Utc).ToList();
    }

    private void OnChat(Dalamud.Game.Chat.IHandleableChatMessage chat)
    {
        if (chat.LogKind != XivChatType.RetainerSale) return;
        var message = chat.Message;
        try
        {
            var text = message.TextValue;
            var item = message.Payloads.OfType<ItemPayload>().FirstOrDefault();
            // The numbers by the message's own template in the client's language, not by a currency word or a number format.
            var (sale, numbers) = SaleTemplates.Value.Select(t => (t.Message, Numbers: Ui.MessageTemplate.Numbers(t.Parts, text))).FirstOrDefault(m => m.Numbers is not null);
            long? gil = numbers is null ? null : sale.Gil.Where(numbers.ContainsKey).Select(g => (long?)numbers[g]).FirstOrDefault();
            var qty = numbers is not null && sale.Quantity > 0 && numbers.TryGetValue(sale.Quantity, out var count) ? (int)count : 1;
            var notice = new SaleNotice(DateTime.UtcNow, Svc.PlayerState.ContentId, item?.ItemId ?? 0,
                item is not null ? Items.Name(item.ItemId) : text, item?.IsHQ ?? false, qty, gil, text);
            lock (sync)
            {
                notices.Add(notice);
                if (notices.Count > 2000) notices.RemoveRange(0, notices.Count - 2000);
                File.WriteAllText(file, JsonSerializer.Serialize(notices));
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Debug($"[MCP] Could not record a sale notice: {ex.Message}");
        }
    }
}
