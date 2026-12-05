using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Shops;

/// <summary>
/// What the character's rank in the free company may do, of what buying with company credits needs: spend the credits ("Company
/// Credits", Basic Settings) and enter the company's house ("Estate Hall Access", Housing), where the workshop's mammet stands.
/// </summary>
public sealed record CompanyRights(bool SpendCredits, bool EstateHall)
{
    /// <summary>Everything: the company master's rank (id 0) has no permission entry and may do all.</summary>
    public static readonly CompanyRights All = new(true, true);

    /// <summary>
    /// A rank's ten permission bytes as the client keeps them (FFXIVClientStructs' InfoProxyFreeCompany.RankData layout): Basic
    /// Settings are bytes 0-1 with Company Credits at bit 12 (byte 1, 0x10); Housing starts at byte 5 bit 3, with Estate Hall Access
    /// its first bit. Checked 2026-12-05 against the Authorization window of rank 9 (Fashionista), which lists Company Credits.
    /// </summary>
    public static CompanyRights FromPermissions(ReadOnlySpan<byte> permissions)
    {
        if (permissions.Length < 10) throw new ArgumentException("A rank has ten permission bytes.", nameof(permissions));
        return new CompanyRights((permissions[1] & 0x10) != 0, (permissions[5] & 0x08) != 0);
    }

    /// <summary>
    /// The character's rights from the copy of their rank's permissions the client keeps apart (<paramref name="own"/>), trusted only
    /// when it matches that rank's entry in the rank table (<paramref name="ofRank"/>): another game version may move either. Rank id 0
    /// is the company master. Null when they don't match.
    /// </summary>
    public static CompanyRights? Mine(byte rankId, ReadOnlySpan<byte> own, ReadOnlySpan<byte> ofRank)
    {
        if (rankId == 0) return All;
        if (own.Length < 10 || ofRank.Length < 10 || !own[..10].SequenceEqual(ofRank[..10]) || own[..10].IndexOfAnyExcept((byte)0) < 0) return null;
        return FromPermissions(own);
    }
}

/// <summary>
/// The character's free company as buying with credits sees it: the credits (null when they could not be read), the company's rank,
/// what the character's rank may do and the Grand Company the company is allied with (each null when unknown: the shop then decides).
/// </summary>
public sealed record CompanyStanding(long? Credits, uint? Rank, CompanyRights? Rights, uint? GrandCompany = null)
{
    /// <summary>
    /// Why the character can't buy from a credit exchange yet, or null: no free company, a company rank below the item's, a rank in
    /// the company that may not spend credits, or (<paramref name="inHouse"/>: the workshop's mammet) one that may not enter the
    /// company's house, or a company without a house (<paramref name="hasHouse"/> false). <paramref name="needCredits"/>: credits that
    /// could not be read lock it too (buy_item, which needs them before asking; find_vendors only reports).
    /// </summary>
    public static string? Lock(CompanyStanding? standing, uint rankNeeded, bool inHouse, bool? hasHouse, bool needCredits)
    {
        if (standing is null) return "needs a free company";
        if (standing.Rank is { } rank && rankNeeded > rank) return $"needs free company rank {rankNeeded}, the company is rank {rank}";
        if (standing.Rights is { SpendCredits: false }) return "your rank in the free company may not spend company credits (Company Credits in its authorizations)";
        if (inHouse && hasHouse == false) return "the free company has no house (this vendor stands in its workshop)";
        if (inHouse && standing.Rights is { EstateHall: false }) return "your rank in the free company may not enter the company's house, where this vendor stands (Estate Hall Access)";
        if (needCredits && standing.Credits is null) return "the company's credits could not be read from the Free Company window";
        return null;
    }

    /// <summary>The vendors of a credit exchange that serve this company: an OIC Quartermaster only its allied Grand Company's (unknown: all).</summary>
    public static List<uint> Serving(IEnumerable<uint> npcs, CompanyStanding? standing) =>
        npcs.Where(n => CreditShop.GrandCompanyOf(n) is not { } gc || standing?.GrandCompany is not { } own || gc == own).ToList();
}
