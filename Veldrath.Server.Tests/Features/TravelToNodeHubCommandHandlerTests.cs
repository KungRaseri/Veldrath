using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RealmEngine.Core.Generators.Modern;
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

/// <summary>Unit tests for <see cref="TravelToNodeHubCommandHandler"/>.</summary>
public class TravelToNodeHubCommandHandlerTests
{
    private static readonly Guid CharacterId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private const string ZoneMapId = "zone:crestfall";
    private const string TargetZoneMapId = "zone:the-droveway";
    private const string EntryNodeId = "zone:crestfall:entry";
    private const string SquareNodeId = "zone:crestfall:location:crestfall-square";
    private const string SecretNodeId = "zone:crestfall:location:secret-location";
    private const string ExitNodeId = "zone:crestfall:exit:zone:the-droveway";
    private const string TargetEntryNodeId = "zone:the-droveway:entry";
    private const string GrevenmireMapId = "zone:grevenmire";
    private const string MireExitNodeId = "zone:crestfall:exit:zone:grevenmire";
    private const string MireCrossingNodeId = "zone:grevenmire:location:mire-crossing";
    private const string DrovewayRoadNodeId = "zone:the-droveway:location:weathered-waypost";
    private const string DrovewayRoadBackDoorId = "zone:the-droveway:exit:zone:crestfall";
    private const string RegionMapId = "region:varenmark";
    private const string RegionNodeId = "region:varenmark";
    private const string RegionExitNodeId = "zone:crestfall:exit:region:varenmark";
    private const string MarketNodeId = "zone:crestfall:location:the-market";
    private const string TempleNodeId = "zone:crestfall:location:the-temple";
    private const string ShrineNodeId = "zone:crestfall:location:the-shrine";
    private const string LockedGateNodeId = "zone:crestfall:location:sealed-gate";
    private const string VaultNodeId = "zone:crestfall:location:the-vault";
    private const string DeepPitNodeId = "zone:crestfall:location:deep-pit";
    private const string CryptNodeId = "zone:crestfall:location:the-crypt";
    private const string HiddenHollowNodeId = "zone:crestfall:location:the-hollow";
    private const string GroveNodeId = "zone:crestfall:location:the-grove";
    private const string LostIsleNodeId = "zone:crestfall:location:the-lost-isle";

    [Fact]
    public async Task Handle_ReturnsError_WhenCharacterIdIsEmpty()
    {
        var (handler, _, _, _, _, _, _, _) = MakeHandler();

        var result = await handler.Handle(
            new TravelToNodeHubCommand(Guid.Empty, ZoneMapId, EntryNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Character ID");
    }

    [Fact]
    public async Task Handle_ReturnsError_WhenCharacterIsMissing()
    {
        var (handler, _, characterRepo, _, _, _, _, _) = MakeHandler();
        characterRepo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CharacterEntity?)null);

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, EntryNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("was not found");
    }

    [Fact]
    public async Task Handle_ReturnsError_WhenMapIsMissing()
    {
        var (handler, mapRepo, _, _, _, _, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetMapAsync("zone:missing", It.IsAny<CancellationToken>()))
            .ReturnsAsync((MapGraph?)null);

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, "zone:missing", EntryNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("zone:missing");
    }

    [Fact]
    public async Task Handle_ReturnsError_WhenTheCharactersCurrentMapIsMissing()
    {
        var (handler, _, _, _, _, _, _, _) = MakeHandler(character =>
        {
            character.CurrentMapId = "zone:other";
            character.CurrentNodeId = "zone:other:entry";
        });

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, EntryNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("zone:other");
        result.ErrorMessage.Should().Contain("was not found");
    }

    [Fact]
    public async Task Handle_ReturnsError_WhenNoRouteReachesTheNode()
    {
        var (handler, _, characterRepo, _, _, _, _, _) = MakeHandler();

        // The Lost Isle has no edge in either direction, and the walk from the square runs through a cycle: the
        // search has to terminate and refuse rather than loop.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, LostIsleNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("no path");
        result.Path.Should().BeEmpty();

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_Walks_A_Multi_Hop_Route_And_Returns_The_Ordered_Path()
    {
        var (handler, _, characterRepo, _, sessionRepo, _, _, _) = MakeHandler();

        // Square → Market → Temple: two walks, and no edge joins the ends.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, TempleNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.MapId.Should().Be(ZoneMapId);
        result.NodeId.Should().Be(TempleNodeId);
        result.MapChanged.Should().BeFalse("the whole walk is inside one zone");
        result.Path.Should().Equal([SquareNodeId, MarketNodeId, TempleNodeId], "the route is the ordered walk, not a shortcut");
        result.Message.Should().Contain("The Temple");

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            ZoneMapId,
            TempleNodeId,
            "crestfall",
            "the-temple",
            It.IsAny<CancellationToken>()), Times.Once, "the journey is charged once, at the destination");

        sessionRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            ZoneMapId,
            TempleNodeId,
            "crestfall",
            "varenmark"), Times.Once);
    }

    [Fact]
    public async Task Handle_Walks_Across_Boards_In_One_Request()
    {
        var (handler, mapRepo, characterRepo, _, _, zoneRepo, locationRepo, _) = MakeHandler();

        mapRepo.Setup(r => r.GetMapAsync(TargetZoneMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DrovewayGraph());
        zoneRepo.Setup(r => r.GetByIdAsync("the-droveway"))
            .ReturnsAsync(new Zone
            {
                Id = "the-droveway",
                Name = "The Droveway",
                RegionId = "varenmark",
                Type = ZoneType.Wilderness,
            });
        locationRepo.Setup(r => r.GetBySlugAsync("weathered-waypost"))
            .ReturnsAsync(new ZoneLocationEntry(
                "weathered-waypost",
                "The Weathered Waypost",
                "locations",
                "the-droveway",
                100,
                null,
                null,
                ActorPool: []));

        // The destination is on another board: the square's road out is the first hop and the arrival rule picks
        // the landing, exactly as a one-hop crossing does.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, TargetZoneMapId, DrovewayRoadNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.MapId.Should().Be(TargetZoneMapId);
        result.NodeId.Should().Be(DrovewayRoadNodeId);
        result.MapChanged.Should().BeTrue();
        result.Path.Should().Equal(SquareNodeId, ExitNodeId, DrovewayRoadNodeId);

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            TargetZoneMapId,
            DrovewayRoadNodeId,
            "the-droveway",
            "weathered-waypost",
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_Refuses_A_Route_Whose_Only_Path_Crosses_A_Locked_Location()
    {
        var (handler, _, characterRepo, _, _, _, _, _) = MakeHandler();

        // The Vault's only road runs through the Sealed Gate, which is hidden behind a quest the character has not
        // finished: the refusal has to name the gate and the quest, and leave the character where they stood.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, VaultNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("The Sealed Gate", "the refusal names the node that blocked the journey");
        result.ErrorMessage.Should().Contain("quest 'sealed-passage'", "the refusal names the requirement that failed");
        result.ErrorMessage.Should().Contain("The Vault", "the refusal names the destination it could not reach");
        result.ErrorMessage.Should().NotContain("no path", "a gated route is not a missing one");

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_Refuses_Passage_Through_An_Instanced_Place_With_No_Open_Run()
    {
        var (handler, _, _, _, _, _, _, _) = MakeHandler();

        // The Crypt's only road runs through the Deep Pit, an instanced room the character holds no run in: a room
        // nobody is running is not a road.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, CryptNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("The Deep Pit");
        result.ErrorMessage.Should().Contain("it is an instanced location the character has no open run inside");
    }

    [Fact]
    public async Task Handle_Refuses_Passage_Through_A_Hidden_Place_The_Character_Has_Not_Discovered()
    {
        var (handler, _, _, _, _, _, _, _) = MakeHandler();

        // The Grove's only road runs through the Hollow, which no quest gates and the character has not found.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, GroveNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("The Hollow");
        result.ErrorMessage.Should().Contain("it has not been discovered");
        result.ErrorMessage.Should().NotContain("locked behind");
    }

    [Fact]
    public async Task Handle_Walks_Through_An_Instanced_Place_The_Character_Is_Running()
    {
        var (handler, _, _, _, _, _, _, _) = MakeHandler(configureInstances: instances =>
        {
            instances.Setup(service => service.FindResumableAsync(
                    "crestfall",
                    "deep-pit",
                    CharacterId,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ZoneInstance { ZoneId = "crestfall", ZoneGroup = "zone:crestfall#i1:any" });
        });

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, CryptNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.NodeId.Should().Be(CryptNodeId);
        result.Path.Should().Equal(SquareNodeId, DeepPitNodeId, CryptNodeId);
    }

    [Fact]
    public async Task Handle_Charges_A_Three_Hop_Journey_Once()
    {
        var store = new FakeEnemyInstanceStore();
        var (handler, _, characterRepo, unlockedRepo, sessionRepo, _, locationRepo, _) =
            MakeHandler(enemyStore: store);

        locationRepo.Setup(r => r.GetBySlugAsync("the-shrine"))
            .ReturnsAsync(new ZoneLocationEntry(
                "the-shrine",
                "The Shrine",
                "locations",
                "crestfall",
                100,
                null,
                null,
                ActorPool: [],
                IsInstanced: true));
        locationRepo.Setup(r => r.GetHiddenByZoneIdAsync("crestfall"))
            .ReturnsAsync(
            [
                new ZoneLocationEntry(
                    "passive-location",
                    "The Passive Path",
                    "locations",
                    "crestfall",
                    50,
                    null,
                    null,
                    IsHidden: true,
                    UnlockType: "skill_check_passive",
                    DiscoverThreshold: 3),
            ]);

        // Square → Market → Temple → Shrine: three hops, one journey.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, ShrineNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Path.Should().Equal(SquareNodeId, MarketNodeId, TempleNodeId, ShrineNodeId);

        // One placement, one session move, one run opened for the instanced landing, one roster at that landing and
        // one passive unlock: nothing fires per hop.
        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        sessionRepo.Verify(r => r.UpdateMapPositionAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>()), Times.Once);
        unlockedRepo.Verify(r => r.AddUnlockAsync(
            CharacterId,
            "passive-location",
            "skill_check_passive",
            It.IsAny<CancellationToken>()), Times.Once);
        locationRepo.Verify(r => r.GetHiddenByZoneIdAsync("crestfall"), Times.Once);

        store.RosterRequests.Should().HaveCount(1, "only the landing is landed on, not the nodes passed through");
        store.RosterRequests[0].LocationSlug.Should().Be("the-shrine");
        store.RosterRequests[0].ZoneGroup.Should().Be(result.ZoneGroup);
        result.PassiveDiscoveries.Should().ContainSingle(d => d.Slug == "passive-location");
    }

    [Fact]
    public async Task Handle_Refuses_The_Reverse_Direction_Over_A_One_Way_Edge()
    {
        var (handler, _, characterRepo, _, _, _, _, _) = MakeHandler(character =>
        {
            character.CurrentNodeId = TempleNodeId;
            character.CurrentZoneLocationSlug = "the-temple";
        });

        // Market → Temple exists; Temple → Market does not. The graph is directed, and the walk has to obey it.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, MarketNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("no path");
        result.ErrorMessage.Should().Contain("The Temple");
        result.ErrorMessage.Should().Contain("The Market");

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_TravelsToAdjacentNode_AndPersistsPosition()
    {
        var (handler, mapRepo, characterRepo, _, sessionRepo, _, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(SquareNodeId, EntryNodeId)]);

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, EntryNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.MapId.Should().Be(ZoneMapId);
        result.NodeId.Should().Be(EntryNodeId);
        result.NodeType.Should().Be("EntryPoint");
        result.MapChanged.Should().BeFalse();
        result.ZoneId.Should().Be("crestfall");
        result.RegionId.Should().Be("varenmark");

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            ZoneMapId,
            EntryNodeId,
            "crestfall",
            null,
            It.IsAny<CancellationToken>()), Times.Once);

        sessionRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            ZoneMapId,
            EntryNodeId,
            "crestfall",
            "varenmark"), Times.Once);
    }

    [Fact]
    public async Task Handle_TravelsToUnlockedLocation_AndRunsArrivalEffects()
    {
        var (handler, mapRepo, characterRepo, unlockedRepo, _, _, locationRepo, _) = MakeHandler();
        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(SquareNodeId, SecretNodeId)]);
        unlockedRepo.Setup(r => r.GetUnlockedSlugsAsync(CharacterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(["secret-location"]);
        unlockedRepo.Setup(r => r.AddUnlockAsync(
                CharacterId, "passive-location", "skill_check_passive", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        locationRepo.Setup(r => r.GetHiddenByZoneIdAsync("crestfall"))
            .ReturnsAsync(
            [
                new ZoneLocationEntry(
                    "passive-location",
                    "The Passive Path",
                    "locations",
                    "crestfall",
                    50,
                    null,
                    null,
                    IsHidden: true,
                    UnlockType: "skill_check_passive",
                    DiscoverThreshold: 3),
            ]);

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, SecretNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.NodeId.Should().Be(SecretNodeId);
        result.NodeType.Should().Be("Location");
        result.LocationSlug.Should().Be("secret-location");
        result.PassiveDiscoveries.Should().ContainSingle(d => d.Slug == "passive-location");

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            ZoneMapId,
            SecretNodeId,
            "crestfall",
            "secret-location",
            It.IsAny<CancellationToken>()), Times.Once);

        unlockedRepo.Verify(r => r.AddUnlockAsync(
            CharacterId, "passive-location", "skill_check_passive", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_TransitionsThroughExitNode_ToTargetMap()
    {
        var (handler, mapRepo, characterRepo, _, sessionRepo, zoneRepo, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(SquareNodeId, ExitNodeId)]);
        mapRepo.Setup(r => r.GetMapAsync(TargetZoneMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TargetZoneGraph());
        zoneRepo.Setup(r => r.GetByIdAsync("the-droveway"))
            .ReturnsAsync(new Zone
            {
                Id = "the-droveway",
                Name = "The Droveway",
                RegionId = "varenmark",
            });

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, ExitNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.MapChanged.Should().BeTrue();
        result.MapId.Should().Be(TargetZoneMapId);
        result.NodeId.Should().Be(TargetEntryNodeId);
        result.Message.Should().Contain("The Droveway");

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            TargetZoneMapId,
            TargetEntryNodeId,
            "the-droveway",
            null,
            It.IsAny<CancellationToken>()), Times.Once);

        sessionRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            TargetZoneMapId,
            TargetEntryNodeId,
            "the-droveway",
            "varenmark"), Times.Once);
    }

    [Fact]
    public async Task Handle_Keys_A_Cross_Zone_Arrival_To_The_Destination_Zones_Scope()
    {
        var store = new FakeEnemyInstanceStore();
        var (handler, mapRepo, _, _, _, zoneRepo, locationRepo, _) = MakeHandler(enemyStore: store);

        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(SquareNodeId, MireExitNodeId)]);
        mapRepo.Setup(r => r.GetMapAsync(GrevenmireMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(GrevenmireGraph());
        zoneRepo.Setup(r => r.GetByIdAsync("grevenmire"))
            .ReturnsAsync(new Zone
            {
                Id = "grevenmire",
                Name = "Grevenmire",
                RegionId = "varenmark",
                Type = ZoneType.Wilderness,
            });
        locationRepo.Setup(r => r.GetBySlugAsync("mire-crossing"))
            .ReturnsAsync(new ZoneLocationEntry(
                "mire-crossing",
                "The Mire Crossing",
                "locations",
                "grevenmire",
                100,
                null,
                null,
                ActorPool: [new ActorPoolEntry("bog-lurker", 1)]));

        // The caller walked out of Crestfall, so its connection is still scoped to the town's group. That group used
        // to key the destination's roster, leaving the same enemies stored under both zones' groups at once.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, MireExitNodeId, "zone:crestfall"),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ZoneId.Should().Be("grevenmire");
        result.ZoneGroup.Should().Be("zone:grevenmire_normal", "a wilderness scope carries the character's difficulty");
        store.RosterRequests.Should().Equal(("zone:grevenmire_normal", "mire-crossing"));
    }

    [Fact]
    public async Task Handle_Keeps_The_Zones_Own_Scope_For_A_Walk_Inside_It()
    {
        var store = new FakeEnemyInstanceStore();
        var (handler, mapRepo, _, _, _, _, locationRepo, _) = MakeHandler(character => character.CurrentNodeId = EntryNodeId, store);
        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, EntryNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(EntryNodeId, SquareNodeId)]);

        // Crestfall is a town, so its shared scope has no difficulty suffix even though the character arrived with a
        // group that carries one: the destination zone decides the shape.
        locationRepo.Setup(r => r.GetBySlugAsync("crestfall-square"))
            .ReturnsAsync(new ZoneLocationEntry(
                "crestfall-square",
                "The Crestfall Square",
                "locations",
                "crestfall",
                100,
                null,
                null,
                ActorPool: [new ActorPoolEntry("town-drunk", 1)]));

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, SquareNodeId, "zone:crestfall_normal"),
            CancellationToken.None);

        result.ZoneGroup.Should().Be("zone:crestfall");
        store.RosterRequests.Should().Equal(("zone:crestfall", "crestfall-square"));
    }

    /// <summary>
    /// A zone row the catalog no longer holds makes the shared scope unknowable, and the only case where the group
    /// the caller arrived with is trusted at all is one that names this zone. Anything else — including another
    /// zone's shard — falls back to the unsharded scope of the destination, because the roster still has to exist.
    /// </summary>
    [Theory]
    [InlineData("zone:crestfall_hardcore", "zone:crestfall_hardcore")]
    [InlineData("zone:other_hardcore", "zone:crestfall")]
    public async Task Handle_Reuses_The_Callers_Scope_Only_When_It_Names_A_Zone_With_No_Row(
        string requestedGroup,
        string expectedGroup)
    {
        var store = new FakeEnemyInstanceStore();
        var (handler, mapRepo, _, _, _, zoneRepo, locationRepo, _) =
            MakeHandler(character => character.CurrentNodeId = EntryNodeId, store);
        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, EntryNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(EntryNodeId, SquareNodeId)]);
        zoneRepo.Setup(r => r.GetByIdAsync("crestfall"))
            .ReturnsAsync((Zone?)null);
        locationRepo.Setup(r => r.GetBySlugAsync("crestfall-square"))
            .ReturnsAsync(new ZoneLocationEntry(
                "crestfall-square",
                "The Crestfall Square",
                "locations",
                "crestfall",
                100,
                null,
                null,
                ActorPool: [new ActorPoolEntry("town-drunk", 1)]));

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, SquareNodeId, requestedGroup),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ZoneGroup.Should().Be(expectedGroup);
        result.ZoneInstanceId.Should().BeNull();
        store.RosterRequests.Should().Equal((expectedGroup, "crestfall-square"));
    }

    [Fact]
    public async Task Handle_ReturnsError_WhenHiddenDestinationIsNotDiscovered()
    {
        var (handler, mapRepo, characterRepo, _, _, _, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(SquareNodeId, SecretNodeId)]);

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, SecretNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not been discovered");
        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_Reports_The_Soft_Gate_Without_Refusing_Entry()
    {
        var (handler, _, _, _, _, _, locationRepo, _) = MakeHandler(character => character.Level = 3);
        locationRepo.Setup(r => r.GetBySlugAsync("crestfall-square"))
            .ReturnsAsync(new ZoneLocationEntry(
                "crestfall-square",
                "The Crestfall Square",
                "dungeons",
                "crestfall",
                100,
                12,
                20,
                IsInstanced: true));

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, SquareNodeId),
            CancellationToken.None);

        // Standing in the square already: the gate still has to be reported, because the party action
        // enters the location you are standing in.
        result.Success.Should().BeTrue("a level gate is advice, never a refusal");
        result.RecommendedLevel.Should().Be(12);
        result.YourLevel.Should().Be(3);
        result.LevelWarning.Should().Contain("expects level 12");
        result.LocationTypeKey.Should().Be("dungeons");
        result.IsDungeonLocation.Should().BeTrue();
        result.IsInstanced.Should().BeTrue("the location is flagged instanced");
        result.ZoneInstanceId.Should().NotBeNull("an instanced arrival belongs to a run");
        result.ZoneGroup.Should().StartWith("zone:crestfall#i1:");
    }

    [Fact]
    public async Task Handle_Reports_No_Gate_When_Neither_Location_Nor_Zone_Sets_A_Level()
    {
        var (handler, _, _, _, _, _, locationRepo, _) = MakeHandler();

        locationRepo.Setup(r => r.GetBySlugAsync("crestfall-square"))
            .ReturnsAsync(new ZoneLocationEntry(
                "crestfall-square",
                "The Crestfall Square",
                "locations",
                "crestfall",
                100,
                null,
                null));

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, SquareNodeId),
            CancellationToken.None);

        result.RecommendedLevel.Should().BeNull();
        result.LevelWarning.Should().BeNull();
        result.IsDungeonLocation.Should().BeFalse();
    }

    [Fact]
    public async Task Handle_ReturnsSuccess_WhenAlreadyAtNode()
    {
        var (handler, mapRepo, characterRepo, _, _, _, _, _) = MakeHandler();

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, SquareNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.NodeId.Should().Be(SquareNodeId);
        result.MapChanged.Should().BeFalse();

        mapRepo.Verify(r => r.GetOutgoingEdgesAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_Lands_On_The_Road_The_Zone_Leaves_By_When_The_Traveller_Came_From_Another_Zone()
    {
        var store = new FakeEnemyInstanceStore();
        var (handler, mapRepo, characterRepo, _, _, zoneRepo, locationRepo, _) = MakeHandler(enemyStore: store);

        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(SquareNodeId, ExitNodeId)]);
        mapRepo.Setup(r => r.GetMapAsync(TargetZoneMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DrovewayGraph());
        zoneRepo.Setup(r => r.GetByIdAsync("the-droveway"))
            .ReturnsAsync(new Zone
            {
                Id = "the-droveway",
                Name = "The Droveway",
                RegionId = "varenmark",
                Type = ZoneType.Wilderness,
            });
        locationRepo.Setup(r => r.GetBySlugAsync("weathered-waypost"))
            .ReturnsAsync(new ZoneLocationEntry(
                "weathered-waypost",
                "The Weathered Waypost",
                "locations",
                "the-droveway",
                100,
                null,
                null,
                ActorPool: []));

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, ExitNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.MapId.Should().Be(TargetZoneMapId);
        result.NodeId.Should().Be(DrovewayRoadNodeId, "the road into the zone from Crestfall leaves from the waypost");
        result.NodeType.Should().Be("Location");
        result.LocationSlug.Should().Be("weathered-waypost");
        result.EdgeLocationSlug.Should().Be("weathered-waypost");
        result.ArrivalNodeId.Should().Be(TargetEntryNodeId, "the door's own target stays populated");
        result.Message.Should().Contain("The Weathered Waypost");

        // The map and the world agree: the placement writes name the road that was landed on, not the zone default.
        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            TargetZoneMapId,
            DrovewayRoadNodeId,
            "the-droveway",
            "weathered-waypost",
            It.IsAny<CancellationToken>()), Times.Once);

        // So do the arrival's side effects: the roster is keyed to the location actually landed on.
        store.RosterRequests.Should().Equal(("zone:the-droveway_normal", "weathered-waypost"));
    }

    [Fact]
    public async Task Handle_Keeps_The_Declared_Arrival_When_The_Road_Back_Is_Hidden()
    {
        var (handler, mapRepo, characterRepo, _, _, zoneRepo, _, _) = MakeHandler();

        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(SquareNodeId, ExitNodeId)]);
        mapRepo.Setup(r => r.GetMapAsync(TargetZoneMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DrovewayGraph(roadHidden: true));
        zoneRepo.Setup(r => r.GetByIdAsync("the-droveway"))
            .ReturnsAsync(new Zone
            {
                Id = "the-droveway",
                Name = "The Droveway",
                RegionId = "varenmark",
                Type = ZoneType.Wilderness,
            });

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, ExitNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue("the declared arrival is visible, so the crossing is still allowed");
        result.NodeId.Should().Be(TargetEntryNodeId);
        result.EdgeLocationSlug.Should().BeNull("a hidden road keeps its visibility behaviour: no unlock, no landing");
        result.ArrivalNodeId.Should().Be(TargetEntryNodeId);

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            TargetZoneMapId,
            TargetEntryNodeId,
            "the-droveway",
            null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_Lands_On_A_Hidden_Road_When_The_Character_Has_Unlocked_It()
    {
        var (handler, mapRepo, _, unlockedRepo, _, zoneRepo, _, _) = MakeHandler();

        unlockedRepo.Setup(r => r.GetUnlockedSlugsAsync(CharacterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>(StringComparer.Ordinal) { "weathered-waypost" });
        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(SquareNodeId, ExitNodeId)]);
        mapRepo.Setup(r => r.GetMapAsync(TargetZoneMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DrovewayGraph(roadHidden: true));
        zoneRepo.Setup(r => r.GetByIdAsync("the-droveway"))
            .ReturnsAsync(new Zone
            {
                Id = "the-droveway",
                Name = "The Droveway",
                RegionId = "varenmark",
                Type = ZoneType.Wilderness,
            });

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, ExitNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.NodeId.Should().Be(DrovewayRoadNodeId);
        result.EdgeLocationSlug.Should().Be("weathered-waypost");
    }

    [Fact]
    public async Task Handle_Refuses_A_Hidden_Declared_Arrival_When_No_Road_Leads_Back()
    {
        var (handler, mapRepo, _, _, _, zoneRepo, _, _) = MakeHandler();

        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(SquareNodeId, ExitNodeId)]);
        mapRepo.Setup(r => r.GetMapAsync(TargetZoneMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DrovewayGraph(withRoadBack: false, arrivalHidden: true));
        zoneRepo.Setup(r => r.GetByIdAsync("the-droveway"))
            .ReturnsAsync(new Zone
            {
                Id = "the-droveway",
                Name = "The Droveway",
                RegionId = "varenmark",
                Type = ZoneType.Wilderness,
            });

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, ExitNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse("with no road to land on, a hidden arrival is still refused");
        result.ErrorMessage.Should().Contain("has not been discovered");
    }

    [Fact]
    public async Task Handle_Refuses_A_Hidden_Exit_Door_As_A_Destination()
    {
        var (handler, _, characterRepo, _, _, _, _, _) = MakeHandler(exitDoorHidden: true);

        // The road to the Droveway is a hidden door gated behind a quest the character has not finished. Its own
        // gate has to be consulted *as the destination*: the passage rule exempts the requested node and the arrival
        // is judged on the node the crossing lands on, so a door judged only at the far side would be entered.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, ExitNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse("a hidden door is not a destination the character has discovered");
        result.ErrorMessage.Should().Contain("Road to The Droveway", "the refusal names the door");
        result.ErrorMessage.Should().Contain("is locked behind quest 'sealed-passage'");
        result.Path.Should().BeEmpty();

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never, "a refused crossing must not move the character");
    }

    [Fact]
    public async Task Handle_Still_Crosses_A_Visible_Exit_Door_As_A_Destination()
    {
        var (handler, mapRepo, characterRepo, _, _, zoneRepo, _, _) = MakeHandler();

        mapRepo.Setup(r => r.GetMapAsync(TargetZoneMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DrovewayGraph(withRoadBack: false));
        zoneRepo.Setup(r => r.GetByIdAsync("the-droveway"))
            .ReturnsAsync(new Zone
            {
                Id = "the-droveway",
                Name = "The Droveway",
                RegionId = "varenmark",
                Type = ZoneType.Wilderness,
            });

        // Nothing but visibility separates this from the refusal above: a visible door is still a crossing, and with
        // no road back it lands on the door's declared target.
        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, ExitNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.MapChanged.Should().BeTrue();
        result.MapId.Should().Be(TargetZoneMapId);
        result.NodeId.Should().Be(TargetEntryNodeId);
        result.ArrivalNodeId.Should().Be(TargetEntryNodeId);
        result.EdgeLocationSlug.Should().BeNull();

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            TargetZoneMapId,
            TargetEntryNodeId,
            "the-droveway",
            null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_Lands_On_The_Region_Node_When_The_Traveller_Enters_A_Region()
    {
        var (handler, mapRepo, characterRepo, _, _, _, _, _) = MakeHandler();

        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Edge(SquareNodeId, RegionExitNodeId)]);
        mapRepo.Setup(r => r.GetMapAsync(RegionMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RegionGraph());

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, RegionExitNodeId),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.MapId.Should().Be(RegionMapId);
        result.NodeId.Should().Be(RegionNodeId);
        result.NodeType.Should().Be("EntryPoint");
        result.LocationSlug.Should().BeNull();
        result.EdgeLocationSlug.Should().BeNull("a region board is one node, so there is no road to resolve");
        result.ArrivalNodeId.Should().Be(RegionNodeId);
        result.ZoneId.Should().BeNull("the character left every zone behind");
        result.RegionId.Should().Be("varenmark");

        characterRepo.Verify(r => r.UpdateMapPositionAsync(
            CharacterId,
            RegionMapId,
            RegionNodeId,
            null,
            null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private static (TravelToNodeHubCommandHandler Handler,
        Mock<IMapGraphRepository> MapRepo,
        Mock<ICharacterRepository> CharacterRepo,
        Mock<ICharacterUnlockedLocationRepository> UnlockedRepo,
        Mock<IPlayerSessionRepository> SessionRepo,
        Mock<IZoneRepository> ZoneRepo,
        Mock<IZoneLocationRepository> LocationRepo,
        Mock<IEnemyRepository> EnemyRepo) MakeHandler(
        Action<CharacterEntity>? configure = null,
        FakeEnemyInstanceStore? enemyStore = null,
        Action<Mock<Veldrath.Server.Features.Zones.IZoneInstanceService>>? configureInstances = null,
        bool exitDoorHidden = false)
    {
        var character = new CharacterEntity
        {
            Id = CharacterId,
            Level = 5,
            CurrentMapId = ZoneMapId,
            CurrentNodeId = SquareNodeId,
            CurrentZoneId = "crestfall",
        };

        configure?.Invoke(character);

        var mapRepo = new Mock<IMapGraphRepository>();
        var characterRepo = new Mock<ICharacterRepository>();
        var unlockedRepo = new Mock<ICharacterUnlockedLocationRepository>();
        var sessionRepo = new Mock<IPlayerSessionRepository>();
        var zoneRepo = new Mock<IZoneRepository>();
        var locationRepo = new Mock<IZoneLocationRepository>();
        var enemyRepo = new Mock<IEnemyRepository>();

        mapRepo.Setup(r => r.GetMapAsync(ZoneMapId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ZoneGraph(exitDoorHidden));
        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        characterRepo.Setup(r => r.GetByIdAsync(CharacterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(character);
        characterRepo.Setup(r => r.UpdateMapPositionAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        unlockedRepo.Setup(r => r.GetUnlockedSlugsAsync(CharacterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        unlockedRepo.Setup(r => r.AddUnlockAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        sessionRepo.Setup(r => r.UpdateMapPositionAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<string?>()))
            .Returns(Task.CompletedTask);

        zoneRepo.Setup(r => r.GetByIdAsync("crestfall"))
            .ReturnsAsync(new Zone
            {
                Id = "crestfall",
                Name = "Crestfall",
                RegionId = "varenmark",
                Type = ZoneType.Town,
            });

        locationRepo.Setup(r => r.GetHiddenByZoneIdAsync(It.IsAny<string>()))
            .ReturnsAsync([]);
        locationRepo.Setup(r => r.GetBySlugAsync("secret-location"))
            .ReturnsAsync(new ZoneLocationEntry(
                "secret-location",
                "The Secret Cellar",
                "locations",
                "crestfall",
                50,
                null,
                null));
        locationRepo.Setup(r => r.GetBySlugAsync("deep-pit"))
            .ReturnsAsync(new ZoneLocationEntry(
                "deep-pit",
                "The Deep Pit",
                "dungeons",
                "crestfall",
                100,
                null,
                null,
                IsInstanced: true));

        enemyRepo.Setup(r => r.GetByFamilyAsync(It.IsAny<string>()))
            .ReturnsAsync([]);

        var actorPoolResolver = new ActorPoolResolver(
            new EnemyGenerator(enemyRepo.Object, NullLogger<EnemyGenerator>.Instance));

        // The one roster read a walk and a resume share; the test's store is the same object either way, so a
        // second arrival sees the cohort the first one spawned.
        var rosters = new LocationRosterReader(
            enemyStore ?? new Veldrath.Server.Tests.Infrastructure.FakeEnemyInstanceStore(),
            new RealmEngine.Data.Repositories.InMemoryActorInstanceRepository(),
            actorPoolResolver,
            NullLogger<LocationRosterReader>.Instance);

        var instanceService = new Mock<Veldrath.Server.Features.Zones.IZoneInstanceService>();
        instanceService
            .Setup(service => service.FindOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Guid>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ZoneInstance
            {
                ZoneId = "crestfall",
                ZoneGroup = $"zone:crestfall#i1:{Guid.NewGuid():D}",
            });
        configureInstances?.Invoke(instanceService);

        var handler = new TravelToNodeHubCommandHandler(
            mapRepo.Object,
            characterRepo.Object,
            unlockedRepo.Object,
            sessionRepo.Object,
            zoneRepo.Object,
            locationRepo.Object,
            rosters,
            instanceService.Object,
            NullLogger<TravelToNodeHubCommandHandler>.Instance);

        return (handler, mapRepo, characterRepo, unlockedRepo, sessionRepo, zoneRepo, locationRepo, enemyRepo);
    }

    private static MapGraph ZoneGraph(bool exitDoorHidden = false) =>
        new(
            ZoneMapId,
            MapType.Zone,
            "crestfall",
            "Crestfall",
            "A prosperous crossroads market town.",
            EntryNodeId,
            [
                Node(EntryNodeId, MapNodeType.EntryPoint, null, "Arrival", isEntryPoint: true, layoutX: 10, layoutY: 8),
                Node(SquareNodeId, MapNodeType.Location, "crestfall-square", "The Crestfall Square", layoutX: 10, layoutY: 10),
                Node(SecretNodeId, MapNodeType.Location, "secret-location", "The Secret Cellar", isHidden: true, layoutX: 14, layoutY: 10),
                Node(MarketNodeId, MapNodeType.Location, "the-market", "The Market", layoutX: 12, layoutY: 10),
                Node(TempleNodeId, MapNodeType.Location, "the-temple", "The Temple", layoutX: 14, layoutY: 12),
                Node(ShrineNodeId, MapNodeType.Location, "the-shrine", "The Shrine", layoutX: 16, layoutY: 14),
                Node(
                    LockedGateNodeId,
                    MapNodeType.Location,
                    "sealed-gate",
                    "The Sealed Gate",
                    isHidden: true,
                    unlockType: "quest",
                    unlockKey: "sealed-passage",
                    layoutX: 8,
                    layoutY: 12),
                Node(VaultNodeId, MapNodeType.Location, "the-vault", "The Vault", layoutX: 6, layoutY: 14),
                Node(DeepPitNodeId, MapNodeType.Location, "deep-pit", "The Deep Pit", layoutX: 8, layoutY: 6),
                Node(CryptNodeId, MapNodeType.Location, "the-crypt", "The Crypt", layoutX: 6, layoutY: 4),
                Node(HiddenHollowNodeId, MapNodeType.Location, "the-hollow", "The Hollow", isHidden: true, layoutX: 16, layoutY: 6),
                Node(GroveNodeId, MapNodeType.Location, "the-grove", "The Grove", layoutX: 18, layoutY: 4),
                Node(LostIsleNodeId, MapNodeType.Location, "the-lost-isle", "The Lost Isle", layoutX: 20, layoutY: 20),
                Node(
                    ExitNodeId,
                    MapNodeType.ZoneExit,
                    "the-droveway",
                    "Road to The Droveway",
                    isExitPoint: true,
                    targetMapId: TargetZoneMapId,
                    targetNodeId: TargetEntryNodeId,
                    isHidden: exitDoorHidden,
                    layoutX: 10,
                    layoutY: 2,
                    unlockType: exitDoorHidden ? "quest" : null,
                    unlockKey: exitDoorHidden ? "sealed-passage" : null),
                Node(
                    MireExitNodeId,
                    MapNodeType.ZoneExit,
                    "grevenmire",
                    "Road to Grevenmire",
                    isExitPoint: true,
                    targetMapId: GrevenmireMapId,
                    targetNodeId: MireCrossingNodeId,
                    layoutX: 14,
                    layoutY: 2),
                Node(
                    RegionExitNodeId,
                    MapNodeType.RegionExit,
                    "varenmark",
                    "Road to Varenmark",
                    isExitPoint: true,
                    targetMapId: RegionMapId,
                    targetNodeId: RegionNodeId,
                    layoutX: 18,
                    layoutY: 2),
            ],
            [
                Edge(EntryNodeId, SquareNodeId),
                Edge(SquareNodeId, EntryNodeId),
                Edge(SquareNodeId, SecretNodeId),
                Edge(SquareNodeId, ExitNodeId),
                Edge(SquareNodeId, MireExitNodeId),
                Edge(SquareNodeId, RegionExitNodeId),
                // The in-zone chain, deliberately directed one way: Market → Temple exists, Temple → Market does not.
                // Market back to the square closes a cycle, so the search must terminate on its visited set.
                Edge(SquareNodeId, MarketNodeId),
                Edge(MarketNodeId, SquareNodeId),
                Edge(MarketNodeId, TempleNodeId),
                Edge(TempleNodeId, ShrineNodeId),
                // Two gated roads, each the only way to what stands behind it.
                Edge(SquareNodeId, LockedGateNodeId),
                Edge(LockedGateNodeId, VaultNodeId),
                Edge(SquareNodeId, DeepPitNodeId),
                Edge(DeepPitNodeId, CryptNodeId),
                Edge(SquareNodeId, HiddenHollowNodeId),
                Edge(HiddenHollowNodeId, GroveNodeId),
            ]);

    /// <summary>
    /// The far side of a border that is not at an entry node, so the walk ends on a location whose roster has to be
    /// keyed by the destination zone rather than by the group the caller arrived with.
    /// </summary>
    private static MapGraph GrevenmireGraph() =>
        new(
            GrevenmireMapId,
            MapType.Zone,
            "grevenmire",
            "Grevenmire",
            "A drowned lowland.",
            MireCrossingNodeId,
            [
                new MapNodeEntry(
                    MireCrossingNodeId,
                    GrevenmireMapId,
                    MapNodeType.Location,
                    "mire-crossing",
                    "The Mire Crossing",
                    "A causeway over black water.",
                    "place",
                    4,
                    4,
                    IsEntryPoint: true,
                    IsExitPoint: false,
                    TargetMapId: null,
                    TargetNodeId: null,
                    IsHidden: false,
                    UnlockType: null,
                    UnlockKey: null,
                    DiscoverThreshold: null,
                    SortOrder: 0),
            ],
            []);

    private static MapGraph TargetZoneGraph() =>
        new(
            TargetZoneMapId,
            MapType.Zone,
            "the-droveway",
            "The Droveway",
            "An old cattle track.",
            TargetEntryNodeId,
            [
                Node(TargetEntryNodeId, MapNodeType.EntryPoint, null, "Arrival", isEntryPoint: true, layoutX: 4, layoutY: 4),
            ],
            []);

    /// <summary>
    /// The far side of a zone border, carrying its own way back: the Droveway's row toward Crestfall leaves from the
    /// weathered waypost, so that is the location a character arriving from Crestfall walks in on.
    /// </summary>
    private static MapGraph DrovewayGraph(
        bool withRoadBack = true,
        bool roadHidden = false,
        bool arrivalHidden = false)
    {
        var arrival = Node(
            TargetEntryNodeId,
            MapNodeType.EntryPoint,
            null,
            "Arrival",
            isEntryPoint: true,
            isHidden: arrivalHidden,
            layoutX: 4,
            layoutY: 4,
            mapId: TargetZoneMapId);

        var road = Node(
            DrovewayRoadNodeId,
            MapNodeType.Location,
            "weathered-waypost",
            "The Weathered Waypost",
            isHidden: roadHidden,
            layoutX: 6,
            layoutY: 6,
            mapId: TargetZoneMapId);

        var wayBack = Node(
            DrovewayRoadBackDoorId,
            MapNodeType.ZoneExit,
            "crestfall",
            "Road to Crestfall",
            isExitPoint: true,
            targetMapId: ZoneMapId,
            targetNodeId: SquareNodeId,
            layoutX: 6,
            layoutY: 2,
            mapId: TargetZoneMapId);

        return new MapGraph(
            TargetZoneMapId,
            MapType.Zone,
            "the-droveway",
            "The Droveway",
            "An old cattle track.",
            TargetEntryNodeId,
            [arrival, road, wayBack],
            withRoadBack
                ? [Edge(road.Id, wayBack.Id, TargetZoneMapId, MapEdgeType.ExitToZone)]
                : []);
    }

    /// <summary>The region board Crestfall belongs to: one node, plus the marker that stands for the town.</summary>
    private static MapGraph RegionGraph() =>
        new(
            RegionMapId,
            MapType.Region,
            "varenmark",
            "Varenmark",
            "A wide river country.",
            RegionNodeId,
            [
                Node(RegionNodeId, MapNodeType.EntryPoint, "varenmark", "Varenmark", isEntryPoint: true, mapId: RegionMapId),
                Node(
                    "region:varenmark:zone:crestfall",
                    MapNodeType.Zone,
                    "crestfall",
                    "Crestfall",
                    targetMapId: ZoneMapId,
                    layoutX: 2,
                    layoutY: 2,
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
        int? layoutX = null,
        int? layoutY = null,
        string mapId = ZoneMapId,
        string? unlockType = null,
        string? unlockKey = null) =>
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
            UnlockType: unlockType ?? (isHidden ? "skill_check_passive" : null),
            UnlockKey: unlockKey,
            DiscoverThreshold: isHidden ? 5 : null,
            SortOrder: 0);

    private static MapEdgeEntry Edge(
        string fromNodeId,
        string toNodeId,
        string mapId = ZoneMapId,
        MapEdgeType edgeType = MapEdgeType.Walk) =>
        new(
            Guid.NewGuid(),
            mapId,
            fromNodeId,
            toNodeId,
            MapDirection.North,
            edgeType,
            Label: null,
            IsTraversable: true,
            IsHidden: false);
}
