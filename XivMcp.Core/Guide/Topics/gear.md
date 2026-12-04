---
id: gear
title: Gear, gearsets, materia, dyes and glamour
when: what am I wearing, put on better gear, switch job, save a gearset, meld materia, dye this, glamour plates, dresser or armoire
tools: get_equipment, list_gearsets, equip_recommended_gear, switch_gearset
---
- `get_equipment`: worn gear per slot with item level, materia, dyes, glamour and the average item level.
- `list_gearsets`: saved sets and missing pieces; with a set or items=true, every piece and where it is. Check it before
  selling or replacing a piece.

## Changing gear
- Change job: `switch_gearset` by number, name or job (that job's highest item level set).
- Best gear on hand: `equip_recommended_gear`, the game's Recommended Gear; save=true also saves into the worn set. Pieces it
  couldn't put on are in notPutOn (e.g. a full armoury tab).
- Given pieces: `equip_items`. It checks job and level; name a ring twice for both hands; 'look' picks a copy by its glamour.
- `update_gearset` saves the worn gear into a set, copies one with 'from', deletes or renames (needs 'UI editing'). Tools
  that pick a job's set take the first one, so fix an old or incomplete first set this way.
- New gear: see buying and market.

## Materia
`meld_materia` with one entry per materia, from the bags. Run 'dry_run' first and show the player the slots, chances and
materia it expects to use: a failed overmeld uses the materia up. 'max_failures' and 'min_chance' bound the loss. Overmelding
needs Advanced Materia Melding.

## Dyes
`dye_item` with the color's name uses one dye from the bags (most colors: Standard Spectrum Dye) and fails without it; buy
one first (`buy_item`). On a glamoured piece the glamour takes the color.

## Dresser, armoire, plates
- `get_glamour_dresser` is a snapshot from the last time the dresser was opened; `get_armoire` is live ('show_missing' lists
  what isn't stored).
- In an inn room (`navigate_to` inn): `retrieve_glamour_item` takes an item out, `store_in_armoire` puts eligible items in,
  `edit_glamour_plate` puts looks and dyes on a plate and applies it to the worn gear. Its other slots are cleared.
  Overwriting a plate in use, or a worn piece losing its look, is asked in game.
- `restore_outfit` only runs as a job's last step: the Fashion Report job uses it to put back the outfit worn when it began.

Gear changes don't work in combat. Melding, dyeing, equipping, dresser and armoire need 'Items & retainers' changes;
`switch_gearset` and `equip_recommended_gear` need 'Game & navigation'.
