---
kind: work-item
date: 2026-11-29
area: map
card: t_2545179f
pr: 358
title: "The map graph is derived from zone locations and connection rows"
---

### Session — `MapGraphSeeder` stops authoring nodes and edges (card t_2545179f)

Every board, node and edge now comes from content rows: one node per active `ZoneLocation`
(`zone:<zone>:location:<slug>`, `RefId` = slug, hidden iff `Traits.IsHidden`), one region node per region,
one marker per non-dev zone on its region board, and one door per derived destination. A location-to-location
`ZoneLocationConnection` row becomes a `Walk` edge, a `ToZoneId` row becomes a door, and `Zone.RegionId` is the
home-region door. The old `zone:<zone>:entry` arrival node is gone. Seeded counts moved 149 nodes / 335 edges →
**147 nodes / 198 edges** (68 locations + 4 regions + 18 markers + 57 doors; 134 row edges + 36 region-board
chain edges + 12 border edges + 16 rowless home doors). The Droveway dead end was fixed by adding connection
rows, not by silencing the check.

**Entry vs landing is two rules, not one.** The board's entry is `PickArrival` (tutorial start first — it may be
hidden, because a character is *placed* there). A door's landing node is `PickLanding` (visible safe respawn,
then first visible, then first location). Landing doors on the hidden tutorial camp made Crestfall one-way:
`TravelToNodeHubCommand` refuses a hidden destination without its unlock, and the camp's unlock is never granted.
`SeededMapGraphTravelTests` walks every zone door through the real handler with no unlocks, and
`MapGraphSeederTests.SeedAsync_EveryDoorLandsOnANodeAnyCharacterMayStandOn` pins the same property at the graph.

**Validation:** 0 errors. With `liveMapIds` built the way `MapEditorService` builds it, the seeded world reports
20 warnings — 19 `entry_type_mismatch` (one per zone board; `MapGraphValidator.ValidateEntryNode` still expects
an artificial `EntryPoint` at `Map.EntryNodeId`, owned by t_a0dfdc10) and 1 pre-existing `map_unreachable
zone:playground` (the command-only dev sandbox; nothing may point at it). Both are pinned by
`SeededContentValidationTests.The_seeded_world_reports_only_the_derived_entry_point_warning`.

**Follow-ups already filed:** t_23624e06 (data-only migration so a live content DB gains the derived graph),
t_a0dfdc10 (may a zone board's entry be a `Location`?), t_8347fe9f (where the zone/region catalogue should live —
`ContentDbContext` has no `Zone` table, so `MapGraphSeeder` carries it), t_b0587ef9 (memory rewrite).
`MapEditorService` still mints `{mapId}:entry` for a map with no entry node; unreachable with today's catalogue,
but a group that ends up in a card that owns the map editor should fix it.
