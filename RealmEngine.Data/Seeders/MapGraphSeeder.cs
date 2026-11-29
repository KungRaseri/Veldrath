using Microsoft.EntityFrameworkCore;
using RealmEngine.Data.Entities;
using RealmEngine.Data.Persistence;
using RealmEngine.Shared.Models;

namespace RealmEngine.Data.Seeders;

/// <summary>
/// Seeds the map graph, deriving every node and every edge from the content tables.
/// </summary>
/// <remarks>
/// <para>
/// The graph is not authored: it is computed. A node exists because a zone location, a zone or a region exists, and
/// an edge exists because a <see cref="ZoneLocationConnection"/> row (or a zone's <c>RegionId</c>) connects two of
/// them. Nothing here is a hand-written row of nodes, so the map cannot disagree with the world: a location that is
/// seeded appears on its zone's board, and a road only exists when a connection row declares it.
/// </para>
/// <para>
/// The board each node lives on is fixed by the map model: a <see cref="MapEdge"/> connects two nodes of the same
/// map (<see cref="MapEdge.MapId"/>), and only a node's <see cref="MapNode.TargetMapId"/> crosses maps. So the
/// derivation produces the node kinds the world model has rows for, plus the door that leaves a zone:
/// </para>
/// <list type="bullet">
///   <item><description>
///     <c>region:&lt;region&gt;</c> — the region's own node, and the region board's entry point.
///   </description></item>
///   <item><description>
///     <c>region:&lt;region&gt;:zone:&lt;zone&gt;</c> — a zone marker on its region board, targeting the zone's map.
///     A dev-only zone has no marker: the sandbox is entered by command, never by walking.
///   </description></item>
///   <item><description>
///     <c>zone:&lt;zone&gt;:location:&lt;slug&gt;</c> — one per active <see cref="ZoneLocation"/>. Its <c>RefId</c>
///     stays the location slug so the per-character visibility rule keeps working, and its hidden-ness is inherited
///     from <c>Traits.IsHidden</c> rather than authored here. No separate arrival node exists: the zone's arrival
///     location <em>is</em> the board's entry point.
///   </description></item>
///   <item><description>
///     <c>zone:&lt;zone&gt;:exit:zone:&lt;zone&gt;</c> / <c>zone:&lt;zone&gt;:exit:region:&lt;region&gt;</c> — the
///     door a connection row leaves through. A zone's own-region door is derived from <c>Zone.RegionId</c>.
///   </description></item>
/// </list>
/// <para>
/// A zone's arrival location is the location a character wakes on when they arrive with no recorded position:
/// <c>Traits.IsTutorialStart</c>, else the zone's visible <c>Traits.SafeRespawn</c> location, else its first visible
/// location, else its first location. That is content, not authoring — the same columns the server already reads to
/// decide where a dead character wakes. It may itself be hidden (the tutorial camp is), because a character can be
/// placed on a hidden node they occupy.
/// </para>
/// <para>
/// A <em>door</em> is stricter: it lands on the first <em>visible</em> location, because
/// <c>TravelToNodeHubCommand</c> refuses a hidden destination the character has not discovered. Landing doors on the
/// tutorial camp made Crestfall one-way; the landing picker never chooses a hidden location while a visible one
/// exists.
/// </para>
/// <para>
/// This seeder is bootstrap-only: it returns as soon as <c>Maps</c> holds a row, exactly as before. An already-seeded
/// database keeps the graph it has until a reviewed, data-only migration patches it (see the map-graph entry in
/// <c>.github/agent-memory/engine-codebase.md</c>).
/// </para>
/// </remarks>
public static class MapGraphSeeder
{
    /// <summary>Seeds every map, node, and edge when the <c>Maps</c> table is empty (bootstrap-only).</summary>
    /// <param name="db">Content database context.</param>
    /// <exception cref="InvalidOperationException">
    /// A connection row names a location, zone, or region the content does not define. The row is the source of
    /// truth for the graph, so a row that points at nothing is reported instead of being dropped silently.
    /// </exception>
    public static async Task SeedAsync(ContentDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (await db.Maps.AnyAsync())
            return;

        var now = DateTimeOffset.UtcNow;

        var locations = await db.ZoneLocations.AsNoTracking()
            .Where(location => location.IsActive)
            .OrderBy(location => location.ZoneId)
            .ThenBy(location => location.Slug)
            .ToListAsync();

        var connections = await db.ZoneLocationConnections.AsNoTracking()
            .Where(connection => connection.IsTraversable)
            .ToListAsync();

        db.Maps.AddRange(Derive(now, locations, connections));
        await db.SaveChangesAsync();
    }

