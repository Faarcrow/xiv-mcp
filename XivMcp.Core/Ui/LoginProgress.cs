using System;

namespace XivMcp.Ui;

/// <summary>
/// What the game shows with nobody in it. <paramref name="Error"/>: the text of the error box. <paramref name="Asks"/>: a Yes/No question.
/// <paramref name="Lists"/>: the character list or the world list. <paramref name="Chooses"/>: the data center map or the service account
/// choice. <paramref name="Title"/>: the title screen's menu, with no list over it; <paramref name="TakesClicks"/>: the menu has faded in
/// and nothing is connecting.
/// </summary>
public sealed record LobbyView(string? Error = null, bool Asks = false, bool Lists = false, bool Chooses = false, bool Title = false, bool TakesClicks = false);

public enum LobbyTurn
{
    /// <summary>Nothing to press now.</summary>
    Wait,

    /// <summary>The login can't go on.</summary>
    Stop,

    /// <summary>The error box's OK.</summary>
    PressOk,

    /// <summary>The game's question, if it names the character.</summary>
    Answer,

    /// <summary>The character in the list, or its world first.</summary>
    Pick,

    /// <summary>The data center on the map, or the service account.</summary>
    Choose,

    /// <summary>Start: the lobby the game was in last.</summary>
    Start,

    /// <summary>The title screen's data center selection.</summary>
    OpenMap,
}

/// <param name="Text">Why it waits or stops, for the player and the assistant.</param>
public readonly record struct LobbyMove(LobbyTurn Turn, string? Text = null);

/// <summary>
/// Where one login stands between the title screen and the game, and what to press next (<see cref="Next"/>); the plugin reads the screen,
/// presses, and says what it pressed. The game closes itself when a login starts without a connection, so whatever starts one waits for the
/// login server: 30 seconds of answers without a break after a lost connection, one answer otherwise. A refused login is tried again later.
/// Logging back in after a lost connection (<paramref name="backIn"/>) also leaves a login that somebody else began to them, and tries
/// again after any error; switching characters stops at an error that a new login doesn't solve (maintenance, a full world).
/// </summary>
/// <param name="lost">The connection was lost.</param>
/// <param name="ours">The lobby's windows are of an earlier login's press here, which this one goes on with.</param>
/// <param name="answers">Whether the login server answers now and has for that long without a break (<see cref="LoginServer.AnswersFor"/>).</param>
public sealed class LoginProgress(bool backIn, bool lost, bool ours, Func<TimeSpan, DateTime, bool> answers)
{
    /// <summary>How long a connection may take to bring up the character list, and the title screen to open the data center map.</summary>
    private static readonly TimeSpan Connects = TimeSpan.FromSeconds(60), Opens = TimeSpan.FromSeconds(5);

    /// <summary>How long the list may stay on screen after its way back to the title screen was pressed.</summary>
    private static readonly TimeSpan Returns = TimeSpan.FromSeconds(20);

    /// <summary>How long the title screen, or the error their login ran into, is left to somebody else.</summary>
    private static readonly TimeSpan Yields = TimeSpan.FromMinutes(1);

    /// <summary>The longest a login runs after the question was answered, queue included.</summary>
    public static readonly TimeSpan QueueLimit = TimeSpan.FromHours(3);

    private const string SomebodyElse = "Somebody is logging in already; waiting for them…";

    private bool connectionLost = backIn || lost;
    private bool reached, boxed;
    private DateTime? connectingSince, openingSince, confirmedAt, pickedAt, returningSince, somebodyAt;
    private DateTime notBefore = DateTime.MinValue;
    private int refusals;
    private string? refusal;

    /// <summary>The windows that follow are of XIV MCP's own press at the title screen.</summary>
    public bool Ours { get; private set; } = ours;

    /// <summary>The game's question was answered: the login runs, queue included.</summary>
    public bool Confirmed => confirmedAt is not null;

    /// <summary>The world picked in the lobby's world list (0: none yet).</summary>
    public uint World { get; private set; }

    /// <summary>It left another data center's character list for the title screen once.</summary>
    public bool Returned { get; private set; }

