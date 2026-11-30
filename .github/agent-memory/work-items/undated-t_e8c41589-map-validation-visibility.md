---
kind: work-item
date: undated
area: map
card: t_e8c41589
title: "The map validation preview is scoped to what the caller can see"
---

### Session — F7 follow-up: preview validation reads the caller's world (card t_0653b187)

PR #332 closed enumeration in the target picker, but the validate-only route was outside its edit list: it
validated against the whole catalog, so an ordinary account could ask whether a guessed map id existed by
posting a candidate whose exit named it. The decision is recorded in
`/home/kung/workspace/veldrath-plans/security-remediation.md` §2.6; this note records what shipped.

#### The shipped contract

- **`POST /api/content/maps/{mapId}/validate` keeps its shape and its auth.** It still requires only a
  signed-in account (`MapEditorEndpoints.cs`, `.RequireAuthorization()`), writes nothing, and returns the same
  `MapGraphValidationResponse`. The handler now passes its `ClaimsPrincipal` through the existing
  `Caller(user)` helper, so `ValidateAsync` knows whose world to read.
- **The preview is the caller's world.** `MapEditorService.ValidateAsync` loads the catalog and narrows the
  map collection through `MapCaller.CanSee(MapEntity)` — the one place the visibility rule lives, the same
  filter the picker and `GetAsync` already use — *before* the world rules see it. Zone locations and unlock
  keys are catalog facts, not authored graphs, so they pass through unchanged.
- **A hidden target and an absent target are indistinguishable.** Both come back as `target_map_unknown`, with
  the same message shape and the same `IsValid`. Verified by posting the same candidate twice against a
  fixture that differs only by the presence of another author's draft (the row is deleted between the two
  passes) and comparing the two response bodies character for character.
- **Legitimate targets still work.** An author's own draft, any live map, and a draft a reviewer or editor may
  see remain valid targets when the referenced node exists; `target_node_unknown` is unchanged for a visible
  map whose node is missing.
- **A candidate is judged from the submitted graph.** An id with no visible row is appended as submitted and
  replaced in place when a visible row matches it, so a validate-before-create works and a self-reference
  resolves against the submitted nodes. A hidden persisted row is never substituted for, or consulted as a
  fallback for, the candidate — not even when the route id matches it.
- **Only the candidate's issues are reported.** `ValidateWorld` gained an explicit scope: the preview projects
  issues whose map id is the candidate's (plus the unscoped diagnostics), while the whole-catalog pass keeps
  the older projection that also surfaces every `target_map_unknown`. Without that split, hiding a map would
  turn a sibling's exit into an error attributed to the candidate. `IsValid` is computed from the issues the
  preview returns, so it answers "does this preview accept the graph", not "will a save or an approval pass".

#### Non-goals, deliberately

- **Save, submit, approval and the review-queue verdict still load and validate the whole catalog**
  (`SaveAsync`, `SubmitAsync`, `ReviewAsync`, `VerdictFor` → `ValidateWorldAsync`/`ValidateWorld(…,
  WholeCatalog)`). Shipping a graph has to leave the whole world walkable, and a reviewer's verdict must be
  the one the decision re-runs.
- **No change** to `MapCaller`, the shared validator rules in `RealmEngine.Data/Validation/MapGraphValidator.cs`,
  the HTTP DTOs, EF schema or data, permissions, or the web client. There is no migration and no new
  dependency.
- **`MapGraphValidationResponse`'s XML summary is now stale**: `Veldrath.Contracts/Map/MapContracts.cs:227–233`
  still says "Outcome of a validate-only pass over the whole world" and "plus any exit that points at a map
  that does not exist". The card's scope excluded contracts, so the comment was left alone rather than widened
  here; it should be corrected when that file is next touched.

#### Tests

`MapEditorServiceTests` updates the three direct `ValidateAsync` calls for the new parameter and adds the
service-level contract: hidden-versus-absent equivalence, own draft, live map, reviewer-visible draft,
`target_node_unknown` on a visible map, an unsaved id with a self-reference, a candidate reusing a hidden id,
and the sibling cross-map error that must not be promoted. `MapEditorEndpointTests` proves the same through the
in-process HTTP pipeline with synthetic maps removed afterwards: private-versus-absent response equality, the
three positive targets, the unknown node, the hidden-id candidate, and `401` for an anonymous caller.

Negative controls run before publishing: restoring the whole-catalog snapshot fails the hidden-target and
reviewer-visibility tests (4 failures); keeping the visible snapshot but the whole-catalog projection fails the
sibling cross-map test alone (1 failure). Both were reverted, and the focused suite returned 68 passed.
