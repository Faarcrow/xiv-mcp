---
id: trading
title: Trading items and gil with another player
when: give X to my friend, trade items or gil with a player, swap items for gil face to face, stop a trade
tools: trade_with_player, get_trade, cancel_trade
---
`trade_with_player` does a whole trade in one direct call: the request, your side, waiting for theirs, the player's approval
in game, and the final confirmation.

## Before calling
- The other player must be nearby (loaded around you), named as shown over their head. XIV MCP walks up to trade range with
  MappingTheRealm; without it, the player walks up first.
- Items come from the bags only: move gear from the armoury chest first (`move_items`), and check counts with
  `search_inventory`.
- Limits: 5 stacks and 1,000,000 gil per side, and only one side can put in gil. Too many stacks: merge them
  (`sort_inventory`) or give less. Untradable items are refused before anything starts.

## What to pass
- 'give': what the player hands over. 'receive': the least they expect back. Without 'receive' it is a gift: your side goes
  in and is locked first.
- The other player accepts the request and fills in their side in their own game; each step waits up to 'timeout_seconds'
  (120 by default).

## The approval
Every trade asks the player in game, with exactly what both sides hold. It can't be approved for the session or turned off,
so don't ask for a separate confirmation of the trade itself; do ask when the name or the amounts are unclear. The window is
checked again right before the trade completes: any change, an unplanned HQ warning or less than 'receive' cancels it, and
nothing changes hands.

## Other tools
- `get_trade` shows an open trade window: who, what each side offers, who pressed Trade.
- `cancel_trade` stops an open trade or request.
- XIV MCP never accepts a request another player sends. If the player already accepted one, `trade_with_player` with that
  name continues in the open window.

Trading needs 'Trading' changes allowed in /xivmcp; reading the window is allowed by default.
