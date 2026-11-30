using Microsoft.EntityFrameworkCore;
using RealmEngine.Data.Entities;
using RealmEngine.Data.Persistence;
using RealmEngine.Data.Seeders;
using RealmEngine.Shared.Models;

namespace RealmEngine.Data.Tests.Seeders;

/// <summary>
/// Guards the tutorial staging content: exactly one location carries the tutorial-start marker, that location is the
/// hidden First Light Camp, the road out of it is one way, and the quest the server names in
/// <c>Tutorial:TutorialQuestSlug</c> is seeded with a step a weaponless character can actually take.
/// </summary>
/// <remarks>
/// The server reads these rows, it does not author them: <c>PrepareTutorialHubCommand</c> places a new character on
/// whichever location carries <c>Traits.IsTutorialStart</c> and accepts the quest slug from options, so a seed that
/// loses either half puts every login back on the degraded path.
/// </remarks>
[Trait("Category", "Seeder")]
public class TutorialStagingSeederTests
{
    private static ContentDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<ContentDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    [Fact]
    public async Task Seeding_authors_first_light_camp_as_the_only_tutorial_start()
    {
        await using var db = CreateDbContext();

        await ZoneLocationsSeeder.SeedAsync(db);

        var camp = await db.ZoneLocations.AsNoTracking()
            .SingleAsync(location => location.Slug == "first-light-camp");

        camp.DisplayName.Should().Be("First Light Camp");
        camp.ZoneId.Should().Be("crestfall", "the camp is the last stop before the town, not a zone of its own");
        camp.TypeKey.Should().Be("locations");
        camp.IsActive.Should().BeTrue();
        camp.Traits.IsTutorialStart.Should().BeTrue(
            "PrepareTutorialHubCommand places a new character on this marker and degrades without it");
        camp.Traits.IsHidden.Should().BeTrue(
            "the map node authored for this slug is hidden, so the camp is drawn only to the character standing on "
            + "it and disappears once they have walked into town");
        camp.Traits.SafeRespawn.Should().BeTrue(
            "the flag is the authored marker that no encounter belongs where the staged character stands; it is not "
            + "the zone's respawn anchor, because respawn resolution takes the first visible safe location (the square)");
        camp.ActorPool.Should().BeEmpty("nothing spawns where a character is staged");

        var starts = await db.ZoneLocations.AsNoTracking()
            .Where(location => location.Traits.IsTutorialStart == true)
            .ToListAsync();

        starts.Should().ContainSingle(
            "the command takes the first flagged location, so two markers would make the start a coin flip");
    }

    [Fact]
    public async Task Seeding_authors_a_one_way_road_from_the_camp_into_the_square()
    {
        await using var db = CreateDbContext();

        await ZoneLocationsSeeder.SeedAsync(db);
        await ZoneLocationsConnectionSeeder.SeedAsync(db);

        var connections = await db.ZoneLocationConnections.AsNoTracking().ToListAsync();

        var outbound = connections.Where(connection => connection.FromLocationSlug == "first-light-camp").ToList();
        outbound.Should().ContainSingle();
        outbound[0].ToLocationSlug.Should().Be("crestfall-square");
        outbound[0].ConnectionType.Should().Be("walk");

        connections.Should().NotContain(
            connection => connection.FromLocationSlug == "crestfall-square"
                && connection.ToLocationSlug == "first-light-camp",
            "a return road would make the staging camp a permanent piece of Crestfall's walk graph");
    }

    [Fact]
    public async Task Seeding_authors_a_tutorial_quest_a_weaponless_character_can_finish()
    {
        // The slug is duplicated from TutorialOptions.TutorialQuestSlug on purpose: this project cannot reference the
        // server, and the pair is what the tutorial handoff needs to line up. A quest the server names but the seed
        // does not carry sends every new character down the "tutorial is unavailable" path.
        await using var db = CreateDbContext();

        await ZoneLocationsSeeder.SeedAsync(db);
        await QuestsSeeder.SeedAsync(db);

        var quest = await db.Quests.AsNoTracking().SingleAsync(candidate => candidate.Slug == "first-steps");

        quest.DisplayName.Should().Be("First Steps");
        quest.TypeKey.Should().Be("story");
        quest.MinLevel.Should().Be(1, "a new character starts at level 1 and must be able to accept it");
        quest.IsActive.Should().BeTrue();
        quest.Traits.MainStory.Should().BeTrue();
        quest.Traits.Repeatable.Should().NotBe(true);

        var objective = quest.Objectives.Items.Should().ContainSingle().Subject;
        objective.Type.Should().Be(
            "talk",
            "the tutorial ends before the player has a weapon, and `talk` is the step the shipped client advances "
            + "(`TalkToNpc`); a `visit` step is advanced only by `NavigateToLocation`, which the web client never calls");
        objective.Target.Should().Be(
            "wayfarer-elder",
            "the old wayfarer is the person placed in the square, so the step and the place agree");
        objective.Quantity.Should().Be(1);

        var camp = await db.ZoneLocations.AsNoTracking()
            .SingleAsync(location => location.Slug == "first-light-camp");
        var square = await db.ZoneLocations.AsNoTracking()
            .SingleAsync(location => location.Slug == "crestfall-square");

        square.ZoneId.Should().Be(camp.ZoneId, "the tutorial step must be walkable from where the character is staged");

        quest.Objectives.Items.Should().OnlyContain(
            step => step.Type != "kill",
            "the tutorial ends before the player has a weapon, so no combat step belongs in it");

        quest.Stats.XpReward.Should().BePositive();
        quest.Stats.GoldReward.Should().BePositive();
    }

