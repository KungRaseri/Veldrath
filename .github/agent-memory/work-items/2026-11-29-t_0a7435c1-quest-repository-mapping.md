---
kind: work-item
date: 2026-11-29
area: engine
card: t_0a7435c1
title: "EfCoreQuestRepository now projects the objectives and rewards the journal copies"
---

## What changed

[`EfCoreQuestRepository.MapToModel`](../../../RealmEngine.Data/Repositories/EfCoreQuestRepository.cs) mapped a
seeded quest row to the shared model with `Id`, `Slug`, `Title`, `DisplayName`, `RarityWeight` and `Type` only.
`AcceptQuestHubCommandHandler` (`Veldrath.Server/Features/Quest/QuestMutationHubCommands.cs`) builds the journal
entry from exactly the fields the mapper left at their defaults, so every accepted quest arrived with zero
objectives and zero rewards:

- `CharacterQuestEntry.IsComplete` (`Objectives.All(...)`) was vacuously true, so `TurnInQuest` paid out
  immediately with 0 gold / 0 xp.
- `QuestJournal.Advance` never matched anything, so every `AdvanceQuestObjectivesHubCommand` call — the `kill:`,
  `collect:`, `talk:` and `visit:` paths in `GameHub` — was a no-op for shipped content.
- `PrepareTutorialHubCommand` still completed the tutorial, because it only looks for a `Completed` slug, so it
  marked `first-steps` done the moment it was accepted.

The mapper now also projects:

| Field | Source | Shape |
|---|---|---|
| `Objectives` | `Objectives.Items` | `"<type>:<target>"` → `Quantity`, the key `QuestJournal.MatchesObjective` splits on; duplicates summed, quantity floored at 1 |
| `GoldReward` / `XpReward` | `Stats.GoldReward` / `Stats.XpReward` | `?? 0`, so an unauthored reward keeps the model default |
| `Description` | first non-blank objective `Description` | quest rows carry no description of their own; blank when no objective authors one |

`Type` (`Traits.MainStory` → `main`/`side`), `Title`, `DisplayName` and `RarityWeight` are unchanged.
`QuestType` and `Difficulty` stay unmapped: `TypeKey` (`story`, `combat`, `gathering`) is the entity's category,
not the shared model's quest type, and `/api/content/quests` keeps reporting it empty.

## Why the key shape matters

`QuestJournal.Advance` builds `<kind>:` per event and `MatchesObjective` requires the remainder to equal the key
case-insensitively (`CharacterQuestEntry.cs`). A dictionary keyed by a plain target would never match, and a
dictionary keyed `<target>:<kind>` would match nothing either. The seeded targets are the slugs the `TalkToNpc`,
combat and collect paths pass verbatim, so no per-kind translation is needed.

## Rows whose quests carry no objectives

A quest with no `Objectives.Items` maps to an empty dictionary and 0/0 rewards — the same values the old mapper
produced, and the journal treats an objective-less entry as complete by definition, which is the existing
documented behaviour for errand quests.

## Verification (this worktree, `development` @ `118faac0`)

- `dotnet build Realm.Full.slnx` → 0 warnings, 0 errors. `dotnet format Realm.Full.slnx --verify-no-changes` → exit 0.
- `dotnet test Realm.Full.slnx` → 6890 passed / 0 failed (Shared 1158, Discord 76, Core 2748, Data 730,
  Server 2178) — base 6885 plus the five new facts.
- New repository facts in [`EfCoreContentRepositoryTests`](../../../RealmEngine.Data.Tests/Repositories/EfCoreContentRepositoryTests.cs)
  (all seeded from `QuestsSeeder`): `first-steps` → one `talk:wayfarer-elder` × 1, 50 xp / 10 gold and the
  authored step text; `the-lost-shipment` → all three objectives (`kill:bandit-ruffian` 3, `collect:lost-cargo` 1,
  `talk:village-blacksmith` 1) with 400 xp / 80 gold; a quest with no objectives stays empty with 0/0.
- New handler facts in [`QuestMutationHubCommandHandlerTests`](../../../Veldrath.Server.Tests/Features/QuestMutationHubCommandHandlerTests.cs)
  run over a SQLite `ContentDbContext` seeded with `QuestsSeeder` and the real `EfCoreQuestRepository`: accepting
  `first-steps` writes that objective, reward and text into the journal and projects `CanTurnIn = false`;
  `TurnInQuest` refuses it before `talk:wayfarer-elder` is advanced, `AdvanceQuestObjectives` then raises
  `QuestsChanged` to 1, and the second `TurnInQuest` grants 10 gold / 50 xp and marks the entry `Completed`.
- Negative control: with the four new mapping lines removed the two repository facts and both handler facts fail
  (`Failed: 2` in each project, the objective-less fact still passes); restoring them turns both green. That is
  what the old summary-only mapper did, so the tests pin the regression rather than the implementation.
- `node scripts/memory/memory-index.mjs --check`, `scripts/check-markdown-links.mjs` and
  `scripts/check-content-names.mjs` all clean.

## Not in this card

- `visit:` objectives are still advanced only by `GameHub.NavigateToLocation`, which the web client never calls
  (it travels through the map graph). A `visit:` step in shipped content is accepted and still cannot progress;
  reactivating that path is a separate card.
- `QuestType`/`Difficulty` projection into `QuestDto` is untouched.
