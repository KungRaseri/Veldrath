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
    public async Task Handle_ReturnsError_WhenCharacterIsOnAnotherMap()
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
        result.ErrorMessage.Should().Contain("not on the requested map");
    }

    [Fact]
    public async Task Handle_ReturnsError_WhenThereIsNoDirectEdge()
    {
        var (handler, mapRepo, _, _, _, _, _, _) = MakeHandler();
        mapRepo.Setup(r => r.GetOutgoingEdgesAsync(
                ZoneMapId, SquareNodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await handler.Handle(
            new TravelToNodeHubCommand(CharacterId, ZoneMapId, EntryNodeId),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("no direct path");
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
        FakeEnemyInstanceStore? enemyStore = null)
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
            .ReturnsAsync(ZoneGraph());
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

    private static MapGraph ZoneGraph() =>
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
                Node(
                    ExitNodeId,
                    MapNodeType.ZoneExit,
                    "the-droveway",
                    "Road to The Droveway",
                    isExitPoint: true,
                    targetMapId: TargetZoneMapId,
                    targetNodeId: TargetEntryNodeId,
                    layoutX: 10,
                    layoutY: 2),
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
        string mapId = ZoneMapId) =>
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
            UnlockType: isHidden ? "skill_check_passive" : null,
            UnlockKey: null,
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
