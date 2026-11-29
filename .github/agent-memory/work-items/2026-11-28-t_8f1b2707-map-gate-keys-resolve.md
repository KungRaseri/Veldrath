---
kind: work-item
date: 2026-11-28
area: map
card: t_8f1b2707
pr: 352
title: "Map gate keys are checked against the content they claim to name"
---

## What changed

[`MapGraphValidator.ValidateWorld`](../../../RealmEngine.Data/Validation/MapGraphValidator.cs) takes an optional
`knownUnlockKeys` map — unlock type to slugs — and reports a key-based gate whose key is absent from its own
type's set as the **warning** `unlock_key_unknown`. Resolution is per type and never across types: the seeded
world has gates named after the room they guard (`relic-chamber`, `deepest-chamber` are location slugs), so
accepting a slug of any kind would pass exactly the broken gates. A type missing from the map is not checked,
because an absent set does not mean that content family is empty. `Validate` (single map) keeps its signature,
and a blank key still raises the existing `unlock_key_missing` error instead.

A warning, not an error: the Foundry write path validates drafts, and a gate written against a quest that lands
next week is a legitimate intermediate state. The build gate is the ratchet in
[`SeededContentValidationTests`](../../../Veldrath.Server.Tests/Features/SeededContentValidationTests.cs):
over shipped content the unresolved set must equal the known-unauthored list exactly, so a new phantom fails the
test and a phantom that starts resolving fails until its line is deleted.

## Achievements are code-declared, not absent

[AchievementService](../../../RealmEngine.Core/Features/Achievement/Services/AchievementService.cs) declares its
six achievements in `InitializeAchievements()`. That method is now `static` and the service exposes
`AchievementService.KnownIds`, so an `achievement` gate resolves against the same six ids the game hands out.
`MapEditorService.LoadWorldAsync` and the seeded-content ratchet both supply `["achievement"]`, alongside the
seeded quest and item slugs.

The catalogue as it stands names none of the shipped achievement gates, so all ten shipped key-based gates
(seven quest, one item, two achievement) are listed as unauthored — including `achievement:storm-watch-peak`,
which gates the real Saltcliff Heights location nobody can unlock yet.

## Not in this card

The hook that makes a completed quest/item/achievement call `AddUnlockAsync`, authoring the ten missing
pieces of content, and the arrival-node removal are follow-up cards. Until the hook exists, a gate that resolves
to real content still cannot open in play; this card only keeps the map from *claiming* it could.
