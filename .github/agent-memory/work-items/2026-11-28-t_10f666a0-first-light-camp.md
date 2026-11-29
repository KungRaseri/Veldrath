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

Three seeded rows close that:

| Row | File | Shape |
|---|---|---|
| `first-light-camp` | [`ZoneLocationsSeeder`](../../../RealmEngine.Data/Seeders/ZoneLocationsSeeder.cs) | `crestfall` zone, `Size 1 / DangerLevel 1 / Population 5 / MinLevel 0`, `Traits` = `SafeRespawn`, `IsTutorialStart`, `IsHidden` |
| `first-light-camp → crestfall-square` | [`ZoneLocationsConnectionSeeder`](../../../RealmEngine.Data/Seeders/ZoneLocationsConnectionSeeder.cs) | one-way `walk`, the only outgoing row from the camp |
| `first-steps` | [`QuestsSeeder`](../../../RealmEngine.Data/Seeders/QuestsSeeder.cs) | `story`, `MinLevel 1`, one `visit:crestfall-square` objective, 50 xp / 10 gold |

## Why the camp is hidden, and what that buys

A hidden location is visible to a character only while they are standing on it — `GetMapGraphHubCommand.IsVisible`
returns true for the current node and for unlocked locations. That is how "the arrival point is gone once the player
has walked on" is expressed without a per-character flag, a new column or a migration: staging the character *onto*
the node is what makes it appear, and moving away is what makes it disappear. Nothing in this change touches
`MapNode.IsHidden`; hidden-ness stays derived from the location trait.

The camp is a `SafeRespawn` for the same reason `crestfall-square` is: it is where a level 0 character stands. It is
deliberately **not** a pool location and **not** an `IsTown` — an empty pool is the correct authored state for a
staging point, and `SeededEncounterCoverageTests` already excludes `SafeRespawn` from "every other location can spawn
something".

The road out is one way because a return road would make the tutorial camp a permanent piece of Crestfall's walk
graph, which is exactly what hiding the location avoids.

## The quest has no combat step

The tutorial ends before the player has a weapon, so the one objective is `visit:crestfall-square`, advanced by
`NavigateToLocation` — no equipment needed. The objective target is in the camp's own zone, so the step is walkable
from the staging point. `visit` is a member of `QuestObjectiveKinds.Implemented`, so the reference audit checks the
slug against the zone-location table rather than reporting an unknown kind.

## Verification (this worktree, `development` @ `d8076456`)

- `dotnet build Realm.Full.slnx` → 0 warnings, 0 errors. `dotnet format Realm.Full.slnx --verify-no-changes` → exit 0.
- `dotnet test Realm.Full.slnx` → 6883 passed, 0 failed (Shared 1158, Discord 76, Core 2748, Data 725,
  Server 2176).
- New tests in [`TutorialStagingSeederTests`](../../../RealmEngine.Data.Tests/Seeders/TutorialStagingSeederTests.cs):
  `Seeding_authors_first_light_camp_as_the_only_tutorial_start`,
  `Seeding_authors_a_one_way_road_from_the_camp_into_the_square`,
  `Seeding_authors_a_tutorial_quest_a_weaponless_character_can_finish`,
  `Seeding_the_tutorial_content_twice_adds_no_duplicate_rows`.
- `SeededContentValidationTests.The_seeded_world_gates_only_on_content_that_exists` never listed `first-steps`, so the
  ratchet needed no edit — the quest slug is not a gate key anywhere in the seeded maps.
- Map-graph validation over the seeded catalog, measured with a throwaway probe on this tree and on a detached
  `origin/development` worktree: **0 errors both sides**; the issue set is unchanged at two `map_without_exit`
  warnings (`zone:soddenfen`, `zone:tidewrack-flats`), both older than this card. Locations went 67 → 68, nodes and
  edges stayed 148/332 because `MapGraphSeeder` is untouched.
- `node scripts/check-content-names.mjs` → no collisions (`First Light Camp` is one of 442 seeded display names).

## Not in this card

- The map node for the camp. This card is content only; placing a new character on the camp's *node*
  (`CurrentMapId` / `CurrentNodeId`) is the follow-up card, and `MapGraphSeeder` was explicitly out of scope.
- `docs/design/content/pool-matrix.md` states "67 zone locations … parsed the seeder's 67 `new ZoneLocation` blocks".
  The seeder now authors 68. The document is a dated measurement, not a live claim, and docs were outside this card's
  paths; it needs its own editing pass rather than a number swapped in here.
