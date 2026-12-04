---
id: plugins
title: Other Dalamud plugins and their settings
when: is this plugin installed, turn a plugin or collection on or off, update my plugins, reload one, read or change a plugin's settings
tools: list_plugins, get_plugin_config, set_plugin_config, set_plugin_enabled
---
Start with `list_plugins`: installed plugins with the internal name the other tools want, version and load state. It is Game
data, so it works when everything else here is refused.

The other tools are the Plugin management module, denied by default (reading too: settings can hold passwords and keys). When
refused, tell the player; only they can allow it in /xivmcp. Don't press for it.

- On or off: `set_plugin_enabled` (kept across restarts). Reload: `reload_plugin`.
- Collections: `list_plugin_collections`, then `set_plugin_collection_enabled`. Turning one off unloads every plugin no other
  enabled collection wants, also one a running job uses. The default collection is always on.
- Updates: `update_plugins` with check_only lists them. XIV MCP updates itself last: the connection drops, so reconnect; jobs
  come back paused (`resume_job`). It is refused while a job step acts in game.
- Settings: `list_plugin_config_files` for a plugin's files, `get_plugin_config` (path and depth for big files),
  `set_plugin_config`.

Changing a setting:
- Always read it with `get_plugin_config` first. That is the saved file: a loaded plugin can hold changes it hasn't saved.
- `set_plugin_config` with dry_run shows before and after without writing.
- The real call asks the player in game with each change, unloads the plugin, writes, loads it again and keeps a backup.
  Existing keys keep their type unless allow_type_change; new keys need create_missing.
- Then tell the player exactly what changed, from what to what.

Every change asks in game, even with the module on Allow. Only turning plugins or collections on or off and updating skip the
question, when the player ticked that option in /xivmcp. Don't ask in chat for the approval: call, and the game asks.

A tool whose plugin is off isn't offered. With "Turn on plugins a task needs" on, XIV MCP loads such a plugin for the task and
unloads it once no tool or job needs it; otherwise `set_plugin_enabled`, or the player. Installing plugins is the player's. XIV MCP
won't manage itself or show its own settings. `get_automation_status` shows which plugins XIV MCP pauses right now.
