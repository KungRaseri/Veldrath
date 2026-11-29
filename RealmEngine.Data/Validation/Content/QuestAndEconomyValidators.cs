using RealmEngine.Data.Entities;

namespace RealmEngine.Data.Validation.Content;

/// <summary>
/// Validates quests: they must be completable, their objectives must resolve, and their rewards must be sane.
/// </summary>
/// <remarks>
/// The objective rules delegate to <see cref="ContentReferenceRules.AuditQuestObjectives"/>, which is the same code
/// the startup audit runs — that is what keeps the audit and the write path reporting one rule and one identifier.
/// </remarks>
public sealed class QuestValidator : ContentValidator<Quest>
{
    /// <inheritdoc />
    public override string ContentType => "quest";

    /// <inheritdoc />
    protected override IReadOnlyList<ContentIssue> ValidateEntity(Quest entity, ContentReferenceCatalog catalog)
    {
        var issues = new List<ContentIssue>();
        ContentShapeRules.ValidateShared(entity, issues);

        if (entity.MinLevel < 0)
        {
            AddError(
                issues,
                ContentRules.ValueOutOfRange,
                $"Quest '{entity.Slug}' has a negative minimum level ({entity.MinLevel}).",
                entity.Slug,
                "minLevel");
        }

        foreach (var (rewardField, amount) in new[]
                 {
                     ("stats.xpReward", entity.Stats.XpReward),
                     ("stats.goldReward", entity.Stats.GoldReward),
                     ("stats.reputationReward", entity.Stats.ReputationReward),
                 })
        {
            if (amount < 0)
            {
                AddError(
                    issues,
                    ContentRules.ValueOutOfRange,
                    $"Quest '{entity.Slug}' has a negative reward in {rewardField} ({amount}).",
                    entity.Slug,
                    rewardField);
            }
        }

        // Nothing pays reputation: the character has no reputation store, so an authored value is a promise the game
        // cannot keep. It is a warning rather than an error because the content schema keeps the field for when a
        // store exists — the sign check above still rejects a nonsensical value.
        if (entity.Stats.ReputationReward is not null)
        {
            AddWarning(
                issues,
                ContentRules.QuestReputationUnpaid,
                $"Quest '{entity.Slug}' promises {entity.Stats.ReputationReward} reputation, but no runtime path pays reputation.",
                entity.Slug,
                "stats.reputationReward");
        }

        ValidateRewardRows(entity, catalog, issues);

        // The objectives are an owned JSON collection nested inside an owned object, so the payload-shape rule
        // (ContentChildRows.NullCollectionIssues) cannot see them: it walks entity navigations, and `Objectives.Items`
        // is neither a navigation nor a child table. A payload that says `"objectives": {"items": null}` therefore has
        // to be tolerated here, or the validator throws a NullReferenceException on every write route and the pack
        // validator. A null nested collection reads as "nothing authored", which is the issue this validator already
        // raises — never an unhandled exception.
        var objectives = entity.Objectives?.Items ?? [];

        if (objectives.Count == 0)
        {
            AddError(
                issues,
                ContentRules.QuestWithoutObjectives,
                $"Quest '{entity.Slug}' declares no objectives, so it would be completable the moment it is accepted.",
                entity.Slug,
                "objectives");
            return issues;
        }

        for (var index = 0; index < objectives.Count; index++)
        {
            var objective = objectives[index];
            var field = $"objectives[{index}]";

            if (string.IsNullOrWhiteSpace(objective.Type))
            {
                AddError(
                    issues,
                    ContentRules.QuestObjectiveInvalid,
                    $"Quest '{entity.Slug}' objective #{index + 1} has no type.",
                    entity.Slug,
                    field);
                continue;
            }

            if (string.IsNullOrWhiteSpace(objective.Target))
            {
                AddError(
                    issues,
                    ContentRules.QuestObjectiveInvalid,
                    $"Quest '{entity.Slug}' objective '{objective.Type}' has no target.",
                    entity.Slug,
                    field);
                continue;
            }

            if (objective.Quantity < 1)
            {
                AddError(
                    issues,
                    ContentRules.QuestObjectiveInvalid,
                    $"Quest '{entity.Slug}' objective '{objective.Type}:{objective.Target}' has quantity {objective.Quantity}; it must be at least 1.",
                    entity.Slug,
                    field);
            }
        }

        issues.AddRange(ContentReferenceRules.AuditQuestObjectives(
            objectives.Select(objective => new QuestObjectiveReference(entity.Slug, objective.Type, objective.Target)),
            catalog.Archetypes,
            catalog.Items,
            catalog.Locations));

        return issues;
    }

