---
id: retainers
title: Retainers, ventures, submersibles and the FC chest
when: what my retainers hold, give or take items or gil from a retainer, send ventures, run AutoRetainer, send or repair subs, FC chest
tools: get_retainers, get_retainer_inventories, refresh_retainer_inventories, get_submersibles
---
`get_retainers` (job, gil, venture end time) and `get_retainer_inventories` (items, gear, crystals, listings) read snapshots:
tell the player the age from their `cache` block. To refresh, `refresh_retainer_inventories` next to a bell opens each
retainer once; or the player opens one while `wait_for_cache_refresh` waits (cache "retainers"). `get_cache_status` lists
every cache.

## At the summoning bell
Next to a bell (`navigate_to` summoning_bell; home world only), retainer tools use it themselves, get past whatever window
is open, and leave the retainer open for the next call ('retainerOpen' in results). Then:
- `transfer_retainer_items`: whole stacks between retainers, or retainer and bags (needs free bag slots).
- Part stacks or crystals: `open_retainer`, then `move_items` (RetainerPage1-7, RetainerCrystals).
- `move_gil` moves gil.
- Done at the bell: `close_retainer` with close_list=true (a job does it when it ends). After `sell_to_vendor` through a
  retainer the player may be asked first; a decline keeps it open.

## Ventures
- `find_ventures`: which venture brings an item, and which retainer can take it.
- `assign_venture` sends one. It never interrupts a running venture but suggests one to recall; `recall_venture` loses that
  progress, only after the player approves in game.
- `run_autoretainer` at a bell lets AutoRetainer collect and resend by its own settings; `get_automation_status` shows if it
  is busy.
- Waiting for a return: a `wait` step in a job; `collect_venture` takes the report without resending.

## Submersibles
`get_submersibles` is a snapshot; return times stay right. In the workshop (`navigate_to` workshop), `deploy_submersible`
without a name resends every returned one on its last route, collecting loot and repairing parts under 20% first. For a new
route, `collect_submersible` first (rank and sectors change), then deploy with the points. `repair_submersible` uses Magitek
Repair Materials; `recall_submersible` ends a voyage without loot or refund. Fuel: `buy_item` Ceruleum Tank (company credits).

## FC chest
`get_fc_chest` shows the last snapshot anywhere. At a chest (`navigate_to` company_chest goes to the nearest: any city's
serves every FC; `interact_with_object` "Company Chest") it reads live, and `move_items` (FreeCompanyPage1-5) and `move_gil`
with where=fc_chest work. FC rank decides gil withdrawals.

Changes need 'Items & retainers'; walking to a bell 'Game & navigation'.
