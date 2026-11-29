using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RealmEngine.Core.Generators.Modern;
using RealmEngine.Data.Entities;
using RealmEngine.Data.Persistence;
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
/// Walks the real seeded graph through <see cref="TravelToNodeHubCommandHandler"/>: every zone door with no unlocks,
/// and the Crestfall → Varenmark → Crestfall round trip the edge-location rule was written for.
/// </summary>
/// <remarks>
/// <para>
/// The seeder test suite proves the derived graph is internally consistent; this test proves it is *enterable*. The
/// defect it was written for: the derivation made the hidden tutorial camp the landing node of every door into
/// Crestfall, and the handler refuses a hidden destination the character has not discovered, so the starter town
/// was one-way. The hand-built fixtures in <see cref="TravelToNodeHubCommandHandlerTests"/> cannot see that class of
/// bug because they never run the seeder and label their nodes by hand.
/// </para>
/// <para>
/// The character is a plain level-1 traveller with an empty unlock set. Every door the seeded world puts on a zone
/// board is walked from a visible origin location; a failure names the door and the handler's own error message.
/// The expected landing is derived independently, from the <c>ZoneLocationConnection</c> rows, not from the map graph
/// the handler reads — so the test fails if the derived graph and the world disagree.
/// </para>
/// </remarks>
[Trait("Category", "Seeder")]
public class SeededMapGraphTravelTests
{
    private static readonly Guid CharacterId = Guid.Parse("4b4b4b4b-4b4b-4b4b-4b4b-4b4b4b4b4b4b");

    private const string CrestfallMapId = "zone:crestfall";
    private const string VarenmarkMapId = "region:varenmark";
    private const string VarenmarkRegionNodeId = "region:varenmark";
    private const string CrestfallRegionDoorId = "zone:crestfall:exit:region:varenmark";
    private const string CrestfallMarkerId = "region:varenmark:zone:crestfall";
    private const string CrestfallSquareNodeId = "zone:crestfall:location:crestfall-square";

    [Fact]
    public async Task Every_zone_door_on_the_seeded_graph_is_walkable_with_no_unlocks()
    {
        await using var travel = await SeededTravel.CreateAsync();

        var doors = travel.Maps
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

            travel.PlaceAt(source.Id, origin.Id);

            var result = await travel.Travel(door.Id);

            if (!result.Success)
            {
                failures.Add($"{source.Id} → {door.Id} from {origin.Id}: {result.ErrorMessage}");
                continue;
            }

            if (!string.Equals(result.MapId, door.TargetMapId, StringComparison.Ordinal))
                failures.Add($"{source.Id} → {door.Id}: landed on map '{result.MapId}', not '{door.TargetMapId}'");

            var expected = travel.ExpectedLandingIntoZone(source.OwnerId, door);
            var expectedKind = expected == travel.DeclaredArrival(door) ? "declared arrival" : "road into the zone";

            if (!string.Equals(result.NodeId, expected, StringComparison.Ordinal))
            {
                failures.Add(
                    $"{source.Id} → {door.Id}: landed on '{result.NodeId}', not '{expected}' ({expectedKind} toward " +
                    $"{source.OwnerId}); the landing was '{result.EdgeLocationSlug ?? "no edge location"}'");
            }
        }

