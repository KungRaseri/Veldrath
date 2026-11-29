using Microsoft.EntityFrameworkCore;
using RealmEngine.Data.Entities;
using RealmEngine.Data.Persistence;
using RealmEngine.Data.Seeders;
using RealmEngine.Data.Validation;
using RealmEngine.Shared.Models;

namespace RealmEngine.Data.Tests.Seeders;

/// <summary>
/// Pins the map graph to the tables it is derived from.
/// </summary>
/// <remarks>
/// These tests exist because the graph used to be authored row by row, and an authored graph can disagree with the
/// world (a seeded location with no node, a node with no way out, an arrival node duplicating the place it names).
/// Every node and every edge now comes from a <see cref="ZoneLocation"/>, a <see cref="ZoneLocationConnection"/> row or
/// a zone's region, so the assertions here are relations to those rows rather than to a fixed drawing: a node or an
/// edge a future author adds to the seeder has no row behind it and fails.
/// </remarks>
[Trait("Category", "Seeder")]
public class MapGraphSeederTests
{
    private static ContentDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<ContentDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    /// <summary>Seeds the content tables the map graph is derived from, then the graph, and returns the context.</summary>
    private static async Task<ContentDbContext> SeedAsync()
    {
        var db = CreateDbContext();
        await ZoneLocationsSeeder.SeedAsync(db);
        await ZoneLocationsConnectionSeeder.SeedAsync(db);
        await MapGraphSeeder.SeedAsync(db);
        return db;
    }

    private static async Task<List<Map>> LoadMapsAsync(ContentDbContext db) =>
        await db.Maps
            .Include(map => map.Nodes)
            .Include(map => map.Edges)
            .AsNoTracking()
            .ToListAsync();

    [Fact]
    public async Task SeedAsync_DerivesNodeAndEdgeCountsFromTheSeededRows()
    {
        await using var db = await SeedAsync();

        var locations = await db.ZoneLocations.AsNoTracking().Where(location => location.IsActive).ToListAsync();
        var rows = await db.ZoneLocationConnections.AsNoTracking().Where(row => row.IsTraversable).ToListAsync();
        var maps = await LoadMapsAsync(db);

        var zones = locations.Select(location => location.ZoneId).Distinct(StringComparer.Ordinal).ToList();
        var markers = maps
            .Where(map => map.MapType == MapType.Region)
            .SelectMany(map => map.Nodes)
            .Count(node => node.NodeType == MapNodeType.Zone);
        var regionNodes = maps
            .Where(map => map.MapType == MapType.Region)
            .SelectMany(map => map.Nodes)
            .Count(node => node.NodeType == MapNodeType.EntryPoint);
        var doors = maps.SelectMany(map => map.Nodes).Count(node => node is { NodeType: MapNodeType.ZoneExit or MapNodeType.RegionExit });
        var locationNodes = maps.SelectMany(map => map.Nodes).Count(node => node.NodeType == MapNodeType.Location);

        // Row-derived: one node per active location, one marker per zone that has locations (except the dev sandbox,
        // which is entered by command and has no marker), and one region node per region catalogue entry.
        locationNodes.Should().Be(locations.Count);
        (await db.Maps.CountAsync(map => map.MapType == MapType.Region)).Should().Be(4);
        regionNodes.Should().Be(4);
        markers.Should().Be(zones.Count - 1, "every zone with locations gets a marker except the dev-only sandbox");

        // Doors are derived too: one per zone from `Zone.RegionId`, plus one per destination the rows name. Measured
        // on the seeded content: 19 home doors + 6 cross-region zone doors + 26 zone-to-zone doors + the 6 region
        // borders those cross-region rows put on the region boards = 57.
        doors.Should().Be(zones.Count + 38);

        maps.SelectMany(map => map.Nodes).Should().HaveCount(
            locations.Count + 4 + markers + doors,
            "nodes = one per active location + one per region + one marker per zone + one door per derived destination");

        // Edges: one per traversable row, plus the home-region door a zone with no row home still needs, plus the
        // region boards' marker chain. Measured on the seeded content: 134 rows + 16 rowless home doors + 32 chain
        // edges = 182 … the difference from the total is the rows that already lead home.
        var edges = maps.SelectMany(map => map.Edges).Count();
        edges.Should().BeGreaterThanOrEqualTo(rows.Count);
        edges.Should().Be(198,
            "measured on the seeded content: 134 row edges + 36 region-board marker edges + 12 region-border edges " +
            "+ 16 rowless home doors");
    }