    [Fact]
    public async Task Seeding_derives_a_hidden_camp_node_with_a_one_way_road_into_the_square()
    {
        // The staging point is a ZoneLocation like any other, and the map graph is derived from the location rows: the
        // camp is the zone's IsTutorialStart location, so the derivation makes its node the board's entry, and its
        // hidden-ness comes from Traits.IsHidden rather than from a seeder-side list. The board's entry may be hidden
        // because a new character is *placed* on it; doors into the zone land on the first visible location instead
        // (`MapGraphSeeder.PickLanding`). The road into the square is one way because the connection row is one way —
        // a road back would put the staging point permanently into Crestfall's walkable graph, which is the one thing
        // hiding the location is for.
        await using var db = CreateDbContext();

        await ZoneLocationsSeeder.SeedAsync(db);
        await ZoneLocationsConnectionSeeder.SeedAsync(db);
        await MapGraphSeeder.SeedAsync(db);

        var map = await db.Maps.AsNoTracking().SingleAsync(candidate => candidate.Id == "zone:crestfall");
        var nodes = await db.MapNodes.AsNoTracking()
            .Where(node => node.MapId == "zone:crestfall")
            .ToListAsync();

        var camp = nodes.Single(node => node.Id == "zone:crestfall:location:first-light-camp");

        camp.NodeType.Should().Be(MapNodeType.Location);
        camp.RefId.Should().Be("first-light-camp");
        camp.IsHidden.Should().BeTrue("the camp is drawn only while a character stands on it");
        camp.IsEntryPoint.Should().BeTrue("the board's entry is the location a new character wakes on, not an arrival node");
        map.EntryNodeId.Should().Be(camp.Id);

        var edges = await db.MapEdges.AsNoTracking()
            .Where(edge => edge.MapId == "zone:crestfall")
            .ToListAsync();

        edges.Should().ContainSingle(
            edge => edge.FromNodeId == camp.Id && edge.ToNodeId == "zone:crestfall:location:crestfall-square",
            "the character staged on the camp has to be able to walk into town");
        edges.Single(edge => edge.FromNodeId == camp.Id && edge.ToNodeId == "zone:crestfall:location:crestfall-square")
            .Should().BeEquivalentTo(new
            {
                EdgeType = MapEdgeType.Walk,
                IsTraversable = true,
                IsHidden = false,
            });

        edges.Should().NotContain(
            edge => edge.FromNodeId == "zone:crestfall:location:crestfall-square" && edge.ToNodeId == camp.Id,
            "a road back from the square would put the staging camp permanently into the town's walkable graph");
        nodes.Should().NotContain(
            node => node.Id.EndsWith(":entry", StringComparison.Ordinal),
            "the arrival node the camp used to hang beside is gone: the camp is the entry");
    }

    [Fact]
    public async Task Seeding_adds_the_camp_road_to_a_database_that_already_has_crestfall_connections()
    {
        // The server seeds on every start against a persistent content database, while the location and quest seeders
        // merge by slug. A whole-batch "any Crestfall row exists" guard therefore skipped the camp row on every
        // install that had ever been seeded: the location and the quest appeared, the road did not. This seeds one
        // older row first and proves the missing one still lands.
        await using var db = CreateDbContext();

        db.ZoneLocationConnections.Add(new ZoneLocationConnection
        {
            FromLocationSlug = "crestfall-square",
            ToLocationSlug = "aurelian-market",
            ConnectionType = "walk",
        });
        await db.SaveChangesAsync();

        await ZoneLocationsSeeder.SeedAsync(db);
        await ZoneLocationsConnectionSeeder.SeedAsync(db);

        var connections = await db.ZoneLocationConnections.AsNoTracking().ToListAsync();

        connections.Should().ContainSingle(
            connection => connection.FromLocationSlug == "first-light-camp"
                && connection.ToLocationSlug == "crestfall-square"
                && connection.ConnectionType == "walk",
            "a pre-seeded database has to gain the tutorial road without being thrown away");
        var locations = await db.ZoneLocations.AsNoTracking()
            .Where(location => location.IsActive)
            .Select(location => location.Slug)
            .ToListAsync();

        connections.Select(connection => connection.FromLocationSlug).Distinct(StringComparer.Ordinal)
            .Should().BeEquivalentTo(
                locations,
                "every seeded location declares at least one road out, so the map graph has an edge for every one of them");
    }

    [Fact]
    public async Task Seeding_the_tutorial_content_twice_adds_no_duplicate_rows()
    {
        await using var db = CreateDbContext();

        await ZoneLocationsSeeder.SeedAsync(db);
        await QuestsSeeder.SeedAsync(db);
        await ZoneLocationsConnectionSeeder.SeedAsync(db);

        var locations = await db.ZoneLocations.CountAsync();
        var quests = await db.Quests.CountAsync();
        var connections = await db.ZoneLocationConnections.CountAsync();

        await ZoneLocationsSeeder.SeedAsync(db);
        await QuestsSeeder.SeedAsync(db);
        await ZoneLocationsConnectionSeeder.SeedAsync(db);

        (await db.ZoneLocations.CountAsync()).Should().Be(locations);
        (await db.Quests.CountAsync()).Should().Be(quests);
        (await db.ZoneLocationConnections.CountAsync()).Should().Be(connections);
        (await db.ZoneLocationConnections.CountAsync(connection => connection.FromLocationSlug == "first-light-camp"))
            .Should().Be(1);
    }
}
