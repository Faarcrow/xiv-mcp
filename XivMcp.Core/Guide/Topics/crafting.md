---
id: crafting
title: Crafting and gathering
when: craft an item or a list, what a recipe needs, gather or fetch the missing materials, craft collectables up to the scrip cap
tools: plan_craft, obtain_items, prepare_craft_plan, gather_until
---
Start with `plan_craft` (it changes nothing): it shows the crafts in order, the stock in the bags and cached retainer inventories,
what is missing and where to get it, and batches when the bags are too small. Its warnings name crafts that can't be done yet
(a recipe whose crafting log page the job hasn't opened, master recipe book, specialist) and `craftByHand` steps: an equipment ingredient Artisan can't select, so the player
crafts those. Quantity "fill" plans as many as fit, for collectables also under the scrip cap.

- A few crafts of one item: `craft_item` (direct: about 40 s, then done=false while Artisan goes on).
- A project: `prepare_craft_plan` writes the Artisan list and builds Raphael solutions with the stats Artisan will use, then
  `run_crafting_list` in a job crafts it and reports per recipe. Prefer it to `crafting_control` start_list, which doesn't
  follow the list.
- Lists by hand: `get_crafting_lists`, `set_crafting_list`, `delete_crafting_list`; `crafting_control` pauses, resumes or stops.

Getting everything: `obtain_items` plans by the player's rules (as `plan_craft`'s decisions show: 'preset', 'max_unit_price')
and adds the steps to its job: retainers, vendors, currency exchanges, market board, gathering, fishing, crafts; then plans
again for what is still missing. Spending a currency is asked in its start window. Ask the player for their rules (cap, what to keep) first. By hand: `transfer_retainer_items`, `gather_until`,
`buy_item`, `buy_from_market_board`, `farm_monster_drops`.

Jobs and gear: Artisan changes to each recipe's job through that job's first gear set, so a crafter needs one. Fix a weak or
outdated first set with `update_gearset` (see `list_gearsets`). `switch_gearset` changes job by hand.

When a step fails the job waits. Missing materials or full bags: get them or make room, then retry (it crafts only what is
missing). A stall names the stuck recipe, usually one with an equipment ingredient: the player crafts it by hand, then retry or
skip. `prepare_craft_plan` refuses when a solution wouldn't finish a craft or reach the lowest collectable tier: better gear,
food or a potion first. Artisan's Endurance mode blocks lists.

Artisan and Gather & Chill have their own modules in /xivmcp (changes denied by default).
