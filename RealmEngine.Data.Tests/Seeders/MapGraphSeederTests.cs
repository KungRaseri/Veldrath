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

        // Edges: one per traversable row on the zone board it leaves, plus the home-region door a zone with no row
        // home still needs, plus the region boards' marker chain and the borders the cross-region rows declare.
        // Measured on the seeded content: 134 row edges + 36 region-board chain edges (varenmark 12 + greymoor 8 +
        // saltcliff 8 + cinderplain 8) + 12 region-border edges (6 cross-region rows, two directions each) + 16
        // rowless home doors = 198.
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

        // The region each zone's marker sits on: `Zone.RegionId` as the region boards show it. The dev sandbox has no
        // marker, and it has no cross-region row either, so its absence is not a hole here.
        var zoneRegion = maps
            .Where(map => map.MapType == MapType.Region)
            .SelectMany(map => map.Nodes
                .Where(node => node.NodeType == MapNodeType.Zone)
                .Select(node => (ZoneId: node.RefId!, map.OwnerId)))
            .ToDictionary(entry => entry.ZoneId, entry => entry.OwnerId, StringComparer.Ordinal);

        // A region board's marker chain is entry → first marker → … in SortOrder, walked both ways.
        var chainEdges = new HashSet<(string MapId, string From, string To)>();
        foreach (var region in maps.Where(map => map.MapType == MapType.Region))
        {
            var path = new List<string> { region.EntryNodeId! };
            path.AddRange(region.Nodes
                .Where(node => node.NodeType == MapNodeType.Zone)
                .OrderBy(node => node.SortOrder)
                .Select(node => node.Id));

            for (var index = 0; index < path.Count - 1; index++)
            {
                chainEdges.Add((region.Id, path[index], path[index + 1]));
                chainEdges.Add((region.Id, path[index + 1], path[index]));
            }
        }

        // A border the rows declare puts an entry↔portal pair on the source region's board, in both directions.
        var borderEdges = new HashSet<(string MapId, string From, string To)>();
        foreach (var row in rows.Where(row => row.ToRegionId is { Length: > 0 }))
        {
            if (!zoneRegion.TryGetValue(zoneOfLocation[row.FromLocationSlug], out var sourceRegion)) continue;
            if (string.Equals(row.ToRegionId, sourceRegion, StringComparison.Ordinal)) continue;

            var regionMapId = $"region:{sourceRegion}";
            var regionNodeId = $"region:{sourceRegion}";
            var portalId = $"region:{sourceRegion}:exit:{row.ToRegionId}";
            borderEdges.Add((regionMapId, regionNodeId, portalId));
            borderEdges.Add((regionMapId, portalId, regionNodeId));
        }

        // A zone with no row leading to its own region still needs its way home; the entry location takes that road.
        // The derivation only ever adds that edge for the zone's own-region door, so "entry → RegionExit with no row
        // from this zone to that region" is exact — including the marker-less dev sandbox.
        var zoneRegionsWithARow = rows
            .Where(row => row.ToRegionId is { Length: > 0 })
            .Select(row => (Zone: zoneOfLocation[row.FromLocationSlug], Region: row.ToRegionId!))
            .ToHashSet();

        var rowlessHomeEdges = maps
            .Where(map => map.MapType == MapType.Zone)
            .SelectMany(map => map.Nodes
                .Where(node => node.NodeType == MapNodeType.RegionExit)
                .Where(node => !zoneRegionsWithARow.Contains((map.OwnerId, node.RefId!)))
                .Select(node => (MapId: map.Id, From: map.EntryNodeId!, node.Id)))
            .ToHashSet();

        var unjustified = new List<string>();

        foreach (var map in maps)
        {
            foreach (var edge in map.Edges)
            {
                if (map.MapType == MapType.Zone && rowEdges.Contains($"{map.Id}|{edge.FromNodeId}|{edge.ToNodeId}"))
                    continue;

                if (chainEdges.Contains((map.Id, edge.FromNodeId, edge.ToNodeId)))
                    continue;

                if (borderEdges.Contains((map.Id, edge.FromNodeId, edge.ToNodeId)))
                    continue;

                if (rowlessHomeEdges.Contains((map.Id, edge.FromNodeId, edge.ToNodeId)))
                    continue;

                unjustified.Add($"{map.Id} → {edge.FromNodeId} → {edge.ToNodeId}");
            }
        }

        unjustified.Should().BeEmpty("an edge no row justifies is a road the world does not have");
    }

    [Fact]
    public async Task SeedAsync_EveryDoorLandsOnANodeAnyCharacterMayStandOn()
    {
        // The failure this pins: with the tutorial camp first in PickArrival, the camp became every Crestfall door's
        // landing node, and TravelToNodeHubCommand refuses a hidden destination without its unlock — so the starter
        // town was one-way. A door has to name a node a character with no unlocks can enter.
        await using var db = await SeedAsync();

        var maps = await LoadMapsAsync(db);
        var mapsById = maps.ToDictionary(map => map.Id, StringComparer.Ordinal);
        var failures = new List<string>();

        foreach (var map in maps)
        {
            foreach (var door in map.Nodes.Where(node => node.NodeType is MapNodeType.ZoneExit or MapNodeType.RegionExit))
            {
                if (door.TargetMapId is not { Length: > 0 } targetMapId)
                {
                    failures.Add($"{door.Id} names no target map");
                    continue;
                }

                if (!mapsById.TryGetValue(targetMapId, out var targetMap))
                {
                    failures.Add($"{door.Id} targets map '{targetMapId}', which does not exist");
                    continue;
                }

                var targetNodeId = string.IsNullOrWhiteSpace(door.TargetNodeId)
                    ? targetMap.EntryNodeId
                    : door.TargetNodeId;

                var target = targetMap.Nodes.FirstOrDefault(node =>
                    string.Equals(node.Id, targetNodeId, StringComparison.OrdinalIgnoreCase));

                if (target is null)
                {
                    failures.Add($"{door.Id} targets node '{targetNodeId}' on '{targetMapId}', which does not exist");
                    continue;
                }

                if (target.IsHidden)
                    failures.Add($"{door.Id} lands on hidden node '{target.Id}'");
            }

            if (map.MapType != MapType.Zone) continue;

            // A board entry may be hidden (the tutorial camp is): a character is placed there, never walks in. The
            // doors that walk in are the nodes checked above, and those must be visible.
            var entry = map.Nodes.FirstOrDefault(node =>
                string.Equals(node.Id, map.EntryNodeId, StringComparison.OrdinalIgnoreCase));

            if (entry is null)
                failures.Add($"{map.Id} has no entry node");
        }

        failures.Should().BeEmpty(
            "a door lands where a character must be able to stand: a hidden target without an unlock is a wall, " +
            $"not a door ({string.Join(", ", failures)})");

        // The specific regression: every crestfall door lands on the square, and the camp keeps its one-way road out.
        maps.SelectMany(map => map.Nodes)
            .Where(node => node.NodeType == MapNodeType.ZoneExit && node.RefId == "crestfall")
            .Should().NotBeEmpty()
            .And.OnlyContain(node => node.TargetNodeId == "zone:crestfall:location:crestfall-square");

        maps.Single(map => map.Id == "zone:crestfall").Edges.Should().Contain(
            edge => edge.FromNodeId == "zone:crestfall:location:first-light-camp"
                && edge.ToNodeId == "zone:crestfall:location:crestfall-square",
            "the tutorial character staged on the hidden camp still needs the road into town");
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

        // Nothing is expected: a zone board's entry is the visible location a character arrives on, and once the
        // entry is validated as a role rather than a node kind there is no warning left to carry. The world rule
        // that needs a live map to report (a live zone no door reaches) is not armed here — `liveMapIds` is not
        // supplied, which is the normal state of a graph being authored.
        result.Issues.Should().BeEmpty("the derived graph is clean: no errors and no warnings");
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