    /// <summary>
    /// Checks the authored reward rows against the channels the turn-in actually pays.
    /// </summary>
    /// <remarks>
    /// The catalog's reward collection mixes channels. An <c>item</c> row is paid by
    /// <c>TurnInQuestHubCommandHandler</c> and must therefore name a real item and a positive copy count. A
    /// <c>gold</c> or <c>xp</c> row is redundant with <c>stats</c> — the turn-in pays the stats figure — so the two
    /// must agree or the content promises a number the game does not pay. A <c>reputation</c> row is warned about,
    /// and an unknown type is refused, because no runtime path reads either.
    /// </remarks>
    /// <param name="entity">Quest being validated.</param>
    /// <param name="catalog">The slugs that exist, for item resolution.</param>
    /// <param name="issues">Issue list to append to.</param>
    private static void ValidateRewardRows(Quest entity, ContentReferenceCatalog catalog, List<ContentIssue> issues)
    {
        // Owned JSON: a NULL column materialises the collection as null even though the CLR property is non-nullable.
        var rewards = entity.Rewards?.Items ?? [];

        for (var index = 0; index < rewards.Count; index++)
        {
            var reward = rewards[index];
            var field = $"rewards.items[{index}]";
            var type = reward.Type?.Trim();

            if (string.Equals(type, "item", StringComparison.OrdinalIgnoreCase))
            {
                var itemRef = reward.ItemSlug?.Trim();

                if (string.IsNullOrEmpty(itemRef))
                {
                    AddError(
                        issues,
                        ContentRules.QuestRewardInvalid,
                        $"Quest '{entity.Slug}' item reward #{index + 1} names no item, so the turn-in would grant nothing.",
                        entity.Slug,
                        $"{field}.itemSlug");
                    continue;
                }

                if (!catalog.ForDomain(reward.ItemDomain).Contains(itemRef))
                {
                    ContentShapeRules.AddMissingReference(
                        issues,
                        entity.Slug,
                        $"{field}.itemSlug",
                        ContentRules.MissingQuestRewardItem,
                        itemRef,
                        "item");
                }

                // Copies are authored in `quantity`; `amount` is accepted for rows written before the field existed.
                var quantity = reward.Quantity ?? reward.Amount ?? 1;
                if (quantity < 1)
                {
                    AddError(
                        issues,
                        ContentRules.QuestRewardInvalid,
                        $"Quest '{entity.Slug}' item reward '{itemRef}' grants {quantity} copies; it must grant at least one.",
                        entity.Slug,
                        field);
                }

                continue;
            }

            if (string.Equals(type, "gold", StringComparison.OrdinalIgnoreCase)
                || string.Equals(type, "xp", StringComparison.OrdinalIgnoreCase))
            {
                var paid = string.Equals(type, "gold", StringComparison.OrdinalIgnoreCase)
                    ? entity.Stats?.GoldReward ?? 0
                    : entity.Stats?.XpReward ?? 0;

                if (reward.Amount is { } amount && amount != paid)
                {
                    AddError(
                        issues,
                        ContentRules.QuestRewardInvalid,
                        $"Quest '{entity.Slug}' {type} reward row says {amount}, but stats pays {paid}; only the stats figure is paid.",
                        entity.Slug,
                        $"{field}.amount");
                }

                continue;
            }

            if (string.Equals(type, "reputation", StringComparison.OrdinalIgnoreCase))
            {
                AddWarning(
                    issues,
                    ContentRules.QuestReputationUnpaid,
                    $"Quest '{entity.Slug}' reward #{index + 1} grants {reward.Amount ?? 0} reputation, but no runtime path pays reputation.",
                    entity.Slug,
                    field);
                continue;
            }

            AddError(
                issues,
                ContentRules.DiscriminatorUnknown,
                $"Quest '{entity.Slug}' reward #{index + 1} has type '{type ?? string.Empty}', which no runtime path pays.",
                entity.Slug,
                $"{field}.type");
        }
    }
}

/// <summary>
/// Validates loot tables: every table must be able to drop something, and every entry must resolve to a real item.
/// </summary>
public sealed class LootTableValidator : ContentValidator<LootTable>
{
    /// <inheritdoc />
    public override string ContentType => "loottable";

    /// <inheritdoc />
    protected override IReadOnlyList<ContentIssue> ValidateEntity(LootTable entity, ContentReferenceCatalog catalog)
    {
        var issues = new List<ContentIssue>();
        ContentShapeRules.ValidateShared(entity, issues);

        // A null collection is refused by the payload-shape rule before the write path gets here
        // (ContentEntityTypes.Validate); the validator itself must still never throw, because the offline pack
        // validator and the CI guard call it directly. A null therefore reads as "nothing authored".
        var entries = entity.Entries ?? [];

        if (entries.Count == 0)
        {
            AddError(
                issues,
                ContentRules.LootTableWithoutEntries,
                $"Loot table '{entity.Slug}' has no entries, so it can never drop anything.",
                entity.Slug,
                "entries");
            return issues;
        }

        var index = 0;
        foreach (var entry in entries)
        {
            var field = $"entries[{index}]";

            if (entry.DropWeight <= 0)
            {
                AddError(
                    issues,
                    ContentRules.LootWeightInvalid,
                    $"Loot table '{entity.Slug}' entry '{entry.ItemSlug}' has drop weight {entry.DropWeight}; it would never drop.",
                    entity.Slug,
                    $"{field}.dropWeight");
            }

            ContentShapeRules.ValidateRange(
                issues,
                entity.Slug,
                $"{field}.quantityMin",
                entry.QuantityMin,
                entry.QuantityMax);

            if (!string.IsNullOrWhiteSpace(entry.ItemSlug) && !catalog.Items.Contains(entry.ItemSlug))
            {
                ContentShapeRules.AddMissingReference(
                    issues,
                    entity.Slug,
                    $"{field}.itemSlug",
                    ContentRules.MissingLootItem,
                    entry.ItemSlug,
                    "item");
            }

            index++;
        }

        return issues;
    }
}

