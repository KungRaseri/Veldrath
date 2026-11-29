namespace RealmEngine.Data.Validation;

/// <summary>
/// The content a gate key may name, indexed by unlock type, and the rule that decides whether a key resolves.
/// </summary>
/// <remarks>
/// <para>
/// Two surfaces carry the same three gate fields — <c>UnlockType</c>, <c>UnlockKey</c> and <c>DiscoverThreshold</c>:
/// a map node (<see cref="MapGraphValidator"/>) and a zone location (<c>ZoneLocation.Traits</c>). The seeded world
/// uses both, and it gates the same ten pieces of missing content twice: once on the node and once on the location
/// that node places. This type is the one definition of "the key resolves", so the two surfaces cannot drift into
/// two slightly different answers to the same question.
/// </para>
/// <para>
/// Resolution is per type and never across types. The seeded world has gates named after the room they guard
/// (<c>relic-chamber</c>, <c>deepest-chamber</c> are location slugs), so a rule that accepted any slug anywhere
/// would bless exactly the gates that are broken.
/// </para>
/// <para>
/// A skill check is not a content gate: it rolls against the player's own skill and keeps its gate in
/// <c>DiscoverThreshold</c>, so its <c>UnlockKey</c> — which names a skill, e.g. <c>perception</c> — is never
/// resolved here. Resolving it would report every skill check as broken.
/// </para>
/// </remarks>
public sealed class UnlockKeyCatalogue
{
    /// <summary>
    /// Stable code for a gate whose key names content of its own unlock type that does not exist. Shared by the
    /// map-node rule and the zone-location rule, because it is the same defect on two surfaces.
    /// </summary>
    public const string UnknownKeyCode = "unlock_key_unknown";

    /// <summary>Unlock types whose key names content a player has to earn.</summary>
    private static readonly IReadOnlySet<string> _contentGatedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "quest",
        "item",
        "achievement",
    };

    private readonly Dictionary<string, HashSet<string>> _byType;

    private UnlockKeyCatalogue(Dictionary<string, HashSet<string>> byType) => _byType = byType;

    /// <summary>
    /// A catalogue that knows no unlock types, so every gate is left unchecked.
    /// </summary>
    /// <remarks>
    /// Distinct from "the content does not exist": an absent set means the caller could not supply that family, and
    /// a gate on it must not be reported as broken.
    /// </remarks>
    public static UnlockKeyCatalogue None { get; } =
        new(new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase));

    /// <summary>Gets the unlock types whose key names content a player has to earn.</summary>
    public static IReadOnlySet<string> ContentGatedTypes => _contentGatedTypes;

    /// <summary>
    /// Builds a catalogue from a caller's unlock type to slugs map.
    /// </summary>
    /// <remarks>
    /// Rebuilt rather than used directly: both the type and the slug are matched case-insensitively, and a caller's
    /// dictionary may be case-sensitive or list the same type twice under different casing.
    /// </remarks>
    /// <param name="knownByType">Unlock type to the slugs that exist for it, or null when the caller supplies nothing.</param>
    /// <returns>The catalogue; <see cref="None"/> when nothing usable was supplied.</returns>
    public static UnlockKeyCatalogue From(IReadOnlyDictionary<string, IReadOnlySet<string>>? knownByType)
    {
        if (knownByType is null || knownByType.Count == 0)
        {
            return None;
        }

        var normalized = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (unlockType, slugs) in knownByType)
        {
            if (string.IsNullOrWhiteSpace(unlockType) || slugs is null)
            {
                continue;
            }

            if (!normalized.TryGetValue(unlockType, out var known))
            {
                known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                normalized[unlockType] = known;
            }

            known.UnionWith(slugs);
        }

        return normalized.Count == 0 ? None : new UnlockKeyCatalogue(normalized);
    }

    /// <summary>
    /// Returns a catalogue that also knows slugs one unlock type gains from a source outside the one the caller read.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The content-pack pipeline validates a whole pack at once, so a pack that defines quest <c>X</c> and hides a
    /// location behind <c>quest:X</c> must resolve that gate. This is a merge, never a replacement: the set the caller
    /// supplied came from the database, and the pack adds to it.
    /// </para>
    /// <para>
    /// A family the caller did not supply stays absent. Adding a family here would turn "this caller cannot see
    /// achievements" into "no achievement resolves" and report every achievement gate in the pack as broken — the
    /// same reason <see cref="IsUnknown"/> treats a missing set as unchecked.
    /// </para>
    /// </remarks>
    /// <param name="unlockType">The gate's <c>UnlockType</c>, e.g. <c>quest</c>.</param>
    /// <param name="slugs">The slugs the other source declares for that type.</param>
    /// <returns>The catalogue with those slugs added; this instance when the type is not content-gated, the family
    /// was not supplied, or nothing new was declared.</returns>
    public UnlockKeyCatalogue WithContent(string unlockType, IEnumerable<string> slugs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(unlockType);
        ArgumentNullException.ThrowIfNull(slugs);

        if (!IsContentGated(unlockType) || !_byType.TryGetValue(unlockType, out var known))
        {
            return this;
        }

        var merged = new HashSet<string>(known, StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var slug in slugs)
        {
            if (!string.IsNullOrWhiteSpace(slug) && merged.Add(slug))
            {
                added++;
            }
        }

        if (added == 0)
        {
            return this;
        }

        var byType = new Dictionary<string, HashSet<string>>(_byType, StringComparer.OrdinalIgnoreCase)
        {
            [unlockType] = merged,
        };

        return new UnlockKeyCatalogue(byType);
    }

    /// <summary>
    /// Reports whether a gate's unlock type names content the player has to earn, as opposed to a skill check or a
    /// manual unlock, which carry their gate elsewhere.
    /// </summary>
    /// <param name="unlockType">The gate's <c>UnlockType</c>.</param>
    /// <returns>True when the type is gated on a quest, item or achievement.</returns>
    public static bool IsContentGated(string? unlockType) =>
        !string.IsNullOrWhiteSpace(unlockType) && _contentGatedTypes.Contains(unlockType);

    /// <summary>
    /// Reports whether a gate names content of its own unlock type that does not exist.
    /// </summary>
    /// <remarks>
    /// False for a skill-check or manual gate, for a gate with no key (that is "not authored yet", a different
    /// defect with its own code), and for an unlock type this catalogue was not given — an absent family is not an
    /// empty family.
    /// </remarks>
    /// <param name="unlockType">The gate's <c>UnlockType</c>.</param>
    /// <param name="unlockKey">The gate's <c>UnlockKey</c>.</param>
    /// <returns>True when the type was supplied and its set does not contain the key.</returns>
    public bool IsUnknown(string? unlockType, string? unlockKey)
    {
        if (!IsContentGated(unlockType) || string.IsNullOrWhiteSpace(unlockKey))
        {
            return false;
        }

        return _byType.TryGetValue(unlockType!, out var known) && !known.Contains(unlockKey);
    }
}
