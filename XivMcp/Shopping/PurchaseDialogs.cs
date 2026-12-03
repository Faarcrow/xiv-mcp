using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using XivMcp.Mcp;
using XivMcp.Tools;
using XivMcp.Ui;
using XivMcp.Util;
using static XivMcp.Shopping.ShopUi;

namespace XivMcp.Shopping;

/// <summary>The dialogs a purchase can raise, whatever the shop window: confirmations, the Proceed box, and the item request window. Framework thread.</summary>
internal static class PurchaseDialogs
{
    private static readonly string[] ConfirmAddons = ["ShopExchangeItemDialog", "ShopExchangeCurrencyDialog"];

    /// <summary>
    /// The prompts whose "Proceed" box XIV MCP ticks (Addon rows): the game's two warnings that the item can't be equipped, "You cannot
    /// currently equip this item." and "You will never be able to equip this item.", which different windows ask from their own rows
    /// (a gil shop asked 2436 or 11502 in game). They only warn about the item being bought; any other prompt with that box (bait above
    /// the fisher's level, a weapon already owned) is answered No.
    /// </summary>
    private static readonly uint[] EquipWarnings = [1939, 1962, 2436, 2437, 11502, 11503];

    /// <summary>
    /// Confirms the shop's dialogs. A prompt that keeps OK greyed out until its "Proceed" box is ticked gets the box ticked, like the
    /// player's click, when it is one of <see cref="EquipWarnings"/> (returning its text, so the caller can say so); OK follows on a
    /// later call, once the window enabled it. Any other such prompt is answered No and stops the purchase.
    /// </summary>
    public static unsafe string? Confirm()
    {
        foreach (var name in ConfirmAddons)
        {
            var dialog = Addon(name);
            if (dialog != null && dialog->IsVisible) { Fire(dialog, true, 0); return null; }
        }
        var yesno = (AddonSelectYesno*)Addon("SelectYesno");
        if (yesno == null || !yesno->AtkUnitBase.IsVisible || yesno->YesButton == null) return null;
        if (yesno->YesButton->IsEnabled) { Fire(&yesno->AtkUnitBase, true, 0); return null; }
        var box = yesno->ConfirmCheckBox;
        if (box == null || box->AtkComponentButton.AtkComponentBase.OwnerNode == null ||
            !box->AtkComponentButton.AtkComponentBase.OwnerNode->AtkResNode.IsVisible() || box->IsChecked) return null;
        if (GameWindows.YesNoPrompt() is not { } prompt) return null;
        if (!EquipWarnings.Any(row => PromptTemplate.Matches(prompt, GameWindows.TemplatePieces(row))))
        {
            GameWindows.AnswerYesNo(false);
            throw new ToolException($"The shop asked \"{prompt.ReplaceLineEndings(" ")}\". buy_item only ticks the Proceed box of the warnings " +
                                    "that the item cannot be equipped, so it answered No. Buy it by hand if you want it anyway.");
        }
        // A mouse click ticks the box itself and then tells the window, which enables OK; the window's event alone leaves it unticked.
        box->SetChecked(true);
        if (!VentureTools.Click(&yesno->AtkUnitBase, &box->AtkComponentButton))
        {
            box->SetChecked(false);
            GameWindows.AnswerYesNo(false);
            throw new ToolException($"The shop asked \"{prompt.ReplaceLineEndings(" ")}\", and its Proceed box could not be ticked, so it answered No. " +
                                    "Buy it by hand.");
        }
        return prompt;
    }

    /// <summary>
    /// An exchange paid with items can ask for them in the game's item request window ("Item Request") instead of a confirmation: each
    /// requested item is put into its slot, as clicking the slot and then the item does, and then Trade is pressed. Returns how many
    /// slots are filled.
    /// </summary>
    public static unsafe int HandIn(int filled)
    {
        var request = (AddonRequest*)Addon("Request");
        if (request == null || !request->AtkUnitBase.IsVisible || !request->AtkUnitBase.IsReady) return filled;
        var trade = AgentNpcTrade.Instance();
        if (trade == null || !trade->IsAgentActive()) return filled;
        if (request->HandOverButton != null && request->HandOverButton->IsEnabled)
        {
            VentureTools.Click(&request->AtkUnitBase, request->HandOverButton);
            return filled;
        }
        if (filled >= UIState.Instance()->NpcTrade.Requests.Count) return filled;
        // The slot was picked but its list of copies came a frame later: pick the copy now. (Without this the first prism exchange
        // at the Itinerant Moogle on 2026-12-03 waited on the slot for 8 s, was cancelled, "Exchange failed.", and bought on a retry.)
        if (trade->SelectedTurnInSlot == filled)
        {
            if (!RankUpHandIn.PickItem(trade, filled)) return filled;
            Svc.Log.Information($"[MCP] Item request: slot {filled + 1}'s list of copies came late; picked the copy on a later look.");
            return filled + 1;
        }
        if (trade->SelectedTurnInSlot >= 0 || RetainerUi.Ready("ContextIconMenu")) return filled; // a slot's item list is still up
        return RankUpHandIn.Fill(trade, filled) ? filled + 1 : filled;
    }

    /// <summary>Cancels an item request window a purchase left open (the payment was not there).</summary>
    public static unsafe bool CancelRequest()
    {
        var request = (AddonRequest*)Addon("Request");
        if (request == null || !request->AtkUnitBase.IsVisible || request->CancelButton == null) return false;
        return VentureTools.Click(&request->AtkUnitBase, request->CancelButton);
    }
}