    public LobbyMove Next(LobbyView view, DateTime now)
    {
        if (view.Error is { } error)
        {
            if (!backIn && !LobbyError.IsDisconnect(error)) return new(LobbyTurn.Stop, $"The lobby shows an error: {error}");
            connectionLost = true;
            // An error with a login on its way refuses it; the first one only tells of the lost connection. One that somebody else's
            // login ran into is theirs to read first.
            if (Confirmed || World != 0 || pickedAt is not null || connectingSince is not null || openingSince is not null)
                Refuse(LobbyError.Code(error) is { } code ? $"error {code}" : error, now);
            else if (backIn && !Ours && reached && !boxed) somebodyAt = now;
            boxed = true;
            return Hold(now) is { } hold ? Wait(hold) : new(LobbyTurn.PressOk);
        }
        boxed = false;

        if (confirmedAt is { } since)
        {
            // Only wait: the question can stay on screen through the queue, and answering it again restarts the login.
            if (!view.Title || !view.TakesClicks)
                return now - since > QueueLimit
                    ? new(LobbyTurn.Stop, $"The login was confirmed {QueueLimit.TotalHours:0} hours ago and nobody is in game yet.")
                    : Wait("Logging in (queue / loading)…");
            Refuse("the game went back to the title screen", now);
        }

        // Windows XIV MCP didn't bring up: what is left of the world the character was in, or somebody else's login.
        var window = view.Asks || view.Lists || view.Chooses;
        if (view.Title || view.Lists || view.Chooses) reached = true;
        if (backIn && !Ours && (window || !view.Title)) return view.Lists || view.Chooses ? Theirs(now) : Wait(null);

        if (window)
        {
            if (now < notBefore)
            {
                // Somebody else pressed the error's OK: from here on it is their login.
                if (backIn) Ours = false;
                return Wait(Hold(now));
            }
            if (view.Asks) return new(LobbyTurn.Answer);
            if (view.Lists) return now - returningSince < Returns ? Wait("Returning to the title screen…") : new(LobbyTurn.Pick);
            return Hold(now) is { } hold ? Wait(hold) : new(LobbyTurn.Choose);
        }

        if (!view.Title) return Wait(null);
        if (connectingSince is { } start)
        {
            // The title screen can stay up while it connects, however long that takes.
            if (!view.TakesClicks) connectingSince = now;
            if (!view.TakesClicks || now - start < Connects) return Wait("Connecting to the data center…");
            if (!backIn) return new(LobbyTurn.Stop, $"The data center connection did not open the character list within {Connects.TotalSeconds:0} s (server busy or a dialog is waiting).");
            Refuse("it got no further than the title screen", now);
        }
        if (now - openingSince < Opens) return Wait("Opening the data center selection…");
        if (Hold(now) is { } wait)
        {
            Ours = false; // what opens before the next press is somebody else's
            return Wait(wait);
        }
        return !view.TakesClicks ? Wait(null) : new(backIn && !Returned ? LobbyTurn.Start : LobbyTurn.OpenMap);
    }

    /// <summary>What the lobby shows next is XIV MCP's; before the title screen was up it is what is left of the world.</summary>
    public void PressedOk() => Ours |= reached;

    public void PressedStart(DateTime now) => (Ours, World, connectingSince) = (true, 0, now);

    public void OpenedMap(DateTime now) => (Ours, World, openingSince, returningSince) = (true, 0, now, null);

    public void ChoseDataCenter(DateTime now) => connectingSince = now;

    /// <summary>A world of the list was picked; 0: it was the wrong one, and another is picked next.</summary>
    public void PickedWorld(uint world) => World = world;

    public void PickedCharacter(DateTime now) => pickedAt = now;

    /// <summary>The character was picked a moment ago, and the game's question is still to come.</summary>
    public bool JustPicked(DateTime now) => now - pickedAt < TimeSpan.FromSeconds(8);

    public void Answered(DateTime now) => confirmedAt = now;

    /// <summary>It left another data center's list for the title screen, whose data center selection comes next.</summary>
    public void ReturnedToTitle(DateTime now) => (Returned, returningSince, connectingSince) = (true, now, null);

    /// <summary>The next press at the title screen begins a new login.</summary>
    public void StartOver() => (confirmedAt, World, connectingSince, openingSince, pickedAt) = (null, 0, null, null, null);

    private void Refuse(string why, DateTime now)
    {
        StartOver();
        refusals++;
        refusal = why;
        notBefore = now + LobbyError.RetryAfter(refusals);
    }

    private LobbyMove Theirs(DateTime now)
    {
        somebodyAt = now;
        return Wait(SomebodyElse);
    }

    /// <summary>Why no login may start yet, or null.</summary>
    private string? Hold(DateTime now) =>
        now < notBefore ? $"The login was refused ({refusal}); trying again after {LobbyError.RetryAfter(refusals).TotalMinutes:0} min…"
        : now - somebodyAt < Yields ? SomebodyElse
        : answers(connectionLost ? LoginServer.Steady : TimeSpan.Zero, now) ? null
        : "Waiting for the login server to answer…";

    private static LobbyMove Wait(string? why) => new(LobbyTurn.Wait, why);
}