    /// <summary>Cardinal slots a node can hand out, in the order the derivation claims them.</summary>
    private static readonly MapDirection[] CardinalSlots =
        [MapDirection.East, MapDirection.South, MapDirection.West, MapDirection.North];

    /// <summary>A region the graph's boards are derived for.</summary>
    /// <param name="Id">Region slug, as <c>Region.Id</c> holds it.</param>
    /// <param name="Name">Display name.</param>
    /// <param name="Description">Board description.</param>
    private sealed record RegionSpec(string Id, string Name, string Description);

    /// <summary>A zone the graph's boards are derived for.</summary>
    /// <param name="Id">Zone slug, as <c>Zone.Id</c> holds it.</param>
    /// <param name="RegionId">The region the zone belongs to, as <c>Zone.RegionId</c> holds it.</param>
    /// <param name="Name">Display name.</param>
    /// <param name="Description">Board description.</param>
    /// <param name="IsDevOnly">True for a sandbox zone that is entered by command and has no marker on any board.</param>
    private sealed record ZoneSpec(string Id, string RegionId, string Name, string Description, bool IsDevOnly = false);

    /// <summary>
    /// The regions the graph is derived for. The content database has no region table — regions live in the server's
    /// world database — so the dimension the boards are built on travels with this seeder.
    /// </summary>
    private static readonly RegionSpec[] Regions =
    [
        new("varenmark", "Varenmark",
            "The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here."),
        new("greymoor", "Greymoor",
            "Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living."),
        new("saltcliff", "Saltcliff",
            "Sea cliffs battered by storm winds, home to sailors, smugglers, and the drowned remains of whatever stood here before them."),
        new("cinderplain", "Cinderplain",
            "A scorched expanse of ash and cooled lava, where fire-touched creatures and those who work the heat stake their claim."),
    ];

