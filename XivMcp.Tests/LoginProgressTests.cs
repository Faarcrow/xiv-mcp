using XivMcp.Ui;

namespace XivMcp.Tests;

public class LoginProgressTests
{
    private static readonly DateTime T0 = new(2026, 12, 24, 3, 1, 22, DateTimeKind.Utc);

    private static readonly LobbyView Lost = new(Error: "The connection with the server was lost. 90002"), Refused = new(Error: "Unable to log in. 3999"),
        Title = new(Title: true, TakesClicks: true), Connecting = new(Title: true), List = new(Lists: true), Asks = new(Asks: true, Lists: true),
        Map = new(Chooses: true, Title: true, TakesClicks: true), Nothing = new();

    /// <summary>When the login server came back (null: it is gone), and the second it is.</summary>
    private DateTime? answersSince = T0;
    private DateTime now = T0;

    private LoginProgress Login(bool backIn = true, bool lost = true, bool ours = false) =>
        new(backIn, lost, ours, (span, at) => answersSince is { } since && at - since >= span);

    /// <summary>Shows a screen for some seconds, a look a second; what it wants pressed first, and says it was pressed.</summary>
    private LobbyTurn Show(LoginProgress login, LobbyView view, int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            now = now.AddSeconds(1);
            var turn = login.Next(view, now).Turn;
            if (turn == LobbyTurn.Wait) continue;
            if (turn == LobbyTurn.PressOk) login.PressedOk();
            if (turn == LobbyTurn.Start) login.PressedStart(now);
            if (turn == LobbyTurn.OpenMap) login.OpenedMap(now);
            if (turn == LobbyTurn.Choose) login.ChoseDataCenter(now);
            if (turn == LobbyTurn.Pick) login.PickedCharacter(now);
            if (turn == LobbyTurn.Answer) login.Answered(now);
            return turn;
        }
        return LobbyTurn.Wait;
    }

    private string? Text(LoginProgress login, LobbyView view) => login.Next(view, now).Text;

    /// <summary>A login that got as far as the character list on its own.</summary>
    private LoginProgress AtTheList()
    {
        var login = Login();
        Assert.Equal(LobbyTurn.PressOk, Show(login, Lost, 40));
        Assert.Equal(LobbyTurn.Start, Show(login, Title, 5));
        Assert.Equal(LobbyTurn.Pick, Show(login, List, 5));
        return login;
    }

    [Fact]
    public void Logging_back_in_presses_ok_start_the_character_and_yes()
    {
        var login = AtTheList();
        Assert.Equal(LobbyTurn.Answer, Show(login, Asks, 5));
        Assert.True(login.Confirmed);
        // The question stays through the queue: it is not answered again.
        Assert.Equal(LobbyTurn.Wait, Show(login, Asks, 600));
    }

    [Fact]
    public void Nothing_is_pressed_before_the_server_has_answered_for_30_seconds()
    {
        answersSince = null;
        var login = Login();
        Assert.Equal(LobbyTurn.Wait, Show(login, Lost, 600));
        Assert.Contains("login server", Text(login, Lost));
        answersSince = now;
        Assert.Equal(LobbyTurn.Wait, Show(login, Lost, 29));
        Assert.Equal(LobbyTurn.PressOk, Show(login, Lost, 1));
        // Gone again between OK and the title screen.
        answersSince = null;
        Assert.Equal(LobbyTurn.Wait, Show(login, Title, 60));
        answersSince = now;
        Assert.Equal(LobbyTurn.Wait, Show(login, Title, 29));
        Assert.Equal(LobbyTurn.Start, Show(login, Title, 1));
    }

    [Fact]
    public void The_data_center_map_and_the_account_choice_wait_for_the_server_too()
    {
        answersSince = null;
        var login = Login(backIn: false, lost: false);
        Assert.Equal(LobbyTurn.Wait, Show(login, Map, 10));
        answersSince = now;
        Assert.Equal(LobbyTurn.Choose, Show(login, Map, 1));
    }

    [Fact]
    public void After_an_ordinary_logout_one_answer_is_enough()
    {
        var login = Login(backIn: false, lost: false);
        Assert.Equal(LobbyTurn.OpenMap, Show(login, Title, 1));
        Assert.Equal(LobbyTurn.Wait, Show(login, Title, 3)); // the map is opening
        Assert.Equal(LobbyTurn.Choose, Show(login, Map, 1));
        Assert.Equal(LobbyTurn.Wait, Show(login, Connecting, 20));
        Assert.Equal(LobbyTurn.Pick, Show(login, List, 1));
        Assert.Equal(LobbyTurn.Answer, Show(login, Asks, 1));
    }

    [Theory]
    [InlineData(1)] // after Start
    [InlineData(2)] // after picking the character
    [InlineData(3)] // after answering the question
    public void A_refused_login_is_tried_again_after_a_minute(int stage)
    {
        var login = Login();
        Show(login, Lost, 40);
        Assert.Equal(LobbyTurn.Start, Show(login, Title, 5));
        if (stage > 1) Assert.Equal(LobbyTurn.Pick, Show(login, List, 5));
        if (stage > 2) Assert.Equal(LobbyTurn.Answer, Show(login, Asks, 5));
        Assert.Equal(LobbyTurn.Wait, Show(login, Refused, 60));
        Assert.False(login.Confirmed);
        Assert.Contains("error 3999", Text(login, Refused));
        Assert.Equal(LobbyTurn.PressOk, Show(login, Refused, 2));
        // OK leads to the title screen or back to the list: it goes on from either.
        Assert.Equal(stage == 1 ? LobbyTurn.Start : LobbyTurn.Pick, Show(login, stage == 1 ? Title : List, 5));
        Assert.Equal(LobbyTurn.Answer, Show(login, Asks, 5));
        // The second time it waits two minutes.
        Assert.Equal(LobbyTurn.Wait, Show(login, Refused, 119));
        Assert.Equal(LobbyTurn.PressOk, Show(login, Refused, 3));
    }

    [Fact]
    public void A_switch_stops_at_an_error_a_new_login_does_not_solve()
    {
        var login = Login(backIn: false, lost: false);
        Assert.Equal(LobbyTurn.Stop, Show(login, Refused, 1));
        Assert.Equal(LobbyTurn.PressOk, Show(Login(backIn: false, lost: false), Lost, 40));
    }

    [Fact]
    public void A_login_that_ends_at_the_title_screen_without_an_error_is_tried_again()
    {
        var login = AtTheList();
        Assert.Equal(LobbyTurn.Answer, Show(login, Asks, 5));
        Assert.Equal(LobbyTurn.Wait, Show(login, Title, 60));
        Assert.Contains("went back to the title screen", Text(login, Title));
        Assert.Equal(LobbyTurn.Start, Show(login, Title, 2));
    }

    [Fact]
    public void A_queue_is_waited_out_but_not_for_ever()
    {
        var login = AtTheList();
        Show(login, Asks, 5);
        Assert.Equal(LobbyTurn.Wait, Show(login, List, 2 * 3600));
        Assert.Equal(LobbyTurn.Stop, Show(login, List, 3601));
    }

    [Fact]
    public void A_slow_connection_is_not_given_up_while_it_connects()
    {
        var login = Login();
        Show(login, Lost, 40);
        Assert.Equal(LobbyTurn.Start, Show(login, Title, 5));
        Assert.Equal(LobbyTurn.Wait, Show(login, Connecting, 150));
        // It has stopped connecting, and the list is a moment away.
        Assert.Equal(LobbyTurn.Wait, Show(login, Title, 2));
        Assert.Equal(LobbyTurn.Pick, Show(login, List, 1));
    }

    [Fact]
    public void A_start_that_leads_nowhere_is_pressed_again_later()
    {
        var login = Login();
        Show(login, Lost, 40);
        Assert.Equal(LobbyTurn.Start, Show(login, Title, 5));
        Assert.Equal(LobbyTurn.Wait, Show(login, Title, 118)); // 60 s for the list, then a minute's pause
        Assert.Equal(LobbyTurn.Start, Show(login, Title, 5));
    }

    [Fact]
    public void What_is_left_of_the_world_is_not_answered()
    {
        var login = Login();
        Assert.Equal(LobbyTurn.Wait, Show(login, new LobbyView(Asks: true), 60));
        Assert.Null(Text(login, new LobbyView(Asks: true)));
    }

    [Fact]
    public void Somebody_else_s_login_is_left_to_them()
    {
        answersSince = null;
        var login = Login();
        Show(login, Title, 5);
        answersSince = now.AddMinutes(-5);
        // They pressed Start, met an error, pressed OK and are at the list: none of it is ours.
        Assert.Equal(LobbyTurn.Wait, Show(login, Refused, 60));
        Assert.Equal(LobbyTurn.Wait, Show(login, List, 60));
        Assert.Equal(LobbyTurn.Wait, Show(login, Asks, 60));
        Assert.Contains("Somebody", Text(login, List));
        // Back at the title screen, they have a minute before it goes on.
        Assert.Equal(LobbyTurn.Wait, Show(login, Title, 58));
        Assert.Equal(LobbyTurn.Start, Show(login, Title, 5));
    }

    [Fact]
    public void An_error_somebody_else_left_on_screen_is_theirs_for_a_minute()
    {
        var login = Login();
        answersSince = null;
        Show(login, Title, 5);
        answersSince = now.AddMinutes(-5);
        Assert.Equal(LobbyTurn.Wait, Show(login, Refused, 60));
        Assert.Contains("Somebody", Text(login, Refused));
        Assert.Equal(LobbyTurn.PressOk, Show(login, Refused, 2));
        // What its OK leads to is XIV MCP's to go on with.
        Assert.Equal(LobbyTurn.Pick, Show(login, List, 2));
    }

    [Fact]
    public void An_error_while_the_map_opens_is_not_run_into_again_at_once()
    {
        var login = Login(backIn: false, lost: false);
        Assert.Equal(LobbyTurn.OpenMap, Show(login, Title, 1));
        Assert.Equal(LobbyTurn.Wait, Show(login, Lost, 60));
        Assert.Equal(LobbyTurn.PressOk, Show(login, Lost, 2));
        Assert.Equal(LobbyTurn.OpenMap, Show(login, Title, 2));
    }

    [Fact]
    public void Somebody_who_presses_the_refused_login_s_ok_takes_over()
    {
        var login = AtTheList();
        Show(login, Refused, 10);
        Assert.Equal(LobbyTurn.Wait, Show(login, List, 300));
        Assert.Equal(LobbyTurn.Wait, Show(login, Asks, 300));
    }

    [Fact]
    public void A_restarted_login_goes_on_with_the_list_the_first_one_opened()
    {
        Assert.Equal(LobbyTurn.Wait, Show(Login(), List, 60));
        Assert.Equal(LobbyTurn.Pick, Show(Login(ours: true), List, 1));
    }

    [Fact]
    public void Start_at_another_data_center_s_list_goes_back_and_opens_the_map()
    {
        var login = AtTheList();
        login.ReturnedToTitle(now);
        Assert.Equal(LobbyTurn.Wait, Show(login, List, 3)); // the list it leaves is still on screen
        Assert.Equal(LobbyTurn.Wait, Show(login, Nothing, 5));
        Assert.Equal(LobbyTurn.OpenMap, Show(login, Title, 2));
        Assert.Equal(LobbyTurn.Choose, Show(login, Map, 2));
        Assert.Equal(LobbyTurn.Pick, Show(login, List, 2));
    }
}
