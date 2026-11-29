---
kind: work-item
date: 2026-11-28
area: content
card: t_10f666a0
title: "First Light Camp and the first-steps tutorial quest"
---

## What changed

The tutorial handoff had two halves and neither was authored. `PrepareTutorialHubCommand`
(`Veldrath.Server/Features/Quest/PrepareTutorialHubCommand.cs`) places a new character on whichever `ZoneLocation`
carries `Traits.IsTutorialStart`, then accepts the quest slug from `Tutorial:TutorialQuestSlug` (default
`first-steps`). No seeded location carried the trait and no seeded quest had that slug, so every login took the
degraded path and printed "The tutorial has not been set up yet, so you begin at the usual place."

Four seeded rows and one map node close that:

| Row | File | Shape |
|---|---|---|
| `first-light-camp` | [`ZoneLocationsSeeder`](../../../RealmEngine.Data/Seeders/ZoneLocationsSeeder.cs) | `crestfall` zone, `Size 1 / DangerLevel 1 / Population 5 / MinLevel 0`, `Traits` = `SafeRespawn`, `IsTutorialStart`, `IsHidden` |
| `first-light-camp → crestfall-square` | [`ZoneLocationsConnectionSeeder`](../../../RealmEngine.Data/Seeders/ZoneLocationsConnectionSeeder.cs) | one-way `walk`, the only outgoing content row from the camp |
| `first-steps` | [`QuestsSeeder`](../../../RealmEngine.Data/Seeders/QuestsSeeder.cs) | `story`, `MinLevel 1`, one `talk:wayfarer-elder` objective, 50 xp / 10 gold |
| `zone:crestfall:location:first-light-camp` | [`MapGraphSeeder`](../../../RealmEngine.Data/Seeders/MapGraphSeeder.cs) | `MapNodeType.Location`, `IsHidden = true`, `SortOrder 10`, one authored walk to the square |

## Why the camp also has a map node

Nothing derives `MapNode` rows from `ZoneLocation` rows: a location only becomes a place a character can stand on
because a node names it. Without one, `MapGraphValidator` reports `location_missing_node` for `zone:crestfall` when it
is run with `locationZones` (the way `MapEditorService` runs it), and a character staged on the camp has no node to
occupy or walk from. The node is hidden, and `GetMapGraphHubCommand.IsVisible` returns a hidden node only to the
character standing on it (or to one holding its unlock slug) — the arrival point is drawn while they are there and
disappears once they have walked into town, with no per-character flag and no extra column.

`ConnectZoneEntriesToLocations` chains every location in sort order, hidden ones included, so the camp also receives
the generated Arrival hop and a discovery hop from the Aurelian Market; that is how every hidden location in this
seeder is linked (Strangled Oak, Bone Hollow, Tidal Grotto). The authored edge the tutorial needs is the one road into
the square, and the square carries no road back — its four cardinal directions are already used, so the generated hop
in that direction is skipped. That one-way authored edge is what a character wakes up and walks.

## Why the quest step is `talk`, not `visit`

`visit` is advanced in exactly one place: `GameHub.NavigateToLocation`. The web client never calls that RPC — it
travels through `TravelToNode` / `EnterLocation` ("Zone locations move through the map graph"), and neither advances
the objective. A `visit:crestfall-square` step would therefore be accepted and never completable, and the tutorial
would never count as finished. `TalkToNpc` does advance `talk:<archetype slug>`, and the client calls it from the
conversation panel, so the step is `talk:wayfarer-elder` — the person seeded at `crestfall-square`
(`LocationNpcsSeeder`, archetype `wayfarer-elder`). Wiring `visit` into the live travel path is separate work. The
quest still has no combat step, because the tutorial ends before the player has a weapon.

## Why the connection seeder writes per row

The server runs `DatabaseSeeder.SeedAsync` on every start against a persistent content database, and the location and
quest seeders merge by slug. The old connection seeder returned from the whole batch as soon as *any* Crestfall
connection existed, so on every install seeded before this change the camp and `first-steps` appeared and the
`first-light-camp → crestfall-square` row never did. It now inserts only the rows whose endpoint/type tuple is missing,
so a re-seed is still a no-op and an older database gains the road. Nothing reads `ZoneLocationConnections` at
runtime — the graph a player walks is the map graph — so the row is the content record of the road, and the map edge
above is the road.

## Verification (this worktree, `development` @ `d8076456` + `origin/wt/t_10f666a0` @ `71def450`)

- `dotnet build Realm.Full.slnx` → 0 warnings, 0 errors. `dotnet format Realm.Full.slnx --verify-no-changes` → exit 0.
- `dotnet test Realm.Full.slnx` → see the PR body for the run on the corrected head.
- Seeder tests in [`TutorialStagingSeederTests`](../../../RealmEngine.Data.Tests/Seeders/TutorialStagingSeederTests.cs):
  `Seeding_authors_first_light_camp_as_the_only_tutorial_start`,
  `Seeding_authors_a_one_way_road_from_the_camp_into_the_square`,
  `Seeding_authors_a_tutorial_quest_a_weaponless_character_can_finish`,
  `Seeding_authors_a_hidden_camp_node_with_a_one_way_road_into_the_square`,
  `Seeding_adds_the_camp_road_to_a_database_that_already_has_crestfall_connections`,
  `Seeding_the_tutorial_content_twice_adds_no_duplicate_rows`.
- `MapGraphSeederTests` counts move with the row: 149 nodes and 335 edges (the node, the authored road, and the two
  generated chain hops).
- Map-graph validation over the seeded catalog **with** `locationZones`, measured with a throwaway probe: 0 errors,
  2 warnings (`map_without_exit` on `zone:soddenfen` and `zone:tidewrack-flats`, both older than this card).
  `location_missing_node` is gone; 68 locations, 149 nodes, 335 edges.
- `SeededContentValidationTests.The_seeded_world_gates_only_on_content_that_exists` never listed `first-steps`, so the
  ratchet needed no edit.

## Not in this card

- `CurrentNodeId` / `CurrentMapId` for the tutorial placement — that is the follow-up card; this one authors the node
  the placement will name.
- `docs/design/content/pool-matrix.md` and `towns.md` quote "67 zone locations" and Crestfall's four locations; the
  seeder now authors 68 and five. Tracked as a docs card rather than widened into this diff.
