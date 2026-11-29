---
kind: work-item
date: 2026-11-29
area: web
card: t_201ac328
pr: null
title: Travel reachability comes from the server, so the map can offer a multi-hop walk
---

# Travel reachability comes from the server (`t_201ac328`)

## The defect

`TravelToNode` has planned a breadth-first route over the derived map graph since `t_80b15c1f` (PR #361), but the
client still derived adjacency itself (`session.svelte.ts` `adjacentNodeIds`, the set of `toNodeId`s of the current
node's traversable visible edges) and disabled the travel button for anything that was not one edge away. A node two
walks away read as unreachable to a player even though the server would have walked it.

## The shape of the fix

- `GetMapGraphHubResult` carries `ReachableNodeIds` (the travel planner's answer for the board the character stands
  on) and `UnreachableReasons` (node id → the sentence `TravelToNode` would refuse with). Both empty when the returned
  board is not the one the character stands on, because travel from it cannot be planned.
- `TravelRoutePlanner.ReachabilityAsync` is the single place the rule lives: one breadth-first walk over the passable
  graph (a destination is exempt from the passage rule exactly as it is in `PlanAsync`; only nodes walked *through*
  must pass), then `PlanAsync` per remaining visible node so the reason is travel's own wording.
- `TravelRefusal.Blocked`/`NoPath` are shared by the handler and the reachability pass, so the two sentences cannot
  drift. `Veldrath.Server/Hubs/GameHub.cs` no longer claims the handler validates adjacency.
- The client reads `reachableNodeIds`/`unreachableReasons` off `MapGraphReceived`, gates the travel button, the map
  node styling, search shortcuts and the dungeon room list on them, and prints the server's sentence under a disabled
  button. `adjacentNodeIds` survives only for the one-step "Routes" shortcut strip, which really is adjacency.
- The board is re-read after *every* walk, not only a cross-board one: reachability is a function of where the
  character stands, so a stale set would offer the previous node's routes.
- `NodeTraveled.path` is announced in the chat log for any route longer than one edge ("Route: A → B → C").

## Evidence

- Seeded: 19 zone boards, 4 map-offered multi-hop walks walked in one request (e.g. Crestfall
  `first-light-camp → crestfall-square → aurelian-market`), 2 map refusals matched verbatim by the walk
  (`The path to 'Road to The Droveway' is blocked at 'The Strangled Oak': it has not been discovered.`).
- Unit: a two-hop destination is reachable and a destination behind a hidden quest-gated node is refused with the
  exact sentence; the client test that used to assert "not adjacent" is re-pointed at the server's answer.