    /// <summary>
    /// The zones the graph is derived for, mirroring <c>Zone</c> rows in the server's world database (the content
    /// database has no zone table). <c>RegionId</c> is the column the derivation reads to place a zone's marker on a
    /// region board and to give the zone its door home; <c>IsDevOnly</c> is the sandbox flag, which keeps the
    /// playground off every board a player can walk.
    /// </summary>
    private static readonly ZoneSpec[] Zones =
    [
        // Varenmark
        new("crestfall", "varenmark", "Crestfall",
            "A prosperous crossroads market town where three old drove roads meet. Warm lanterns, merchant stalls, and the last comfortable beds for many miles."),
        new("the-droveway", "varenmark", "The Droveway",
            "An old cattle track heading north from Crestfall. Dry-stone walls, pastures gone to seed, and a quiet that feels like it is waiting for something."),
        new("ashlen-wood", "varenmark", "The Ashlen Wood",
            "Old-growth forest south of Crestfall. The light is wrong here. Animals behave strangely and old clearings refuse to grow back."),
        new("grevenmire", "varenmark", "Grevenmire",
            "Deep boggy country beyond the Ashlen Wood. Half-sunken ruins, fog that does not lift, and a hostility that feels personal."),
        new("the-halrow", "varenmark", "The Halrow",
            "A buried estate at the end of the Droveway, walls still standing but roof long collapsed. Something has lived in the cellars for a very long time."),
        new("drowning-pits", "varenmark", "The Drowning Pits",
            "Subterranean chambers beneath Grevenmire, half-flooded and ancient. Whatever built this was not building for humans."),

        // Greymoor
        new("aldenmere", "greymoor", "Aldenmere",
            "A grey-stoned waytown built atop old foundations, known for its mead, its mercenaries, and its many secrets."),
        new("pale-moor", "greymoor", "The Pale Moor",
            "Endless fog-blanketed moors where waymarks shift overnight and travellers learn quickly to trust local guides."),
        new("soddenfen", "greymoor", "Soddenfen",
            "A waterlogged fenland buzzing with plague insects and half-submerged ruins, avoided by all with good sense."),
        new("barrow-deeps", "greymoor", "The Barrow Deeps",
            "A sprawling underground burial network carved through the moorland, where ancestor-beasts guard relics older than the moor above them."),

        // Saltcliff
        new("tolvaren", "saltcliff", "Tolvaren",
            "A salt-caked port city clinging to the cliff face, its harbour full of storm-worn ships and bold-faced traders."),
        new("tidewrack-flats", "saltcliff", "The Tidewrack Flats",
            "Tide-scoured mudflats littered with shipwreck timber and kelp-draped bones, hunted by scavengers and wading predators."),
        new("saltcliff-heights", "saltcliff", "The Saltcliff Heights",
            "Wind-blasted clifftops above a sea that never settles, dotted with lighthouse ruins and contested by rival gull-rider clans."),
        new("sunken-name", "saltcliff", "The Sunken Name",
            "The drowned heart of a city no surviving record names, now a flooded ruin accessible only to the brave and the waterproofed."),

        // Cinderplain
        new("skarhold", "cinderplain", "Skarhold",
            "A forge-city built inside a dormant caldera, where the best smiths in Veldrath ply their trade under sulphur skies."),
        new("ashfields", "cinderplain", "The Ashfields",
            "Grey ash plains stretching to the horizon, dotted with fused obsidian trees and the scorched skulls of fallen armies."),
        new("smoldering-reach", "cinderplain", "The Smoldering Reach",
            "A cracked lava field where vents of superheated gas erupt without warning and heat-adapted predators hunt at dusk."),
        new("kaldrek-maw", "cinderplain", "The Maw",
            "A vast volcanic vent complex, lair of a fire-bound ancient and the final test of the worthy."),

        // Dev sandbox — entered by command only.
        new("playground", "varenmark", "Dev Playground",
            "An unreleased sandbox zone seeded with one representative location for every game mechanic. Not accessible to players.",
            IsDevOnly: true),
    ];

    /// <summary>Derives every board, node, and edge from the content rows.</summary>
    /// <param name="now">Timestamp stamped on every derived map.</param>
    /// <param name="locations">Active zone locations.</param>
    /// <param name="connections">Traversable zone location connections.</param>
    /// <returns>The derived maps, ready to be added to the context.</returns>
    private static List<Map> Derive(
        DateTimeOffset now,
        IReadOnlyList<ZoneLocation> locations,
        IReadOnlyList<ZoneLocationConnection> connections)
    {
        var locationsBySlug = locations.ToDictionary(location => location.Slug, StringComparer.Ordinal);
        var locationsByZone = locations
            .GroupBy(location => location.ZoneId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(location => location.Slug, StringComparer.Ordinal).ToList(),
                StringComparer.Ordinal);

        var zonesById = Zones.ToDictionary(zone => zone.Id, StringComparer.Ordinal);
        var regionsById = Regions.ToDictionary(region => region.Id, StringComparer.Ordinal);

        foreach (var zoneId in locationsByZone.Keys)
        {
            if (!zonesById.ContainsKey(zoneId))
            {
                throw new InvalidOperationException(
                    $"Zone locations exist for zone '{zoneId}', which the map graph's zone catalogue does not carry. " +
                    "Add the zone to MapGraphSeeder.Zones or fix the location's ZoneId.");
            }
        }

        ValidateConnections(connections, locationsBySlug, zonesById, regionsById);

        // An exit node has to name the node it lands on, so every zone's landing node is resolved once, up front. The
        // landing picker is visibility-first: a door that lands on a hidden node is a door the handler refuses until
        // its unlock is granted, and the tutorial camp's unlock never is.
        var landingNodeByZone = Zones
            .Where(zone => locationsByZone.ContainsKey(zone.Id))
            .ToDictionary(
                zone => zone.Id,
                zone => PickLanding(locationsByZone[zone.Id]) is { } landing
                    ? LocationNodeId(zone.Id, landing.Slug)
                    : null,
                StringComparer.Ordinal);

        // A connection row that leaves its zone for another region is the world's region border. It puts a door on
        // the source region's board, so the border is walkable from either side of the map change.
        var regionDoors = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);

