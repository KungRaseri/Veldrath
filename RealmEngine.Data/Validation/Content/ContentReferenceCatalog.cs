using Microsoft.EntityFrameworkCore;
using RealmEngine.Data.Persistence;

namespace RealmEngine.Data.Validation.Content;

/// <summary>
/// The set of slugs that actually exist in content, used by reference rules to prove a pointer resolves.
/// </summary>
/// <remarks>
/// Validators stay pure (entity in, issues out) and receive this catalog as an argument, which is what lets the
/// startup audit, the write endpoints and the CI guard all share one rule set without any of them owning a
/// <see cref="ContentDbContext"/>. Every set is case-insensitive and every lookup ignores blank entries, matching how
/// gameplay resolves content at runtime.
/// </remarks>
public sealed partial class ContentReferenceCatalog
{
    /// <summary>A catalog with no known content: every reference therefore reports as dangling.</summary>
    public static ContentReferenceCatalog Empty { get; } = new();

    /// <summary>Gets the actor-archetype slugs present in content.</summary>
    public IReadOnlySet<string> Archetypes { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the item slugs present in content (weapons, armour and consumables share one table).</summary>
    public IReadOnlySet<string> Items { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the material slugs present in content. Recipe ingredients and loot entries distinguish the two by domain
    /// (<c>items/materials</c> versus <c>items/general</c>), so both sets are needed to resolve them honestly.
    /// </summary>
    public IReadOnlySet<string> Materials { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the zone-location slugs present in content.</summary>
    public IReadOnlySet<string> Locations { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the power (ability/spell) slugs present in content.</summary>
    public IReadOnlySet<string> Powers { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the recipe slugs present in content.</summary>
    public IReadOnlySet<string> Recipes { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the loot-table slugs present in content.</summary>
    public IReadOnlySet<string> LootTables { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the ids of the loot tables present in content. Ids as well as slugs, because an override that is a foreign
    /// key (<c>ActorInstance.LootTableOverride</c>) can only be proved to resolve against the id set.
    /// </summary>
    public IReadOnlySet<Guid> LootTableIds { get; init; } = new HashSet<Guid>();

    /// <summary>Gets the skill slugs present in content.</summary>
    public IReadOnlySet<string> Skills { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the organisation slugs present in content.</summary>
    public IReadOnlySet<string> Organizations { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the dialogue slugs present in content.</summary>
    public IReadOnlySet<string> Dialogues { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the quest slugs present in content, used by dialogue requirements and grants.</summary>
    public IReadOnlySet<string> Quests { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the node ids present per map id, for map-edge checks.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> NodeIdsByMap { get; init; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the content that satisfies a gate, by unlock type — the quest, item and achievement slugs a
    /// <c>ZoneLocation.Traits.UnlockKey</c> may name.
    /// </summary>
    /// <remarks>
    /// <see cref="UnlockKeyCatalogue.None"/> when the caller supplied no catalogue, which leaves every gate unchecked.
    /// Unlike the other sets on this type, absent does not mean empty: quests and items are read from the content
    /// database, but achievements are declared in code and this library cannot see them, so a caller that knows them
    /// supplies them and a caller that does not leaves the family out rather than claiming it is empty.
    /// </remarks>
    public UnlockKeyCatalogue UnlockKeys { get; init; } = UnlockKeyCatalogue.None;

    /// <summary>
    /// Loads the catalog from the content catalog database.
    /// </summary>
    /// <remarks>
    /// One set per family a reference rule resolves against. Families no rule points at are deliberately absent: loading
    /// one would add a query to every validation — the write path's included — for a set nothing reads. Achievement
    /// gates are not resolved here because achievements live in code, not in this database; see the overload.
    /// </remarks>
    /// <param name="db">Content context to read.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A catalog describing every slug currently stored.</returns>
    public static Task<ContentReferenceCatalog> LoadAsync(
        ContentDbContext db,
        CancellationToken cancellationToken = default) =>
        LoadAsync(db, knownAchievements: null, cancellationToken);

    /// <summary>
    /// Loads the catalog from the content catalog database, resolving <c>achievement</c> gates against the ids the
    /// game declares in code.
    /// </summary>
    /// <remarks>
    /// Achievements are the one gate family the content database cannot answer: they are declared in code, so a
    /// caller that can reach that declaration passes it in and a caller that cannot leaves
    /// <c>["achievement"]</c> out — an unchecked family, never an empty one.
    /// </remarks>
    /// <param name="db">Content context to read.</param>
    /// <param name="knownAchievements">
    /// Every achievement id the game defines, or null to leave achievement gates unchecked.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A catalog describing every slug currently stored.</returns>
    public static async Task<ContentReferenceCatalog> LoadAsync(
        ContentDbContext db,
        IReadOnlySet<string>? knownAchievements,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        var maps = await db.Maps.AsNoTracking()
            .Select(map => new
            {
                map.Id,
                NodeIds = map.Nodes.Select(node => node.Id).ToList(),
            })
            .ToListAsync(cancellationToken);

        var items = Slugs(await db.Items.AsNoTracking().Select(i => i.Slug).ToListAsync(cancellationToken));
        var quests = Slugs(await db.Quests.AsNoTracking().Select(q => q.Slug).ToListAsync(cancellationToken));

        // Quest and item slugs come from the rows above; achievements only when the caller could see them.
        var unlockKeys = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["quest"] = quests,
            ["item"] = items,
        };

        if (knownAchievements is not null)
        {
            unlockKeys["achievement"] = knownAchievements;
        }

        return new ContentReferenceCatalog
        {
            Archetypes = Slugs(await db.ActorArchetypes.AsNoTracking().Select(a => a.Slug).ToListAsync(cancellationToken)),
            Items = items,
            Materials = Slugs(await db.Materials.AsNoTracking().Select(m => m.Slug).ToListAsync(cancellationToken)),
            Locations = Slugs(await db.ZoneLocations.AsNoTracking().Select(l => l.Slug).ToListAsync(cancellationToken)),
            Powers = Slugs(await db.Powers.AsNoTracking().Select(p => p.Slug).ToListAsync(cancellationToken)),
            Recipes = Slugs(await db.Recipes.AsNoTracking().Select(r => r.Slug).ToListAsync(cancellationToken)),
            LootTables = Slugs(await db.LootTables.AsNoTracking().Select(t => t.Slug).ToListAsync(cancellationToken)),
            LootTableIds = (await db.LootTables.AsNoTracking().Select(t => t.Id).ToListAsync(cancellationToken)).ToHashSet(),
            Skills = Slugs(await db.Skills.AsNoTracking().Select(s => s.Slug).ToListAsync(cancellationToken)),
            Organizations = Slugs(await db.Organizations.AsNoTracking().Select(o => o.Slug).ToListAsync(cancellationToken)),
            Dialogues = Slugs(await db.Dialogues.AsNoTracking().Select(d => d.Slug).ToListAsync(cancellationToken)),
            Quests = quests,
            UnlockKeys = UnlockKeyCatalogue.From(unlockKeys),
            NodeIdsByMap = maps.ToDictionary(
                map => map.Id,
                map => (IReadOnlySet<string>)map.NodeIds.ToHashSet(StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// Resolves the catalog that a domain-qualified reference belongs to.
    /// </summary>
    /// <param name="domain">Domain string as stored on the row, e.g. <c>items/materials</c> or <c>items/general</c>.</param>
    /// <returns>The matching set, defaulting to <see cref="Items"/> when the domain is absent or unrecognised.</returns>
    public IReadOnlySet<string> ForDomain(string? domain) =>
        domain is not null && domain.Contains("materials", StringComparison.OrdinalIgnoreCase)
            ? Materials
            : Items;

    /// <summary>Builds a case-insensitive set from a slug sequence, dropping blanks and duplicates.</summary>
    /// <param name="slugs">Slugs to include.</param>
    /// <returns>The set.</returns>
    public static IReadOnlySet<string> Slugs(IEnumerable<string?> slugs) =>
        slugs.Where(slug => !string.IsNullOrWhiteSpace(slug))
            .Select(slug => slug!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
