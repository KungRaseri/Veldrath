using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using RealmEngine.Data.Persistence;
using RealmEngine.Data.Repositories;
using RealmEngine.Data.Seeders;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;
using Veldrath.Server.Data;
using Veldrath.Server.Data.Entities;
using Veldrath.Server.Data.Repositories;
using Veldrath.Server.Features.Quest;
using Veldrath.Server.Settings;
using Veldrath.Server.Tests.Infrastructure;
using Character = Veldrath.Server.Data.Entities.Character;
using ZoneLocationEntry = RealmEngine.Shared.Models.ZoneLocationEntry;

namespace Veldrath.Server.Tests.Features;

/// <summary>
/// Tests for the A3 tutorial handoff: placement on the authored tutorial start location, the map node that makes the
/// camp visible, the auto-accepted quest, and the loud degradations when the content is missing.
/// </summary>
public class PrepareTutorialHubCommandTests : IDisposable
{
    private const string Slug = "first-steps";

    private readonly TestDbContextFactory _dbFactory = new();

    public void Dispose() => _dbFactory.Dispose();

    private static async Task<Character> SeedCharacterAsync(
        ApplicationDbContext db,
        string? attributes = null,
        string? questBlob = null,
        string? currentMapId = null,
        string? currentNodeId = null)
    {
        var account = new PlayerAccount { UserName = $"u_{Guid.NewGuid():N}" };
        account.NormalizedUserName = account.UserName.ToUpperInvariant();
        db.Users.Add(account);

        var character = new Character
        {
            AccountId = account.Id,
            Name = $"Char_{Guid.NewGuid():N}",
            ClassName = "Warrior",
            SlotIndex = 1,
            Attributes = attributes ?? "{}",
            QuestBlob = questBlob ?? string.Empty,
            CurrentMapId = currentMapId,
            CurrentNodeId = currentNodeId,
        };
        db.Characters.Add(character);
        await db.SaveChangesAsync();
        return character;
    }

    private static ZoneLocationEntry TutorialStart() =>
        new("tutorial-glade", "The Glade", "locations", "zone-tutorial", 10, null, null, IsTutorialStart: true);

    private static PrepareTutorialHubCommandHandler MakeHandler(
        ApplicationDbContext db,
        IZoneLocationRepository zoneLocations,
        ISender? mediator = null,
        IMapGraphRepository? maps = null,
        ILogger<PrepareTutorialHubCommandHandler>? logger = null) =>
        new(
            new CharacterRepository(db),
            zoneLocations,
            maps ?? NoMapGraph(),
            mediator ?? AcceptedQuestSender(),
            Options.Create(new TutorialOptions { TutorialQuestSlug = Slug }),
            logger ?? NullLogger<PrepareTutorialHubCommandHandler>.Instance);

    private static ISender AcceptedQuestSender()
    {
        var mediator = new Mock<ISender>();
        mediator
            .Setup(sender => sender.Send(It.IsAny<AcceptQuestHubCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AcceptQuestHubResult { Success = true });
        return mediator.Object;
    }

    private static IMapGraphRepository NoMapGraph()
    {
        var maps = new Mock<IMapGraphRepository>();
        maps
            .Setup(repo => repo.GetMapForZoneAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MapGraph?)null);
        return maps.Object;
    }

    private static IZoneLocationRepository LocationsWith(params ZoneLocationEntry[] locations)
    {
        var zones = new Mock<IZoneLocationRepository>();
        zones.Setup(repo => repo.GetAllAsync()).ReturnsAsync([.. locations]);
        return zones.Object;
    }

