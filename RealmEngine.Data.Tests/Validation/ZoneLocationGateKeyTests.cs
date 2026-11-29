using RealmEngine.Data.Entities;
using RealmEngine.Data.Validation;
using RealmEngine.Data.Validation.Content;

namespace RealmEngine.Data.Tests.Validation;

/// <summary>
/// The gate rule on a zone location's hidden trait. A location carries the same <c>UnlockType</c>/<c>UnlockKey</c>
/// pair a map node does, and the seeded world gates eleven locations with the same keys it gates their nodes, so the
/// rule that decides "does this key name content that exists" has to be the map node's rule, not a second opinion.
/// </summary>
/// <remarks>
/// The map-node half is pinned in <see cref="MapGraphValidatorIssueCodeTests"/>; these tests pin the location half and
/// the shared rule itself.
/// </remarks>
[Trait("Category", "Validation")]
public class ZoneLocationGateKeyTests
{
    private static readonly ContentReferenceCatalog NoGateCatalogue = new()
    {
        Archetypes = ContentReferenceCatalog.Slugs(["giant-rat"]),
    };

    private static ZoneLocation Location(string? unlockType = null, string? unlockKey = null) => new()
    {
        Slug = "relic-chamber",
        TypeKey = "dungeons",
        DisplayName = "Relic Chamber",
        ZoneId = "crestfall",
        Stats = new ZoneLocationStats { MinLevel = 1, MaxLevel = 5, DangerLevel = 2 },
        Traits = new ZoneLocationTraits
        {
            IsHidden = unlockType is not null || unlockKey is not null,
            UnlockType = unlockType,
            UnlockKey = unlockKey,
        },
        ActorPool = [new ActorPoolEntry { ArchetypeSlug = "giant-rat", Weight = 5 }],
    };

    /// <summary>Builds a catalogue carrying the unlock types named, and nothing else.</summary>
    private static ContentReferenceCatalog CatalogueWith(params (string Type, string[] Slugs)[] knownUnlockKeys) =>
        new()
        {
            Archetypes = ContentReferenceCatalog.Slugs(["giant-rat"]),
            UnlockKeys = UnlockKeyCatalogue.From(knownUnlockKeys.ToDictionary(
                entry => entry.Type,
                entry => ContentReferenceCatalog.Slugs(entry.Slugs),
                StringComparer.OrdinalIgnoreCase)),
        };

    [Fact]
    public void A_location_gated_on_a_quest_key_that_does_not_exist_is_a_warning()
    {
        // Arrange — the seeded world has seven locations gated exactly like this: the key names the room the gate
        // guards rather than a quest, so no quest with that slug exists.
        var location = Location("quest", "relic-chamber");
        var catalog = CatalogueWith(("quest", ["some-other-quest"]));

        // Act
        var result = new ZoneLocationValidator().Validate(location, catalog);

        // Assert
        var issue = result.Issues.Should().ContainSingle(i => i.Rule == "unlock_key_unknown").Subject;
        issue.Severity.Should().Be(ContentIssueSeverity.Warning);
        issue.Identifier.Should().Be("relic-chamber");
        issue.Field.Should().Be("traits.unlockKey");
        issue.Message.Should().Contain("relic-chamber").And.Contain("quest");
        result.IsValid.Should().BeTrue("a gate may be authored before the content that satisfies it");
    }

    [Fact]
    public void A_location_gated_on_a_quest_key_that_exists_is_accepted()
    {
        // Act
        var result = new ZoneLocationValidator().Validate(
            Location("quest", "relic-chamber"),
            CatalogueWith(("quest", ["relic-chamber"])));

        // Assert
        result.Issues.Should().BeEmpty();
    }

