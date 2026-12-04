using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using XivMcp.Mcp;
using XivMcp.Util;

namespace XivMcp.Tools;

internal static class CacheTools
{
    public static IEnumerable<McpTool> Create(CacheRegistry caches)
    {
        yield return new McpTool
        {
            Name = "get_cache_status",
            Description = "Shows how old each snapshot is (retainers, submersibles, FC chest, saddlebag, glamour dresser) and how to refresh it.\n" +
                          "Data the game only sends at certain times; also achievements and titles, and background jobs. Each entry is live " +
                          "(the game has it loaded now) or a snapshot with its age, a stale flag and what the player does in game to " +
                          "refresh it. Each cache is also an MCP resource (xiv://cache/<id>) clients can subscribe to for updates.",
            Handler = (_, _) => Game.Run<object?>(() => new
            {
                staleAfterHours = CacheFreshness.StaleAfter.TotalHours,
                caches = caches.Status(),
            }),
        };

        yield return new McpTool
        {
            Name = "wait_for_cache_refresh",
            Description = "Waits until the player refreshes a snapshot in game, such as opening a retainer or entering the FC workshop.\n" +
                          "since_version (a 'version' from get_cache_status or an earlier call): return at the first refresh after it; " +
                          "else at the next refresh from now. Default timeout: the longest one call may take in your app (120 s in a job).",
            InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "cache": { "type": "string", "description": "Cache id: retainers, submersibles, storage (saddlebag, FC chest), glamour (dresser), progress (achievements, titles), jobs; or resource URI (xiv://cache/<id>)." },
                    "since_version": { "type": "integer", "description": "Return as soon as the cache version is greater than this." },
                    "timeout_seconds": { "type": "integer", "description": "How long to wait (default: the longest your app allows for one call, 120 in a job; max 600)." }
                  },
                  "required": ["cache"]
                }
                """,
            Handler = async (args, ct) =>
            {
                var cache = caches.Get(args.String("cache") ?? throw new ToolException("'cache' is required."));
                var since = args.Node("since_version") is not null ? (long)args.Int("since_version", 0, 0) : cache.Version;
                // A direct call holds the conversation: the default stays under the app's limit for one call (about 50 s in most apps).
                var fits = args.InJob ? 120 : (int)Math.Min(600, XivMcp.Guide.ClientApps.Waiting(XivMcp.Guide.ClientApps.FromName(args.Caller?.Client)).Limit.TotalSeconds);
                var timeout = TimeSpan.FromSeconds(args.Int("timeout_seconds", fits, 1, 600));
                var started = DateTime.UtcNow;
                var refreshed = await CacheRegistry.WaitForUpdate(cache, since, timeout, ct).ConfigureAwait(false);
                return new
                {
                    cache = cache.Id,
                    refreshed,
                    version = cache.Version,
                    waitedSeconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1),
                    note = refreshed ? "The cache was refreshed; read it again with the matching tool." : "No refresh within the timeout. The player may not have done the refresh action yet.",
                };
            },
        };
    }
}