    [Fact]
    public async Task Handle_Places_A_New_Character_On_The_Tutorial_Start_And_Accepts_The_Quest()
    {
        await using var db = _dbFactory.CreateContext();
        var character = await SeedCharacterAsync(db);
        var mediator = new Mock<ISender>();
        mediator
            .Setup(sender => sender.Send(It.IsAny<AcceptQuestHubCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AcceptQuestHubResult { Success = true });

        var result = await MakeHandler(db, LocationsWith(TutorialStart()), mediator.Object)
            .Handle(new PrepareTutorialHubCommand(character.Id), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Placed.Should().BeTrue();
        result.ZoneId.Should().Be("zone-tutorial");
        result.LocationSlug.Should().Be("tutorial-glade");
        result.Warning.Should().BeNull();

        mediator.Verify(
            sender => sender.Send(
                It.Is<AcceptQuestHubCommand>(command => command.CharacterId == character.Id && command.Slug == Slug),
                It.IsAny<CancellationToken>()),
            Times.Once);

        var stored = await _dbFactory.CreateContext().Characters.AsNoTracking().SingleAsync(c => c.Id == character.Id);
        stored.CurrentZoneId.Should().Be("zone-tutorial", "the placement must be persisted, not just reported");
        stored.CurrentZoneLocationSlug.Should().Be("tutorial-glade");
        stored.Attributes.Should().Contain(PrepareTutorialHubCommandHandler.StartedAttributeKey);
    }

    [Fact]
    public async Task Handle_Places_A_New_Character_On_The_Camps_Map_Node()
    {
        await using var db = _dbFactory.CreateContext();
        var character = await SeedCharacterAsync(db);

        // The real authored catalog, so the map and node asserted below are the camp's rather than a fixture's echo.
        using var catalog = await SeedRealCatalogAsync();
        await using var content = catalog.CreateContext();

        var result = await MakeHandler(
                db,
                new EfCoreZoneLocationRepository(content, NullLogger<EfCoreZoneLocationRepository>.Instance),
                maps: new EfCoreMapGraphRepository(content, NullLogger<EfCoreMapGraphRepository>.Instance))
            .Handle(new PrepareTutorialHubCommand(character.Id), CancellationToken.None);

        result.Placed.Should().BeTrue();
        result.ZoneId.Should().Be("crestfall", "the camp is the only location flagged IsTutorialStart");
        result.LocationSlug.Should().Be("first-light-camp");

        var stored = await _dbFactory.CreateContext().Characters.AsNoTracking().SingleAsync(c => c.Id == character.Id);
        stored.CurrentMapId.Should().Be("zone:crestfall", "the map is the one the graph says owns the staging zone");
        stored.CurrentNodeId.Should().Be("zone:crestfall:location:first-light-camp");
        stored.CurrentNodeId.Should().Contain(
            "first-light-camp",
            "the hidden camp node is what the client draws once it is the character's current node");
    }

    [Fact]
    public async Task Handle_Leaves_A_Finished_Tutorials_Map_Position_Alone()
    {
        await using var db = _dbFactory.CreateContext();
        var journal = QuestJournal.Parse(null);
        journal.Add(new CharacterQuestEntry(
            Slug, "First steps", "Welcome.", CharacterQuestEntry.StatusCompleted, 0, 0,
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow));
        var character = await SeedCharacterAsync(
            db,
            questBlob: QuestJournal.Serialize(journal),
            currentMapId: "zone:crestfall",
            currentNodeId: "zone:crestfall:location:crestfall-square");

        var maps = new Mock<IMapGraphRepository>();
        var result = await MakeHandler(db, LocationsWith(TutorialStart()), maps: maps.Object)
            .Handle(new PrepareTutorialHubCommand(character.Id), CancellationToken.None);

        result.Skipped.Should().BeTrue("the tutorial is finished");
        result.Placed.Should().BeFalse();
        maps.Verify(
            repo => repo.GetMapForZoneAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a finished tutorial must not be re-placed on the camp");

        var stored = await _dbFactory.CreateContext().Characters.AsNoTracking().SingleAsync(c => c.Id == character.Id);
        stored.CurrentMapId.Should().Be("zone:crestfall", "where they are is not the tutorial's to rewrite");
        stored.CurrentNodeId.Should().Be("zone:crestfall:location:crestfall-square");
    }

    [Fact]
    public async Task Handle_Leaves_The_Map_Position_Unset_When_The_Graph_Has_No_Map_For_The_Zone()
    {
        await using var db = _dbFactory.CreateContext();
        var character = await SeedCharacterAsync(db);
        var logger = new CapturingLogger();
        var maps = new Mock<IMapGraphRepository>();
        maps
            .Setup(repo => repo.GetMapForZoneAsync("zone-tutorial", It.IsAny<CancellationToken>()))
            .ReturnsAsync((MapGraph?)null);

        var result = await MakeHandler(db, LocationsWith(TutorialStart()), maps: maps.Object, logger: logger)
            .Handle(new PrepareTutorialHubCommand(character.Id), CancellationToken.None);

        result.Success.Should().BeTrue("onboarding degrades, it does not fail the login");
        result.Placed.Should().BeTrue("the zone and location placement still happened");
        result.ZoneId.Should().Be("zone-tutorial");
        result.LocationSlug.Should().Be("tutorial-glade");
        result.Warning.Should().BeNull("the player-facing warnings stay reserved for the holes they name");

        var stored = await _dbFactory.CreateContext().Characters.AsNoTracking().SingleAsync(c => c.Id == character.Id);
        stored.CurrentZoneId.Should().Be("zone-tutorial");
        stored.CurrentZoneLocationSlug.Should().Be("tutorial-glade");
        stored.CurrentMapId.Should().BeNull("no fallback map id is invented");
        stored.CurrentNodeId.Should().BeNull("no fallback node id is invented");

        logger.Entries.Should().Contain(
            entry => entry.Level == LogLevel.Warning && entry.Message.Contains("no map node", StringComparison.Ordinal),
            "content debt is reported to the log rather than thrown");
    }

    [Fact]
    public async Task Handle_Skips_A_Character_Who_Finished_The_Tutorial()
    {
        await using var db = _dbFactory.CreateContext();
        var journal = QuestJournal.Parse(null);
        journal.Add(new CharacterQuestEntry(
            Slug, "First steps", "Welcome.", CharacterQuestEntry.StatusCompleted, 0, 0,
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            DateTimeOffset.UtcNow));
        var character = await SeedCharacterAsync(db, questBlob: QuestJournal.Serialize(journal));

        var result = await MakeHandler(db, LocationsWith(TutorialStart()))
            .Handle(new PrepareTutorialHubCommand(character.Id), CancellationToken.None);

        result.Skipped.Should().BeTrue("the tutorial is finished");
        result.Placed.Should().BeFalse();
    }

    [Fact]
    public async Task Handle_Skips_A_Character_Who_Already_Started()
    {
        await using var db = _dbFactory.CreateContext();
        var character = await SeedCharacterAsync(
            db, attributes: $$"""{"{{PrepareTutorialHubCommandHandler.StartedAttributeKey}}":1}""");

        var result = await MakeHandler(db, LocationsWith(TutorialStart()))
            .Handle(new PrepareTutorialHubCommand(character.Id), CancellationToken.None);

        result.Skipped.Should().BeTrue("a started tutorial must not be re-run on every login");
        result.Placed.Should().BeFalse();
    }

    [Fact]
    public async Task Handle_Warns_And_Does_Not_Move_When_No_Tutorial_Start_Is_Authored()
    {
        await using var db = _dbFactory.CreateContext();
        var character = await SeedCharacterAsync(db);

        var result = await MakeHandler(db, LocationsWith())
            .Handle(new PrepareTutorialHubCommand(character.Id), CancellationToken.None);

        result.Success.Should().BeTrue("onboarding degrades, it does not block the login");
        result.Placed.Should().BeFalse();
        result.Warning.Should().Contain("tutorial has not been set up");

        var stored = await _dbFactory.CreateContext().Characters.AsNoTracking().SingleAsync(c => c.Id == character.Id);
        stored.CurrentZoneId.Should().Be(character.CurrentZoneId, "the character keeps the normal starting point");
    }

    [Fact]
    public async Task Handle_Warns_And_Does_Not_Move_When_The_Tutorial_Quest_Is_Missing()
    {
        await using var db = _dbFactory.CreateContext();
        var character = await SeedCharacterAsync(db);
        var mediator = new Mock<ISender>();
        mediator
            .Setup(sender => sender.Send(It.IsAny<AcceptQuestHubCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AcceptQuestHubResult { Success = false, ErrorMessage = "Quest 'first-steps' does not exist." });

        var result = await MakeHandler(db, LocationsWith(TutorialStart()), mediator.Object)
            .Handle(new PrepareTutorialHubCommand(character.Id), CancellationToken.None);

        result.Placed.Should().BeFalse("there is no point moving the player for a quest that does not exist");
        result.Warning.Should().Contain("unavailable");

        var stored = await _dbFactory.CreateContext().Characters.AsNoTracking().SingleAsync(c => c.Id == character.Id);
        stored.CurrentZoneId.Should().Be(character.CurrentZoneId, "the character keeps the normal starting point");
    }

    /// <summary>
    /// Seeds the authored map graph and zone locations into a throwaway content catalog, so a test can resolve the
    /// camp's map and node through the real repositories instead of a stub that agrees with itself.
    /// </summary>
    /// <returns>The catalog, which the caller disposes and reads contexts from.</returns>
    private static async Task<SqliteContentCatalog> SeedRealCatalogAsync()
    {
        var catalog = new SqliteContentCatalog();
        await using var content = catalog.CreateContext();
        await ZoneLocationsSeeder.SeedAsync(content);
        await ZoneLocationsConnectionSeeder.SeedAsync(content);
        await MapGraphSeeder.SeedAsync(content);
        return catalog;
    }

    /// <summary>An in-memory SQLite content catalog for the authored seeders.</summary>
    private sealed class SqliteContentCatalog : IDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");

        /// <summary>Opens the connection the catalog's contexts share.</summary>
        public SqliteContentCatalog() => _connection.Open();

        /// <summary>Creates a context with the content schema in place.</summary>
        /// <returns>The context, owned by the caller.</returns>
        public ContentDbContext CreateContext()
        {
            var context = new ContentDbContext(
                new DbContextOptionsBuilder<ContentDbContext>().UseSqlite(_connection).Options);
            context.Database.EnsureCreated();
            return context;
        }

        /// <inheritdoc />
        public void Dispose() => _connection.Dispose();
    }

    /// <summary>Keeps what the handler logged, so a degradation can be asserted rather than assumed.</summary>
    private sealed class CapturingLogger : ILogger<PrepareTutorialHubCommandHandler>
    {
        /// <summary>Gets the captured entries in the order they were logged.</summary>
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
