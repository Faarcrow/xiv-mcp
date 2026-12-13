using System.Text;
using XivMcp.Connect;

namespace XivMcp.Tests;

/// <summary>Which distros wsl.exe --list --running --quiet says run (the bytes as wsl.exe wrote them on a Windows 10 PC, 2026-12-12).</summary>
public class WslListTests
{
    private static readonly string[] Registered = ["Ubuntu-24.04", "Debian", "docker-desktop"];

    [Fact]
    public void Running_distros_come_from_wsl_exes_utf16_lines()
    {
        // "Ubuntu-24.04\r\n" exactly as wsl.exe printed it with docker-desktop stopped.
        byte[] output = [.. Encoding.Unicode.GetBytes("Ubuntu-24.04\r\n")];
        Assert.Equal(["Ubuntu-24.04"], WslList.Running(output, Registered));
    }

    [Fact]
    public void Several_lines_utf8_and_a_byte_order_mark_are_read_too()
    {
        Assert.Equal(["Debian", "Ubuntu-24.04"], WslList.Running(Encoding.UTF8.GetBytes("Ubuntu-24.04\nDebian\n"), Registered).Order());
        Assert.Equal(["Debian"], WslList.Running([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("Debian\r\n")], Registered));
        Assert.Equal(["Debian"], WslList.Running([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Debian\r\n")], Registered));
    }

    [Theory]
    [InlineData("There are no running distributions.\r\n")]
    [InlineData("Es werden keine Distributionen ausgeführt.\r\n")]
    [InlineData("実行中のディストリビューションはありません。\r\n")]
    [InlineData("")]
    public void The_message_for_none_running_names_no_distro_in_any_language(string message)
    {
        Assert.Empty(WslList.Running(Encoding.Unicode.GetBytes(message), Registered));
        Assert.Empty(WslList.Running(Encoding.UTF8.GetBytes(message), Registered));
    }

    [Fact]
    public void Names_match_without_case_and_keep_the_registrys_spelling() =>
        Assert.Equal(["Ubuntu-24.04"], WslList.Running(Encoding.Unicode.GetBytes("ubuntu-24.04\r\n"), Registered));

    [Fact]
    public void A_line_that_only_contains_a_distros_name_is_not_it() =>
        Assert.Empty(WslList.Running(Encoding.Unicode.GetBytes("Debian is starting\r\n"), Registered));
}
