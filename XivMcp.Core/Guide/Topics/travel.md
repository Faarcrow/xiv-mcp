---
id: travel
title: Travel, map flags and other worlds
when: take me to an NPC, a bell, the inn, my house or a spot on the map, go to a zone, teleport, flag the map, route through stops, visit a world
tools: navigate_to, get_navigation_status, set_map_flag, visit_world
---
`navigate_to` is how the character moves. With MappingTheRealm (2.0 or newer) every trip is planned for it:
aetherytes, aethernet, zone doors, mount and flying. Lifestream takes it into the inn room, a house, the apartment or the
workshop. Without them XIV MCP flags the map or asks in game and waits for the player: tell them. `get_navigation_status` says
which applies and what a running trip waits for.

Destinations:
- npc: anyone by name or id; add `zone` when the name stands in several places. Unplaced namesakes: the error lists their ids.
- object: a named thing in this zone, such as an aetheryte, an aethernet shard or a market board.
- place (map x/y, or a fishing spot), flag (the map flag), zone (anywhere in it).
- summoning_bell (bell=preferred for the player's chosen spot), company_chest, workshop, inn, home, fc_house, apartment, and plot
  (district, ward, plot on this world; MappingTheRealm only).

There is no teleport tool: MappingTheRealm teleports when that is the way, never below the gil the player keeps in /xivmcp
(only `visit_world`'s teleport to the World Visit aetheryte does not check it).
`get_aetherytes` lists the attuned aetherytes and what each teleport costs.

It returns on arrival with the steps taken; then `interact_with_object` (`get_nearby_objects` finds things, `get_position` gives
the spot). Call it directly for one trip; a trip followed by work there, or one the player makes themselves, fits better as
steps of one `start_job`. Tools that go somewhere themselves (`buy_item`, `turn_in_collectables`, quests) need no trip first.
MappingTheRealm maps a zone on the first visit, standing still for up to two minutes in a big one: that is no reason to stop it.

The player travels, XIV MCP marks the way: `set_map_flag` and `clear_map_flag`; `start_route` flags stop after stop as its own
job; `wait_until_arrived` is a job step that waits for the player.

`visit_world` goes to another world (MappingTheRealm in the region, Lifestream to another region, else the player travels and it
waits); `switch_character` logs into another one.

Failures: "already running" or the player wants to stop: `stop_navigation`. No travel in a duty. A failed route gives
MappingTheRealm's reason and the steps so far; an NPC missing on arrival may only show during a quest. Needs Game & navigation.