        foreach (var row in connections)
        {
            if (row.ToRegionId is not { Length: > 0 } target) continue;

            var zone = zonesById[locationsBySlug[row.FromLocationSlug].ZoneId];
            if (string.Equals(target, zone.RegionId, StringComparison.Ordinal)) continue;

            if (!regionDoors.TryGetValue(zone.RegionId, out var targets))
            {
                targets = new SortedSet<string>(StringComparer.Ordinal);
                regionDoors[zone.RegionId] = targets;
            }

            targets.Add(target);
        }

        var maps = new List<Map>();

        foreach (var region in Regions)
            maps.Add(DeriveRegionMap(region, now, regionsById, regionDoors.GetValueOrDefault(region.Id)));

        foreach (var zone in Zones)
        {
            maps.Add(DeriveZoneMap(
                zone,
                now,
                locationsByZone.TryGetValue(zone.Id, out var zoneLocations) ? zoneLocations : [],
                connections,
                zonesById,
                regionsById,
                landingNodeByZone));
        }

        return maps;
    }

    /// <summary>Fails loudly on a connection row whose endpoints the content does not define.</summary>
    private static void ValidateConnections(
        IReadOnlyList<ZoneLocationConnection> connections,
        IReadOnlyDictionary<string, ZoneLocation> locationsBySlug,
        IReadOnlyDictionary<string, ZoneSpec> zonesById,
        IReadOnlyDictionary<string, RegionSpec> regionsById)
    {
        foreach (var connection in connections)
        {
            if (!locationsBySlug.TryGetValue(connection.FromLocationSlug, out var from))
            {
                throw new InvalidOperationException(
                    $"Zone location connection '{connection.FromLocationSlug}' names a location the content does not define.");
            }

            if (connection.ToLocationSlug is { Length: > 0 })
            {
                if (!locationsBySlug.TryGetValue(connection.ToLocationSlug, out var to))
                {
                    throw new InvalidOperationException(
                        $"Zone location connection '{connection.FromLocationSlug}' → '{connection.ToLocationSlug}' names a location the content does not define.");
                }

                if (!string.Equals(from.ZoneId, to.ZoneId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Zone location connection '{connection.FromLocationSlug}' → '{connection.ToLocationSlug}' crosses zones " +
                        $"('{from.ZoneId}' → '{to.ZoneId}'); a cross-zone road is a row naming ToZoneId, not a location.");
                }
            }

            if (connection.ToZoneId is { Length: > 0 } toZone && !zonesById.ContainsKey(toZone))
            {
                throw new InvalidOperationException(
                    $"Zone location connection '{connection.FromLocationSlug}' → zone '{toZone}' names a zone the map graph's catalogue does not carry.");
            }

            if (connection.ToRegionId is { Length: > 0 } toRegion && !regionsById.ContainsKey(toRegion))
            {
                throw new InvalidOperationException(
                    $"Zone location connection '{connection.FromLocationSlug}' → region '{toRegion}' names a region the map graph's catalogue does not carry.");
            }
        }
    }

    /// <summary>
    /// Derives one region board: the region's own node, and one marker per zone that belongs to it.
    /// </summary>
    /// <remarks>
    /// The markers are chained in slug order rather than hung off the region node as a star: the validator allows one
    /// edge per direction out of a node, so a board with more than four zones cannot hold a star. The chain runs both
    /// ways, so every marker is reachable from the region node and back.
    /// </remarks>
    private static Map DeriveRegionMap(
        RegionSpec region,
        DateTimeOffset now,
        IReadOnlyDictionary<string, RegionSpec> regionsById,
        SortedSet<string>? portalTargets)
    {
        var members = Zones
            .Where(zone => !zone.IsDevOnly && string.Equals(zone.RegionId, region.Id, StringComparison.Ordinal))
            .OrderBy(zone => zone.Id, StringComparer.Ordinal)
            .ToList();

        var map = new Map
        {
            Id = $"region:{region.Id}",
            MapType = MapType.Region,
            OwnerId = region.Id,
            Name = region.Name,
            Description = region.Description,
            EntryNodeId = $"region:{region.Id}",
            IsActive = true,
            Version = 1,
            UpdatedAt = now,
        };

        map.Nodes.Add(new MapNode
        {
            Id = map.EntryNodeId!,
            MapId = map.Id,
            NodeType = MapNodeType.EntryPoint,
            RefId = region.Id,
            DisplayName = region.Name,
            Description = region.Description,
            IconKey = "login",
            LayoutX = 0,
            LayoutY = 0,
            IsEntryPoint = true,
            SortOrder = 0,
        });

        var path = new List<string> { map.EntryNodeId! };

        foreach (var zone in members)
        {
            var index = path.Count;
            var node = new MapNode
            {
                Id = $"region:{region.Id}:zone:{zone.Id}",
                MapId = map.Id,
                NodeType = MapNodeType.Zone,
                RefId = zone.Id,
                DisplayName = zone.Name,
                Description = zone.Description,
                IconKey = "map",
                TargetMapId = $"zone:{zone.Id}",
                LayoutX = 2 + ((index % 3) * 2),
                LayoutY = (index / 3) * 2,
                SortOrder = index * 10,
            };

            map.Nodes.Add(node);
            path.Add(node.Id);
        }

        LinkPath(map, path, MapEdgeType.Walk);

        foreach (var target in portalTargets ?? [])
        {
            var destination = regionsById[target];
            var portalId = $"region:{region.Id}:exit:{target}";

            map.Nodes.Add(new MapNode
            {
                Id = portalId,
                MapId = map.Id,
                NodeType = MapNodeType.RegionExit,
                RefId = target,
                DisplayName = destination.Name,
                Description = destination.Description,
                IconKey = "public",
                LayoutX = 2 + ((map.Nodes.Count % 3) * 2),
                LayoutY = (map.Nodes.Count / 3) * 2,
                IsExitPoint = true,
                TargetMapId = $"region:{target}",
                TargetNodeId = $"region:{target}",
                SortOrder = 500 + (map.Nodes.Count * 10),
            });

            AddEdge(map, map.EntryNodeId!, portalId, MapEdgeType.ExitToRegion);
            AddEdge(map, portalId, map.EntryNodeId!, MapEdgeType.ExitToRegion);
        }

        return map;
    }

    /// <summary>Derives one zone board: one node per location, the zone's doors, and the edges the rows justify.</summary>
    private static Map DeriveZoneMap(
        ZoneSpec zone,
        DateTimeOffset now,
        IReadOnlyList<ZoneLocation> locations,
        IReadOnlyList<ZoneLocationConnection> connections,
        IReadOnlyDictionary<string, ZoneSpec> zonesById,
        IReadOnlyDictionary<string, RegionSpec> regionsById,
        IReadOnlyDictionary<string, string?> landingNodeByZone)
    {
        var map = new Map
        {
            Id = $"zone:{zone.Id}",
            MapType = MapType.Zone,
            OwnerId = zone.Id,
            Name = zone.Name,
            Description = zone.Description,
            IsActive = true,
            Version = 1,
            UpdatedAt = now,
        };

        var arrival = PickArrival(locations);
        if (arrival is not null)
            map.EntryNodeId = LocationNodeId(zone.Id, arrival.Slug);

        foreach (var location in locations)
        {
            var index = map.Nodes.Count;
            map.Nodes.Add(new MapNode
            {
                Id = LocationNodeId(zone.Id, location.Slug),
                MapId = map.Id,
                NodeType = MapNodeType.Location,
                RefId = location.Slug,
                DisplayName = location.DisplayName ?? location.Slug,
                Description = DescribeLocation(location, zone.Name),
                IconKey = "place",
                LayoutX = RingX(index, locations.Count),
                LayoutY = RingY(index, locations.Count),
                IsEntryPoint = ReferenceEquals(location, arrival),
                IsHidden = location.Traits.IsHidden == true,
                UnlockType = location.Traits.UnlockType,
                UnlockKey = location.Traits.UnlockKey,
                DiscoverThreshold = location.Traits.DiscoverThreshold,
                SortOrder = 10 + (index * 10),
            });
        }

        // Rows whose origin is one of this zone's locations. The slug set is the zone's own, so a row belonging to a
        // neighbouring zone is never drawn twice.
        var slugs = locations
            .Where(location => string.Equals(location.ZoneId, zone.Id, StringComparison.Ordinal))
            .Select(location => location.Slug)
            .ToHashSet(StringComparer.Ordinal);

        var rows = connections
            .Where(connection => slugs.Contains(connection.FromLocationSlug))
            .OrderBy(connection => connection.FromLocationSlug, StringComparer.Ordinal)
            .ThenBy(connection => connection.ToLocationSlug, StringComparer.Ordinal)
            .ThenBy(connection => connection.ToZoneId, StringComparer.Ordinal)
            .ThenBy(connection => connection.ToRegionId, StringComparer.Ordinal)
            .ToList();

        var doors = new Dictionary<(string Kind, string Target), string>();

        void AddDoor(string kind, string target)
        {
            var id = kind == "zone"
                ? $"zone:{zone.Id}:exit:zone:{target}"
                : $"zone:{zone.Id}:exit:region:{target}";

            var (displayName, description, iconKey, nodeType, targetMapId, targetNodeId) = kind == "zone"
                ? ($"Road to {zonesById[target].Name}", zonesById[target].Description, "exit_to_app",
                    MapNodeType.ZoneExit, $"zone:{target}", landingNodeByZone.GetValueOrDefault(target))
                : ($"Road to {regionsById[target].Name}", regionsById[target].Description, "public",
                    MapNodeType.RegionExit, $"region:{target}", $"region:{target}");

            var index = map.Nodes.Count;
            map.Nodes.Add(new MapNode
            {
                Id = id,
                MapId = map.Id,
                NodeType = nodeType,
                RefId = target,
                DisplayName = displayName,
                Description = description,
                IconKey = iconKey,
                LayoutX = RingX(index, locations.Count + 4),
                LayoutY = RingY(index, locations.Count + 4),
                IsExitPoint = true,
                TargetMapId = targetMapId,
                TargetNodeId = targetNodeId,
                SortOrder = 500 + (doors.Count * 10),
            });

            doors[(kind, target)] = id;
        }

        // The zone's own region is recorded on the zone row, not in a connection row: `Zone.RegionId` is what places
        // the marker on the region board and what gives the zone a way home.
        var homeRegion = regionsById[zone.RegionId];
        AddDoor("region", homeRegion.Id);
        var homeDoor = doors[("region", homeRegion.Id)];
        var homeDoorHasARow = false;

        foreach (var row in rows)
        {
            var fromNodeId = LocationNodeId(zone.Id, row.FromLocationSlug);

            if (row.ToLocationSlug is { Length: > 0 } toSlug)
            {
                AddEdge(map, fromNodeId, LocationNodeId(zone.Id, toSlug), MapEdgeType.Walk);
                continue;
            }

            if (row.ToZoneId is { Length: > 0 } toZone)
            {
                if (!doors.ContainsKey(("zone", toZone))) AddDoor("zone", toZone);
                AddEdge(map, fromNodeId, doors[("zone", toZone)], MapEdgeType.ExitToZone);
                continue;
            }

            if (row.ToRegionId is { Length: > 0 } toRegion)
            {
                if (!doors.ContainsKey(("region", toRegion))) AddDoor("region", toRegion);
                if (string.Equals(toRegion, zone.RegionId, StringComparison.Ordinal)) homeDoorHasARow = true;
                AddEdge(map, fromNodeId, doors[("region", toRegion)], MapEdgeType.ExitToRegion);
            }
        }

        // "A zone connects to its region": when no row leads home, the arrival location takes the road out. A zone
        // with no door at all is the one thing a board may not be — a character who arrives could never leave.
        if (!homeDoorHasARow && map.EntryNodeId is { Length: > 0 } entryNodeId)
            AddEdge(map, entryNodeId, homeDoor, MapEdgeType.ExitToRegion);

        return map;
    }

    /// <summary>The node id a zone's location is placed at.</summary>
    private static string LocationNodeId(string zoneId, string slug) => $"zone:{zoneId}:location:{slug}";

    /// <summary>Picks the location a character arriving in the zone stands on, as the board's entry.</summary>
    /// <remarks>
    /// Tutorial start first (it is where a new character wakes), then the zone's visible safe-respawn location, then
    /// its first visible location, then its first location. Every one of those is a content column the server already
    /// reads; nothing is authored here, so a zone whose respawn point moves moves its arrival with it.
    /// <para>
    /// This result may be hidden: the tutorial camp is. That is correct for a board's entry, because a character is
    /// <em>placed</em> there rather than walking in. Doors use <see cref="PickLanding"/> instead.
    /// </para>
    /// </remarks>
    private static ZoneLocation? PickArrival(IReadOnlyList<ZoneLocation> locations) =>
        locations.FirstOrDefault(location => location.Traits.IsTutorialStart == true)
        ?? locations.FirstOrDefault(location => location.Traits.SafeRespawn == true && location.Traits.IsHidden != true)
        ?? locations.FirstOrDefault(location => location.Traits.IsHidden != true)
        ?? locations.FirstOrDefault(location => location.Traits.SafeRespawn == true)
        ?? locations.FirstOrDefault();

    /// <summary>Picks the location a door into the zone lands on: a place any character may enter.</summary>
    /// <remarks>
    /// Never a hidden location while a visible one exists. <c>TravelToNodeHubCommand</c> refuses a hidden destination
    /// unless the character holds its unlock, and the tutorial camp's unlock is never granted — so landing Crestfall's
    /// doors on the camp made the starter town one-way. A hidden location is only the fallback when the whole zone is
    /// hidden, where there is no enterable alternative to pick.
    /// </remarks>
    private static ZoneLocation? PickLanding(IReadOnlyList<ZoneLocation> locations) =>
        locations.FirstOrDefault(location => location.Traits.SafeRespawn == true && location.Traits.IsHidden != true)
        ?? locations.FirstOrDefault(location => location.Traits.IsHidden != true)
        ?? locations.FirstOrDefault();

    /// <summary>The location's map description, derived from the location and its zone.</summary>
    private static string DescribeLocation(ZoneLocation location, string zoneName)
    {
        var name = location.DisplayName ?? location.Slug;

        // "The Maw" mid-sentence takes a lower-case article: "The Maw Descent in the Maw."
        var inZone = zoneName.StartsWith("The ", StringComparison.Ordinal)
            ? $"the {zoneName[4..]}"
            : zoneName;

        var text = $"{name} in {inZone}.";

        if (location.Traits.IsHidden != true)
            return text;

        var gate = string.IsNullOrWhiteSpace(location.Traits.UnlockType)
            ? string.Empty
            : $" Unlock: {location.Traits.UnlockType}.";

        return $"{text} Hidden until discovered.{gate}";
    }

    /// <summary>Chains a list of node ids as a two-way walk.</summary>
    private static void LinkPath(Map map, IReadOnlyList<string> path, MapEdgeType edgeType)
    {
        for (var index = 0; index < path.Count - 1; index++)
        {
            AddEdge(map, path[index], path[index + 1], edgeType);
            AddEdge(map, path[index + 1], path[index], edgeType);
        }
    }

    /// <summary>Adds one directed edge, claiming the next free cardinal slot on the origin node.</summary>
    /// <remarks>
    /// The validator allows one edge per direction out of a node, so the direction is a placement detail rather than
    /// authored content: the derivation claims the first free slot. An exhausted node is a programming error in the
    /// derivation (more than four roads out of one place), never a content problem, and it is reported as such.
    /// </remarks>
    private static void AddEdge(Map map, string fromNodeId, string toNodeId, MapEdgeType edgeType)
    {
        if (map.Edges.Any(edge =>
                string.Equals(edge.FromNodeId, fromNodeId, StringComparison.Ordinal) &&
                string.Equals(edge.ToNodeId, toNodeId, StringComparison.Ordinal) &&
                edge.EdgeType == edgeType))
        {
            return;
        }

        var used = map.Edges
            .Where(edge => string.Equals(edge.FromNodeId, fromNodeId, StringComparison.Ordinal))
            .Select(edge => edge.Direction)
            .ToHashSet();

        MapDirection? direction = null;

        foreach (var slot in CardinalSlots)
        {
            if (used.Contains(slot)) continue;
            direction = slot;
            break;
        }

        if (direction is null)
        {
            throw new InvalidOperationException(
                $"Node '{fromNodeId}' on map '{map.Id}' has all four cardinal directions taken; a node cannot carry more than four roads. " +
                "Split the roads over more locations in ZoneLocationsConnectionSeeder rather than adding a fifth here.");
        }

        map.Edges.Add(new MapEdge
        {
            Id = Guid.NewGuid(),
            MapId = map.Id,
            FromNodeId = fromNodeId,
            ToNodeId = toNodeId,
            Direction = direction.Value,
            EdgeType = edgeType,
            // Labels are authoring metadata and the connection table has no label column to derive one from: the old
            // hand-written graph carried names like `field-track`, and inventing them here would be authored content
            // again. Nothing in the player map renders an edge label (Foundry edits them), so the derivation leaves
            // the column empty until a row can justify a value. `ConnectionType` is a road's character, not a name.
            Label = null,
            IsTraversable = true,
            IsHidden = false,
        });
    }

    /// <summary>Horizontal offset of the node at <paramref name="index"/> on a ring of <paramref name="count"/>.</summary>
    private static int RingX(int index, int count) =>
        count <= 1 ? 0 : (int)Math.Round(Math.Cos(2 * Math.PI * index / count) * Math.Max(4, count));

    /// <summary>Vertical offset of the node at <paramref name="index"/> on a ring of <paramref name="count"/>.</summary>
    private static int RingY(int index, int count) =>
        count <= 1 ? 0 : (int)Math.Round(Math.Sin(2 * Math.PI * index / count) * Math.Max(4, count));
}
