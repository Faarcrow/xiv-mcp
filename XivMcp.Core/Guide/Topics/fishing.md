---
id: fishing
title: Fishing and ocean fishing
when: how and when a fish bites, catch a fish for me, bait and weather, ocean fishing boats, board the next one, voyages for points
tools: find_fish, catch_fish, go_ocean_fishing, get_ocean_fishing_schedule
---
Questions about a fish: `find_fish` gives the spot, bait and mooches, tug and hookset, bite times, its time and weather windows
in real time, folklore and advice. `get_weather_forecast` is a zone's weather alone. Bait is bought with `buy_item`; a folklore
tome is read with `use_item`. To fish by hand, `navigate_to` destination place with the spot's name takes the player there.

Catching with WahTools:
- `catch_fish` starts a job: WahTools switches to Fisher, buys missing bait if its setting allows, travels, waits for the
  window and fishes. A rare fish's window can be hours away; the timeout counts that wait.
- `fish_until` is the same catch as a step of a job of your own; don't call it directly.
- `collectability` counts only collectables at or above it (lower ones stay as plain fish); `turn_in_collectables` trades them.
- To stop, pause or cancel the job; `stop_fishing` stops WahTools when no job runs it, and skips a voyage booked in WahTools
  that it is getting ready for: when WahTools is busy, ask the player first.
- `find_fish` gives 'cannotReach' when WahTools can't get to the spot (no attuned aetheryte in its zone).

Failures: "did not take the catch" means no spot it can reach, no bait it may buy, or fish data still loading: check
`find_fish`, buy the bait, retry. "WahTools is busy": `stop_fishing` first. A catch that ends short fails with WahTools' reason
and the count, and the job waits for retry or skip.

## Ocean fishing

Boarding opens every even UTC hour for 15 minutes at Limsa Lominsa's ferry docks. `get_ocean_fishing_schedule` lists the next
voyages and routes. `board_ocean_fishing` boards the one boarding now and leaves the fishing to the player; outside the window
it refuses and says when the next opens. `go_ocean_fishing` starts a job: WahTools fishes voyages until a count, points or a
fish (one voyage without a target), waiting for each boarding, so it can run for hours. Its step, `fish_ocean_voyages`, only
belongs in a job. On the boat, `get_ocean_fishing_status` shows the stop, time left, missions and points.

Ocean fishing must be unlocked, and the Ruby route for Ruby. WahTools needs a Fisher gear set, and turns AutoHook,
GatherBuddy Reborn and Pandora's Box off while it fishes.

`find_fish` needs Online lookups. The WahTools tools are the Fishing and hunting module (changes denied until allowed); the
schedule, status and boarding work without it.
