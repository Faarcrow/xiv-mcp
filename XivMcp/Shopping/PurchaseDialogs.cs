using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using XivMcp.Mcp;
using XivMcp.Tools;
using XivMcp.Ui;
using XivMcp.Util;
using static XivMcp.Shopping.ShopUi;
using static XivMcp.Util.GameWindows;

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
    /// The Yes/No questions that only confirm the purchase the player approved (Addon rows): "Purchase X for Y gil?" (1963, 1964,
    /// 3406, 11513), "Purchase X for Y?" (3473), "Purchase selected item for X gil?" (6959), "Exchange X for Y?" (3290, 4928, 11194,
    /// 11195) and "Trade X for Y?" (8894, 8956, 10376). Any other question is answered No and stops the purchase: the game warning that
    /// the payment has materia (17860, 102433), belongs to a gear set (17862) or is high quality (102434), or one XIV MCP doesn't know.
    /// </summary>
    private static readonly uint[] PurchasePrompts = [1963, 1964, 3290, 3406, 3473, 4928, 6959, 8894, 8956, 10376, 11194, 11195, 11513];

    /// <summary>
    /// The warnings about what is paid (Addon rows), checked before <see cref="PurchasePrompts"/> so that one never passes for a purchase
    /// question (the short ones, "Exchange X for Y?", match a lot): materia (17860, 102433), a gear set (17862), high quality (102434).
    /// </summary>
    private static readonly uint[] PaymentWarnings = [17860, 17862, 102433, 102434];

    /// <summary>
    /// Confirms the shop's dialogs. The seal exchange's quantity window gets the amount asked for (<see cref="SealExchangeWindow.FillQuantityDialog"/>).
    /// A Yes/No question is answered Yes only when it is one of <see cref="PurchasePrompts"/>. A prompt that keeps OK greyed out until
    /// its "Proceed" box is ticked gets the box ticked, like the player's click, when it is one of <see cref="EquipWarnings"/> (returning
    /// its text, so the caller can say so); OK follows on a later call, once the window enabled it. Any other prompt is answered No and
    /// stops the purchase.
    /// </summary>
    public static unsafe string? Confirm()
    {
        if (!SealExchangeWindow.FillQuantityDialog())
            foreach (var name in ConfirmAddons)
            {
                var dialog = Addon(name);
                if (dialog != null && dialog->IsVisible) { Fire(dialog, true, 0); return null; }
            }
        var yesno = (AddonSelectYesno*)Addon("SelectYesno");
        if (yesno == null || !yesno->AtkUnitBase.IsVisible || yesno->YesButton == null) return null;
        if (GameWindows.YesNoPrompt() is not { } prompt) return null;
        if (Known(prompt, PaymentWarnings) is not null)
        {
            GameWindows.AnswerYesNo(false);
            throw new ToolException($"The game warned \"{prompt.ReplaceLineEndings(" ")}\", so buy_item answered No and stopped. Buy it by hand if you " +
                                    "want to pay with that item anyway.");
        }
        if (yesno->YesButton->IsEnabled)
        {
            // An equip warning's Yes is enabled once XIV MCP ticked its Proceed box.
            if ((Known(prompt, PurchasePrompts) ?? Known(prompt, EquipWarnings)) is { } row)
            {
                Svc.Log.Information($"[MCP] Purchase: answered Yes to \"{prompt.ReplaceLineEndings(" ")}\" (Addon {row}).");
                Fire(&yesno->AtkUnitBase, true, 0);
                return null;
            }
            GameWindows.AnswerYesNo(false);
            throw new ToolException($"The shop asked \"{prompt.ReplaceLineEndings(" ")}\". buy_item only answers Yes to the game's own purchase " +
                                    "questions, so it answered No and stopped. Buy it by hand if you want it anyway.");
        }
        var box = yesno->ConfirmCheckBox;
        if (box == null || box->AtkComponentButton.AtkComponentBase.OwnerNode == null ||
            !box->AtkComponentButton.AtkComponentBase.OwnerNode->AtkResNode.IsVisible() || box->IsChecked) return null;
        if (Known(prompt, EquipWarnings) is null)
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

    /// <summary>The Addon row among <paramref name="rows"/> whose text the prompt is, or null.</summary>
    private static uint? Known(string prompt, uint[] rows)
    {
        foreach (var row in rows)
            if (PromptTemplate.Matches(prompt, GameWindows.TemplatePieces(row))) return row;
        return null;
    }

    /// <summary>
    /// An exchange paid with items can ask for them in the game's item request window ("Item Request") instead of a confirmation: each
    /// requested item is put into its slot (<see cref="RankUpHandIn.FillSlot"/>), and then Trade is pressed. Presses Trade once the
    /// window enables it; returns the slot to fill next (<paramref name="filled"/> are filled), or -1 when there is none.
    /// </summary>
    public static unsafe int NextSlot(int filled)
    {
        var request = (AddonRequest*)Addon("Request");
        if (request == null || !request->AtkUnitBase.IsVisible || !request->AtkUnitBase.IsReady) return -1;
        var trade = AgentNpcTrade.Instance();
        if (trade == null || !trade->IsAgentActive()) return -1;
        if (request->HandOverButton != null && request->HandOverButton->IsEnabled)
        {
            VentureTools.Click(&request->AtkUnitBase, request->HandOverButton);
            return -1;
        }
        if (filled >= UIState.Instance()->NpcTrade.Requests.Count) return -1;
        if (trade->SelectedTurnInSlot == filled) return filled; // picked, its list of copies not taken yet
        if (trade->SelectedTurnInSlot >= 0 || GameWindows.Ready("ContextIconMenu")) return -1; // another slot's list is up
        return filled;
    }

    /// <summary>Cancels an item request window a purchase left open (the payment was not there).</summary>
    public static unsafe bool CancelRequest()
    {
        var request = (AddonRequest*)Addon("Request");
        if (request == null || !request->AtkUnitBase.IsVisible || request->CancelButton == null) return false;
        return VentureTools.Click(&request->AtkUnitBase, request->CancelButton);
    }
}
