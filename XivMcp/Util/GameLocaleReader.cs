using System;
using Dalamud.Game;
using Dalamud.Game.Config;
using Dalamud.Game.Text.Evaluator;
using XivMcp.Locale;
using FrameworkStruct = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace XivMcp.Util;

/// <summary>
/// Keeps <see cref="GameLocale.Current"/> to how the game writes for the player: at load, at login, and when the 12-hour clock setting
/// changes. Logged in, the game's own text rows write the samples (Dalamud evaluates them with the game's language, region and time
/// zone); before that, or if they can't be read, the samples the game writes per language stand in (<see cref="GameLocale.For"/>).
/// </summary>
internal sealed class GameLocaleReader : IDisposable
{
    // Addon rows: a number with the thousands separator, a percentage with one decimal, day and month, the 12-hour time of day
    // (24-hour outside English), and hours and minutes.
    private const uint NumberRow = 17, DecimalRow = 5509, DayMonthRow = 25, Clock12Row = 28, ClockRow = 33;

    public GameLocaleReader()
    {
        Svc.ClientState.Login += Read;
        Svc.GameConfig.UiConfigChanged += OnUiConfigChanged;
        Svc.Framework.RunOnFrameworkThread(Read);
    }

    public void Dispose()
    {
        Svc.ClientState.Login -= Read;
        Svc.GameConfig.UiConfigChanged -= OnUiConfigChanged;
    }

    private void OnUiConfigChanged(object? sender, ConfigChangeEvent e)
    {
        if (e.Option is UiConfigOption.Time12) Read();
    }

    /// <summary>Framework thread: the game's global text values (its region among them) and its macro time live there.</summary>
    private static unsafe void Read()
    {
        var language = Svc.ClientState.ClientLanguage switch
        {
            ClientLanguage.Japanese => "ja",
            ClientLanguage.German => "de",
            ClientLanguage.French => "fr",
            _ => "en",
        };
        var framework = FrameworkStruct.Instance();
        int region = framework == null ? 0 : framework->Region;
        var clock12 = Svc.GameConfig.UiConfig.TryGet(nameof(UiConfigOption.Time12), out bool twelve) && twelve;
        var locale = GameLocale.For(language, region, clock12);
        if (Svc.ClientState.IsLoggedIn)
        {
            try
            {
                static string Write(uint row, params SeStringParameter[] values) => Svc.SeStrings.EvaluateFromAddon(row, values).ExtractText();
                static uint Unix(DateTime local) => (uint)new DateTimeOffset(local).ToUnixTimeSeconds();
                var am = new DateTime(2001, 12, 15, 8, 5, 0, DateTimeKind.Local);
                var pm = am.AddHours(12);
                locale = GameLocale.FromSamples(
                    Write(NumberRow, 1_234_567u),
                    Write(DecimalRow, 132u),
                    Write(DayMonthRow, Unix(am)),
                    clock12 ? Write(Clock12Row, Unix(am)) : Write(ClockRow, 8u, 5u),
                    clock12 ? Write(Clock12Row, Unix(pm)) : Write(ClockRow, 20u, 5u));
            }
            catch (Exception ex)
            {
                Svc.Log.Warning($"[MCP] Could not read how the game writes numbers and dates ({ex.Message}); using {locale.Source}.");
            }
        }
        if (GameLocale.Current.ToString() != locale.ToString()) Svc.Log.Information($"[MCP] Numbers, dates and times as the game writes them: {locale}");
        GameLocale.Current = locale;
    }
}
