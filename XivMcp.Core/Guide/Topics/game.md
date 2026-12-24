---
id: game
title: Game state, character, windows and game data
when: am I logged in, connection lost, my character and levels, what I unlocked or collected, look up game data, a stuck window, macros, waymarks, switch character
tools: get_game_status, get_character, check_unlocks, search_game_data
---
Start with `get_game_status`: logged in, character, zone, duty and condition flags (combat, mounted, crafting, cutscene)
explaining why an action would be refused. Game data works logged out. What is left today and this week, and when it resets:
`get_timers`; Challenge Log: `get_challenge_log`.

- Character: `get_character` (profile, stats, effects), `get_class_jobs` (levels, EXP), `get_job_actions`, `get_hotbars`,
  `get_party`, `get_targets`, `get_fates`, `get_companions`.
- Collections: `get_collections` for mounts, minions, emotes, orchestrion, fashion accessories and facewear. Others:
  `list_unlock_categories`, then `check_unlocks` (filter locked for what is missing). Achievements and titles may be a
  snapshot: `load_game_data` loads them fresh.
- Game data: `search_game_data` finds rows by name, `get_game_data_row` gives all columns (depth for nested lists),
  `list_game_sheets` names the sheets.

Windows: `list_windows`, `open_window`, `close_window` for main menu windows; `inspect_window` lists what is shown or
reads a window no other tool covers. After talking to an NPC, `get_menu` shows its choices or a Yes/No prompt and
`select_menu_option` answers. A window or conversation holding the character (interacting "did not react"):
`recover_game_state`.

Macros: `get_macros`, then `set_macro` (dry_run first) or `clear_macro`; both back up the old content and refuse while the
macro window is open. Waymarks: `list_waymark_presets`, `get_waymark_preset` (with an arena picture), `set_waymark_preset`, and
`place_waymark_preset` inside a duty, out of combat.

Caches: retainers, submersibles, glamour dresser, saddlebag and FC chest are snapshots. `get_cache_status` gives each age
and how to refresh it: ask the player, then `wait_for_cache_refresh`.

`take_screenshot` asks the player by default; describe only what they asked about, not chat or names. `switch_character` logs
into a character from `list_characters` (not in a duty, combat, crafting or gathering); `refresh_character_list` learns the
data center's list. Connection lost (90002): `log_back_in`. `show_xivmcp_window` shows the player a job or setting in /xivmcp. If tools act oddly: `run_self_test`;
`get_automation_status` shows what XIV MCP pauses.

Changes need Game & navigation (windows, menus, logins) or UI editing (macros, waymark slots).