/// <summary>
/// Validates recipes: the output and every ingredient must resolve, quantities must be positive, and the crafting
/// skill must exist.
/// </summary>
public sealed class RecipeValidator : ContentValidator<Recipe>
{
    /// <inheritdoc />
    public override string ContentType => "recipe";

    /// <inheritdoc />
    protected override IReadOnlyList<ContentIssue> ValidateEntity(Recipe entity, ContentReferenceCatalog catalog)
    {
        var issues = new List<ContentIssue>();
        ContentShapeRules.ValidateShared(entity, issues);

        if (string.IsNullOrWhiteSpace(entity.OutputItemSlug))
        {
            AddError(
                issues,
                ContentRules.RecipeInconsistent,
                $"Recipe '{entity.Slug}' produces no item.",
                entity.Slug,
                "outputItemSlug");
        }
        else if (!catalog.Items.Contains(entity.OutputItemSlug))
        {
            ContentShapeRules.AddMissingReference(
                issues,
                entity.Slug,
                "outputItemSlug",
                ContentRules.RecipeInconsistent,
                entity.OutputItemSlug,
                "item");
        }

        if (entity.OutputQuantity < 1)
        {
            AddError(
                issues,
                ContentRules.ValueOutOfRange,
                $"Recipe '{entity.Slug}' produces {entity.OutputQuantity} items; it must produce at least one.",
                entity.Slug,
                "outputQuantity");
        }

        if (string.IsNullOrWhiteSpace(entity.CraftingSkill))
        {
            AddError(
                issues,
                ContentRules.FieldInconsistent,
                $"Recipe '{entity.Slug}' names no crafting skill, so nothing can gate it.",
                entity.Slug,
                "craftingSkill");
        }
        else if (catalog.Skills.Count > 0 && !catalog.Skills.Contains(entity.CraftingSkill))
        {
            // A warning, not an error: `craftingSkill` is a crafting-profession name (blacksmithing, leatherworking)
            // and the game currently has no seeded skill catalog to resolve it against. Blocking on it would reject
            // every shipped recipe for a reference the game never reads.
            AddWarning(
                issues,
                ContentRules.FieldInconsistent,
                $"Recipe '{entity.Slug}' names crafting skill '{entity.CraftingSkill}', which is not in the skill catalog.",
                entity.Slug,
                "craftingSkill");
        }

        if (entity.CraftingLevel < 0)
        {
            AddError(
                issues,
                ContentRules.ValueOutOfRange,
                $"Recipe '{entity.Slug}' has a negative crafting level ({entity.CraftingLevel}).",
                entity.Slug,
                "craftingLevel");
        }

        // See the loot-table note: null-tolerant here, refused by ContentChildRows.NullCollectionIssues on the write path.
        var ingredients = entity.Ingredients ?? [];

        if (ingredients.Count == 0)
        {
            AddWarning(
                issues,
                ContentRules.RecipeInconsistent,
                $"Recipe '{entity.Slug}' consumes nothing, so its output is free.",
                entity.Slug,
                "ingredients");
        }

        var index = 0;
        foreach (var ingredient in ingredients)
        {
            var field = $"ingredients[{index}]";

            if (ingredient.Quantity < 1)
            {
                AddError(
                    issues,
                    ContentRules.ValueOutOfRange,
                    $"Recipe '{entity.Slug}' ingredient '{ingredient.ItemSlug}' has quantity {ingredient.Quantity}; it must be at least 1.",
                    entity.Slug,
                    $"{field}.quantity");
            }

            // Ingredients carry their own domain (`items/materials` versus `items/general`), so the lookup has to use
            // it — resolving every ingredient against the item table would report every material as missing.
            if (!string.IsNullOrWhiteSpace(ingredient.ItemSlug)
                && !catalog.ForDomain(ingredient.ItemDomain).Contains(ingredient.ItemSlug))
            {
                ContentShapeRules.AddMissingReference(
                    issues,
                    entity.Slug,
                    $"{field}.itemSlug",
                    ContentRules.RecipeInconsistent,
                    ingredient.ItemSlug,
                    ingredient.ItemDomain?.Contains("materials", StringComparison.OrdinalIgnoreCase) == true
                        ? "material"
                        : "item");
            }

            index++;
        }

        return issues;
    }
}
