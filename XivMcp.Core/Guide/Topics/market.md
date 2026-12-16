---
id: market
title: Market board: prices, buying, selling, listings
when: what is X worth, buy X on the market board, sell this, undercut my listings, what sold, sell junk to a vendor
tools: get_market_prices, sell_item, buy_from_market_board, reprice_listings
---
## Prices
- `get_market_prices` (needs 'Online lookups'): Universalis listings, sales, averages and sales per day for home world, data
  center or region; can lag.
- `refresh_market_prices` reads the live board for current prices (walks to one; Dalamud uploads it to Universalis). A direct
  call reads up to 10 items on the current world; more, or other worlds, go in `start_job`.

## Buying
`buy_from_market_board` with each item's quantity (or 'own') and 'max_unit_price': set it from recent prices; tell the
player. The player picks the plan (how many worlds) in game; don't ask. A direct call whose plans visit other worlds, or with
more than 10 items, is refused: run it as a job step, or pass 'this_world_only' (it says what a trip would save). Other
worlds' prices need 'Online lookups'. Items still missing fail the call at the end; a job then waits.

## Selling
Check `get_item_uses` and `list_gearsets` first. Next to a bell (`navigate_to` summoning_bell); the retainer stays open:
- `sell_item` lists 'items' from the bags (from=retainer: hers) just under the live cheapest offer (Penny Pincher's rules
  if installed); 'split' makes equal listings. It refuses less than half the Universalis average unless 'allow_low_price';
  'min_price' sets a floor, 'max_price' a ceiling. 20 listings per retainer.
- `reprice_listings` undercuts where someone is cheaper; 'dry_run' first. Cuts over 'max_drop_percent' are skipped and
  reported. 'items' limits it to those listings, and with 'price' sets each exact price: one call for many.
- `retrieve_listing` takes listings back, to merge small ones into one stack.
- `get_sale_history`: a retainer's last 20 sales, with buyers.

Anywhere: `get_market_listings` (from the cache; compare=true flags undercut ones) and `get_sales` (notices seen while XIV
MCP ran).

## Selling to a vendor
`sell_to_vendor` sells at a merchant's open shop, or through the 'retainer' named next to a bell; from=retainer sells that
retainer's own items, nothing moved to the bags. Vendors pay little: compare the vendor price (`get_item_uses`) with
`get_market_prices`. Gear-set pieces are skipped, untradables need the player's OK in game, saddlebag
copies must be moved to the bags. Closing that shop or retainer may ask the player about buyback; if declined,
`close_retainer` or `close_window` fails.

Needs 'Market & purchases' changes; other worlds also 'Game & navigation'.
