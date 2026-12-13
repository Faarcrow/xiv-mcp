using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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

    private List<SaleNotice> notices;
    // By the moment each notice came: each game client on this PC records its own character's sales.
    private readonly SharedJsonList<SaleNotice> stored = new("sales.json", nameof(SaleNotice.Utc));
    private readonly object sync = new();
    // Saves run in the background, one at a time: a login brings many notices at once, each in the game's frame.
    private readonly object writing = new();
    private int saveScheduled;
    // Notices recorded, and recorded as of the last save that went through. Under sync.
    private int recorded, saved;

    public SalesTracker()
    {
        try { notices = stored.Load(); }
        catch { notices = []; }
        Svc.Chat.ChatMessage += OnChat;
    }

    public void Dispose()
    {
        Svc.Chat.ChatMessage -= OnChat;
        bool pending;
        lock (sync) pending = recorded != saved;
        if (pending) Save();
    }

    /// <summary>Writes the notices, merged with what other game clients on this PC recorded, and takes theirs in.</summary>
    private void Save()
    {
        lock (writing)
        {
            Interlocked.Exchange(ref saveScheduled, 0);
            List<SaleNotice> sent;
            int upTo;
            lock (sync)
            {
                if (recorded == saved) return; // an earlier save took these too
                sent = [.. notices];
                upTo = recorded;
            }
            List<SaleNotice> merged;
            try { merged = stored.Save(sent); }
            catch (Exception ex)
            {
                // Left unsaved: the next notice saves them, and unloading does.
                Svc.Log.Warning($"[MCP] Could not save sales.json: {ex.Message}");
                return;
            }
            var sentAt = sent.Select(n => n.Utc).ToHashSet();
            var mergedAt = merged.Select(n => n.Utc).ToHashSet();
            lock (sync)
            {
                // Notices that came during the save stay; the save they asked for writes them.
                notices = [.. merged, .. notices.Where(n => !sentAt.Contains(n.Utc) && !mergedAt.Contains(n.Utc))];
                if (notices.Count > 2000) notices.RemoveRange(0, notices.Count - 2000);
                saved = upTo;
            }
        }
    }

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
                recorded++;
            }
            if (Interlocked.Exchange(ref saveScheduled, 1) == 0) _ = System.Threading.Tasks.Task.Run(Save);
        }
        catch (Exception ex)
        {
            Svc.Log.Debug($"[MCP] Could not record a sale notice: {ex.Message}");
        }
    }
}
