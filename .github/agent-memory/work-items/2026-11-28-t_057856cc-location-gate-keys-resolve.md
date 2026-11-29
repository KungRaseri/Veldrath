---
kind: work-item
date: 2026-11-28
area: map
card: t_057856cc
pr: 354
title: "Location gate keys resolve against the content they claim to name"
---

## What changed

A zone location carries the same gate fields a map node does — `Traits.UnlockType`, `Traits.UnlockKey`,
`Traits.DiscoverThreshold` — and eleven seeded locations are hidden behind them. Nothing validated the key, so a
location gated on a quest slug no quest defines shipped with the suite green: the same hole `t_8f1b2707` closed for
map nodes, one surface down.

The rule now lives in exactly one place,
[`UnlockKeyCatalogue`](../../../RealmEngine.Data/Validation/UnlockKeyCatalogue.cs): an unlock type is content-gated
(`quest`, `item`, `achievement`) or it is not, and a key is resolved only against the set for its own type. Both
callers use it — [`MapGraphValidator`](../../../RealmEngine.Data/Validation/MapGraphValidator.cs) for nodes,
[`ZoneLocationValidator`](../../../RealmEngine.Data/Validation/Content/WorldAndActorValidators.cs) for locations —
and both report the same code, `unlock_key_unknown`. Resolution is per type and never across types:
`relic-chamber` and `deepest-chamber` are location slugs *and* gate keys in the seeded world, so a rule that
accepted any slug anywhere would bless exactly the gates that are broken. A skill-check gate is never resolved: its
gate is `DiscoverThreshold`, and its `UnlockKey` (the seeded `perception` gate) names a skill.

Configured rather than assumed, on both surfaces:

- `MapGraphValidator.ValidateWorld(knownUnlockKeys:)` was already optional; unchanged.
- [`ContentReferenceCatalog`](../../../RealmEngine.Data/Validation/Content/ContentReferenceCatalog.cs) now carries
  `UnlockKeys`, built by `LoadAsync` from the quest and item rows it already read. Achievements are declared in code,
  so `RealmEngine.Data` cannot see them: the new `LoadAsync(db, knownAchievements, ct)` overload takes them, and
  **all five Foundry write-path call sites** (`ContentWriteEndpoints` ×4, `ContentWriteService`) pass
  `AchievementService.KnownIds`. A family the caller does not supply is unchecked, never "empty" — an empty set would
  claim no achievement exists.

The catalogue defaults to `UnlockKeyCatalogue.None`, so a hand-built or `Empty` catalogue is silent, which is what
`ContentReferenceCatalog.Empty` promises for every other set as well.

## Why the location surface rather than the map save path

Location traits are authored through `/api/content/zonelocation`, and that write path is the only place a bad key can
be caught while it is being typed: the map save path validates *maps*, and `MapEditorService` filters its world
issues down to the map being saved, so a location-only issue would be dropped on the floor there.

## Interim semantics, stated rather than blessed

The grant hook still compares a hidden location's key to the **cleared room's slug**
(`EfCoreZoneInstanceService.LocationCleared`), so a key that names a room rather than a quest does open its door in
play today — through the room, not through the content the gate type promises. The ten unresolved keys are therefore
not dead data, and the rule is a warning, not an error. The card that follows `t_8f1b2707` (the grant hook) is what
makes `quest`/`item`/`achievement` mean what they say; until then this warning reports the truth ("no quest with that
slug exists") without pretending the door never opens.

## The ratchet

`SeededContentValidationTests.The_seeded_locations_gate_only_on_content_that_exists` pins the unresolved set to
exactly the ten shipped keys — the same ten the node ratchet lists, seven quest, one item, two achievement — and
authoring any one of them now fails the test until its line is deleted. The seeded `skill_check_active:perception`
gate stays out of the list, which is the pin that the type guard works.

## Not in this card

Authoring the ten missing content pieces, and the grant hook. Also deliberately not added: an `unlock_key_missing`
error for a location gated on a content type with a blank key. It is the node rule's sibling and a real defect, but
making it an error would newly block Foundry writes for a shape the card did not ask about; it belongs with the
authoring pass that gives these gates real content.
