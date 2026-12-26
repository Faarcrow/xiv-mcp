---
id: gold-saucer
title: Triple Triad and the Cactpot
when: which Triple Triad cards I'm missing, beat or farm an NPC, collect every card, build a deck, play Mini or Jumbo Cactpot
tools: list_triad_cards, farm_triad_cards, play_triple_triad, play_mini_cactpot
---
Reading cards, opponents and decks works with Saucy or TriadBuddy; playing and the Cactpot need Saucy. They are the Gold Saucer
module in /xivmcp (changes denied until the player allows them).

## Triple Triad

- Missing cards: `list_triad_cards` (missing by default; source npc keeps cards opponents give, with a summary of where).
  Opponents: `list_triad_npcs` gives where they stand, rules, fee, cards, `unlockQuests`, `notThere` (not put up by
  the story yet), `hours` and `availableNow`.
- Collecting: `farm_triad_cards` starts a job. With an npc (and a card) it plays that opponent until the card, or all their
  cards, drop. Without one it goes opponent to opponent from the current zone, leaving out locked opponents and, by default,
  those outside their hours; zone and max_npcs keep it small.
- A number of matches, or until any card drops: `play_triple_triad` as a job step. Match fees cost MGP.
- Decks: `get_triad_decks`; `set_triad_deck` saves five owned cards (at most one 5-star and two of 4 stars or more);
  `build_triad_deck` runs Saucy's optimizer into deck 5 for a few minutes, best as a job step. Deck "optimized" on play or
  farm builds it first.
- Dropped cards wait in the bags and count as had, but join the collection only once used: register them with `use_item`.
- `get_saucy_stats` gives wins, MGP and drops. `stop_saucy` stops Saucy outside a job; a job is paused or cancelled instead.

Failures: "can't be challenged yet" names the quest to finish first. "Saucy stopped before a match began": the opponent is out
of reach or outside their hours. An opponent that turns the player away fails the step: skip it. "Saucy is already playing":
`stop_saucy`, or wait.

## Cactpot

- `play_mini_cactpot`: today's tickets, up to 3 (10 MGP each); Saucy picks the spots. They reset at 15:00 UTC.
- `play_jumbo_cactpot`: weekly. Collects last week's prizes and buys up to 3 tickets with the player's 4-digit numbers, or
  random ones. Saucy walks to the broker with MappingTheRealm; without it the player talks to the broker.

Both go to the Gold Saucer first: from far away, run them as job steps. A Gold Saucer VIP Card is used before collecting
Jumbo prizes when the /xivmcp setting says so. MGP is in `get_currencies`.
