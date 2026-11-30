---
kind: work-item
date: 2026-11-29
area: content
card: t_da91187f
title: "Quest turn-in now pays the authored item rewards; reputation is recorded as unpaid"
---

### Session — quest rewards: pay what the content promises, stop promising what nothing pays

Found while reviewing PR #356: the catalog authors three reward channels and turn-in paid one. Gold and
experience came from `stats` through the journal; `rewards.items` rows of type `item` and
`stats.reputationReward` were read by no runtime path, so `gather-mushrooms` promised three health potions and
paid none. This note records the decisions and what shipped.

#### Item rewards are paid at turn-in

- **`EfCoreQuestRepository` projects the `type: "item"` rows only** into the new
  `RealmEngine.Shared.Models.Quest.RewardItems` (`QuestItemReward(ItemRef, Quantity)`). The `gold` and `xp` rows in
  the same collection restate `stats`, which is the channel the journal copies and the hub pays, so projecting them
  would pay twice. Copies are read from `quantity`, falling back to `amount` because rows written before the field
  existed (and still sitting in deployed databases, since the seeder is insert-only) used `amount`.
- **`TurnInQuestHubCommandHandler` grants them into `CharacterBag`** — the `InventoryBlob` the client reads — in
  the same `UpdateAsync` as the journal, so a turn-in either pays everything and completes the quest, or writes
  neither. It reads the catalog row at turn-in rather than baking rewards into the journal, so a quest accepted
  before this shipped still pays, and a catalog miss costs only the items (logged) and never the gold/xp the journal
  already holds.
- **The grant is announced.** `TurnInQuestHubResult.Rewards` carries `QuestItemRewardDto(ItemRef, Quantity)`;
  `GameHub.TurnInQuest` sends it as `QuestTurnedIn.rewards` and, when it is non-empty, asks for a fresh inventory
  snapshot (`InventoryLoaded`) because nothing else would tell the shell the bag grew. The client appends
  "You also receive 3 × health-potion." to its system message (`session.svelte.ts`); the toast shape is unchanged.
- **The seeder uses the documented field**: `gather-mushrooms` now authors `Quantity = 3` instead of `Amount = 3`.
  The repository and validator accept both so already-seeded rows keep working.
- No new inventory command exists (`AddItemHubCommand` in the card body was never a real type); `CharacterBag` is
  the store every item-granting handler already writes, and the hub announces the result. There is no double-pay
  window: the gold/xp channel is untouched.

#### Reputation is deliberately not paid

The Veldrath character has no reputation store — the engine's `ReputationStanding`/`SaveGame.FactionReputations`
are not persisted on server characters — so paying it would need an architect decision and a schema. **Decision:
reputation stays unimplemented and the content stops promising it.**

- `QuestsSeeder` no longer authors `ReputationReward` on `clear-the-forest`, `gather-mushrooms` or
  `the-lost-shipment`, nor the `type: "reputation"` reward row on `the-lost-shipment`.
- `QuestValidator` keeps the negative-value check and adds **`quest_reputation_unpaid` as a warning** (not an
  error) for any authored `stats.reputationReward` or `type: "reputation"` row, so the field survives in the
  schema for when a store exists but an author is told the game cannot pay it. Warnings do not block a Foundry
  write and do not fail the seeded-content guard.
- To revisit: give the character a persisted reputation column/table, then re-seed the values and delete the
  warning path.

#### New reward-row rules

`quest_reward_invalid` (error): an `item` row with no `itemSlug`, a non-positive copy count, or a `gold`/`xp` row
whose `amount` disagrees with the `stats` figure the turn-in pays. `missing-quest-reward-item` (error): an item row
pointing at an item that does not exist. An unknown reward `type` is refused with `discriminator_unknown`. This is
the same "content must not promise what the runtime cannot pay" rule the reputation warning states.

#### Tests

- `QuestMutationHubCommandHandlerTests`: accept → advance `collect:glowcap-mushroom` ×10 → turn in pays exactly
  `(health-potion, 3)` into the bag and 15/75 gold/xp (not doubled), journal `Completed`, one write; a second
  turn-in grants nothing; a quest gone from the catalog and a catalog that throws both still complete without items.
- `GameHubQuestItemTests`: the item reward rides on `QuestTurnedIn` and the turn-in reloads the inventory.
- `EfCoreQuestRepositoryTests` (`EfCoreContentRepositoryTests.cs`): the seeded gathering quest projects one item
  reward and the tutorial (xp/gold rows only) projects none.
- `ContentValidatorBranchTests`: eight facts over the new reward rules; the `pack-gather-potions` fixture in
  `ContentPackEdgeCaseTests` gained the matching `stats.goldReward`, since its gold row now has to agree with it.
- Client: `session-events.test.ts` asserts the item clause in the turn-in announcement.

Negative control: reverting the handler's catalog read and the repository projection fails the seeded handler fact
and the repository fact while the pre-existing first-steps fact stays green.

Gates: `dotnet build Realm.Full.slnx` 0/0; `dotnet test Realm.Full.slnx` 6951 passed / 0 failed; `dotnet format
--verify-no-changes` exit 0; web `typecheck` 0/0, `lint` clean, `test:unit` 109 files / 1643 tests, `build` OK.

#### Deliberately not in this card

- `AvailableQuestDto` (the offer list) still shows only gold/xp, so a player cannot see the potions before
  accepting — a client surface the card did not scope.
- `visit:` objectives are still only advanced by `GameHub.NavigateToLocation`, which the web client never calls.
- `QuestTracker.svelte` still renders raw objective keys.
