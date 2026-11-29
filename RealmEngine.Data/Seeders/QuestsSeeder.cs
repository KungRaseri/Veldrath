using Microsoft.EntityFrameworkCore;
using RealmEngine.Data.Entities;
using RealmEngine.Data.Persistence;

namespace RealmEngine.Data.Seeders;

/// <summary>Seeds baseline <see cref="Quest"/> rows into <see cref="ContentDbContext"/>.</summary>
/// <remarks>
/// No quest authors a reputation reward. The Veldrath character has no reputation store — the engine's
/// <c>FactionReputations</c> live on a save game the server never persists — so a seeded value would promise a
/// currency no runtime path can pay. <see cref="Validation.Content.QuestValidator"/> warns about any authored
/// reputation reward for the same reason; put the values back when a reputation store exists.
/// </remarks>
public static class QuestsSeeder
{
    /// <summary>Seeds all quest rows (idempotent).</summary>
    public static async Task SeedAsync(ContentDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var existing = await db.Quests.AsNoTracking().Select(x => x.Slug).ToHashSetAsync();
        var missing = GetAllQuests(now).Where(x => !existing.Contains(x.Slug)).ToList();
        if (missing.Count == 0) return;
        db.Quests.AddRange(missing);
        await db.SaveChangesAsync();
    }

    private static Quest[] GetAllQuests(DateTimeOffset now) =>
    [
            // Tutorial quest. Auto-accepted on first login by PrepareTutorialHubCommand, which reads the slug from
            // Tutorial:TutorialQuestSlug; the character is placed at the camp and this quest is the walk into town.
            // No combat objective on purpose: the tutorial ends before the player has a weapon, so the one step is a
            // conversation. It is a `talk` objective because that is the step the shipped client can actually finish:
            // `TalkToNpc` advances `talk:<archetype slug>` (GameHub, called from the conversation panel), while a
            // `visit` objective is advanced only by `NavigateToLocation` — an RPC the web client never calls, because
            // zone locations move through the map graph. `wayfarer-elder` is the person placed in the square, so the
            // step and the place agree.
            new Quest
            {
                Slug         = "first-steps",
                TypeKey      = "story",
                DisplayName  = "First Steps",
                RarityWeight = 100,
                MinLevel     = 1,
                IsActive     = true,
                Version      = 1,
                UpdatedAt    = now,
                Stats = new QuestStats
                {
                    XpReward   = 50,
                    GoldReward = 10,
                },
                Traits = new QuestTraits
                {
                    Repeatable            = false,
                    MainStory             = true,
                    Timed                 = false,
                    GroupQuest            = false,
                    HiddenUntilDiscovered = false,
                },
                Objectives = new QuestObjectives
                {
                    Items =
                    [
                        new QuestObjective
                        {
                            Type        = "talk",
                            Target      = "wayfarer-elder",
                            Quantity    = 1,
                            Description = "Follow the road down into the square and speak with the old wayfarer waiting there.",
                        },
                    ],
                },
                Rewards = new QuestRewards
                {
                    Items =
                    [
                        new QuestReward { Type = "xp",   Amount = 50 },
                        new QuestReward { Type = "gold", Amount = 10 },
                    ],
                },
            },

            // Combat quest
            new Quest
            {
                Slug         = "clear-the-forest",
                TypeKey      = "combat",
                DisplayName  = "Clear the Forest",
                RarityWeight = 80,
                MinLevel     = 1,
                IsActive     = true,
                Version      = 1,
                UpdatedAt    = now,
                Stats = new QuestStats
                {
                    XpReward   = 150,
                    GoldReward = 30,
                },
                Traits = new QuestTraits
                {
                    Repeatable            = true,
                    MainStory             = false,
                    Timed                 = false,
                    GroupQuest            = false,
                    HiddenUntilDiscovered = false,
                },
                Objectives = new QuestObjectives
                {
                    Items =
                    [
                        new QuestObjective
                        {
                            Type        = "kill",
                            Target      = "goblin-scout",
                            Quantity    = 5,
                            // Named the Ashlen Wood because that is where the goblins actually spawn (wood-road and
                            // old-clearing); the old text sent players to a "Darkwood Forest" that does not exist.
                            Description = "Defeat 5 Goblin Scouts on the Ashlen Wood roads.",
                        },
                    ],
                },
                Rewards = new QuestRewards
                {
                    Items =
                    [
                        new QuestReward { Type = "xp",   Amount = 150 },
                        new QuestReward { Type = "gold", Amount = 30  },
                    ],
                },
            },

            // Gathering quest
            new Quest
            {
                Slug         = "gather-mushrooms",
                TypeKey      = "gathering",
                DisplayName  = "Gather Mushrooms",
                RarityWeight = 70,
                MinLevel     = 1,
                IsActive     = true,
                Version      = 1,
                UpdatedAt    = now,
                Stats = new QuestStats
                {
                    XpReward   = 75,
                    GoldReward = 15,
                },
                Traits = new QuestTraits
                {
                    Repeatable            = true,
                    MainStory             = false,
                    Timed                 = false,
                    GroupQuest            = false,
                    HiddenUntilDiscovered = false,
                },
                Objectives = new QuestObjectives
                {
                    Items =
                    [
                        new QuestObjective
                        {
                            Type        = "collect",
                            Target      = "glowcap-mushroom",
                            Quantity    = 10,
                            Description = "Collect 10 Glowcap Mushrooms from the forest floor.",
                        },
                    ],
                },
                Rewards = new QuestRewards
                {
                    Items =
                    [
                        new QuestReward { Type = "xp",   Amount = 75  },
                        new QuestReward { Type = "gold", Amount = 15  },
                        new QuestReward { Type = "item", ItemDomain = "items/general", ItemSlug = "health-potion", Quantity = 3 },
                    ],
                },
            },

            // Story quest
            new Quest
            {
                Slug         = "the-lost-shipment",
                TypeKey      = "story",
                DisplayName  = "The Lost Shipment",
                RarityWeight = 40,
                MinLevel     = 3,
                IsActive     = true,
                Version      = 1,
                UpdatedAt    = now,
                Stats = new QuestStats
                {
                    XpReward   = 400,
                    GoldReward = 80,
                },
                Traits = new QuestTraits
                {
                    Repeatable            = false,
                    MainStory             = true,
                    Timed                 = false,
                    GroupQuest            = false,
                    HiddenUntilDiscovered = false,
                },
                Objectives = new QuestObjectives
                {
                    Items =
                    [
                        new QuestObjective
                        {
                            Type        = "kill",
                            Target      = "bandit-ruffian",
                            Quantity    = 3,
                            Description = "Defeat the bandits who ambushed the merchant convoy.",
                        },
                        new QuestObjective
                        {
                            Type        = "collect",
                            Target      = "lost-cargo",
                            Quantity    = 1,
                            Description = "Recover the stolen cargo crate.",
                        },
                        new QuestObjective
                        {
                            Type        = "talk",
                            Target      = "village-blacksmith",
                            Quantity    = 1,
                            Description = "Return the cargo to the Village Blacksmith.",
                        },
                    ],
                },
                Rewards = new QuestRewards
                {
                    Items =
                    [
                        new QuestReward { Type = "xp",   Amount = 400 },
                        new QuestReward { Type = "gold", Amount = 80  },
                    ],
                },
            }
    ];
}
