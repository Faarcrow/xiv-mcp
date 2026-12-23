---
id: items
title: Items: what you have and what it is for
when: do I have X, where is it, what's in my bags, what is this for, where do I get it, can I sell or toss it, sort my bags, use, desynth or throw away items
tools: search_inventory, get_inventory, get_item_uses, get_item_sources
---
- "Do I have X, where is it": `search_inventory`. It looks everywhere: bags, worn gear, armoury, currency, crystals, key
  items, saddlebag, FC chest and every retainer. Retainer, saddlebag and chest hits are snapshots: give their age (see
  retainers).
- "What's in my bags": `get_inventory` by container group, with free bag slots. Each item has `slot` (the real slot
  `move_items` wants) and `shown` (where the player sees it). The saddlebag is readable once opened this session
  (`open_window` "Chocobo Saddlebag").
- Gil, tomestones, scrips, seals: `get_currencies`.

## What it is for, where it comes from
- `get_item_uses`: exchanges, recipes, turn-ins and quests that take it, plus vendor price, tradable, discardable. Read
  `notChecked`: no uses listed doesn't mean useless.
- `get_item_sources` (needs 'Online lookups'): every source, from Teamcraft. For NPC shops only, `find_vendors` works offline
  (see buying).
- Raw rows: `search_game_data`, then `get_game_data_row` on the Item sheet.

Before suggesting to sell, discard or desynthesize, check `get_item_uses` (old currencies and materials often still trade),
`list_gearsets` with items=true (sets that use it) and its value (`get_market_prices`).

## Using, sorting, moving
- `use_item` for food, potions, manuals, recipe books, orchestrion rolls, mount and minion items; it answers the game's Yes
  itself.
- Tidying: prefer `sort_inventory` (the game's /itemsort) over many single moves.
- `move_items`: read `get_inventory` first and confirm a big rearrangement with the player. Saddlebag, retainer or chest
  moves need that window open; a `quantity` splits the stack (needs a free slot in the source). Worn gear, currency and key
  items don't move.
- Short of space: `store_in_armoire` (see gear).

## Desynthesis, discarding
`desynthesize_items`: the player approves the list in game on every call, so just call it. Gear-set pieces, glamoured,
melded, unique and untradable items are left alone and reported. It needs desynthesis unlocked and free bag slots; at 3 to 5
seconds an item, many items go in `start_job`. Collectables: `reduce_items` (aetherial reduction), asked the same way.
`discard_items` throws whole stacks away for good, also asked every time: only for what the player named or agreed to, and
what a vendor buys is better sold (see market).

Acting on items needs 'Items & retainers' changes in /xivmcp.
