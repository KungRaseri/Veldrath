---
kind: work-item
date: 2026-11-29
area: map
card: t_23624e06
title: "A seeded database is re-derived from zone locations, not just new ones"
---

### Session — the derived map graph reaches a live database (card t_23624e06)

`MapGraphSeeder` is bootstrap-only, so #358 changed the graph a fresh database gets and left every
already-seeded install on the authored one: 23 maps, 149 nodes, 335 edges, one `:entry` arrival node per
map, and `zone:the-droveway` unreachable from its own arrival node.
`RedriveMapGraphFromZoneLocations` (data-only, `RealmEngine.Data/Migrations/`) converges that database onto
the derived graph: 23 maps, 147 nodes, 198 edges over 68 active locations and 134 traversable connection
rows. Both numbers were measured on throwaway databases, not taken from the card.

**The diff is far wider than the entry nodes.** Measured against a real pre-#358 seed: 24 nodes and 312 of
the 335 edges have no derived counterpart, 22 nodes and 175 edges are missing, 58 nodes change the branch
the derivation owns (39 door targets, 19 entry flags), and only 23 edge slots already match by
`(MapId, FromNodeId, Direction)` + endpoint/type/visibility. A convergence here is a replacement of the
authored topology, which is exactly what the derivation is; the previous backfill could stay add-only
because it only ever added twelve doors.

Decisions taken, and why:

- **Delete, don't guess.** Every node and edge on an eligible map that the frozen graph does not produce is
  removed — the `:entry` nodes, the `region:saltcliff:exit:cinderplain` portal whose border no connection
  row justifies, and the hand-written walks. An edge is inserted at the direction the frozen graph
  declares; the stale edge in that slot is removed with the rest. Nothing picks an alternative direction.
- **Authoring survives.** Text, description, icon, layout and sort order are never rewritten on a node that
  already exists; an equivalent edge slot keeps its own uuid and label. Verified: 0 of 125 shared nodes
  rewritten, 23 authored edge uuids kept (4 with labels), 22 inserted nodes byte-identical to a fresh seed.
- **Abort set is identity, not difference.** Abort on: an internal spec inconsistency, a door targeting a
  map or landing node that will not exist, a door outside the patched maps pointing at a node this deletes,
  an existing node id worn by a different node (map/type/ref/hidden/unlock), or a frozen uuid already worn
  by another edge. A slot the derivation does not claim is not a conflict — it is a row with no content
  behind it, and removing it is the migration's whole job.
- **Only live, seed-owned maps.** `IsActive`, `CreatedByAccountId IS NULL`, expected `MapType`/`OwnerId`.
  Absent, inactive and Foundry-authored maps are named in the preflight and left alone; a live seed-owned
  map with another owner aborts as a different map wearing the id.
- **One bump, empty `Down`.** `Version`/`UpdatedAt` move once for a map whose rows actually changed; a
  replay or restart writes nothing (measured: 0 inserted/removed/retargeted/bumped on the second run,
  `sum(Version)` 46 after 23 maps went 1 → 2).

**The gate had a hole of its own.** `scripts/verify-map-graph-upgrade.sh` interpolated `Password=***` into
the server's connection string instead of the script's own `$DB_PASSWORD`, so it could never authenticate
against the container it starts. Fixed to `Password=${DB_PASSWORD}`; the gate now runs all eight
databases and compares each upgraded one against a fresh seed's topology digest.

Throwaway databases used for the manual before/after (same disposable container, `DROP DATABASE` refused in
worker shells, so they stay): `old_seed`, `new_seed`, `redrive_probe1`…`redrive_probe4`, `redrive_applied`,
`redrive_ef`, `pre270_seed`, `redrive_conf_node`, `redrive_conf_uuid`, `redrive_conf_owner`, `redrive_draft`,
all on container `maptarget-pg` (host port 55491).
