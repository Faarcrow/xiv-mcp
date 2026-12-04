---
id: duties
title: Dungeons and duties with AutoDuty
when: run or loop a dungeon, farm a dungeon drop or tomestones, level a job in Trust or Duty Support, what is AutoDuty doing, stop or leave a duty
tools: run_duty, list_duties, farm_duty_item, leave_duty
---
Duties run through AutoDuty; its tools are only offered while it is loaded, and running needs the AutoDuty module and Game &
navigation allowed in /xivmcp. The character fights for real and can be defeated.

Check first:
- `list_duties`: what AutoDuty has a path for, with level, item level and modes (Support, Trust, Squadron, Regular, ...).
- A combat job: on a crafter or gatherer, pass `gearset` (`list_gearsets` names them).

Which tool:
- A known duty: `run_duty`, a number of `loops`, or `until` the bags hold an item or currency ({item, quantity} to have,
  {item, gain} more than now).
- An item, duty unknown: `farm_duty_item` finds a duty that drops it (an online lookup, unless `duty` is given), preferring one
  with NPC allies and the lowest level, and starts its own job. None found: `get_item_sources`; a monster drop out in the world
  is `farm_monster_drops`.
- Levelling a job: `run_duty` with `leveling` (Support; Trust_Group levels the Trust members evenly; Trust_Solo) and
  until_level. AutoDuty picks the dungeon before each run; when it doesn't know the Trust levels, XIV MCP has it read them (the
  Trust window opens for a moment).

A run takes about 20 minutes, so `run_duty` always goes into `start_job`. It runs on a copy of the player's default AutoDuty
profile (their repair and food settings apply) and puts their profile back afterwards.

While it runs, `get_duty_status` shows the stage, duty and loop. `pause_job` or `cancel_job` stops AutoDuty after the fight and
leaves the duty. `stop_duty` is for AutoDuty running outside a job and can leave the character inside; `leave_duty` leaves any
duty after the fight, also without AutoDuty.

Failures:
- AutoDuty stopped before the target: the job goes pending with the runs done. Check `get_duty_status` and where the
  character is, then retry the step or cancel.
- "already running": AutoDuty was started elsewhere; stop it first. A mode the duty lacks: the error lists the ones it has.
- Timed out: AutoDuty was stopped after the fight and the duty left; the error counts the runs done.

A quest job that stops at a duty: run it with `run_duty`, then go on with the quests.
