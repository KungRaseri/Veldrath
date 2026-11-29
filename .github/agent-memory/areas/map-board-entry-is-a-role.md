---
kind: area
date: 2026-11-29
area: map
card: t_c0bc8680
pr: 371
title: "Map board entry is a role, not a node kind"
---

# Map board entry is a role, not a node kind

## Decision

`Map.EntryNodeId` names an existing node on the same board, and that node must carry `IsEntryPoint = true`.
The node keeps whatever kind, catalog reference, visibility, layout and targets it already has. The board entry
is a **role** a node plays; it is not a node kind, and nothing may infer one from the other in either direction.

## Why

PR #358 (card t_2545179f) made the map graph derive from zone-location and connection rows, which deleted the
artificial `zone:<zone>:entry` arrival node every zone board used to carry. Each board's entry became
`PickArrival` — the location a character is *placed* on, which may be hidden (Crestfall's tutorial camp) and is
deliberately distinct from `PickLanding`, the visible node a door lands on. The old validator still demanded an
`EntryPoint`-kind node at `EntryNodeId`, so the seeded world carried 19 `entry_type_mismatch` warnings — one per
zone board. Those 19 warnings were the stale rule, not 19 content defects.

Two rules encoded the same confusion, and both are removed:

- `entry_type_mismatch` — the named entry is not `EntryPoint`-kind. It made every real arrival a warning.
- `entry_flag_missing` — a node of the `EntryPoint` kind that is not flagged. It made a retained structural
  placeholder an error the moment the entry moved elsewhere.

Kept: `entry_missing`, `entry_not_found`, `entry_flag_mismatch` and every other rule. The map must name one
node, that node must exist on the map, and it must carry the flag — which is the whole of the role. There is no
node-kind allowlist, no new duplicate-flag rejection, and no live rewrite of existing graphs.

## Why the other options lost

- **Option 2 — put an `EntryPoint` back at `EntryNodeId`**, by re-authoring the artificial arrival node or by
  retyping the arrival location. Both restore what #358 deleted, and retyping lies about the node: downstream
  code resolves a `Location` node's `RefId` to place a character and to open that location's interior, so a
  location dressed as an entry point breaks the thing the node is for.
- **Option 3 — allow a list of node kinds at `EntryNodeId`.** An arbitrary allowlist still confuses what the
  node *is* with the role it serves: every new kind needs a decision, and the rule still says nothing about
  which node actually carries the role. The flag is the role; no list is needed.

## Where the rule lives now

- `RealmEngine.Data/Validation/MapGraphValidator.cs` — `ValidateEntryNode` checks id → existence → flag. Its
  remarks record why kind is not read and why an `EntryPoint`-kind hub is not required to stay flagged.
- `web/client/src/lib/foundry/map-nodes.ts` — `setEntryNode(graph, entryNodeId)` moves the role: exactly the
  chosen node is flagged, every other node (including the placeholder it left) loses the flag, `null` clears it,
  and an id that names no node on the map returns the graph unchanged. `addNode` no longer flags from kind, so a
  newly drawn node never becomes the arrival without the author saying so.
- `web/client/src/routes/(foundry)/maps/[mapId]/+page.svelte` — `patchGraph` routes any `entryNodeId` patch
  through `setEntryNode` inside `remember`, so undo/redo moves the id and the flag together.

Unchanged on purpose: the dropdown, its visuals and the DTO; the door picker defaults; seeders; migrations;
runtime travel; deployment. Doors are not retargeted at board entries — Crestfall's hidden tutorial entry is not
its public landing, which is why the entry is a role rather than the zone's front door. A structural
`EntryPoint` hub remains supported and is still what a region board's arrival is, flagged.

The one placeholder worth naming: `MapEditorService.CreateDraftAsync` mints `{mapId}:entry` as a flagged
`EntryPoint` node for a map that has none. That draft placeholder is preserved — it is a legal entry — and the
editor now lets the author move the role off it onto a location, leaving the placeholder in place, unflagged.

## Consequences and gates

- Seeded world with no `liveMapIds`: zero issues
  (`MapGraphSeederTests.SeedAsync_ProducesAWorldThatValidates`).
- Seeded world with every active map as `liveMapIds`, the way `MapEditorService` builds it: exactly one warning,
  `map_unreachable` on `zone:playground` — the intentional dev sandbox nothing may point at — zero errors and no
  `entry_*` warning (`SeededContentValidationTests.The_seeded_world_reports_only_the_dev_sandbox_warning`).
- **Backend ships before frontend** if the two are rolled out separately. An editor that reassigns the role runs
  against the old validator as a draft that names an unflagged placeholder — the old `entry_flag_missing` error
  — so the validator change is the prerequisite, not the follow-up.

## Status

Implemented in PR #371 (branch `wt/t_c0bc8680`, card `t_c0bc8680`), awaiting independent review and required
Forgejo CI. The decision itself is final; this note is the durable record, and it replaces the provisional
marker the architect's note carried.
