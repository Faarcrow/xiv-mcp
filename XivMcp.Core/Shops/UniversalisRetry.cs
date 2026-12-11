using System;

namespace XivMcp.Shops;

/// <summary>
/// When a Universalis request that failed is sent again: no answer, a timeout or a server error (5xx: it answers 502 now and then for a
/// moment, seen 2026-12-05), twice, after 1 and then 3 seconds. A client error (4xx) is never sent again.
/// </summary>
public static class UniversalisRetry
{
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    /// <param name="status">The HTTP status, or null when there was no answer.</param>
    /// <param name="attempt">How many times it was sent before this failure (0 for the first).</param>
    public static bool Again(int? status, int attempt, out TimeSpan pause)
    {
        pause = attempt < Pauses.Length ? Pauses[attempt] : TimeSpan.Zero;
        return attempt < Pauses.Length && (status is null || status >= 500);
    }
}