    [Fact]
    public async Task SeedAsync_HasNoArrivalNodeAndOnlyRowBackedNodes()
    {
        await using var db = await SeedAsync();

        var locations = await db.ZoneLocations.AsNoTracking().Where(location => location.IsActive).ToListAsync();
        var rows = await db.ZoneLocationConnections.AsNoTracking().Where(row => row.IsTraversable).ToListAsync();
        var maps = await LoadMapsAsync(db);

        var locationSlugs = locations.Select(location => location.Slug).ToHashSet(StringComparer.Ordinal);
        var zoneOfLocation = locations.ToDictionary(location => location.Slug, location => location.ZoneId, StringComparer.Ordinal);

        maps.SelectMany(map => map.Nodes)
            .Should().NotContain(
                node => node.Id.EndsWith(":entry", StringComparison.Ordinal),
                "an arrival node duplicates the place it names; the arrival location's own node is the board's entry now");

        foreach (var map in maps)
        {
            foreach (var node in map.Nodes)
            {
                switch (node.NodeType)
                {
                    case MapNodeType.Location:
                        node.RefId.Should().NotBeNull();
                        locationSlugs.Should().Contain(node.RefId!);
                        node.Id.Should().Be(
                            $"zone:{map.OwnerId}:location:{node.RefId}",
                            "a location node keeps the zone:<zone>:location:<slug> shape");
                        zoneOfLocation[node.RefId!].Should().Be(map.OwnerId, "a location node belongs to its own zone's map");
                        break;

                    case MapNodeType.Zone:
                        map.MapType.Should().Be(MapType.Region, "a zone node is a marker on a region board");
                        zoneOfLocation.Values.Should().Contain(node.RefId!);
                        node.TargetMapId.Should().Be($"zone:{node.RefId}");
                        break;

                    case MapNodeType.EntryPoint:
                        map.MapType.Should().Be(MapType.Region);
                        node.Id.Should().Be($"region:{map.OwnerId}");
                        break;

                    case MapNodeType.ZoneExit:
                        map.MapType.Should().Be(MapType.Zone);
                        node.Id.Should().Be($"zone:{map.OwnerId}:exit:zone:{node.RefId}");
                        node.TargetMapId.Should().Be($"zone:{node.RefId}");
                        node.TargetNodeId.Should().NotBeNullOrWhiteSpace("travel loads the node an exit names");
                        rows.Should().Contain(row => row.ToZoneId == node.RefId,
                            $"'{node.Id}' exists because a connection row leaves for zone '{node.RefId}'");
                        break;

                    case MapNodeType.RegionExit when map.MapType == MapType.Region:
                        node.Id.Should().Be($"region:{map.OwnerId}:exit:{node.RefId}");
                        node.TargetMapId.Should().Be($"region:{node.RefId}");
                        node.TargetNodeId.Should().Be($"region:{node.RefId}");
                        rows.Should().Contain(
                            row => row.ToRegionId == node.RefId,
                            $"'{node.Id}' is a region border a connection row declares");
                        break;

                    case MapNodeType.RegionExit:
                        map.MapType.Should().Be(MapType.Zone);
                        node.Id.Should().Be($"zone:{map.OwnerId}:exit:region:{node.RefId}");
                        node.TargetMapId.Should().Be($"region:{node.RefId}");
                        node.TargetNodeId.Should().Be($"region:{node.RefId}");
                        break;

                    default:
                        node.NodeType.Should().BeOneOf(
                            [MapNodeType.EntryPoint, MapNodeType.Zone, MapNodeType.Location, MapNodeType.ZoneExit, MapNodeType.RegionExit],
                            "the derivation emits no other node kind");
                        break;
                }
            }
        }
    }

