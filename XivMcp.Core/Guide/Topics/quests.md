---
id: quests
title: Quests and allied society dailies
when: do this quest and the ones before it, unlock something, carry on the story, beast tribe dailies, is this quest done, find quests, abandon one
tools: complete_quest, get_quests, do_tribe_dailies, find_quests
---
Quests are done by Questionable (16.1 or newer), which walks (with MappingTheRealm), fights, teleports and talks by itself. Its
changes need the Questionable module allowed in /xivmcp.

- The journal, or whether given quests are done, accepted and on which step (live): `get_quests`. Allied society ranks and
  reputation: `get_allied_societies`; allowances: `get_timers`. Questionable's state and the next main scenario quest:
  `get_questing_status`.
- Which quests unlock or reward something: `find_quests`, then hand the ones the player picks to `complete_quest`.
- Quests with everything they need first: `complete_quest`, which starts its own job (no tool only accepts a quest). With dry_run
  it only shows the plan. Quests Questionable has no path for stop it: the player does those first. Read its duties and level
  warnings to the player; Questionable switches to a job that has the level by itself.
- The day's allied society quests: `do_tribe_dailies`, also its own job, with a preview. Allowances come back at 15:00 UTC.
- The main scenario with no end: `start_main_scenario`, no job; it runs until `stop_questing`, a duty or a level stops it
  (`get_questing_status` shows where it is). To stop at a quest, use `complete_quest` with it. `do_quests` is the step those jobs
  run: use it only inside your own `start_job`.

## The story

Questionable skips talk and cutscenes and answers dialogue choices. If the player wants to watch, pass `watch` (kinds such as
main_scenario, or quests): those scenes are then theirs in game. A choice between quests that shut each other out is always made
by the player in game; never ask for it.

## When the job stops

- It names a step left to the player (a duty, a quest battle, something by hand): they do it (a duty can be a `run_duty` job),
  then retry the job's step; completed quests are left out.
- Paused: the player stopped Questionable; ask before `resume_job`. Failed with Questionable's reason: tell the player.
- `stop_questing` stops after the fight and pauses the job; `cancel_job` ends it.

`abandon_quest` loses the quest's progress (a daily's allowance stays spent) and doesn't ask in game: be sure the player wants it.
