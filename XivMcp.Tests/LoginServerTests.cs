using System.Net;
using System.Net.Sockets;
using XivMcp.Ui;

namespace XivMcp.Tests;

public class LoginServerTests
{
    private static readonly DateTime T0 = new(2026, 12, 24, 3, 1, 22, DateTimeKind.Utc);

    private bool up = true;

    /// <summary>Asks once a second from one second to another, with the server up or down as <see cref="up"/> says.</summary>
    private void Watch(LoginServer server, int from, int to)
    {
        for (var s = from; s <= to; s++)
        {
            server.Ask("lobby", 54994, T0.AddSeconds(s));
            Thread.Sleep(5); // the answer comes on another thread
        }
    }

    private LoginServer Server() => new((_, _, _) => Task.FromResult(up));

    [Fact]
    public void It_counts_as_back_once_it_has_answered_for_a_while()
    {
        var server = Server();
        Assert.False(server.AnswersFor(TimeSpan.Zero, T0));
        Watch(server, 0, 10);
        Assert.True(server.AnswersFor(TimeSpan.Zero, T0.AddSeconds(10)));
        Assert.False(server.AnswersFor(LoginServer.Steady, T0.AddSeconds(10)));
        Watch(server, 11, 31);
        Assert.True(server.AnswersFor(LoginServer.Steady, T0.AddSeconds(31)));
    }

    [Fact]
    public void A_break_starts_the_wait_over()
    {
        var server = Server();
        Watch(server, 0, 20);
        up = false;
        Watch(server, 21, 27);
        Assert.False(server.AnswersFor(TimeSpan.Zero, T0.AddSeconds(27)));
        up = true;
        Watch(server, 28, 45);
        Assert.True(server.AnswersFor(TimeSpan.Zero, T0.AddSeconds(45)));
        Assert.False(server.AnswersFor(LoginServer.Steady, T0.AddSeconds(45)));
    }

    [Fact]
    public void Old_answers_do_not_count()
    {
        var server = Server();
        Watch(server, 0, 40);
        Assert.False(server.AnswersFor(TimeSpan.Zero, T0.AddSeconds(60)));
        // Asked again after a gap: it answers, but not yet for a while.
        Watch(server, 60, 62);
        Assert.True(server.AnswersFor(TimeSpan.Zero, T0.AddSeconds(62)));
        Assert.False(server.AnswersFor(LoginServer.Steady, T0.AddSeconds(62)));
    }

    [Fact]
    public void Without_a_known_server_it_never_answers()
    {
        var server = Server();
        for (var s = 0; s < 40; s++) server.Ask("", 0, T0.AddSeconds(s));
        Assert.False(server.AnswersFor(TimeSpan.Zero, T0.AddSeconds(40)));
    }

    [Fact]
    public async Task A_server_that_takes_the_connection_answers_and_a_closed_port_does_not()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = new LoginServer();
        Assert.True(await Until(server, true, T0));
        // The next question finds the port closed, and that ends what the first answer said.
        listener.Stop();
        Assert.True(await Until(server, false, T0.AddSeconds(6)));

        async Task<bool> Until(LoginServer asked, bool answers, DateTime at)
        {
            for (var i = 0; i < 100; i++)
            {
                asked.Ask("127.0.0.1", port, at);
                if (asked.AnswersFor(TimeSpan.Zero, at) == answers) return true;
                await Task.Delay(50);
            }
            return false;
        }
    }
}
