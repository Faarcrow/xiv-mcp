---
id: fashion
title: Fashion Report
when: do this week's Fashion Report, 80 or 100 points, what is the theme, present my own outfit, put my normal gear back on
tools: get_fashion_report, complete_fashion_report, present_fashion_report
---
Start with `get_fashion_report` (it changes nothing). Check:
- `unlocked` (else `unlockQuest`), `judgingOpen` with its times (Friday 08:00 UTC to the Tuesday reset), `attemptsLeft` (4 a
  week, the best counts; known after talking to the Masked Rose this session).
- `hintsAreThisWeeks`: from the reset until fashionreportxiv.com posts the week there is no theme or plan yet. Until
  `dyesKnown`, the plan leaves dyes out.
- `plan`: expected score, the gear set it is for, where each piece comes from, about how much gil it spends. With
  `hasLeaderTitle` true, 100 adds nothing over 80.

To do it: `complete_fashion_report` with the target (80 by default). It plans again and starts one job that gets the pieces
(retainer, armoire, dresser looks on a glamour plate, vendor, market board up to max_market_price, a dungeon with AutoDuty),
buys and applies the dyes, puts the outfit on and presents it. Choices are asked in game, not by you: purchases, replacing
a dye or look the player chose, starting while judging is closed (the job then only prepares the outfit) or before the week's
hints are out. If no outfit reaches the target it says how far the best gets and starts nothing: offer 80, a higher
max_market_price, or the player's own outfit.

The job's finally steps, which also run on cancel, put back the gear set and outfit worn at the start (`restore_outfit`) and
move pieces worn for the report to the bags. `restore_outfit` only runs as such a step, with the job's snapshot. After a
second cancel stops them, `switch_gearset` puts the set back. A glamour plate can only be reapplied outside the Gold Saucer.

The player's own outfit: `present_fashion_report` puts on the pieces given and presents (judging must be open). To prepare
them: `equip_items`, `dye_item`, and in an inn room (`navigate_to` inn) `retrieve_glamour_item` or `edit_glamour_plate`;
`get_glamour_dresser` (cached when the dresser was last opened) and `get_armoire` show what is stored.

Pieces the job bought may be thrown away after judging, only once the player approves in game. Needs Online lookups; the tools
are the Gold Saucer module (no plugin needed) and each job step follows its own module.
