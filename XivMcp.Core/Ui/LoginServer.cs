using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace XivMcp.Ui;

/// <summary>
/// Whether the game's login server can be reached: it accepts a connection, which is closed again at once. The game closes itself when
/// it starts a login without a connection, so nothing is pressed at the title screen before this says yes. Asked every few seconds on
/// another thread; an answer counts until the next one is overdue.
/// </summary>
public sealed class LoginServer(Func<string, int, CancellationToken, Task<bool>>? connect = null)
{
    /// <summary>How long it has to have answered without a break after a lost connection, which often comes and goes at first.</summary>
    public static readonly TimeSpan Steady = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5), Patience = TimeSpan.FromSeconds(4);

    private readonly Func<string, int, CancellationToken, Task<bool>> connect = connect ?? Connect;
    private Task<bool>? asking;
    private DateTime askedAt, answeredAt;
    private DateTime? answersSince;

    /// <summary>Takes in the last answer and asks again when it is time to. Call it often; it never waits.</summary>
    public void Ask(string? host, int port, DateTime now)
    {
        if (asking is { IsCompleted: true } done)
        {
            if (!done.Result) answersSince = null;
            else
            {
                if (askedAt - answeredAt > Every + Patience) answersSince = null; // nobody asked for a while: what was before doesn't count
                answersSince ??= askedAt;
                answeredAt = askedAt;
            }
            asking = null;
        }
        if (asking is not null || string.IsNullOrEmpty(host) || now - askedAt < Every) return;
        askedAt = now;
        asking = Task.Run(async () =>
        {
            using var patience = new CancellationTokenSource(Patience);
            try { return await connect(host, port, patience.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException) { return false; }
        });
    }

    /// <summary>Whether it answers now and has done so for <paramref name="span"/> without a break.</summary>
    public bool AnswersFor(TimeSpan span, DateTime now) =>
        answersSince is { } since && now - answeredAt <= Every + Patience && now - since >= span;

    private static async Task<bool> Connect(string host, int port, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
        return true;
    }
}
