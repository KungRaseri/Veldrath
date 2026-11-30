using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;
using Veldrath.Contracts.Map;
using Veldrath.Server.Data.Repositories;
using Veldrath.Server.Features.Map;
using Veldrath.Server.Features.Zones;
using CharacterEntity = Veldrath.Server.Data.Entities.Character;

namespace Veldrath.Server.Tests.Features;

/// <summary>Unit tests for <see cref="GetMapGraphHubCommandHandler"/>.</summary>
public class GetMapGraphHubCommandHandlerTests
{
    private static readonly Guid CharacterId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private const string CrestfallMapId = "zone:crestfall";
    private const string EntryNodeId = "zone:crestfall:entry";
    private const string SquareNodeId = "zone:crestfall:location:crestfall-square";
    private const string SecretNodeId = "zone:crestfall:location:secret-location";
    private const string MarketNodeId = "zone:crestfall:location:the-market";
    private const string TempleNodeId = "zone:crestfall:location:the-temple";
    private const string LockedGateNodeId = "zone:crestfall:location:sealed-gate";
    private const string VaultNodeId = "zone:crestfall:location:the-vault";
    private const string ExitNodeId = "zone:crestfall:exit:zone:the-droveway";
    private const string RegionDoorNodeId = "zone:crestfall:exit:region:varenmark";
    private const string DrovewayMapId = "zone:the-droveway";
    private const string DrovewayRoadNodeId = "zone:the-droveway:location:weathered-waypost";
    private const string RegionMapId = "region:varenmark";
    private const string RegionNodeId = "region:varenmark";

    [Fact]
    public async Task Handle_ReturnsError_WhenCharacterIdIsEmpty()
    {
        var (handler, mapRepo, _, _) = MakeHandler();

        var result = await handler.Handle(
            new GetMapGraphHubCommand(Guid.Empty),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Character ID");
        mapRepo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Handle_ReturnsError_WhenCharacterIsMissing()
    {
        var (handler, _, characterRepo, _) = MakeHandler();
        characterRepo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CharacterEntity?)null);

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("was not found");
    }

    [Fact]
    public async Task Handle_UsesCurrentMapAndCurrentNode()
    {
        var (handler, mapRepo, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Map.Should().NotBeNull();
        result.Map!.Id.Should().Be(CrestfallMapId);
        result.CurrentNodeId.Should().Be(SquareNodeId);
        result.Map.Nodes.Should().Contain(n => n.Id == SquareNodeId);
    }

    [Fact]
    public async Task Handle_FallsBackToZoneMap_WhenCharacterHasNoCurrentMap()
    {
        var (handler, mapRepo, _, _) = MakeHandler(character =>
        {
            character.CurrentMapId = null;
            character.CurrentNodeId = null;
            character.CurrentZoneId = "crestfall";
        });

        mapRepo.Setup(r => r.GetMapForZoneAsync("crestfall", It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Map!.Id.Should().Be(CrestfallMapId);
        result.CurrentNodeId.Should().Be(EntryNodeId);
    }

    [Fact]
    public async Task Handle_ReturnsError_WhenMapDoesNotExist()
    {
        var (handler, mapRepo, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetMapAsync("zone:missing", It.IsAny<CancellationToken>()))
            .ReturnsAsync((MapGraph?)null);

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId, "zone:missing"),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("zone:missing");
    }

    [Fact]
    public async Task Handle_FiltersHiddenNodesAndEdges_WhenNotUnlocked()
    {
        var (handler, mapRepo, _, unlockedRepo) = MakeHandler();
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());
        unlockedRepo.Setup(r => r.GetUnlockedSlugsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        result.Map!.Nodes.Should().NotContain(n => n.Id == SecretNodeId);
        result.Map.Edges.Should().NotContain(e =>
            e.FromNodeId == SecretNodeId || e.ToNodeId == SecretNodeId);
        result.Map.Edges.Should().NotContain(e => e.IsHidden);
        result.Map.Edges.Should().ContainSingle(e =>
            e.FromNodeId == EntryNodeId && e.ToNodeId == SquareNodeId);
    }

    [Fact]
    public async Task Handle_IncludesHiddenCurrentNode()
    {
        var (handler, mapRepo, _, unlockedRepo) = MakeHandler(character =>
        {
            character.CurrentNodeId = SecretNodeId;
        });
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());
        unlockedRepo.Setup(r => r.GetUnlockedSlugsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        result.Map!.Nodes.Should().Contain(n => n.Id == SecretNodeId);
        result.CurrentNodeId.Should().Be(SecretNodeId);
    }

    [Fact]
    public async Task Handle_IncludesUnlockedHiddenLocation()
    {
        var (handler, mapRepo, _, unlockedRepo) = MakeHandler();
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());
        unlockedRepo.Setup(r => r.GetUnlockedSlugsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["secret-location"]);

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        result.Map!.Nodes.Should().Contain(n => n.Id == SecretNodeId);
    }

    [Fact]
    public async Task Handle_UsesEntryNode_WhenRequestingAnotherMap()
    {
        var (handler, mapRepo, _, _) = MakeHandler(character =>
        {
            character.CurrentMapId = "zone:other";
            character.CurrentNodeId = "zone:other:entry";
        });
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId, CrestfallMapId),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.CurrentNodeId.Should().Be(EntryNodeId);
    }

