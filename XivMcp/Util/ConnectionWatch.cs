using System;
using System.Threading;
using XivMcp.Jobs;

namespace XivMcp.Util;

/// <summary>
/// The game's logouts and logins, for the job runner (<see cref="JobManager"/> pauses and resumes jobs) and for direct calls (an error
/// says the game logged out). What a logout means is <see cref="ConnectionLoss"/>'s; logouts XIV MCP makes itself are marked with
/// <see cref="Deliberately"/>. Events come on the framework thread.
/// </summary>
internal sealed class ConnectionWatch : IDisposable
{
    /// <param name="World">The world the character was on (0: not known).</param>
    public sealed record Logout(DateTime At, int Code, ConnectionLoss.Kind Kind, ulong ContentId, string? Character, uint World);

    private static int deliberate;

    /// <summary>The latest logout since the plugin loaded.</summary>
    public static Logout? Last { get; private set; }

    /// <summary>The connection was lost, and nobody has been in game since. Framework thread.</summary>
    public static bool LostNow => !Svc.ClientState.IsLoggedIn && Last is { } last && ConnectionLoss.Lost(last.Code);

    /// <summary>The character in the world now (0 at the title screen), and the last one seen.</summary>
    private static ulong lastContentId;
    private static string? lastName;
    private static uint lastWorld;

    public event Action<Logout>? LoggedOut;
    public event Action? LoggedIn;

    public ConnectionWatch()
    {
        Svc.ClientState.Logout += OnLogout;
        Svc.ClientState.Login += OnLogin;
        Svc.Framework.RunOnFrameworkThread(Remember);
    }

    public void Dispose()
    {
        Svc.ClientState.Logout -= OnLogout;
        Svc.ClientState.Login -= OnLogin;
    }

    /// <summary>While the returned scope lives, logouts are XIV MCP's own (switching characters, data center travel): no job pauses.</summary>
    public static IDisposable Deliberately()
    {
        Interlocked.Increment(ref deliberate);
        return new Scope();
    }

    /// <summary>The logout that happened since <paramref name="since"/>, if any.</summary>
    public static Logout? Since(DateTime since) => Last is { } last && last.At >= since ? last : null;

    private sealed class Scope : IDisposable
    {
        private int done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 0) Interlocked.Decrement(ref deliberate);
        }
    }

    private static void Remember()
    {
        if (!Svc.ClientState.IsLoggedIn || Svc.PlayerState.ContentId == 0) return;
        lastContentId = Svc.PlayerState.ContentId;
        lastName = Svc.Objects.LocalPlayer?.Name.TextValue ?? lastName;
        lastWorld = Svc.PlayerState.CurrentWorld.RowId;
    }

    private void OnLogout(int type, int code)
    {
        var who = Svc.PlayerState.ContentId is var id and not 0 ? id : lastContentId;
        var name = Svc.Objects.LocalPlayer?.Name.TextValue ?? lastName;
        var world = Svc.PlayerState.CurrentWorld.RowId is var w and not 0 ? w : lastWorld;
        var logout = new Logout(DateTime.UtcNow, code, ConnectionLoss.Of(code, Volatile.Read(ref deliberate) > 0), who, name, world);
        Last = logout;
        Svc.Log.Information($"[MCP] Logout: type {type}, code {code} ({logout.Kind}).");
        try { LoggedOut?.Invoke(logout); }
        catch (Exception ex) { Svc.Log.Error(ex, "[MCP] Logout handler failed"); }
    }

    private void OnLogin()
    {
        Remember();
        try { LoggedIn?.Invoke(); }
        catch (Exception ex) { Svc.Log.Error(ex, "[MCP] Login handler failed"); }
    }
}