    [Fact]
    public void A_location_gate_key_is_resolved_only_within_its_own_unlock_type()
    {
        // Arrange — `relic-chamber` is also a location slug, and a check that accepted a slug of any kind would pass
        // exactly the gates that are broken.
        var catalog = new ContentReferenceCatalog
        {
            Archetypes = ContentReferenceCatalog.Slugs(["giant-rat"]),
            Locations = ContentReferenceCatalog.Slugs(["relic-chamber"]),
            UnlockKeys = UnlockKeyCatalogue.From(new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["quest"] = ContentReferenceCatalog.Slugs(["some-other-quest"]),
                ["location"] = ContentReferenceCatalog.Slugs(["relic-chamber"]),
            }),
        };

        // Act
        var result = new ZoneLocationValidator().Validate(Location("quest", "relic-chamber"), catalog);

        // Assert
        result.Issues.Should().ContainSingle(issue => issue.Rule == "unlock_key_unknown");
    }

    [Fact]
    public void A_location_gate_is_not_resolved_when_the_caller_supplies_no_catalogue()
    {
        // Arrange — the catalog carries no unlock types at all, which is what a caller that never loaded them passes.
        // Silence is the contract: an empty catalogue is not a statement that the content does not exist.
        var result = new ZoneLocationValidator().Validate(Location("quest", "relic-chamber"), NoGateCatalogue);

        // Assert
        result.Issues.Should().NotContain(issue => issue.Rule == "unlock_key_unknown");
    }

    [Fact]
    public void A_location_gate_on_an_unlock_type_the_caller_did_not_supply_is_skipped()
    {
        // Arrange — a caller that knows quests but cannot see the achievement catalogue must not have every
        // achievement gate reported as broken.
        var result = new ZoneLocationValidator().Validate(
            Location("achievement", "storm-watch-peak"),
            CatalogueWith(("quest", ["some-other-quest"])));

        // Assert
        result.Issues.Should().NotContain(issue => issue.Rule == "unlock_key_unknown");
    }

    [Theory]
    [InlineData("skill_check_active")]
    [InlineData("skill_check_passive")]
    public void A_skill_check_location_gate_is_left_alone_even_with_its_type_supplied(string unlockType)
    {
        // Arrange — the seeded world has one hidden location whose UnlockKey is `perception` on a
        // `skill_check_active` gate, and eight more skill gates that carry their gate in DiscoverThreshold. A skill
        // check is not content, so resolving that key against a content catalogue would report a working gate as
        // broken. The type is supplied here precisely so a missing content-gated guard cannot hide behind "the caller
        // skipped it".
        var location = Location(unlockType, "perception");
        location.Traits.DiscoverThreshold = 8;

        var result = new ZoneLocationValidator().Validate(
            location,
            CatalogueWith((unlockType, ["some-other-skill"]), ("quest", ["relic-chamber"])));

        // Assert
        result.Issues.Should().NotContain(issue => issue.Rule == "unlock_key_unknown");
        result.Issues.Should().BeEmpty();
    }

    [Fact]
    public void A_location_gate_with_no_key_is_not_reported_as_unknown()
    {
        // Arrange — an unauthored gate is a different defect; reporting it here would double-report the same trait.
        var result = new ZoneLocationValidator().Validate(
            Location("quest", null),
            CatalogueWith(("quest", ["relic-chamber"])));

        // Assert
        result.Issues.Should().NotContain(issue => issue.Rule == "unlock_key_unknown");
    }

    [Fact]
    public void A_location_gate_key_resolves_case_insensitively()
    {
        // Act
        var result = new ZoneLocationValidator().Validate(
            Location("Quest", "relic-chamber"),
            CatalogueWith(("quest", ["Relic-Chamber"])));

        // Assert
        result.Issues.Should().NotContain(issue => issue.Rule == "unlock_key_unknown");
    }

    [Fact]
    public void The_catalogue_merges_one_unlock_type_listed_under_two_casings()
    {
        // Arrange — a case-sensitive caller can list the same type twice, and both halves must count.
        var catalogue = UnlockKeyCatalogue.From(new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["quest"] = ContentReferenceCatalog.Slugs(["relic-chamber"]),
            ["Quest"] = ContentReferenceCatalog.Slugs(["ash-shrine"]),
        });

        // Assert
        catalogue.IsUnknown("quest", "relic-chamber").Should().BeFalse();
        catalogue.IsUnknown("QUEST", "ash-shrine").Should().BeFalse();
        catalogue.IsUnknown("quest", "deepest-chamber").Should().BeTrue();
    }

    [Fact]
    public void The_catalogue_leaves_skill_check_and_manual_gates_unresolved()
    {
        // Arrange — both types are supplied, so only the content-gated guard can be what keeps them quiet.
        var catalogue = UnlockKeyCatalogue.From(new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["skill_check_active"] = ContentReferenceCatalog.Slugs(["some-other-skill"]),
            ["manual"] = ContentReferenceCatalog.Slugs(["some-other-key"]),
        });

        // Assert
        UnlockKeyCatalogue.IsContentGated("skill_check_active").Should().BeFalse();
        UnlockKeyCatalogue.IsContentGated("manual").Should().BeFalse();
        catalogue.IsUnknown("skill_check_active", "perception").Should().BeFalse();
        catalogue.IsUnknown("manual", "staff-hand").Should().BeFalse();
    }

    [Fact]
    public void A_catalogue_copy_keeps_the_unlock_families_the_caller_supplied()
    {
        // Arrange — the content-pack pipeline folds a pack's own slugs into the catalogue before validating it, and
        // that copy carries every set. The gate catalogue has to travel with them: a copy that dropped it turned each
        // supplied family into "not supplied", so the pack path blessed exactly the location gates this card reports.
        var catalog = CatalogueWith(("quest", ["ashes-of-the-fen"]));

        // Act
        var copied = catalog.WithContent("zonelocation", ["relic-chamber"]);

        // Assert
        copied.UnlockKeys.IsUnknown("quest", "relic-chamber").Should().BeTrue();
        copied.UnlockKeys.IsUnknown("quest", "ashes-of-the-fen").Should().BeFalse();
        copied.Locations.Should().Contain("relic-chamber");
    }

    [Fact]
    public void A_pack_quest_feeds_the_gate_catalogue_it_is_validated_against()
    {
        // Arrange — a self-contained pack may define the quest its own location is hidden behind, and that gate has
        // to resolve. Merging the pack's quests must not empty the family either: the database's quests still count.
        var catalog = CatalogueWith(("quest", ["ashes-of-the-fen"]));

        // Act
        var copied = catalog.WithContent("quest", ["pack-quest"]);

        // Assert
        copied.UnlockKeys.IsUnknown("quest", "pack-quest").Should().BeFalse();
        copied.UnlockKeys.IsUnknown("quest", "ashes-of-the-fen").Should().BeFalse();
        copied.UnlockKeys.IsUnknown("quest", "relic-chamber").Should().BeTrue();
        catalog.UnlockKeys.IsUnknown("quest", "pack-quest").Should().BeTrue("the copy is a new catalogue");

        // A family the caller supplied as empty — a database with no quests — is still a supplied family, so the
        // pack's own quest resolves against it.
        CatalogueWith(("quest", []))
            .WithContent("quest", ["pack-quest"])
            .UnlockKeys.IsUnknown("quest", "pack-quest").Should().BeFalse();
    }

    [Fact]
    public void A_pack_slug_does_not_make_an_unchecked_family_checked()
    {
        // Arrange — a catalogue that supplied no gate families is the "caller cannot see this content" case, e.g.
        // achievements. Folding a pack's slugs in must not turn that silence into "nothing exists".
        var catalog = CatalogueWith(("quest", ["ashes-of-the-fen"]));

        // Act
        var copied = catalog.WithContent("achievement", ["dev-achieve"]);

        // Assert
        copied.UnlockKeys.IsUnknown("achievement", "storm-watch-peak").Should().BeFalse();
        ContentReferenceCatalog.Empty.WithContent("quest", ["pack-quest"])
            .UnlockKeys.IsUnknown("quest", "pack-quest").Should().BeFalse();
    }
}