    [Fact]
    public async Task Handle_ProjectsEnumsAsStringsAndReturnsSummaries()
    {
        var (handler, mapRepo, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());
        mapRepo.Setup(r => r.GetMapsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new MapSummary(
                    CrestfallMapId,
                    MapType.Zone,
                    "crestfall",
                    "Crestfall",
                    "A market town.",
                    EntryNodeId,
                    4,
                    3),
            ]);

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        result.Map!.MapType.Should().Be("Zone");
        result.Map.Nodes.Single(n => n.Id == SquareNodeId).NodeType.Should().Be("Location");
        result.Map.Edges.Should().Contain(e => e.Direction == "North" && e.EdgeType == "Walk");
        result.AvailableMaps.Should().ContainSingle();
        result.AvailableMaps[0].MapType.Should().Be("Zone");
        result.AvailableMaps[0].NodeCount.Should().Be(4);
    }

    [Fact]
    public async Task Handle_Reports_The_Road_A_Door_Leads_To_As_Its_Target()
    {
        var (handler, mapRepo, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());
        mapRepo.Setup(r => r.GetMapAsync(DrovewayMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DrovewayGraph());

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        // Travel lands on the Droveway's own road toward Crestfall, so the door names it too: the map may not point at
        // a node the traveller will not stand on.
        result.Map!.Nodes.Single(n => n.Id == ExitNodeId).TargetNodeId.Should().Be(DrovewayRoadNodeId);
    }

    [Fact]
    public async Task Handle_Reports_The_Road_As_A_Region_Markers_Target()
    {
        var (handler, mapRepo, _, _) = MakeHandler(character =>
        {
            character.CurrentMapId = RegionMapId;
            character.CurrentNodeId = RegionNodeId;
            character.CurrentZoneId = string.Empty;
        });
        mapRepo.Setup(r => r.GetMapAsync(RegionMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RegionGraph());
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        var marker = result.Map!.Nodes.Single(n => n.NodeType == "Zone" && n.RefId == "crestfall");
        marker.TargetNodeId.Should().Be(SquareNodeId, "the road into Crestfall from Varenmark leaves the square");
    }

    [Fact]
    public async Task Handle_Leaves_A_Region_Doors_Target_Alone()
    {
        var (handler, mapRepo, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());
        mapRepo.Setup(r => r.GetMapAsync(RegionMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RegionGraph());

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        // A region board is one node and that node is where a traveller lands, so the door keeps its own target.
        result.Map!.Nodes.Single(n => n.Id == RegionDoorNodeId).TargetNodeId.Should().Be(RegionNodeId);
    }

    [Fact]
    public async Task Handle_Marks_A_Destination_Two_Walks_Away_Reachable()
    {
        var (handler, mapRepo, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        // The character stands on the square: the market is one walk away and the temple two, with no edge joining the
        // square to it. Both are reachable, so the client can offer the whole route instead of only the first step.
        result.ReachableNodeIds.Should().Contain(MarketNodeId);
        result.ReachableNodeIds.Should().Contain(TempleNodeId);
        result.ReachableNodeIds.Should().Contain(ExitNodeId, "a door is reachable by the one edge that leads to it");
        result.UnreachableReasons.Should().NotContainKey(TempleNodeId);
    }

    [Fact]
    public async Task Handle_Refuses_A_Destination_Whose_Only_Route_Crosses_A_Locked_Road()
    {
        var (handler, mapRepo, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId),
            CancellationToken.None);

        // The Vault is visible, but its only road runs through the Sealed Gate, which is hidden behind a quest the
        // character has not finished. The map must not offer the walk, and must explain it in travel's own words.
        result.Map!.Nodes.Should().Contain(n => n.Id == VaultNodeId);
        result.ReachableNodeIds.Should().NotContain(VaultNodeId);
        result.UnreachableReasons.Should().ContainKey(VaultNodeId);
        result.UnreachableReasons[VaultNodeId].Should().Be(
            "The path to 'The Vault' is blocked at 'The Sealed Gate': it is locked behind quest 'sealed-passage'.");
    }

    [Fact]
    public async Task Handle_Leaves_Reachability_Empty_For_A_Board_The_Character_Does_Not_Stand_On()
    {
        var (handler, mapRepo, _, _) = MakeHandler(character =>
        {
            character.CurrentMapId = "zone:other";
            character.CurrentNodeId = "zone:other:entry";
        });
        mapRepo.Setup(r => r.GetMapAsync(CrestfallMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeGraph());

        var result = await handler.Handle(
            new GetMapGraphHubCommand(CharacterId, CrestfallMapId),
            CancellationToken.None);

        // Browsing another board reports its entry node as current, while travel from it would start wherever the
        // character really stands. Nothing on that board may be advertised as reachable.
        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Map!.Nodes.Should().NotBeEmpty();
        result.ReachableNodeIds.Should().BeEmpty();
        result.UnreachableReasons.Should().BeEmpty();
    }

    private static (GetMapGraphHubCommandHandler Handler,
        Mock<IMapGraphRepository> MapRepo,
        Mock<ICharacterRepository> CharacterRepo,
        Mock<ICharacterUnlockedLocationRepository> UnlockedRepo) MakeHandler(
        Action<CharacterEntity>? configure = null)
    {
        var character = new CharacterEntity
        {
            Id = CharacterId,
            CurrentMapId = CrestfallMapId,
            CurrentNodeId = SquareNodeId,
            CurrentZoneId = "crestfall",
        };

        configure?.Invoke(character);

        var mapRepo = new Mock<IMapGraphRepository>();
        var characterRepo = new Mock<ICharacterRepository>();
        var unlockedRepo = new Mock<ICharacterUnlockedLocationRepository>();
        var locationRepo = new Mock<IZoneLocationRepository>();
        var instances = new Mock<IZoneInstanceService>();

        characterRepo.Setup(r => r.GetByIdAsync(character.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(character);
        unlockedRepo.Setup(r => r.GetUnlockedSlugsAsync(character.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        mapRepo.Setup(r => r.GetMapsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var handler = new GetMapGraphHubCommandHandler(
            mapRepo.Object,
            characterRepo.Object,
            unlockedRepo.Object,
            locationRepo.Object,
            instances.Object,
            NullLogger<GetMapGraphHubCommandHandler>.Instance);

        return (handler, mapRepo, characterRepo, unlockedRepo);
    }

    private static MapGraph MakeGraph()
    {
        var entry = Node(
            EntryNodeId,
            MapNodeType.EntryPoint,
            refId: null,
            displayName: "Arrival",
            isEntryPoint: true,
            sortOrder: 0,
            layoutX: 10,
            layoutY: 8);

        var square = Node(
            SquareNodeId,
            MapNodeType.Location,
            refId: "crestfall-square",
            displayName: "The Crestfall Square",
            sortOrder: 20,
            layoutX: 10,
            layoutY: 10);

        var secret = Node(
            SecretNodeId,
            MapNodeType.Location,
            refId: "secret-location",
            displayName: "The Secret Cellar",
            sortOrder: 30,
            layoutX: 14,
            layoutY: 10,
            isHidden: true,
            unlockType: "skill_check_passive",
            discoverThreshold: 5);

        var exit = Node(
            ExitNodeId,
            MapNodeType.ZoneExit,
            refId: "the-droveway",
            displayName: "Road to The Droveway",
            isExitPoint: true,
            targetMapId: DrovewayMapId,
            targetNodeId: "zone:the-droveway:entry",
            sortOrder: 40,
            layoutX: 10,
            layoutY: 2);

        var regionExit = Node(
            RegionDoorNodeId,
            MapNodeType.RegionExit,
            refId: "varenmark",
            displayName: "Road to Varenmark",
            isExitPoint: true,
            targetMapId: RegionMapId,
            targetNodeId: RegionNodeId,
            sortOrder: 50,
            layoutX: 14,
            layoutY: 2);

        // The in-zone chain the square opens onto: The Market is one walk away, The Temple two. The Sealed Gate is
        // hidden behind a quest the fixture character has not finished, and it is the Vault's only road.
        var market = Node(
            MarketNodeId,
            MapNodeType.Location,
            refId: "the-market",
            displayName: "The Market",
            sortOrder: 60,
            layoutX: 12,
            layoutY: 10);

        var temple = Node(
            TempleNodeId,
            MapNodeType.Location,
            refId: "the-temple",
            displayName: "The Temple",
            sortOrder: 70,
            layoutX: 14,
            layoutY: 12);

        var lockedGate = Node(
            LockedGateNodeId,
            MapNodeType.Location,
            refId: "sealed-gate",
            displayName: "The Sealed Gate",
            sortOrder: 80,
            layoutX: 8,
            layoutY: 12,
            isHidden: true,
            unlockType: "quest",
            unlockKey: "sealed-passage");

        var vault = Node(
            VaultNodeId,
            MapNodeType.Location,
            refId: "the-vault",
            displayName: "The Vault",
            sortOrder: 90,
            layoutX: 6,
            layoutY: 14);

        return new MapGraph(
            CrestfallMapId,
            MapType.Zone,
            "crestfall",
            "Crestfall",
            "A prosperous crossroads market town.",
            EntryNodeId,
            [entry, square, secret, exit, regionExit, market, temple, lockedGate, vault],
            [
                Edge("entry-square", entry.Id, square.Id, MapDirection.North),
                Edge("square-secret", square.Id, secret.Id, MapDirection.East),
                Edge("square-exit", square.Id, exit.Id, MapDirection.North),
                Edge("square-region-exit", square.Id, regionExit.Id, MapDirection.West, edgeType: MapEdgeType.ExitToRegion),
                Edge("secret-square", secret.Id, square.Id, MapDirection.West, isHidden: true),
                Edge("square-market", square.Id, market.Id, MapDirection.East),
                Edge("market-temple", market.Id, temple.Id, MapDirection.North),
                Edge("square-locked-gate", square.Id, lockedGate.Id, MapDirection.West),
                Edge("locked-gate-vault", lockedGate.Id, vault.Id, MapDirection.South),
            ]);
    }

    /// <summary>A zone whose own road toward Crestfall leaves from the waypost: the road a traveller comes in on.</summary>
    private static MapGraph DrovewayGraph()
    {
        var arrival = Node(
            "zone:the-droveway:entry",
            MapNodeType.EntryPoint,
            refId: null,
            displayName: "Arrival",
            isEntryPoint: true,
            sortOrder: 0,
            mapId: DrovewayMapId);

        var road = Node(
            DrovewayRoadNodeId,
            MapNodeType.Location,
            refId: "weathered-waypost",
            displayName: "The Weathered Waypost",
            sortOrder: 10,
            mapId: DrovewayMapId);

        var back = Node(
            "zone:the-droveway:exit:zone:crestfall",
            MapNodeType.ZoneExit,
            refId: "crestfall",
            displayName: "Road to Crestfall",
            isExitPoint: true,
            targetMapId: CrestfallMapId,
            targetNodeId: SquareNodeId,
            sortOrder: 20,
            mapId: DrovewayMapId);

        return new MapGraph(
            DrovewayMapId,
            MapType.Zone,
            "the-droveway",
            "The Droveway",
            "An old cattle track.",
            arrival.Id,
            [arrival, road, back],
            [Edge("waypost-crestfall", road.Id, back.Id, MapDirection.North, mapId: DrovewayMapId, edgeType: MapEdgeType.ExitToZone)]);
    }

    /// <summary>The region board Crestfall belongs to, with the marker that stands for the town.</summary>
    private static MapGraph RegionGraph() =>
        new(
            RegionMapId,
            MapType.Region,
            "varenmark",
            "Varenmark",
            "A wide river country.",
            RegionNodeId,
            [
                Node(
                    RegionNodeId,
                    MapNodeType.EntryPoint,
                    refId: "varenmark",
                    displayName: "Varenmark",
                    isEntryPoint: true,
                    sortOrder: 0,
                    mapId: RegionMapId),
                Node(
                    "region:varenmark:zone:crestfall",
                    MapNodeType.Zone,
                    refId: "crestfall",
                    displayName: "Crestfall",
                    targetMapId: CrestfallMapId,
                    sortOrder: 10,
                    mapId: RegionMapId),
            ],
            []);

    private static MapNodeEntry Node(
        string id,
        MapNodeType nodeType,
        string? refId,
        string displayName,
        bool isEntryPoint = false,
        bool isExitPoint = false,
        string? targetMapId = null,
        string? targetNodeId = null,
        bool isHidden = false,
        string? unlockType = null,
        string? unlockKey = null,
        int? discoverThreshold = null,
        int sortOrder = 0,
        int? layoutX = null,
        int? layoutY = null,
        string mapId = CrestfallMapId) =>
        new(
            id,
            mapId,
            nodeType,
            refId,
            displayName,
            $"{displayName} description.",
            "place",
            layoutX,
            layoutY,
            isEntryPoint,
            isExitPoint,
            targetMapId,
            targetNodeId,
            isHidden,
            unlockType,
            UnlockKey: unlockKey,
            DiscoverThreshold: discoverThreshold,
            SortOrder: sortOrder);

    private static MapEdgeEntry Edge(
        string key,
        string fromNodeId,
        string toNodeId,
        MapDirection direction,
        bool isHidden = false,
        string mapId = CrestfallMapId,
        MapEdgeType edgeType = MapEdgeType.Walk) =>
        new(
            Guid.NewGuid(),
            mapId,
            fromNodeId,
            toNodeId,
            direction,
            edgeType,
            Label: key,
            IsTraversable: true,
            IsHidden: isHidden);
}
