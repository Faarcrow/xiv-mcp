using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using XivMcp.Deliveries;
using XivMcp.Mcp;
using XivMcp.Timers;
using XivMcp.Util;

namespace XivMcp.Tools;

/// <summary>
/// get_timers: the game's timers, row by row like the Timers window lists them, read from the values the game keeps (no window opens).
/// The details stay with each timer's own tool, named per row.
/// </summary>
internal static class TimerTools
{
    /// <summary>Rows of the Timers window not read yet: their state is only in that window, or not checked against it.</summary>
    private static readonly string[] NotRead = ["Ehcatl Nine delivery quests", "Doman Enclave reconstruction", "Housing lottery", "Company projects"];

    public static IEnumerable<McpTool> Create()
    {
        yield return new McpTool
        {
            Name = "get_timers",
            Description = "Shows your daily and weekly timers: Grand Company missions, allowances, maps, ventures, resets and more.\n" +
                          "Read-only, from what the game keeps (no window opens). One row per timer, as the Timers window lists them: its state, " +
                          "the moment it names in UTC ('at': a reset, or when something is ready) and the tool with its details ('details'). " +
                          "Rows: Grand Company missions (open of all, as last fetched), leve allowances, allied society daily quest allowances, " +
                          "the next map allowance, ventures (with retainer data loaded), custom deliveries left this week, the Fashion Report, " +
                          "Adventurer Squadron training and mission, the Challenge Log reset. 'notRead' lists the Timers window's rows it " +
                          "doesn't read yet.",
            ReadOnly = true,
            Handler = (_, _) => Game.RunLoggedIn<object?>(() => new { timers = Rows(DateTime.UtcNow), notRead = NotRead }),
        };
    }

    private static unsafe List<TimerRow> Rows(DateTime now)
    {
        var rows = new List<TimerRow>();
        var (open, total, fetched) = GrandCompanyTools.MissionState();
        rows.Add(new TimerRow("Grand Company missions",
            total == 0 ? "not fetched yet" : $"{open} of {total} open" + (fetched ? "" : " as last fetched, maybe before the reset"),
            GrandCompanyDelivery.MissionDayStart(now).AddDays(1), "get_grand_company_missions"));

        var quests = QuestManager.Instance();
        rows.Add(new TimerRow("Leve allowances", $"{quests->NumLeveAllowances} allowances; more at 'at'",
            GameTimers.FromUnix(QuestManager.GetNextLeveAllowancesUnixTimestamp()), "get_active_quests"));
        rows.Add(new TimerRow("Allied society daily quests", $"{quests->GetBeastTribeAllowance()} allowances left today", null, "do_tribe_dailies"));

        var ui = UIState.Instance();
        rows.Add(GameTimers.Moment("Map allowance", ui->NextMapAllowanceTimestamp, now, "available now", "next allowance at 'at'", "not known yet"));
        rows.Add(Ventures(now));
        rows.Add(new TimerRow("Custom deliveries", $"{SatisfierBridge.Allowances()} deliveries left this week", GameTimers.NextWeeklyReset(now), "get_custom_deliveries"));
        rows.Add(Fashion(now));

        var army = GcArmyManager.Instance();
        if (army != null && army->LastTrainingCompleteNotificationTimestamp > 0)
            rows.Add(GameTimers.Moment("Adventurer Squadron training", army->LastTrainingCompleteNotificationTimestamp, now, "complete", "until 'at'", "none"));
        if (army != null && army->LastMissionCompleteNotificationTimestamp > 0)
            rows.Add(GameTimers.Moment("Adventurer Squadron mission", army->LastMissionCompleteNotificationTimestamp, now, "complete", "until 'at'", "none"));

        rows.Add(GameTimers.Moment("Challenge Log", ui->NextChallengeLogResetTimestamp, now, "reset due", "resets at 'at'", "not known yet"));
        return rows;
    }

    private static unsafe TimerRow Ventures(DateTime now)
    {
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady) return new TimerRow("Ventures", "retainer data not loaded (open a summoning bell)", null, "get_retainers");
        var retainers = new List<(ushort, uint)>();
        for (var i = 0u; i < manager->GetRetainerCount(); i++)
        {
            var r = manager->GetRetainerBySortedIndex(i);
            if (r != null && r->RetainerId != 0) retainers.Add((r->VentureId, r->VentureComplete));
        }
        var (back, out_, next) = GameTimers.Ventures(retainers.ToArray(), now);
        return new TimerRow("Ventures", out_ == 0 ? "no ventures out" : $"{back} of {out_} complete" + (next is null ? "" : "; next back at 'at'"), next, "get_retainers");
    }

    private static unsafe TimerRow Fashion(DateTime now)
    {
        var report = FashionCheckManager.Instance();
        var status = report == null || !report->IsInfoRequested || report->Theme.WeeklyTheme == 0
            ? "not looked up this week"
            : $"{report->PlayerInfo.Remaining} attempts left, high score {report->PlayerInfo.HighScore}";
        return new TimerRow("Fashion Report", status, GameTimers.NextWeeklyReset(now), "get_fashion_report");
    }
}
