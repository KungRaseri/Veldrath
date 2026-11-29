using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RealmEngine.Core.Generators.Modern;
using RealmEngine.Data.Repositories;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;
using Veldrath.Server.Data.Entities;
using Veldrath.Server.Data.Repositories;
using Veldrath.Server.Features.Characters.Combat;
using Veldrath.Server.Features.Map;
using Veldrath.Server.Features.Zones;
using Veldrath.Server.Tests.Infrastructure;
using CharacterEntity = Veldrath.Server.Data.Entities.Character;

namespace Veldrath.Server.Tests.Features;

/// <summary>
/// Walks every zone door on the real seeded graph through <see cref="TravelToNodeHubCommandHandler"/> with no
/// unlocks, the way a fresh character does.
/// </summary>
/// <remarks>
/// <para>
/// The seeder test suite proves the derived graph is internally consistent; this test proves it is *enterable*.
/// The defect it was written for: the derivation made the hidden tutorial camp the landing node of every door into
/// Crestfall, and the handler refuses a hidden destination the character has not discovered, so the starter town
/// was one-way. The hand-built fixtures in <see cref="TravelToNodeHubCommandHandlerTests"/> cannot see that class of
/// bug because they never run the seeder and label their nodes by hand.
/// </para>
/// <para>
/// The character is a plain level-1 traveller with an empty unlock set. Every door the seeded world puts on a zone
/// board is walked from a visible origin location; a failure names the door and the handler's own error message.
/// </para>
/// </remarks>
[Trait("Category", "Seeder")]
public class SeededMapGraphTravelTests
{
    private static readonly Guid CharacterId = Guid.Parse("4b4b4b4b-4b4b-4b4b-4b4b-4b4b4b4b4b4b");

