using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RealmEngine.Data.Persistence;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;

namespace RealmEngine.Data.Repositories;

/// <summary>EF Core-backed repository for quest catalog data.</summary>
public class EfCoreQuestRepository(ContentDbContext db, ILogger<EfCoreQuestRepository> logger)
    : IQuestRepository
{
    /// <inheritdoc />
    public async Task<List<Quest>> GetAllAsync()
    {
        var entities = await db.Quests.AsNoTracking()
            .Where(q => q.IsActive)
            .ToListAsync();

        logger.LogDebug("Loaded {Count} quests from database", entities.Count);
        return entities.Select(MapToModel).ToList();
    }

    /// <inheritdoc />
    public async Task<Quest?> GetBySlugAsync(string slug)
    {
        var entity = await db.Quests.AsNoTracking()
            .Where(q => q.IsActive && q.Slug == slug)
            .FirstOrDefaultAsync();

        return entity is null ? null : MapToModel(entity);
    }

    /// <inheritdoc />
    public async Task<List<Quest>> GetByTypeKeyAsync(string typeKey)
    {
        var entities = await db.Quests.AsNoTracking()
            .Where(q => q.IsActive && q.TypeKey == typeKey)
            .ToListAsync();

        return entities.Select(MapToModel).ToList();
    }

    private static Quest MapToModel(Entities.Quest e) => new()
    {
        Id = e.Slug,
        Slug = e.Slug,
        Title = e.DisplayName ?? e.Slug,
        DisplayName = e.DisplayName ?? e.Slug,
        RarityWeight = e.RarityWeight,
        Type = e.Traits.MainStory == true ? "main" : "side",
        Description = DescribeQuest(e),
        Objectives = MapObjectives(e),
        GoldReward = e.Stats.GoldReward ?? 0,
        XpReward = e.Stats.XpReward ?? 0,
        RewardItems = MapRewardItems(e),
    };

    /// <summary>
    /// Builds the journal's objective dictionary from the owned objective rows.
    /// </summary>
    /// <remarks>
    /// Keys use the <c>&lt;kind&gt;:&lt;target&gt;</c> shape (<c>talk:wayfarer-elder</c>) because that is what
    /// <c>QuestJournal.MatchesObjective</c> splits on: a plain target would never match an advance, and a
    /// missing objective would make the journal entry report as complete the moment it is accepted. Two rows
    /// naming the same kind and target are summed rather than overwritten, so neither requirement is silently
    /// dropped.
    /// </remarks>
    private static Dictionary<string, int> MapObjectives(Entities.Quest e)
    {
        var objectives = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var items = e.Objectives?.Items;
        if (items is null)
            return objectives;

        foreach (var objective in items)
        {
            if (string.IsNullOrWhiteSpace(objective.Type) || string.IsNullOrWhiteSpace(objective.Target))
                continue;

            var key = $"{objective.Type.Trim()}:{objective.Target.Trim()}";
            // Content validation requires at least one; a zero here would satisfy itself with no progress made.
            var quantity = Math.Max(1, objective.Quantity);
            objectives[key] = objectives.GetValueOrDefault(key) + quantity;
        }

        return objectives;
    }

    /// <summary>
    /// Projects the catalog's item reward rows — and only those — into the model the turn-in path pays from.
    /// </summary>
    /// <remarks>
    /// The reward collection mixes channels: <c>item</c> rows name an item, while <c>gold</c>, <c>xp</c> and
    /// <c>reputation</c> rows restate (or, for reputation, promise) another channel. Gold and experience are paid
    /// from <see cref="QuestStats.GoldReward"/>/<see cref="QuestStats.XpReward"/>, so projecting those rows here as
    /// well would pay them twice. Item copies are read from <c>quantity</c> and fall back to <c>amount</c>, because
    /// authored content may use either; a row that names no item or no positive count is dropped rather than
    /// granted as a zero-quantity stack.
    /// </remarks>
    private static List<QuestItemReward> MapRewardItems(Entities.Quest e)
    {
        var rewards = e.Rewards?.Items;
        if (rewards is null)
            return [];

        var items = new List<QuestItemReward>();
        foreach (var reward in rewards)
        {
            if (!string.Equals(reward.Type?.Trim(), "item", StringComparison.OrdinalIgnoreCase))
                continue;

            var itemRef = reward.ItemSlug?.Trim();
            if (string.IsNullOrEmpty(itemRef))
                continue;

            var quantity = reward.Quantity ?? reward.Amount ?? 1;
            if (quantity < 1)
                continue;

            items.Add(new QuestItemReward(itemRef, quantity));
        }

        return items;
    }

    /// <summary>
    /// Picks the journal text: the first authored objective description, since the quest row carries no
    /// description of its own.
    /// </summary>
    private static string DescribeQuest(Entities.Quest e)
    {
        var items = e.Objectives?.Items;
        if (items is null)
            return string.Empty;

        return items
            .Select(objective => objective.Description)
            .FirstOrDefault(description => !string.IsNullOrWhiteSpace(description))
            ?? string.Empty;
    }
}
