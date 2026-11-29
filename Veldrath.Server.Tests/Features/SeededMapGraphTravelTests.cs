using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RealmEngine.Core.Generators.Modern;
using RealmEngine.Data.Entities;
using RealmEngine.Data.Persistence;
using RealmEngine.Data.Repositories;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;
using Veldrath.Contracts.Map;
using Veldrath.Server.Data.Entities;
using Veldrath.Server.Data.Repositories;
using Veldrath.Server.Features.Characters.Combat;
using Veldrath.Server.Features.Map;
using Veldrath.Server.Features.Zones;
using Veldrath.Server.Tests.Infrastructure;
using Xunit.Abstractions;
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

    private readonly ITestOutputHelper _output;

    /// <summary>Initializes a new instance of <see cref="SeededMapGraphTravelTests"/>.</summary>
    /// <param name="output">Test output, where each journey's route is printed as the evidence it walked one.</param>
    public SeededMapGraphTravelTests(ITestOutputHelper output) => _output = output;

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
    /// The round trip the edge-location rule was written for, walked in one request: the square's road out of the
    /// zone, the region board, and back into the town on the road toward the region. Before multi-hop travel the
    /// return leg needed a placement on the marker beside Crestfall's; the route now crosses the chain itself.
    /// </summary>
    [Fact]
    public async Task The_crestfall_varenmark_crestfall_round_trip_walks_the_region_board_in_one_request()
    {
        await using var travel = await SeededTravel.CreateAsync();

        travel.PlaceAt(CrestfallMapId, CrestfallSquareNodeId);

        var result = await travel.TravelTo(VarenmarkMapId, CrestfallMarkerId);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.MapId.Should().Be(CrestfallMapId, "the marker's crossing is the last hop");
        result.NodeId.Should().Be(CrestfallSquareNodeId, "the character walks in on the road toward Varenmark");
        result.LocationSlug.Should().Be("crestfall-square");
        result.EdgeLocationSlug.Should().Be("crestfall-square");
        result.ArrivalNodeId.Should().Be("zone:crestfall:location:first-light-camp", "the marker still declares the camp");
        result.NodeType.Should().Be("Location");
        result.ZoneId.Should().Be("crestfall");
        result.RegionId.Should().Be("varenmark");
        result.MapChanged.Should().BeTrue("the journey left the zone board and came back");

        result.Path[0].Should().Be(CrestfallSquareNodeId);
        result.Path.Should().Contain(CrestfallRegionDoorId);
        result.Path.Should().Contain(VarenmarkRegionNodeId);
        result.Path.Should().Contain(CrestfallMarkerId);
        result.Path[^1].Should().Be(CrestfallSquareNodeId);

        _output.WriteLine($"Round trip route ({result.Path.Count} nodes, {result.Path.Count - 1} hops): {string.Join(" → ", result.Path)}");

        travel.Character.CurrentZoneLocationSlug.Should().Be(
            "crestfall-square",
            "the placement writes must name the location that was landed on");
        travel.Character.CurrentZoneId.Should().Be("crestfall");
        travel.Character.CurrentMapId.Should().Be(CrestfallMapId);
        travel.Character.CurrentNodeId.Should().Be(CrestfallSquareNodeId);
    }

    /// <summary>
    /// One request, two boards: the square's road into the region, the region board's marker chain, and the crossing
    /// the far marker declares. Before multi-hop travel this was a request per marker with a placement between them.
    /// </summary>
    [Fact]
    public async Task One_request_walks_from_the_square_through_the_region_board_into_a_zone_two_markers_away()
    {
        await using var travel = await SeededTravel.CreateAsync();

        var region = travel.Maps.Single(map => map.Id == VarenmarkMapId);
        var markers = region.Nodes
            .Where(node => node.NodeType == MapNodeType.Zone)
            .OrderBy(node => node.SortOrder)
            .ToList();

        markers.Should().HaveCountGreaterThan(2, "the region board has to chain more than two zones for this to be multi-hop");
        var far = markers[^1];

        travel.PlaceAt(CrestfallMapId, CrestfallSquareNodeId);

        var result = await travel.TravelTo(VarenmarkMapId, far.Id);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.MapId.Should().Be(far.TargetMapId, "the marker's own crossing is the last hop");
        result.MapChanged.Should().BeTrue();
        result.Path[0].Should().Be(CrestfallSquareNodeId);
        result.Path.Should().Contain(CrestfallRegionDoorId);
        result.Path.Should().Contain(VarenmarkRegionNodeId);
        result.Path.Should().Contain(far.Id);
        result.Path[^1].Should().Be(result.NodeId);
        result.Path.Should().HaveCountGreaterThan(3, "the marker is not adjacent to the region node");
        result.Path.Should().OnlyHaveUniqueItems("a route never revisits a node");

        _output.WriteLine(
            $"Region chain route ({result.Path.Count} nodes, {result.Path.Count - 1} hops) to {far.Id}: " +
            string.Join(" → ", result.Path));

        travel.Character.CurrentMapId.Should().Be(result.MapId);
        travel.Character.CurrentNodeId.Should().Be(result.NodeId);
    }

    /// <summary>
    /// The map the client draws agrees with the walk, over the whole seeded world: every node it refuses is refused
    /// by <see cref="TravelToNodeHubCommandHandler"/> in exactly the same words, and a destination two or more edges
    /// away is offered and then walked in one request.
    /// </summary>
    /// <remarks>
    /// The two halves matter for different reasons. The refusal cross-check is what makes the disabled travel button
    /// trustworthy: the client shows the map's sentence, so the map's sentence has to be the one travel would answer
    /// with. The multi-hop half is the card itself — before this, a node two walks away read as unreachable and the
    /// walk that the server already planned could never be asked for from the client. Both directions are asserted:
    /// a node the map refuses is refused by the walk, and every node the map offers is walked in one request, so the
    /// panel can neither hide a legal destination nor show a button the server rejects.
    /// </remarks>
    [Fact]
    public async Task The_map_agrees_with_the_walk_on_the_seeded_graph()
    {
        await using var travel = await SeededTravel.CreateAsync();

        var boards = travel.Maps
            .Where(map => map.MapType == MapType.Zone)
            .OrderBy(map => map.Id, StringComparer.Ordinal)
            .ToList();

        boards.Should().NotBeEmpty("the seeded world has to carry zone boards");

        var multiHopWalks = new List<string>();
        var refusalsChecked = new List<string>();
        var offeredWalks = new List<string>();

        foreach (var board in boards)
        {
            var origin = board.EntryNodeId is { Length: > 0 } entry &&
                         board.Nodes.Any(node => string.Equals(node.Id, entry, StringComparison.Ordinal))
                ? entry
                : board.Nodes
                    .Where(node => !node.IsHidden)
                    .OrderBy(node => node.SortOrder)
                    .Select(node => node.Id)
                    .FirstOrDefault();

            if (origin is null)
                continue;

            travel.PlaceAt(board.Id, origin);

            var graph = await travel.Graph();

            graph.Success.Should().BeTrue($"{board.Id}: {graph.ErrorMessage}");
            graph.CurrentNodeId.Should().Be(origin);

            // An independent hop count over the edges the map itself carries: a node listed as reachable may be
            // several walks away, which is exactly what the client previously refused.
            var distance = HopsFrom(graph.Map!.Edges, origin);

            var multiHop = graph.ReachableNodeIds
                .Where(nodeId => distance.GetValueOrDefault(nodeId, int.MaxValue) > 1)
                // A door lands the walk on another board and appends that arrival to the path, so its route is not a
                // pure in-board walk; the chain nodes are the case this test is about.
                .Where(nodeId => string.IsNullOrWhiteSpace(
                    graph.Map!.Nodes.FirstOrDefault(node => node.Id == nodeId)?.TargetMapId))
                .OrderBy(nodeId => distance[nodeId])
                .ThenBy(nodeId => nodeId, StringComparer.Ordinal)
                .FirstOrDefault();

            if (multiHop is not null)
            {
                var walked = await travel.Travel(multiHop);

                walked.Success.Should().BeTrue($"{board.Id}: {walked.ErrorMessage}");
                walked.Path[0].Should().Be(origin);
                walked.Path[^1].Should().Be(multiHop);
                walked.Path.Should().OnlyHaveUniqueItems("a route never revisits a node");

                multiHopWalks.Add($"{board.Id}: {string.Join(" → ", walked.Path)}");
                travel.PlaceAt(board.Id, origin);
            }

            foreach (var (nodeId, reason) in graph.UnreachableReasons)
            {
                var refused = await travel.Travel(nodeId);

                refused.Success.Should().BeFalse(
                    "{0}: the map refused '{1}', so the walk must too",
                    board.Id,
                    nodeId);
                refused.ErrorMessage.Should().Be(reason, "the map shows the walk's own sentence");

                refusalsChecked.Add($"{board.Id}: {reason}");
                travel.PlaceAt(board.Id, origin);
            }

            // The other direction, which would be the worse failure of the two: every node the map offers has to be
            // walked in one request, or the panel shows a button that the server then rejects.
            foreach (var nodeId in graph.ReachableNodeIds.OrderBy(id => id, StringComparer.Ordinal))
            {
                var offered = await travel.Travel(nodeId);

                offered.Success.Should().BeTrue(
                    "{0}: the map offered '{1}', so the walk has to accept it — {2}",
                    board.Id,
                    nodeId,
                    offered.ErrorMessage);
                offered.Path.Should().OnlyHaveUniqueItems("a route never revisits a node");

                travel.PlaceAt(board.Id, origin);
                offeredWalks.Add($"{board.Id}: {nodeId}");
            }
        }

        foreach (var walk in multiHopWalks.Take(6))
            _output.WriteLine($"Map-offered multi-hop, walked in one request: {walk}");

        foreach (var refusal in refusalsChecked.Take(6))
            _output.WriteLine($"Map refusal, matched by the walk: {refusal}");

        _output.WriteLine(
            $"{boards.Count} zone boards: {multiHopWalks.Count} multi-hop walks, " +
            $"{refusalsChecked.Count} refusals cross-checked, {offeredWalks.Count} map-offered nodes walked");

        multiHopWalks.Should().NotBeEmpty(
            "the seeded world has to hold a destination two or more walks away that the map offers");
        refusalsChecked.Should().NotBeEmpty(
            "the seeded world has to hold a node the map refuses, or the cross-check proves nothing");
        offeredWalks.Should().NotBeEmpty(
            "the seeded world has to hold nodes the map offers, or the walkable direction proves nothing");
    }

    /// <summary>Shortest edge distance from <paramref name="origin"/> over the visible graph the map returned.</summary>
    /// <param name="edges">Edges of the returned board.</param>
    /// <param name="origin">Node the walk starts on.</param>
    /// <returns>Node id to hop count.</returns>
    private static Dictionary<string, int> HopsFrom(IReadOnlyList<MapEdgeDto> edges, string origin)
    {
        var distance = new Dictionary<string, int>(StringComparer.Ordinal) { [origin] = 0 };
        var queue = new Queue<string>();
        queue.Enqueue(origin);

        while (queue.Count > 0)
        {
            var here = queue.Dequeue();

            foreach (var edge in edges.Where(candidate =>
                         candidate.IsTraversable &&
                         !candidate.IsHidden &&
                         string.Equals(candidate.FromNodeId, here, StringComparison.Ordinal)))
            {
                if (distance.ContainsKey(edge.ToNodeId))
                    continue;

                distance[edge.ToNodeId] = distance[here] + 1;
                queue.Enqueue(edge.ToNodeId);
            }
        }

        return distance;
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
            _graphHandler = mocks.GraphHandler;
            Character = mocks.Character;
            Maps = mocks.Maps;
            _connections = mocks.Connections;
        }

        private readonly IReadOnlyList<ZoneLocationConnection> _connections;
        private readonly GetMapGraphHubCommandHandler _graphHandler;

        public TravelToNodeHubCommandHandler Handler { get; }

        public CharacterEntity Character { get; }

        public IReadOnlyList<Map> Maps { get; }

        /// <summary>Asks for the board the character stands on, exactly as the hub's <c>GetMapGraph</c> does.</summary>
        /// <returns>The graph the client would draw, with the reachability the server computed for it.</returns>
        public Task<GetMapGraphHubResult> Graph() =>
            _graphHandler.Handle(
                new GetMapGraphHubCommand(Character.Id),
                CancellationToken.None);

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
            TravelTo(Character.CurrentMapId!, nodeId);

        /// <summary>Sends one travel to a node on any board, which is how a journey over more than one board starts.</summary>
        /// <param name="mapId">Board the node lives on.</param>
        /// <param name="nodeId">Node to travel to.</param>
        /// <returns>The handler's result.</returns>
        public Task<TravelToNodeHubResult> TravelTo(string mapId, string nodeId) =>
            Handler.Handle(
                new TravelToNodeHubCommand(Character.Id, mapId, nodeId),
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
        GetMapGraphHubCommandHandler GraphHandler,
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

            // The map the client draws is answered by the sibling handler, over the same world and the same fakes —
            // which is what lets a test prove the map's reachability and the walk agree.
            var graphHandler = new GetMapGraphHubCommandHandler(
                new EfCoreMapGraphRepository(content, NullLogger<EfCoreMapGraphRepository>.Instance),
                characterRepo.Object,
                unlockedRepo.Object,
                locationRepo.Object,
                instances.Object,
                NullLogger<GetMapGraphHubCommandHandler>.Instance);

            return new TravelMockery(handler, graphHandler, character, maps, connections);
        }
    }
}