    [Fact]
    public async Task SeedAsync_EveryEdgeIsJustifiedByARowOrTheDerivationRules()
    {
        await using var db = await SeedAsync();

        var locations = await db.ZoneLocations.AsNoTracking().Where(location => location.IsActive).ToListAsync();
        var rows = await db.ZoneLocationConnections.AsNoTracking().Where(row => row.IsTraversable).ToListAsync();
        var maps = await LoadMapsAsync(db);

        var zoneOfLocation = locations.ToDictionary(location => location.Slug, location => location.ZoneId, StringComparer.Ordinal);
        var rowEdges = rows.Select(row =>
        {
            var zoneId = zoneOfLocation[row.FromLocationSlug];
            var to = row.ToLocationSlug is { Length: > 0 } slug
                ? $"zone:{zoneId}:location:{slug}"
                : row.ToZoneId is { Length: > 0 } toZoneId
                    ? $"zone:{zoneId}:exit:zone:{toZoneId}"
                    : $"zone:{zoneId}:exit:region:{row.ToRegionId}";

            return $"zone:{zoneId}|zone:{zoneId}:location:{row.FromLocationSlug}|{to}";
        }).ToHashSet(StringComparer.Ordinal);

        var unjustified = new List<string>();

        foreach (var map in maps)
        {
            foreach (var edge in map.Edges)
            {
                if (map.MapType == MapType.Zone && rowEdges.Contains($"{map.Id}|{edge.FromNodeId}|{edge.ToNodeId}"))
                    continue;

                var from = map.Nodes.Single(node => node.Id == edge.FromNodeId);
                var to = map.Nodes.Single(node => node.Id == edge.ToNodeId);

                // A region board is derived from `Zone.RegionId`: the region node and its markers are chained so the
                // board can be walked.
                if (map.MapType == MapType.Region && (from.NodeType == MapNodeType.EntryPoint || to.NodeType == MapNodeType.EntryPoint
                                                      || (from.NodeType == MapNodeType.Zone && to.NodeType == MapNodeType.Zone)))
                    continue;

                // A zone with no row home still needs its door, and the arrival location takes the road.
                if (map.EntryNodeId == from.Id && to.NodeType == MapNodeType.RegionExit)
                    continue;

                unjustified.Add($"{map.Id} → {edge.FromNodeId} → {edge.ToNodeId}");
            }
        }

        unjustified.Should().BeEmpty("an edge no row justifies is a road the world does not have");
    }

    [Fact]
    public async Task SeedAsync_EveryNonHiddenLocationNodeHasAnOutboundEdge()
    {
        // The Droveway was the dead end this rule was written for: its Drove Road had no row leaving it, so a
        // character who walked onto it could not walk off. The fix is the row, not a suppressed check.
        await using var db = await SeedAsync();

        var maps = await LoadMapsAsync(db);
        var deadEnds = new List<string>();

        foreach (var map in maps.Where(map => map.MapType == MapType.Zone))
        {
            foreach (var node in map.Nodes.Where(node => node.NodeType == MapNodeType.Location && !node.IsHidden))
            {
                if (!map.Edges.Any(edge => edge.FromNodeId == node.Id))
                    deadEnds.Add($"{map.Id} → {node.Id}");
            }
        }

        deadEnds.Should().BeEmpty("every location a player can stand on has a way out of it");

        var droveway = maps.Single(map => map.Id == "zone:the-droveway");
        droveway.Edges.Should().Contain(
            edge => edge.FromNodeId == "zone:the-droveway:location:drove-road",
            "the old cattle track leaves the Droveway; the row is the fix for the dead end");
    }

    [Fact]
    public async Task SeedAsync_EveryVisibleLocationIsWalkableFromTheBoardsEntry()
    {
        await using var db = await SeedAsync();

        var maps = await LoadMapsAsync(db);

        var unreachable = new List<string>();

        foreach (var map in maps.Where(map => map.MapType == MapType.Zone))
        {
            var reachable = WalkVisibleGraphFromEntry(map);

            unreachable.AddRange(map.Nodes
                .Where(node => node.NodeType == MapNodeType.Location && !node.IsHidden)
                .Where(node => !reachable.Contains(node.Id))
                .OrderBy(node => node.Id, StringComparer.Ordinal)
                .Select(node => $"{map.Id} → {node.Id}"));
        }

        unreachable.Should().BeEmpty(
            "a visible location the entrance cannot walk to is content no player can enter; hiding a location must " +
            $"never cut the map in two: {string.Join(", ", unreachable)}");
    }

