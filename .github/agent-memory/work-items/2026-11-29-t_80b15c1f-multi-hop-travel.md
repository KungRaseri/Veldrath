---
kind: work-item
date: 2026-11-29
area: map
card: t_80b15c1f
title: "Travel plans a route over the map graph instead of requiring one edge"
---

### Session — travel is a route over the derived graph (card t_80b15c1f)

`TravelToNodeHubCommand` no longer asks whether an edge joins the character's node to the requested one. It plans a
breadth-first route over the graph the seeder derived — across boards as well as within one — and walks it, then runs
the arrival once. The old adjacency check is gone, and so is the refusal that a destination on another board produced
(`Character is not on the requested map`); a journey may now start on one board and end on another.

What the code looks like now:

- **`TravelRoutePlanner`** (same file, `internal`) owns the search. Nodes are keyed by `(mapId, nodeId)`; a hop is
  either a traversable `MapEdge` in its declared direction or a door's crossing, and a crossing lands on the road
  that leaves toward where the traveller came from, and on the door's declared target when no road applies — a
  region entrance, a one-way road into the zone, or a road the character may not see. Boards are loaded lazily
  through `IMapGraphRepository.GetMapAsync` and cached per request, misses included.
- **One implementation.** A single hop is a route of two waypoints; the passage rules and the landing rule are the
  same code for a walk, a crossing and a journey of nine hops. `TravelToNodeHubResult.Path` carries the ordered node
  ids (origin first, the landing appended when the last hop crosses), so a client can render the way it came.
- **Passage is refused, never rerouted.** A whole-graph walk (no passage rules) is run only when the legal search
  finds nothing, to name the node that refuses the journey: a hidden place locked behind a `UnlockType` in
  `UnlockKeyCatalogue.ContentGatedTypes` reports the quest/item/achievement key, a merely hidden one reports that it
  has not been discovered, and an `IsInstanced` room reports that the character holds no open run
  (`IZoneInstanceService.FindResumableAsync`). The destination is exempt from that rule and keeps the arrival's own
  visibility check, which is what still lets a character reach the staged camp they were placed on.
- **Charged once.** One `UpdateMapPositionAsync` per repository, one scope resolution, one roster, one passive
  discovery sweep — all at the landing. Intermediate nodes are passed through and produce nothing.
- **Bounded.** The search is iterative, visits a node at most once, and stops expanding a path longer than the number
  of nodes the loaded boards carry, so a cyclic or hand-edited board cannot loop it.

Measured on the seeded world (`SeededMapGraphTravelTests`, routes printed by the test):

- Crestfall Square → Varenmark → back to the square in **one request**: 6 nodes / 5 hops
  (`crestfall-square → exit:region:varenmark → region:varenmark → zone:ashlen-wood → zone:crestfall → crestfall-square`).
- Crestfall Square → the furthest Varenmark marker (`the-halrow`) in **one request**: 10 nodes / 9 hops.
- Unit fixtures: 2 hops, 3 hops, and a cross-board journey of 2 hops; the refusal text names the blocker, e.g.
  `The path to 'The Vault' is blocked at 'The Sealed Gate': it is locked behind quest 'sealed-passage'.`

Not changed, and worth knowing: the seeded region boards chain their zone markers **alphabetically** by zone id, not
by geography, so a route across a region board walks markers in that order. `GetMapGraphHubCommand` was left alone —
the client already receives every visible node of the board it is looking at, which is what a within-board multi-hop
click needs; a cross-board route is expressible through the hub, but no client surface offers it yet.