        failures.Should().BeEmpty(
            "every door the derived graph draws must let a character with no unlocks through, otherwise the world " +
            "is one-way: " + string.Join("; ", failures));
    }

    /// <summary>
    /// The worked example from the card: the Crestfall Square → Road to Varenmark → Varenmark Region → Travel to
    /// Crestfall → back into town. The return leg must land on the square, because that is the location Crestfall's
    /// own road toward Varenmark leaves from — not on the camp a character is *placed* at.
    /// </summary>
    /// <remarks>
    /// The region board's zone markers are chained, and an adjacent marker is a whole map change rather than a walk,
    /// so crossing the chain hop by hop is the multi-hop travel card. This test enters the region exactly as a player
    /// does, then takes the return hop from the marker standing next to Crestfall's, which is the state that travel
    /// produces. The legs and their landing nodes are asserted, and the whole sequence is printed as the evidence the
    /// card asks for.
    /// </remarks>
    [Fact]
    public async Task The_crestfall_varenmark_crestfall_round_trip_lands_on_the_road_back_into_the_town()
    {
        await using var travel = await SeededTravel.CreateAsync();

        travel.PlaceAt(CrestfallMapId, CrestfallSquareNodeId);

        var legs = new List<string>();

        // Leg 1 — the square's own road out of the zone. A region board is one node, so that node is the landing.
        var outward = await travel.Travel(CrestfallRegionDoorId);

        outward.Success.Should().BeTrue(outward.ErrorMessage);
        outward.MapId.Should().Be(VarenmarkMapId);
        outward.NodeId.Should().Be(VarenmarkRegionNodeId, "entering a region lands on the region node");
        outward.EdgeLocationSlug.Should().BeNull("a region board has no road to resolve");
        outward.ArrivalNodeId.Should().Be(VarenmarkRegionNodeId);
        outward.ZoneId.Should().BeNull();
        outward.RegionId.Should().Be("varenmark");

        legs.Add($"{CrestfallSquareNodeId} → {CrestfallRegionDoorId} → {outward.NodeId} (no edge location)");

        // Leg 2 — the board's marker next to Crestfall's. Reaching it is the travel the client offers with Crestfall
        // selected; the marker is a map change, so it is entered from the marker beside it.
        var neighbour = travel.Maps.Single(map => map.Id == VarenmarkMapId).Edges
            .Where(edge => edge.IsTraversable && edge.ToNodeId == CrestfallMarkerId)
            .Select(edge => edge.FromNodeId)
            .OrderBy(nodeId => nodeId, StringComparer.Ordinal)
            .First();

        travel.PlaceAt(VarenmarkMapId, neighbour);

        // Leg 3 — into Crestfall. The town's road toward Varenmark leaves from the square, so the square is the road.
        var homeward = await travel.Travel(CrestfallMarkerId);

        homeward.Success.Should().BeTrue(homeward.ErrorMessage);
        homeward.MapId.Should().Be(CrestfallMapId);
        homeward.NodeId.Should().Be(CrestfallSquareNodeId, "the character walks in on the road toward Varenmark");
        homeward.LocationSlug.Should().Be("crestfall-square");
        homeward.EdgeLocationSlug.Should().Be("crestfall-square");
        homeward.ArrivalNodeId.Should().Be("zone:crestfall:location:first-light-camp", "the marker still declares the camp");
        homeward.NodeType.Should().Be("Location");
        homeward.ZoneId.Should().Be("crestfall");
        homeward.RegionId.Should().Be("varenmark");

        legs.Add($"{neighbour} → {CrestfallMarkerId} → {homeward.NodeId} (edge location {homeward.EdgeLocationSlug})");

        travel.Character.CurrentZoneLocationSlug.Should().Be(
            "crestfall-square",
            "the placement writes must name the location that was landed on");
        travel.Character.CurrentZoneId.Should().Be("crestfall");
        travel.Character.CurrentMapId.Should().Be(CrestfallMapId);
        travel.Character.CurrentNodeId.Should().Be(CrestfallSquareNodeId);

        legs.Should().HaveCount(2);
    }

    /// <summary>
    /// One seeded content database, one handler, and the character row the placements write through.
    /// </summary>
    private sealed class SeededTravel : IAsyncDisposable
    {
        private readonly SeededContentProbe _probe;
        private readonly ContentDbContext _content;

        private SeededTravel(SeededContentProbe probe, ContentDbContext content, TravelMockery mocks)
        {
            _probe = probe;
            _content = content;
            Handler = mocks.Handler;
            Character = mocks.Character;
            Maps = mocks.Maps;
            _connections = mocks.Connections;
        }

        private readonly IReadOnlyList<ZoneLocationConnection> _connections;

        public TravelToNodeHubCommandHandler Handler { get; }

        public CharacterEntity Character { get; }

        public IReadOnlyList<Map> Maps { get; }

        /// <summary>Seeds the catalog and wires the handler over it, the way the server does.</summary>
        /// <returns>A disposable travel harness.</returns>
        public static async Task<SeededTravel> CreateAsync()
        {
            var probe = new SeededContentProbe();
            var content = await probe.CreateContextAsync();
            var mocks = await TravelMockery.BuildAsync(content);
            return new SeededTravel(probe, content, mocks);
        }

        /// <summary>Puts the character on a node, as a previous arrival or a client walk would.</summary>
        /// <param name="mapId">Map to stand on.</param>
        /// <param name="nodeId">Node to stand on.</param>
        public void PlaceAt(string mapId, string nodeId)
        {
            var map = Maps.Single(entry => entry.Id == mapId);
            Character.CurrentMapId = mapId;
            Character.CurrentNodeId = nodeId;
            Character.CurrentZoneId = map.MapType == MapType.Zone ? map.OwnerId : string.Empty;
            Character.CurrentZoneLocationSlug = string.Empty;
        }

        /// <summary>Sends one travel through the real handler.</summary>
        /// <param name="nodeId">Node to travel to on the character's current map.</param>
        /// <returns>The handler's result.</returns>
        public Task<TravelToNodeHubResult> Travel(string nodeId) =>
            Handler.Handle(
                new TravelToNodeHubCommand(Character.Id, Character.CurrentMapId!, nodeId),
                CancellationToken.None);

        /// <summary>The node the destination map declares for a door when no road applies.</summary>
        /// <param name="door">Exit node being entered.</param>
        /// <returns>The door's own target, or the destination map's entry node.</returns>
        public string DeclaredArrival(MapNode door)
        {
            var destination = Maps.Single(map => map.Id == door.TargetMapId);
            return string.IsNullOrWhiteSpace(door.TargetNodeId) ? destination.EntryNodeId! : door.TargetNodeId;
        }

        /// <summary>
        /// The landing the edge-location rule requires, derived from the <c>ZoneLocationConnection</c> rows rather than
        /// from the map graph: the destination's location whose own row leaves toward the zone the door leaves.
        /// </summary>
        /// <param name="originZoneId">Zone the door stands in.</param>
        /// <param name="door">Door being entered.</param>
        /// <returns>The landing node id.</returns>
        public string ExpectedLandingIntoZone(string originZoneId, MapNode door)
        {
            var destination = Maps.Single(map => map.Id == door.TargetMapId);

            var roads = _connections
                .Where(row =>
                    string.Equals(row.ToZoneId, originZoneId, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(row.FromLocationSlug))
                .Select(row => $"zone:{destination.OwnerId}:location:{row.FromLocationSlug}")
                .ToList();

            foreach (var nodeId in roads)
            {
                var node = destination.Nodes.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, nodeId, StringComparison.Ordinal));

                // A hidden road is not a landing for a character without its unlock, so the declared arrival stands.
                if (node is not null && !node.IsHidden)
                    return node.Id;
            }

            return DeclaredArrival(door);
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            await _content.DisposeAsync();
            await _probe.DisposeAsync();
        }
    }

    /// <summary>The handler and the fakes it reads the world through, built once per test.</summary>
    private sealed record TravelMockery(
        TravelToNodeHubCommandHandler Handler,
        CharacterEntity Character,
        IReadOnlyList<Map> Maps,
        IReadOnlyList<ZoneLocationConnection> Connections)
    {
        /// <summary>Builds the handler over the seeded content.</summary>
        /// <param name="content">Seeded content database.</param>
        /// <returns>The wired handler, character and graph facts.</returns>
        public static async Task<TravelMockery> BuildAsync(ContentDbContext content)
        {
            var maps = await content.Maps
                .Include(map => map.Nodes)
                .Include(map => map.Edges)
                .AsNoTracking()
                .ToListAsync();
            var locations = await content.ZoneLocations.AsNoTracking().ToListAsync();
            var connections = await content.ZoneLocationConnections.AsNoTracking().ToListAsync();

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
                .Callback<Guid, string, string, string?, string?, CancellationToken>((_, mapId, nodeId, zoneId, slug, _) =>
                {
                    character.CurrentMapId = mapId;
                    character.CurrentNodeId = nodeId;
                    character.CurrentZoneId = zoneId ?? string.Empty;
                    character.CurrentZoneLocationSlug = slug ?? string.Empty;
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

            return new TravelMockery(handler, character, maps, connections);
        }
    }
}
