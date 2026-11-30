---
kind: work-item
date: 2026-11-29
area: web
card: t_21e092ba
title: The A1 e2e journeys walk the derived map graph, and a dev teleport survives the tutorial handoff
---

# The A1 e2e journeys walk the derived map graph (`t_21e092ba`)

The `Authenticated e2e (real server)` job on PR #336 was red in six specs after the map graph stopped being
authored (`t_2545179f`) and the tutorial staging landed (`t_10f666a0`). Every failure was the spec describing
the old world; one was a real interaction bug in the dev tooling.

## What the derived graph changed for the specs

- **No `Arrival` node.** A zone board's entry *is* the zone's arrival location. `Arrival` was the old
  `zone:<zone>:entry` node, deleted with the hand-authored graph. Walk the entry location by name instead:
  `The Wood Road` (ashlen-wood), `The Pit Descent` (drowning-pits), `The Weathered Waypost` (the-droveway).
  `Support/a1-journey.ts`'s `MAP_NODES.arrival` and the spec-local `arrival` keys are the places that named it.
- **Doors are named from their destination.** `MapGraphSeeder` writes `Road to {zone.Name}` /
  `Road to {region.Name}`, so `Path to Grevenmire` is `Road to Grevenmire`, `Track to Ashlen Wood` is
  `Road to The Ashlen Wood`, `Descent into the Halrow` is `Road to The Halrow`, `Return to Varenmark` is
  `Road to Varenmark`. A stale label makes `walkTo` burn its 30 s node wait and answer `false`.
- **A crossing lands on the road that leaves toward where you came from** (`EdgeLanding`), not on the
  destination's entry node. Crestfall → Ashlen Wood lands on `wood-road`, not the Old Clearing; Ashlen Wood →
  Grevenmire lands on `mire-crossing`; Crestfall → the-droveway lands on `weathered-waypost`; into
  the-halrow and the drowning-pits lands on their lobbies (no row leaves those zones toward the origin, so
  the declared arrival stands). Specs that expected "arrive at the first location" must walk one hop more.
- **Crestfall has five locations.** `first-light-camp` is a `crestfall` row (tutorial start, hidden), so the
  `CRESTFALL_LOCATIONS` assertion in `support/a1-journey.ts` had to name it. It pools nothing, which is what
  the assertion is about.

## The one product bug: a dev teleport was undone by the next login

`encounters.e2e.ts` teleports a brand-new character into the Droveway and then loads `/play/<id>`. That page
runs `SelectCharacter`, which runs `PrepareTutorialHubCommand` for any character that has not started the
tutorial — and that handoff places the character on `first-light-camp`. So the teleport was reverted by the
login it was preparing for, the map on screen was Crestfall's, and the spec waited 120 s for a
`The Drove Road` node that was not on that board. The spec's own timeout hid this (`a1-*` specs would have
failed at their first `walkTo`).

`POST /api/dev/teleport` now records the handoff's own marker (`PrepareTutorialHubCommandHandler.StartedAttributeKey`)
on the character's attribute blob: an explicit operator placement has been onboarded by definition, and the
next login leaves it alone. `DevEndpointTests.Teleport_SurvivesTheTutorialHandoffOnTheNextLogin` pins the
outcome (a second `PrepareTutorialHubCommand` skips and the zone does not move); with the marker write reverted
it fails at `tutorial.Skipped should be True, but found False`.

## Verification

- `scripts/e2e-stack.sh start --fresh`, then `node tests/run-e2e.mjs stack` → **28 passed / 0 failed**, all 21
  specs (1.3 m, 6 workers); `node tests/run-e2e.mjs outage` → 1 passed. Each of the six repaired specs also ran
  alone, green.
- `cd web && npm run typecheck --workspace client` → 0 errors / 0 warnings; `npm run lint --workspace client`
  → Prettier + ESLint clean; `npm run test:unit --workspace client -- --run` → 110 files / 1655 tests passed.
- `dotnet build Veldrath.Server.slnx` → 0 warnings / 0 errors;
  `dotnet format Veldrath.Server.slnx --verify-no-changes` → exit 0; `dotnet test Veldrath.Server.slnx` → 6880
  passed / 0 failed.
- `node scripts/check-e2e-manifest.mjs` → clean (27 spec files).
