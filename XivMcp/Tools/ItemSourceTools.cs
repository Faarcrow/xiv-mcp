using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;
using XivMcp.Mcp;
using XivMcp.Util;
using SourceType = XivMcp.Util.Teamcraft.SourceType;

namespace XivMcp.Tools;

/// <summary>Where an item comes from: Teamcraft's item data (vendors, exchanges, drops, ventures, nodes, ...) and optionally the wiki.</summary>
internal static class ItemSourceTools
{
    private const string WikiApi = "https://ffxiv.consolegameswiki.com/mediawiki/api.php";

    public static IEnumerable<McpTool> Create(Configuration config)
    {
        yield return new McpTool
        {
            Name = "get_item_sources",
            Description = "Shows where to get an item: crafting, vendors, exchanges, gathering, fishing, drops, duties, ventures, quests.\n" +
                          "From FFXIV Teamcraft's item data: crafted by (job, level, ingredients), gil vendors (NPC, zone, map coordinates, " +
                          "price), currency exchanges (cost in tomestones, scrips, seals or items), timed nodes, FATEs, voyages, " +
                          "desynthesis, reduction, treasure coffers and more. include_wiki=true adds its ffxiv.consolegameswiki.com entry " +
                          "(acquisition notes). The Teamcraft data (~30 MB) downloads once and refreshes when Teamcraft updates it. " +
                          "Requires 'Online lookups' in /xivmcp.",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "item": { "type": "string", "description": "Item name or id." },
                    "types": { "type": "array", "items": { "type": "string" }, "description": "Only these source kinds, e.g. [\"vendor\", \"exchange\", \"gathering\", \"drop\", \"venture\", \"crafted\"]." },
                    "include_wiki": { "type": "boolean", "description": "Also fetch the wiki page (default false)." },
                    "max_per_type": { "type": "integer", "description": "Cap entries per kind, and each exchange's trades and NPCs (default 10, max 100). What it cuts is counted in leftOut." }
                  },
                  "required": ["item"]
                }
                """,
            Handler = async (args, ct) =>
            {
                RequireOnline(config);
                var item = await Game.Run(() => Items.Resolve(args.String("item") ?? throw new ToolException("'item' is required."))).ConfigureAwait(false);
                var filter = args.StringList("types").Select(t => t.ToLowerInvariant()).ToHashSet();
                var max = args.Int("max_per_type", 10, 1, 100);
                var raw = await Teamcraft.Sources(item.RowId, ct).ConfigureAwait(false);
                var leftOut = new Dictionary<string, int>();
                var sources = await Game.Run(() => Describe(raw, filter, max, leftOut)).ConfigureAwait(false);
                object? wiki = args.Bool("include_wiki", false) ? await Wiki(item.Name.ExtractText(), ct).ConfigureAwait(false) : null;
                return new
                {
                    item = new { id = item.RowId, name = item.Name.ExtractText() },
                    sources,
                    leftOut = leftOut.Count > 0 ? leftOut : null,
                    leftOutNote = leftOut.Count > 0
                        ? $"Some lists were cut at max_per_type ({max}): leftOut counts what is not shown (per kind, and an exchange's trades and NPCs " +
                          "added up; each exchange also says its own tradesLeftOut/npcsLeftOut). Ask again with a higher max_per_type (up to 100) to see them."
                        : null,
                    none = sources.Count == 0 ? "Teamcraft lists no source for this item (it may be untradeable event/quest only, or unobtainable)." : null,
                    wiki,
                    data = Teamcraft.Status(),
                };
            },
        };
    }

    public static void RequireOnline(Configuration config)
    {
        if (!config.AllowOnlineData)
            throw new ToolException("Online lookups are disabled. Enable \"Online lookups\" in the XIV MCP settings window (/xivmcp) in game.");
    }

    // ------------------------------------------------------------------ describing Teamcraft sources

    private static readonly Dictionary<SourceType, string> Kinds = new()
    {
        [SourceType.CraftedBy] = "crafted", [SourceType.TradeSources] = "exchange", [SourceType.Vendors] = "vendor",
        [SourceType.ReducedFrom] = "reduction", [SourceType.Desynths] = "desynthesis", [SourceType.Instances] = "duty",
        [SourceType.GatheredBy] = "gathering", [SourceType.Gardening] = "gardening", [SourceType.Voyages] = "voyage", [SourceType.Drops] = "drop",
        [SourceType.Alarms] = "timed_node", [SourceType.Masterbooks] = "masterbook", [SourceType.Treasures] = "treasure", [SourceType.Fates] = "fate",
        [SourceType.Ventures] = "venture", [SourceType.TripleTriadDuels] = "triple_triad", [SourceType.TripleTriadPack] = "triple_triad_pack",
        [SourceType.Quests] = "quest", [SourceType.Achievements] = "achievement", [SourceType.Requirements] = "requirement",
        [SourceType.Mogstation] = "mogstation", [SourceType.IslandPasture] = "island_pasture", [SourceType.IslandCrop] = "island_crop",
    };

    /// <summary>
    /// Teamcraft sources as { kind → entries } with names resolved from the game data. Framework thread (sheet access).
    /// <paramref name="leftOut"/>, when given, counts what <paramref name="max"/> cut, per kind (and an exchange's trades and NPCs).
    /// </summary>
    public static Dictionary<string, object> Describe(JsonArray? sources, HashSet<string> filter, int max, Dictionary<string, int>? leftOut = null)
    {
        var result = new Dictionary<string, object>();
        if (sources is null) return result;
        foreach (var source in sources.OfType<JsonObject>())
        {
            var type = (SourceType)(JsonNumber.Int(source["type"]) ?? 0);
            if (!Kinds.TryGetValue(type, out var kind)) continue;
            if (filter.Count > 0 && !filter.Contains(kind) && !filter.Contains(kind + "s")) continue;
            var data = source["data"];
            if (leftOut is not null && type is not SourceType.GatheredBy && Count(type, data) is var total and > 0 && total > max)
                leftOut[kind] = total - max;
            object? described = type switch
            {
                SourceType.CraftedBy => Each(data, max, Crafted),
                SourceType.Vendors => Each(data, max, Vendor),
                SourceType.TradeSources => Each(data, max, t => Exchange(t, max, leftOut)),
                SourceType.GatheredBy => Gathered(data, max, leftOut),
                SourceType.Alarms => Each(data, max, TimedNode),
                SourceType.Drops => Each(data, max, Drop),
                SourceType.Ventures => Each(data, max, Venture),
                SourceType.Fates => Each(data, max, Fate),
                SourceType.Instances => Ids(data, max, Duty),
                SourceType.ReducedFrom or SourceType.Desynths or SourceType.Treasures => Ids(data, max, id => Excel.Ref<Item>(id)),
                SourceType.Quests => Ids(data, max, id => Excel.Ref<Quest>(id)),
                SourceType.Achievements => Ids(data, max, id => Excel.Ref<Achievement>(id)),
                SourceType.Voyages => Each(data, max, v => new { kind = JsonNumber.Int(v["type"]) == 1 ? "submersible" : "airship", name = En(v["name"]) }),
                SourceType.Masterbooks => Each(data, max, m => Excel.Ref<Item>(UInt(m["id"]))),
                _ => data?.DeepClone(),
            };
            if (described is not null) result[kind] = described;
        }
        return result;
    }

    private static List<object> Each(JsonNode? data, int max, Func<JsonObject, object?> map) =>
        (data as JsonArray ?? []).OfType<JsonObject>().Select(map).Where(o => o is not null).Take(max).ToList()!;

    private static List<object> Ids(JsonNode? data, int max, Func<uint, object> map) => IdList(data).Take(max).Select(map).ToList();

    private static IEnumerable<uint> IdList(JsonNode? data) =>
        (data as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue<uint>(out var id) ? id : UInt(n?["id"])).Where(id => id != 0).Distinct();

    /// <summary>How many entries a kind's data holds before <c>max</c> cuts it (0 for data that is not a list).</summary>
    private static int Count(SourceType type, JsonNode? data) => type switch
    {
        SourceType.Instances or SourceType.ReducedFrom or SourceType.Desynths or SourceType.Treasures or SourceType.Quests or SourceType.Achievements
            => IdList(data).Count(),
        _ => (data as JsonArray)?.Count ?? 0,
    };

    private static void AddLeftOut(Dictionary<string, int>? leftOut, string key, int total, int max)
    {
        if (leftOut is not null && total > max) leftOut[key] = leftOut.GetValueOrDefault(key) + total - max;
    }

    private static object Crafted(JsonObject r) => new
    {
        recipeId = uint.TryParse(r["id"]?.ToString(), out var rid) ? rid : 0,
        job = JobAbbr(UInt(r["job"])),
        level = JsonNumber.Int(r["lvl"]),
        yield = JsonNumber.Int(r["yield"]),
        ingredients = (r["ingredients"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(i => new { id = UInt(i["id"]), name = Items.Name(UInt(i["id"])), amount = JsonNumber.Int(i["amount"]) }).ToList(),
    };

    private static object Vendor(JsonObject v) => new
    {
        npc = Npcs.Name(UInt(v["npcId"])),
        npcId = UInt(v["npcId"]),
        shop = En(v["shopName"]) is { Length: > 0 } s ? s : null,
        priceGil = JsonNumber.Int(v["price"]),
        location = Location(v),
    };

    private static object Exchange(JsonObject t, int max, Dictionary<string, int>? leftOut)
    {
        var npcs = (t["npcs"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var trades = (t["trades"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        AddLeftOut(leftOut, "exchange trades", trades.Count, max);
        AddLeftOut(leftOut, "exchange npcs", npcs.Count, max);
        return new
        {
            shop = En(t["shopName"]),
            shopId = UInt(t["id"]),
            shopType = t["type"]?.ToString(),
            npcs = npcs.Take(max).Select(n => new { npc = Npcs.Name(UInt(n["id"])), npcId = UInt(n["id"]), location = Location(n) }).ToList(),
            npcsLeftOut = npcs.Count > max ? npcs.Count - max : (int?)null,
            trades = trades.Take(max).Select(tr => new
            {
                cost = (tr["currencies"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(c => new { id = UInt(c["id"]), name = Items.Name(UInt(c["id"])), amount = JsonNumber.Int(c["amount"]) }).ToList(),
                receive = (tr["items"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(c => new { id = UInt(c["id"]), name = Items.Name(UInt(c["id"])), amount = JsonNumber.Int(c["amount"]) }).ToList(),
            }).ToList(),
            tradesLeftOut = trades.Count > max ? trades.Count - max : (int?)null,
        };
    }

    private static readonly string[] NodeTypes = ["mining", "quarrying", "logging", "harvesting"];

    private static object? Gathered(JsonNode? data, int max, Dictionary<string, int>? leftOut)
    {
        if (data is not JsonObject g) return null;
        AddLeftOut(leftOut, "gathering nodes", (g["nodes"] as JsonArray)?.Count ?? 0, max);
        return new
        {
            level = JsonNumber.Int(g["level"]),
            nodes = (g["nodes"] as JsonArray ?? []).OfType<JsonObject>().Take(max).Select(n => new
            {
                type = JsonNumber.Int(n["type"]) is int t && t >= 0 && t < NodeTypes.Length ? NodeTypes[t] : n["type"]?.ToString(),
                level = JsonNumber.Int(n["level"]),
                // Teamcraft's zoneId names the area within the zone ("The Crushing Brand"); the node's map names the zone (Mare Lamentorum).
                zone = MapZone(n["map"]) ?? Excel.NameOf<PlaceName>(UInt(n["zoneId"])),
                area = MapZone(n["map"]) is { } zone && Excel.NameOf<PlaceName>(UInt(n["zoneId"])) is { Length: > 0 } area && area != zone ? area : null,
                map = new { x = n["x"]?.GetValue<double>(), y = n["y"]?.GetValue<double>() },
                timed = n["limited"]?.GetValue<bool>() == true || (n["spawns"] as JsonArray)?.Count > 0,
                legendary = n["legendary"]?.GetValue<bool>() == true ? true : (bool?)null,
                ephemeral = n["ephemeral"]?.GetValue<bool>() == true ? true : (bool?)null,
                spawnsEorzeaHours = (n["spawns"] as JsonArray)?.Count > 0 ? n["spawns"]!.DeepClone() : null,
            }).ToList(),
        };
    }

    /// <summary>The zone a Teamcraft node's map id is in (its Map row's place name), or null.</summary>
    private static string? MapZone(JsonNode? map) =>
        UInt(map) is var id && id != 0 && Svc.Data.GetExcelSheet<Map>().GetRowOrDefault(id) is { } row && Excel.Name(row.PlaceName) is { Length: > 0 } name ? name : null;

    private static object TimedNode(JsonObject n) => new
    {
        type = JsonNumber.Int(n["type"]) is int t && t >= 0 && t < NodeTypes.Length ? NodeTypes[t] : n["type"]?.ToString(),
        zone = Excel.NameOf<PlaceName>(UInt(n["zoneId"])),
        map = n["coords"]?.DeepClone(),
        spawnsEorzeaHours = n["spawns"]?.DeepClone(),
        durationHours = JsonNumber.Int(n["duration"]),
        ephemeral = n["ephemeral"]?.GetValue<bool>(),
    };

    private static object Drop(JsonObject d) => new
    {
        monster = Excel.NameOf<BNpcName>(UInt(d["id"])) is { Length: > 0 } m ? Game.TitleCase(m) : $"monster {UInt(d["id"])}",
        zone = d["zoneid"] is { } z ? Excel.NameOf<PlaceName>(UInt(z)) : null,
        map = d["position"] is JsonObject p ? new { x = Math.Round(p["x"]?.GetValue<double>() ?? 0, 1), y = Math.Round(p["y"]?.GetValue<double>() ?? 0, 1) } : null,
    };

    private static object Venture(JsonObject v)
    {
        var task = Svc.Data.GetExcelSheet<RetainerTask>().GetRowOrDefault(UInt(v["id"]));
        return new
        {
            ventureId = UInt(v["id"]),
            retainerClass = task is { } t ? t.ClassJobCategory.ValueNullable?.Name.ExtractText() : null,
            retainerLevel = JsonNumber.Int(v["lvl"]),
            ventureCost = JsonNumber.Int(v["cost"]),
            requiredItemLevel = JsonNumber.Int(v["reqIlvl"]) is > 0 and var il ? il : (int?)null,
            requiredGathering = JsonNumber.Int(v["reqGathering"]) is > 0 and var rg ? rg : (int?)null,
            quantities = (v["quantities"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(q => new { quantity = JsonNumber.Int(q["quantity"]), stat = q["stat"]?.ToString(), atLeast = JsonNumber.Int(q["value"]) ?? 0 }).ToList(),
        };
    }

    private static object Fate(JsonObject f) => new
    {
        fate = Excel.NameOf<Fate>(UInt(f["id"])),
        level = JsonNumber.Int(f["level"]),
        zone = Excel.NameOf<PlaceName>(UInt(f["zoneId"])),
        map = f["coords"]?.DeepClone(),
    };

    private static object Duty(uint instanceContentId)
    {
        var cfc = Svc.Data.GetExcelSheet<ContentFinderCondition>()
            .FirstOrDefault(c => c.ContentLinkType == 1 && c.Content.RowId == instanceContentId);
        return new { id = instanceContentId, name = cfc.RowId != 0 ? Game.TitleCase(cfc.Name.ExtractText()) : null };
    }

    public static object? Location(JsonObject n)
    {
        if (n["zoneId"] is null) return null;
        return new
        {
            zone = Excel.NameOf<PlaceName>(UInt(n["zoneId"])),
            map = n["coords"] is JsonObject c ? new { x = c["x"]?.GetValue<double>(), y = c["y"]?.GetValue<double>() } : null,
        };
    }

    private static string? JobAbbr(uint job) => Svc.Data.GetExcelSheet<ClassJob>().GetRowOrDefault(job)?.Abbreviation.ExtractText();

    public static uint UInt(JsonNode? n) =>
        n is JsonValue v ? (v.TryGetValue<uint>(out var u) ? u : v.TryGetValue<double>(out var d) ? (uint)d : uint.TryParse(v.ToString(), out var p) ? p : 0) : 0;

    public static string? En(JsonNode? n) => n?["en"]?.ToString();

    // ------------------------------------------------------------------ wiki

    /// <summary>The item's wiki page (consolegameswiki), trimmed to the parts about obtaining it.</summary>
    private static async Task<object> Wiki(string itemName, CancellationToken ct)
    {
        var url = $"{WikiApi}?action=parse&prop=wikitext&format=json&redirects=1&page={Uri.EscapeDataString(itemName)}";
        var page = $"https://ffxiv.consolegameswiki.com/wiki/{Uri.EscapeDataString(itemName.Replace(' ', '_'))}";
        try
        {
            var json = JsonNode.Parse(await Teamcraft.Http.GetStringAsync(url, ct).ConfigureAwait(false));
            var text = json?["parse"]?["wikitext"]?["*"]?.ToString();
            if (text is null) return new { url = page, found = false, error = json?["error"]?["info"]?.ToString() };

            // Keep the template fields and sections that describe acquisition; drop the rest to stay compact.
            var interesting = new Regex(@"(?im)^\|\s*(?<k>[a-z ]*(acquir|obtain|gather|drop|vendor|purchas|sold|shop|venture|reward|desynth|reduc|trade|exchange|cost|currency|source|note)[a-z ]*)\s*=\s*(?<v>.*)$");
            var fields = interesting.Matches(text).Select(m => new { field = m.Groups["k"].Value.Trim(), value = Clean(m.Groups["v"].Value) })
                .Where(f => f.value.Length > 0).Take(30).ToList();
            var sections = Regex.Matches(text, @"(?ms)^==+\s*(?<h>[^=]+?)\s*==+\s*$(?<b>.*?)(?=^==|\z)")
                .Where(m => Regex.IsMatch(m.Groups["h"].Value, "(?i)acqui|obtain|source|gather|purchas|drop|venture|reward"))
                .Select(m => new { heading = m.Groups["h"].Value.Trim(), text = Truncate(Clean(m.Groups["b"].Value), 1500) }).ToList();
            return new { url = page, found = true, fields, sections, rawExcerpt = fields.Count == 0 && sections.Count == 0 ? Truncate(Clean(text), 2000) : null };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { url = page, found = false, error = ex.Message };
        }
    }

    private static string Clean(string wikitext)
    {
        var s = Regex.Replace(wikitext, @"\[\[(?:[^|\]]*\|)?([^\]]*)\]\]", "$1");   // [[link|text]] → text
        s = Regex.Replace(s, @"<[^>]+>", " ");
        s = Regex.Replace(s, @"'{2,}", "");
        return Regex.Replace(s, @"[ \t]+", " ").Trim();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + " …";
}
