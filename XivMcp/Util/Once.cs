using System;
using System.Threading;

namespace XivMcp.Util;

/// <summary>
/// A value built once, on first use: a caller that comes while it is being built waits for that build (a Lazy with PublicationOnly
/// would build it again, maybe on the game thread), and a build that failed is tried again by the next caller (a plain Lazy would keep
/// its error).
/// </summary>
internal sealed class Once<T>(Func<T> build) where T : class
{
    private readonly object gate = new();
    private T? value;

    public T Value
    {
        get
        {
            if (Volatile.Read(ref value) is { } built) return built;
            lock (gate) return value ??= build();
        }
    }
}
