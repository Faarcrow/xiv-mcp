using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using XivMcp.Shops;
using XivMcp.Util;

namespace XivMcp.Shopping;

/// <summary>
/// The character's free company for buying with credits (<see cref="CompanyStanding"/>): the credits from the Free Company window's
/// header, the company's rank and what the character's rank may do from the client's company info.
/// </summary>
internal static class CompanyStatus
{
    private const string Window = "FreeCompany";
    private const uint WindowCommand = 27; // the main menu's Free Company
    private const uint CreditsNode = 17;   // the header's credits, as read 2026-12-05

    // InfoProxyFreeCompany beyond what FFXIVClientStructs names (read 2026-12-05): the character's rank id at 0x6A (0: the master), a
    // copy of that rank's permissions at 0x48, and the rank table at 0x198, 0x58 a rank from rank id 1 (FFXIVClientStructs: 0x178).
    private const int OwnRankId = 0x6A, OwnPermissions = 0x48, RankTable = 0x198, RankSize = 0x58, Ranks = 14;

    /// <summary>
    /// The standing, null outside a free company. With <paramref name="open"/> the Free Company window is opened for the credits (and
    /// closed again); without, they are known only while it is open. Never changes anything else.
    /// </summary>
    public static async Task<CompanyStanding?> Read(bool open, CancellationToken ct)
    {
        if (!await Game.Run(() => Svc.Objects.LocalPlayer?.CompanyTag.TextValue is { Length: > 0 }).ConfigureAwait(false)) return null;
        var opened = false;
        if (open && await Game.Run(Credits).ConfigureAwait(false) is null)
        {
            opened = await Game.Run(() =>
            {
                unsafe
                {
                    var ui = UIModule.Instance();
                    if (GameWindows.Ready(Window) || !ui->IsMainCommandUnlocked(WindowCommand)) return false;
                    ui->ExecuteMainCommand(WindowCommand);
                    return true;
                }
            }).ConfigureAwait(false);
            for (var i = 0; i < 25 && await Game.Run(Credits).ConfigureAwait(false) is null; i++) await Task.Delay(200, ct).ConfigureAwait(false);
            await Task.Delay(300, ct).ConfigureAwait(false); // the company's details come with the window
        }
        try { return await Game.Run(Standing).ConfigureAwait(false); }
        finally
        {
            if (opened) await Game.Run(() => { unsafe { if (GameWindows.Addon(Window) is var a && a != null && a->IsVisible) a->Close(true); } return true; }).ConfigureAwait(false);
        }
    }

    private static unsafe CompanyStanding Standing()
    {
        var credits = Credits();
        var info = InfoModule.Instance();
        var fc = info == null ? null : (InfoProxyFreeCompany*)info->GetInfoProxyById(InfoProxyId.FreeCompany);
        if (fc == null || fc->Id == 0 || fc->Rank == 0) return new CompanyStanding(credits, null, null);
        var gc = (uint)fc->GrandCompany;
        var raw = (byte*)fc;
        var rankId = raw[OwnRankId];
        var rights = rankId > Ranks ? null
            : CompanyRights.Mine(rankId, new ReadOnlySpan<byte>(raw + OwnPermissions, 10),
                                 rankId == 0 ? default : new ReadOnlySpan<byte>(raw + RankTable + (rankId - 1) * RankSize, 10));
        return new CompanyStanding(credits, fc->Rank, rights, gc is >= 1 and <= 3 ? gc : null);
    }

    /// <summary>The credits the Free Company window's header shows, digits only (any client language); null when it isn't open.</summary>
    private static unsafe long? Credits()
    {
        var a = GameWindows.Addon(Window);
        if (a == null || !a->IsVisible) return null;
        var node = a->GetNodeById(CreditsNode);
        if (node == null || node->Type != NodeType.Text) return null;
        var digits = new string(((AtkTextNode*)node)->NodeText.ToString().Where(char.IsAsciiDigit).ToArray());
        return long.TryParse(digits, out var credits) ? credits : null;
    }
}