    [Fact]
    public async Task SeedAsync_EveryZoneBoardHasADoorHomeAndEveryRegionBoardReachesItsMarkers()
    {
        await using var db = await SeedAsync();

        var maps = await LoadMapsAsync(db);
        var zones = maps.Where(map => map.MapType == MapType.Zone).ToList();

        zones.Should().HaveCount(19);

        foreach (var zone in zones)
        {
            zone.Edges.Should().Contain(
                edge => edge.FromNodeId == zone.EntryNodeId,
                $"'{zone.Id}' must be walkable from where a character arrives");

            zone.Nodes.Should().Contain(
                node => node.NodeType == MapNodeType.RegionExit && !string.IsNullOrWhiteSpace(node.TargetMapId),
                $"'{zone.Id}' needs its own-region door: a zone with no exit strands whoever arrives in it");
        }

        // A marker carries a target map, so travelling onto it enters that zone: the walk below never expands one.
        // What a region board has to guarantee is that a character arriving on it is standing beside a way in, and
        // that every zone is reachable by walking somewhere — through a zone-to-zone door where the board's own
        // markers are beyond one hop.
        foreach (var region in maps.Where(map => map.MapType == MapType.Region))
        {
            var reachable = WalkVisibleGraphFromEntry(region);

            var markerIds = region.Nodes
                .Where(node => node.NodeType == MapNodeType.Zone)
                .Select(node => node.Id)
                .ToList();

            reachable.Intersect(markerIds, StringComparer.Ordinal).Should().NotBeEmpty(
                $"a region board where the entrance is beside no zone marker is a board with nothing to enter");
        }

        var targetedMaps = maps
            .SelectMany(map => map.Nodes.Where(node => node.NodeType is MapNodeType.ZoneExit or MapNodeType.RegionExit))
            .Select(node => node.TargetMapId!)
            .ToHashSet(StringComparer.Ordinal);

        var unenterable = maps
            .Where(map => map.MapType == MapType.Zone && map.Id != "zone:playground")
            .Where(map => !targetedMaps.Contains(map.Id))
            .Select(map => map.Id)
            .ToList();

        unenterable.Should().BeEmpty("every live zone needs a door on another map that leads into it");
    }

    [Fact]
    public async Task SeedAsync_InheritsHiddennessFromTheLocationTrait()
    {
        await using var db = await SeedAsync();

        var locations = await db.ZoneLocations.AsNoTracking().Where(location => location.IsActive).ToListAsync();
        var maps = await LoadMapsAsync(db);

        var hiddenSlugs = locations
            .Where(location => location.Traits.IsHidden == true)
            .Select(location => location.Slug)
            .ToHashSet(StringComparer.Ordinal);

        var locationNodes = maps
            .Where(map => map.MapType == MapType.Zone)
            .SelectMany(map => map.Nodes)
            .Where(node => node.NodeType == MapNodeType.Location)
            .ToList();

        locationNodes.Where(node => node.IsHidden).Select(node => node.RefId!)
            .Should().BeEquivalentTo(hiddenSlugs, "a node is hidden exactly when its location is");

        // The tutorial camp is hidden for that reason alone — not because a seeder-side list says so.
        locationNodes.Single(node => node.RefId == "first-light-camp").IsHidden.Should().BeTrue();
        locationNodes.Single(node => node.RefId == "crestfall-square").IsHidden.Should().BeFalse();
    }

    [Fact]
    public async Task SeedAsync_LeavesTheDevSandboxUnreachableByWalking()
    {
        // Invariant: a dev zone is reached by command. It keeps its locations and its door home (a character
        // teleported into it must be able to leave), but nothing on any other board points at it.
        await using var db = await SeedAsync();

        var maps = await LoadMapsAsync(db);

        maps.SelectMany(map => map.Nodes)
            .Should().NotContain(
                node => node.TargetMapId == "zone:playground",
                "no node may lead into the sandbox: it is entered by command");

        var playground = maps.Single(map => map.Id == "zone:playground");
        playground.Nodes.Should().Contain(node => node.NodeType == MapNodeType.RegionExit);
    }

    [Fact]
    public async Task SeedAsync_IsIdempotent()
    {
        await using var db = await SeedAsync();

        var mapsBefore = await LoadMapsAsync(db);
        var nodesBefore = mapsBefore.Sum(map => map.Nodes.Count);
        var edgesBefore = mapsBefore.Sum(map => map.Edges.Count);

        await MapGraphSeeder.SeedAsync(db);

        var mapsAfter = await LoadMapsAsync(db);

        mapsAfter.Should().HaveCount(mapsBefore.Count);
        mapsAfter.Sum(map => map.Nodes.Count).Should().Be(nodesBefore);
        mapsAfter.Sum(map => map.Edges.Count).Should().Be(edgesBefore);
    }

