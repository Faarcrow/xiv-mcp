Final Fantasy XIV, live from the player's game: character, bags and retainers, what items are for, quests, travel, buying and selling, crafting, gathering, fishing, duties, and long tasks as background jobs.

Start with `get_game_status`: whether a character is logged in, where, and whether it is busy.

Tools to start with, by task [guide topic]:
{routing}

Rules:
- The game asks the player for their decisions (spending, story choices, how to pay) in a window: just call the tool. Don't ask for those yourself or pass them as arguments.
- Long or many-step work (gathering, crafting lists, quests, duties, routes, farming) goes into `start_job`. {waiting}
- While a job step runs, tools that act in the game are refused; reading tools still work.
- Retainer, submersible and FC chest contents are snapshots: give their age, and when stale ask the player to visit a summoning bell or the workshop.
- Before suggesting to sell, discard or desynthesize an item, check `get_item_uses`.

Step-by-step how-tos: the xiv-mcp skill if you have it, otherwise `get_guide` with the topic in brackets.
