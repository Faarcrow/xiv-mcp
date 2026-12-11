---
id: jobs
title: Background jobs: long work, and how it went
when: do this for hours, run it in the background, is it done yet, why did it stop, pause it, carry on, cancel it
tools: start_job, wait_for_job, get_job, update_job
---
A job is a queue of tool calls XIV MCP runs in the game, one after another, for as long as they take. It does not need this
conversation: the player can close the app and the job keeps going.

## When to use a job

- Use `start_job` for anything long or with several steps: gathering or crafting lists, quests, duties, farming, routes,
  fishing, voyages, waiting for ventures (`wait` as a step). Some tools only run as a job step; their description says so.
- Call a tool directly when it is quick and you need its answer to decide what comes next (reading state, one purchase, one
  trip). Mixing works well: look around directly, then start a job for the long stretch.
- Steps run with the player's settings, each step checked on its own. A string argument `"{{stepId.path}}"` takes a value from
  an earlier step's result.
- The player sees a step by a title made from its arguments; add a 'note' only when it says more.
- While a step runs, tools that act in the game are refused; reading still works. Pause the job first if you must act.

## Watching a job

- `wait_for_job` returns when the job stops running: completed, failed, cancelled, paused, or pending. Use it instead of
  calling `get_job` again and again. If it comes back with `stillRunning`, the job is fine and still going.
- If your app keeps the conversation free while a tool runs, wait right away and keep talking. If it doesn't, wait only while
  the player waits too; otherwise end your turn and say you will look when they ask.
- `get_job` shows every step with its result or error and the log ('brief' keeps it short). `list_jobs` shows all jobs.
- The current step's `status` says what it does now, with a count and any `warning`, as the player's overlay shows it.

## When a job stops

- Pending: a step failed, was stopped, or fell short (did part of its work; 'left' says what). Read it in `get_job`, then
  `update_job`: accept a short step as it is, retry (a list goes on with the rest), skip, edit or add steps, and resume.
  Mark a step 'accept_partial' when short is fine for it.
- Paused: by the player, by you (`pause_job`), a reload or a logout. `resume_job` continues it (the step starts over); after a
  lost connection it goes on when the same character is back.
- Stopped by the player in the game (Esc, their own stop): ask before resuming.
- A job that used a summoning bell leaves it before it counts as completed (cancelled: right after); a retainer the player
  kept for its buyback stays.
- `cancel_job` ends it for good. Jobs from earlier sessions stay: check `list_jobs` before starting a duplicate.
