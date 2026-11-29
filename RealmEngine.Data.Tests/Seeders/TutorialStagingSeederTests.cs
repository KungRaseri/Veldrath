using Microsoft.EntityFrameworkCore;
using RealmEngine.Data.Persistence;
using RealmEngine.Data.Seeders;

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
            "a hidden location is visible to a character only while they stand on it, which is how the arrival point "
            + "disappears once the player has walked on");
        camp.Traits.SafeRespawn.Should().BeTrue("a level 0 character wakes up here");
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
        objective.Type.Should().Be("visit", "the tutorial ends before the player has a weapon, so it has no kill step");
        objective.Target.Should().Be("crestfall-square");
        objective.Quantity.Should().Be(1);

        var camp = await db.ZoneLocations.AsNoTracking()
            .SingleAsync(location => location.Slug == "first-light-camp");
        var square = await db.ZoneLocations.AsNoTracking()
            .SingleAsync(location => location.Slug == objective.Target);

        square.ZoneId.Should().Be(camp.ZoneId, "the tutorial step must be walkable from where the character is staged");

        quest.Stats.XpReward.Should().BePositive();
        quest.Stats.GoldReward.Should().BePositive();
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
