---
id: buying
title: Buying from NPC vendors and exchanges
when: buy X from a vendor, where can I buy X, spend my tomestones, scrips or seals, buy ceruleum tanks or other FC credit items
tools: find_vendors, buy_item, get_currencies, request_spending_approval
---
"Where can I buy X": `find_vendors` gives every gil shop and exchange (tomestones, scrips, seals, items), the cost of one
trade, what the player holds, the NPCs, and why a way is locked or unreachable ('notThere': vendors the story hasn't put up yet). `get_currencies` gives balances. For items no
NPC sells, `get_item_sources` (needs 'Online lookups').

To buy, call `buy_item` with the whole shopping list; it plans the fewest stops, travels and buys. Don't ask the player how
to pay or to confirm prices: one window in game shows each cost and, where there are several ways, lets them choose. Gil-only
lists ask only above the player's gil limit. Use 'pay_with' only if the player named a currency; 'own' for "until I have N"
(a retry then buys only what is missing); 'up_to' after farming a currency whose yield varies.

More than 6 items or more than one stop is refused as a direct call: put it in `start_job` as one `buy_item` step.

## Reading the result
- Left out, with the reason: already learned, locked (quest, achievement, GC rank), a zone not unlocked or aetheryte not
  attuned, can't afford, or below what the player keeps in /xivmcp. Tell the player.
- Not bought in full: the call fails at the end, saying what was bought; a job waits.
- A stop not reached: one reason for all its items, with "Also sold by" naming other vendors; buy each alone with 'npc'.
- Full bags stop the list.
- Wrong vendor or shop: pass 'npc' (an id from `find_vendors`), or 'menu_option' if the menu entry isn't found.
- Sold by no NPC in the game data: the player is asked to open a shop that sells it.
- Seal exchange: only the player's own Grand Company, Ventures included.
- Company credits (Ceruleum Tanks, the OIC Quartermasters' items): `buy_item` reads the credits and the character's FC rights from
  the Free Company window first; the workshop mammet is reached through the FC house. Credits are always asked in game.

## Standing approvals
For a job that buys repeatedly, `request_spending_approval` asks once in game. If it's still waiting after 20 seconds, check
`list_approvals` later. Pass its id as 'approval' to `buy_item` (or, for gil, `buy_from_market_board`). `revoke_approval`
ends one.

Needs 'Market & purchases' changes; travel needs MappingTheRealm and 'Game & navigation'.
