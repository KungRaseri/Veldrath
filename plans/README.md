# Plans

Only **live** work lives here. Design history is not archived as plans — when a plan is
finished or superseded, the still-useful decisions are folded into `docs/` and the plan is
deleted (git history keeps it).

| Plan | Status | Purpose |
|---|---|---|
| [`dotnet-coverage-gate.md`](dotnet-coverage-gate.md) | 🔧 **Live** — decided 2026-11-03; P1–P7 shipped (P1 in #21, `ab5dfe72`), P8's documentation fold outstanding | The .NET half of the 90% coverage goal: which assemblies are gated, the enforcement mechanism (a script over ReportGenerator's merged Cobertura, in a new `ci-coverage.yml`), and the per-assembly floors measured on 10.0.402. Target 90% line; floors are a no-regression ratchet at today's measured baseline. |
| [`web-feature-parity-and-coverage.md`](web-feature-parity-and-coverage.md) | 🔧 **Live** | Web feature parity matrix plus the 90% Vitest gate with per-glob floors. |
| [`e2e-reporting.md`](e2e-reporting.md) | 🔧 **Live** — opened 2026-11-20 | The Playwright half of the CI summary: one spec manifest instead of two hand-copied lists (the copy had dropped `tests/encounters.e2e.ts`), per-run JSON/JUnit/HTML reports, a `ci-e2e` sticky comment separate from the coverage one, and an integrity gate that fails when a spec stops running rather than when a test fails. Reports what flaky means without gating it. |
| [`ui-depth.md`](ui-depth.md) | 🔧 **Live** — milestone E; E1–E6 shipped (E4 in [`dialogue-depth.md`](dialogue-depth.md), PR #94/#98; E6 as F4 of `dungeons.md`). The Quests row in the evidence table is the one surface still unmarked | Turns wired game systems into usable surfaces: powers and abilities, the skill sheet, party-aware combat, NPC dialogue, crafting on the real engine, dungeons. Separates stub surfaces from placeholder bridges from absent features, and gives each phase a definition of done plus seven milestone-wide rules (no identifier on screen, cost and consequence shown before commit, snapshot-first state, no new deferral). |
| [`dialogue-depth.md`](dialogue-depth.md) | ✅ **Complete** — opened 2026-11-20, E4 shipped in PR #94 and PR #98; fold into `docs/` and delete outstanding | E4 was the last unshipped ui-depth phase: options on the existing `Dialogue` content row (owned JSON, no new content type), a requirement and consequence vocabulary reusing the quest/item/gold machinery, a per-character one-shot record so a gold-bearing option cannot be farmed, two hub bridges, a panel, and a Foundry form extension. All of it shipped; the conversations themselves are content authored in Foundry, not part of the phase. |
| [`content-seeding-pass.md`](content-seeding-pass.md) | 🔧 **Live** — opened 2026-11-17 from the web e2e finding | A dated log, not a live claim. §3 records what the stack measured on 2026-11-17 — no location had an actor pool, so nothing spawned anywhere and combat was unreachable for a player; two hostile archetypes for a world that ran to 20; four loot tables no archetype referenced, two of them naming content that did not exist; three quests whose targets nothing could produce; NPC archetypes that no pool placed. §4 keeps that list verbatim and answers it in place rather than deleting it: a gap whose heading has since moved carries its own inline stamp (`**fixed 2026-11-18**` on the loot tables and the death lockout today) with a status paragraph under it saying how it moved, so what is still open is read from §4's status paragraphs, not from this row. Also says where content lives (the seeders, which only insert by slug), the phases C0–C6, the guardrail test that stops the world regressing to "nothing spawns", and the PascalCase-JSON trap that made an earlier version of this row claim safe respawn was missing (it is not — 8 safe locations plus a lobby per dungeon zone). |
| [`dungeons.md`](dungeons.md) | 🔧 **Live**: F1–F5 shipped in PR #70 and milestone G shipped in PR #71. Deep-room unlocks remain open. | Dungeon zone maps and nested interiors, public and instanced rooms, shared entry, scoped progress, safe lobbies and soft level warnings. Of the §4 content defects, the three missing exits and the broken connections in The Halrow and the Drowning Pits were fixed. Deep rooms now have keys, but the quests those keys name are still missing. F5 shipped map read, inspect and save; G added canvas authoring, node and edge editing, map creation and deletion, and review. See [`foundry-map-editor.md`](foundry-map-editor.md) for the separate location-side work on traits and actor pools. |
| [`foundry-map-editor.md`](foundry-map-editor.md) | ✅ **Complete**: G0–G7 shipped in [PR #71](https://git.kungraseri.cloud/Veldrath/Veldrath/pulls/71). Folding the plan into `docs/` and retiring it is separate cleanup. | Foundry map authoring: canvas and node movement, node and edge editing, exits and metadata, validation with per-node issues, map creation and deletion, and review. Location-side authoring of traits, actor pools and interior links is outside milestone G. |
| [`server-first-world-state.md`](server-first-world-state.md) | ✅ Complete — milestone D (epic #32) | Move live enemies, respawn timers and combat sessions out of process memory into Postgres so a restart is lossless. First of D → C → A → B. |
| [`party-play.md`](party-play.md) | ✅ Complete — milestone C (epic #37) | Multiplayer party: persisted parties and invites, shared combat with contribution-based rewards, party chat. Builds directly on D. |
| [`death-and-first-hour.md`](death-and-first-hour.md) | ✅ Complete — milestone A (epic #38) | Gold-first death cost, safe respawn plus death sickness, tutorial handoff, quest HUD tracker, new objective kinds, hardcore memorial and leaderboard. |
| [`content-pipeline.md`](content-pipeline.md) | ✅ Complete — milestone B (epic #39) | Authoring-time validators for every content family, a RBAC-gated Foundry write path (RealmForge was removed), content validation in CI, and coverage/Codecov honesty. |
| [`github-issue-refresh.md`](github-issue-refresh.md) | ✅ Complete — roadmap + issue bodies | Issue bodies for milestones C, A and B, plus the roadmap refresh. Superseded: every phase it described has shipped. |
| [`blazor-decommission-and-cleanup.md`](blazor-decommission-and-cleanup.md) | ✅ Complete (W1–W12) | Blazor residue removed, desktop client retired, Identity auth surface removed (tables kept for RBAC). One open question left: whether internal `Veldrath.Contracts` DTOs move next to their feature slices. |
| [`sveltekit-migration.md`](sveltekit-migration.md) | ✅ Complete (phases 0–6) | Canonical record of the Blazor → SvelteKit migration and the post-migration log. Its three unfinished items (authenticated game-loop coverage, WebView2 smoke, payload drift) now live in the decommission plan as W7–W9. |
| [`staff-console.md`](staff-console.md) | 🔧 **Live** — opened 2026-11-28; H1–H4 outlined, none shipped | `/staff` shows Admin, Moderator, GameMaster, Curator, Developer and ContentEditor only the panels their permissions allow, and links to Foundry for edits. Later phases add world and reachability views backed by the map graph, a game overlay, Foundry reverse references, and a read-only map list for authors. |

> **All four roadmap milestones (D → C → A → B) are closed**, and `plans/` is now older than the repository
> around it: these five plans are complete but still present. The convention at the top of this file says a
> finished plan should have its durable decisions folded into `docs/` and then be deleted. That fold has not
> happened yet — the four plans each carry an "Explicitly deferred" section (guild/trade/PvP from C, resurrection
> and corpse runs from A, bulk content import and content versioning from B) that needs to become either a docs
> note or a tracked issue before the files go. Until then, read them as history, not as live work.

## Where the deleted plans' knowledge went

| Topic | Now documented in |
|---|---|
| Panel-driven client UI (no tilemap/sprite rendering) and the DB map graph | [`docs/client-ui-architecture.md`](../docs/client-ui-architecture.md) |
| Design tokens, typography, retired Blazor surfaces | [`docs/design-system.md`](../docs/design-system.md) |
| Deployment, Coolify resources, env vars, troubleshooting | [`docs/deployment.md`](../docs/deployment.md), [`docs/coolify-deployment.md`](../docs/coolify-deployment.md) |
| Web app conventions and skill references | [`AGENTS.md`](../AGENTS.md), [`web/README.md`](../web/README.md), [`.roo/skills/`](../.roo/skills/) |
| Session-by-session context (including why each pivot happened) | [`.github/agent-memory/`](../.github/agent-memory/) |

## Adding a plan

Write it here only if the work is not yet done. Once it ships, move the durable decisions into
`docs/` and delete the file.