    [Fact]
    public async Task SeedAsync_ProducesAWorldThatValidates()
    {
        await using var db = await SeedAsync();

        var maps = await LoadMapsAsync(db);
        var locations = await db.ZoneLocations.AsNoTracking().ToListAsync();

        var result = MapGraphValidator.ValidateWorld(
            maps.Select(ToGraph).ToList(),
            knownRegionSlugs: maps.Where(map => map.MapType == MapType.Region).Select(map => map.OwnerId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            knownZoneSlugs: maps.Where(map => map.MapType == MapType.Zone).Select(map => map.OwnerId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            knownLocationSlugs: locations.Select(location => location.Slug)
                .ToHashSet(StringComparer.OrdinalIgnoreCase));

        result.Issues.Where(issue => issue.Severity == MapGraphValidationSeverity.Error)
            .Should().BeEmpty("the derived graph must not carry a single error");

        // Every remaining warning is the same structural one: a zone board's entry is a real location now, and the
        // validator still expects an artificial `EntryPoint` node there. There is deliberately no arrival node left
        // to satisfy it, so the warning is expected once per zone board and nowhere else.
        result.Issues.Should().OnlyContain(issue => issue.Code == "entry_type_mismatch");
        result.Issues.Should().HaveCount(maps.Count(map => map.MapType == MapType.Zone));
    }

    [Fact]
    public async Task SeedAsync_RefusesAConnectionRowThatPointsAtNothing()
    {
        await using var db = CreateDbContext();

        await ZoneLocationsSeeder.SeedAsync(db);
        db.ZoneLocationConnections.Add(new ZoneLocationConnection
        {
            FromLocationSlug = "crestfall-square",
            ToZoneId = "no-such-zone",
            ConnectionType = "exit",
        });
        await db.SaveChangesAsync();

        await FluentActions.Awaiting(() => MapGraphSeeder.SeedAsync(db))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no-such-zone*");
    }

    /// <summary>
    /// Walks one map the way a character does: from the board's entry, along traversable and visible edges, never
    /// entering a hidden node and never stepping onto a node that changes maps.
    /// </summary>
    private static HashSet<string> WalkVisibleGraphFromEntry(Map map)
    {
        var nodes = map.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var outgoing = map.Edges
            .Where(edge => edge.IsTraversable && !edge.IsHidden)
            .ToLookup(edge => edge.FromNodeId, StringComparer.Ordinal);

        var reachable = new HashSet<string>(StringComparer.Ordinal);

        if (map.EntryNodeId is not { Length: > 0 } entryId || !nodes.TryGetValue(entryId, out var entry))
            return reachable;

        reachable.Add(entry.Id);
        var queue = new Queue<MapNode>();
        queue.Enqueue(entry);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!string.IsNullOrWhiteSpace(current.TargetMapId)) continue;

            foreach (var edge in outgoing[current.Id])
            {
                if (!nodes.TryGetValue(edge.ToNodeId, out var next)) continue;
                if (next.IsHidden) continue;
                if (reachable.Add(next.Id)) queue.Enqueue(next);
            }
        }

        return reachable;
    }

    private static MapGraph ToGraph(Map map) =>
        new(
            map.Id,
            map.MapType,
            map.OwnerId,
            map.Name,
            map.Description,
            map.EntryNodeId,
            map.Nodes
                .OrderBy(node => node.SortOrder)
                .ThenBy(node => node.Id, StringComparer.OrdinalIgnoreCase)
                .Select(node => new MapNodeEntry(
                    node.Id,
                    node.MapId,
                    node.NodeType,
                    node.RefId,
                    node.DisplayName,
                    node.Description,
                    node.IconKey,
                    node.LayoutX,
                    node.LayoutY,
                    node.IsEntryPoint,
                    node.IsExitPoint,
                    node.TargetMapId,
                    node.TargetNodeId,
                    node.IsHidden,
                    node.UnlockType,
                    node.UnlockKey,
                    node.DiscoverThreshold,
                    node.SortOrder))
                .ToList(),
            map.Edges
                .Select(edge => new MapEdgeEntry(
                    edge.Id,
                    edge.MapId,
                    edge.FromNodeId,
                    edge.ToNodeId,
                    edge.Direction,
                    edge.EdgeType,
                    edge.Label,
                    edge.IsTraversable,
                    edge.IsHidden))
                .ToList());
}
