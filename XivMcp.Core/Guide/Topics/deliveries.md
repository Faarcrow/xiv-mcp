---
id: deliveries
title: Custom deliveries, Grand Company and collectables
when: do my custom deliveries, what do my clients want, watch the rank-up, grand company supply and provisioning missions, expert delivery, collectables for scrips
tools: do_custom_deliveries, get_custom_deliveries, deliver_to_grand_company, turn_in_collectables
---
## Custom deliveries

Satisfier (0.0.0.51 or newer) does them, with the Custom Deliveries module allowed; crafting needs Artisan, gathering Gather &
Chill, fishing WahTools.

Start with `get_custom_deliveries`: deliveries left this week (shared by all clients), each client's rank and requests,
`levelOk`, `fitUnderScripCap`, and which kinds can be delivered here.
- The whole week: `do_custom_deliveries` plans every client (those still ranking up first) and starts its own job; show the
  player the plan. `clients` and `kind` narrow it.
- One client: `deliver_custom_delivery`, which waits until it is turned in (minutes): run it as a `start_job` step.
- Fishing only when the player asks for it (kind fish). The weekly job catches the fish; for one client, `catch_fish` first.
- Satisfier's Job choice setting picks the crafter and gatherer, whatever the request's level: a request with `levelOk` false is
  refused before anything is bought.
- Only what fits under the scrip cap is delivered; when nothing fits it refuses: the player spends scrips first.
- Satisfier clicks through rank-up stories. If the player wants to watch, pass player_ranks_up: XIV MCP hands that delivery in
  and the story is theirs in game. If XIV MCP asks them in game to hand it in and the step fails though they did, skip it.
- `stop_custom_delivery` stops Satisfier; a job is stopped with `pause_job` or `cancel_job`.

## Grand Company

`get_grand_company_missions` lists today's supply and provisioning missions from anywhere, and which the bags can cover. Get the
missing items (crafting, gathering or the market board), then `deliver_to_grand_company` walks to the Personnel Officer and hands in
those missions (HQ first for supply) and spare gear for Expert Delivery, once the player approves the list in game; 'kinds' limits
the tabs. Needs Items & retainers. What would pass the seal cap goes only if the player says so in that window; otherwise spend
seals with `buy_item`, then deliver again.

## Collectables

`turn_in_collectables` trades bag collectables to an appraiser for scrips, going to one when none is near. It stops before a
scrip cap (answers No, nothing lost) and at a trade that doesn't go through (collectability too low). Needs Items & retainers.