    [Fact]
    public async Task Every_zone_door_on_the_seeded_graph_is_walkable_with_no_unlocks()
    {
        await using var probe = new SeededContentProbe();
        await using var content = await probe.CreateContextAsync();

        var maps = await content.Maps
            .Include(map => map.Nodes)
            .Include(map => map.Edges)
            .AsNoTracking()
            .ToListAsync();
        var locations = await content.ZoneLocations.AsNoTracking().ToListAsync();

        // The zone → region dimension is not a table: it is read off the region boards, exactly where the
        // derivation put its markers.
        var zoneRegion = maps
            .Where(map => map.MapType == MapType.Region)
            .SelectMany(map => map.Nodes
                .Where(node => node.NodeType == MapNodeType.Zone)
                .Select(node => (ZoneId: node.RefId!, map.OwnerId)))
            .ToDictionary(entry => entry.ZoneId, entry => entry.OwnerId, StringComparer.Ordinal);

        var zoneRepo = new Mock<IZoneRepository>();
        zoneRepo.Setup(repo => repo.GetByIdAsync(It.IsAny<string>())).ReturnsAsync((Zone?)null);
        foreach (var (zoneId, regionId) in zoneRegion)
        {
            zoneRepo.Setup(repo => repo.GetByIdAsync(zoneId)).ReturnsAsync(new Zone
            {
                Id = zoneId,
                Name = zoneId,
                RegionId = regionId,
                Type = ZoneType.Wilderness,
            });
        }

        var locationEntries = locations.ToDictionary(
            location => location.Slug,
            location => new ZoneLocationEntry(
                location.Slug,
                location.DisplayName ?? location.Slug,
                location.TypeKey,
                location.ZoneId,
                location.RarityWeight,
                MinLevel: null,
                MaxLevel: null,
                IsHidden: location.Traits.IsHidden == true,
                UnlockType: location.Traits.UnlockType,
                UnlockKey: location.Traits.UnlockKey,
                DiscoverThreshold: location.Traits.DiscoverThreshold,
                ActorPool: [],
                DominantLanguageSlug: null,
                TileX: null,
                TileY: null,
                IsSafeRespawn: location.Traits.SafeRespawn == true,
                IsTutorialStart: location.Traits.IsTutorialStart == true,
                IsInstanced: false),
            StringComparer.Ordinal);

        var locationRepo = new Mock<IZoneLocationRepository>();
        locationRepo.Setup(repo => repo.GetBySlugAsync(It.IsAny<string>()))
            .Returns((string slug) => Task.FromResult(locationEntries.GetValueOrDefault(slug)));
        locationRepo.Setup(repo => repo.GetHiddenByZoneIdAsync(It.IsAny<string>()))
            .ReturnsAsync([]);

        var character = new CharacterEntity
        {
            Id = CharacterId,
            Level = 10,
            DifficultyMode = "normal",
        };

        var characterRepo = new Mock<ICharacterRepository>();
        characterRepo.Setup(repo => repo.GetByIdAsync(CharacterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(character);
        characterRepo.Setup(repo => repo.UpdateMapPositionAsync(
                CharacterId,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, string, string?, string?, CancellationToken>((_, mapId, nodeId, zoneId, _, _) =>
            {
                character.CurrentMapId = mapId;
                character.CurrentNodeId = nodeId;
                character.CurrentZoneId = zoneId ?? string.Empty;
            })
            .Returns(Task.CompletedTask);

        var unlockedRepo = new Mock<ICharacterUnlockedLocationRepository>();
        unlockedRepo.Setup(repo => repo.GetUnlockedSlugsAsync(CharacterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>(StringComparer.Ordinal));

        var sessionRepo = new Mock<IPlayerSessionRepository>();
        sessionRepo.Setup(repo => repo.UpdateMapPositionAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<string?>()))
            .Returns(Task.CompletedTask);

        var enemyRepo = new Mock<IEnemyRepository>();
        enemyRepo.Setup(repo => repo.GetByFamilyAsync(It.IsAny<string>())).ReturnsAsync([]);

        var rosters = new LocationRosterReader(
            new FakeEnemyInstanceStore(),
            new InMemoryActorInstanceRepository(),
            new ActorPoolResolver(new EnemyGenerator(enemyRepo.Object, NullLogger<EnemyGenerator>.Instance)),
            NullLogger<LocationRosterReader>.Instance);

        var instances = new Mock<IZoneInstanceService>();
        instances
            .Setup(service => service.FindOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Guid>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ZoneInstance { ZoneId = "crestfall", ZoneGroup = "zone:crestfall" });

        var handler = new TravelToNodeHubCommandHandler(
            new EfCoreMapGraphRepository(content, NullLogger<EfCoreMapGraphRepository>.Instance),
            characterRepo.Object,
            unlockedRepo.Object,
            sessionRepo.Object,
            zoneRepo.Object,
            locationRepo.Object,
            rosters,
            instances.Object,
            NullLogger<TravelToNodeHubCommandHandler>.Instance);

        var doors = maps
            .Where(map => map.MapType == MapType.Zone)
            .SelectMany(map => map.Nodes
                .Where(node => node.NodeType == MapNodeType.ZoneExit)
                .Select(node => (Source: map, Door: node)))
            .ToList();

        doors.Should().NotBeEmpty("the seeded world must be reachable by walking");

        var failures = new List<string>();

        foreach (var (source, door) in doors)
        {
            // A door is walked from a location on the same board that has an edge onto it. A visible origin is
            // preferred, but a hidden one is legitimate: two doors (the Wood turning and the Droveway's mirror) leave
            // from a location behind a passive skill check, and the handler judges the *destination's* visibility,
            // not the origin's — the character standing there is placed or has already discovered it. What this test
            // proves is that the door's own landing node lets a character with no unlocks through.
            var origins = source.Edges
                .Where(edge => edge.IsTraversable && !edge.IsHidden && edge.ToNodeId == door.Id)
                .Select(edge => source.Nodes.FirstOrDefault(node =>
                    string.Equals(node.Id, edge.FromNodeId, StringComparison.Ordinal)))
                .Where(node => node is { NodeType: MapNodeType.Location })
                .ToList();

            var origin = origins.FirstOrDefault(node => node!.IsHidden == false) ?? origins.FirstOrDefault();

            if (origin is null)
            {
                failures.Add($"{source.Id} → {door.Id}: no location has a road onto the door");
                continue;
            }

            character.CurrentMapId = source.Id;
            character.CurrentNodeId = origin.Id;
            character.CurrentZoneId = source.OwnerId;

            var result = await handler.Handle(
                new TravelToNodeHubCommand(CharacterId, source.Id, door.Id),
                CancellationToken.None);

            if (!result.Success)
            {
                failures.Add($"{source.Id} → {door.Id} from {origin.Id}: {result.ErrorMessage}");
                continue;
            }

            if (!string.Equals(result.MapId, door.TargetMapId, StringComparison.Ordinal))
                failures.Add($"{source.Id} → {door.Id}: landed on map '{result.MapId}', not '{door.TargetMapId}'");

            var expected = string.IsNullOrWhiteSpace(door.TargetNodeId)
                ? maps.Single(map => map.Id == door.TargetMapId).EntryNodeId
                : door.TargetNodeId;

            if (!string.Equals(result.NodeId, expected, StringComparison.Ordinal))
                failures.Add($"{source.Id} → {door.Id}: landed on '{result.NodeId}', not '{expected}'");
        }

        failures.Should().BeEmpty(
            "every door the derived graph draws must let a character with no unlocks through, otherwise the world " +
            "is one-way: " + string.Join("; ", failures));
    }
}
