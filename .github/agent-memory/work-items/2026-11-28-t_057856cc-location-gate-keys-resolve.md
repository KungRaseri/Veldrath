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

## The pack path, where the rule nearly escaped again

`ContentPackValidator` builds the catalogue from the database and then folds each pack family in through
`ContentReferenceCatalog.WithContent` before validating a single entity. That copy (`Replace`) did not carry
`UnlockKeys`, so every supplied family was reset to `None` and a pack's location gates were never checked — the
`validate` dry run reported the two phantom gates shipped in `content/zonelocations/` (`deepest-chamber`,
`collapsed-vault`) as clean. Fixed in the same copy step:

- `Replace` carries `UnlockKeys` through, like every other set.
- The `quest` and `item` families also feed the gate catalogue, because a self-contained pack may define the very
  quest or item its own location names — without that, the fix would have traded a silent hole for a false positive
  on a first-ever import. `UnlockKeyCatalogue.WithContent` is a **merge**, never a replace, and only into a family the
  caller already supplied: an absent family stays unchecked rather than becoming "nothing exists".
- Achievements stay unchecked on the pack surface, and deliberately so. `Veldrath.ContentPack` references only
  `RealmEngine.Data`, so it cannot reach `AchievementService.KnownIds`; `ContentPackValidator` therefore calls
  `LoadAsync(db, ct)` without the achievements overload. That is the card's "skipped for a type with no set" contract,
  not a hole: a pack location gated on an achievement is left alone, and
  `ContentPackTests.A_pack_location_gated_on_an_achievement_is_left_unchecked` pins it.

Measured after the fix: `dotnet run --project Veldrath.ContentPack -- validate content/` → 83 entities in 24 pack
files, **0 errors, 7 warnings** — the five pre-existing `spawn_pool_empty` ones plus `unlock_key_unknown` for
`collapsed-vault` and `deepest-chamber`. All warnings, so the shipped packs still validate and import.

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

Negative controls run in this worktree (each restored afterwards, `git status --porcelain` clean before the commit):

| Control | Result |
|---|---|
| a seeded location key renamed to `<key>-phantom` | `SeededContentValidationTests` location ratchet fails |
| an allowlisted location key given real content | the same ratchet fails (the exact-list pin holds in both directions) |
| the content-gated guard deleted in `UnlockKeyCatalogue.IsUnknown` | location and node skill-check tests both fail |
| `UnlockKeys` dropped from `ContentReferenceCatalog.Replace` | the two catalogue-copy tests and the pack phantom-gate test fail |
| the pack's quests no longer merged into the gate catalogue | `A_pack_quest_feeds_the_gate_catalogue_it_is_validated_against` and `A_pack_location_gated_on_a_quest_the_same_pack_defines_is_accepted` fail |

## Not in this card

Authoring the ten missing content pieces, and the grant hook. Also deliberately not added: an `unlock_key_missing`
error for a location gated on a content type with a blank key. It is the node rule's sibling and a real defect, but
making it an error would newly block Foundry writes for a shape the card did not ask about; it belongs with the
authoring pass that gives these gates real content.
