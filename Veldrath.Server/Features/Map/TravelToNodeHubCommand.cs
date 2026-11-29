using MediatR;
using Microsoft.Extensions.Logging;
using RealmEngine.Data.Validation;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;
using Veldrath.Server.Data.Entities;
using Veldrath.Server.Data.Repositories;
using Veldrath.Server.Features.Zones;
using ZoneEntity = Veldrath.Server.Data.Entities.Zone;

namespace Veldrath.Server.Features.Map;

/// <summary>
/// Walks a character to any node of the derived map graph — across one board or several — along a route of
/// legal edges, or through an exit node to the node the arrival rule lands them on.
/// </summary>
/// <param name="CharacterId">Character performing the travel.</param>
/// <param name="MapId">Map containing the selected node.</param>
/// <param name="NodeId">Selected destination node.</param>
/// <param name="ZoneGroup">
/// SignalR group the caller's connection is currently scoped to. The arrival's scope is derived from the
/// destination zone, so this is relied on only when the destination zone row cannot be read.
/// </param>
public record TravelToNodeHubCommand(
    Guid CharacterId,
    string MapId,
    string NodeId,
    string ZoneGroup = "")
    : IRequest<TravelToNodeHubResult>;

/// <summary>Result returned by <see cref="TravelToNodeHubCommandHandler"/>.</summary>
public record TravelToNodeHubResult
{
    /// <summary>Gets a value indicating whether the character moved.</summary>
    public bool Success { get; init; }

    /// <summary>Gets the failure reason when <see cref="Success"/> is <see langword="false"/>.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Gets the map the character occupies after the action.</summary>
    public string? MapId { get; init; }

    /// <summary>Gets the node the character occupies after the action.</summary>
    public string? NodeId { get; init; }

    /// <summary>Gets the node type at the destination, such as <c>Location</c> or <c>EntryPoint</c>.</summary>
    public string? NodeType { get; init; }

    /// <summary>Gets whether the action crossed into another map.</summary>
    public bool MapChanged { get; init; }

    /// <summary>Gets a human-readable outcome message.</summary>
    public string? Message { get; init; }

    /// <summary>
    /// Gets the ordered node ids the journey walked, from the character's current node to the node they landed on:
    /// a one-hop walk has two entries, and a crossing appends the node the arrival rule lands them on. Re-entering
    /// the node the character already occupies is the one-entry case — the journey never left it. A route carried by
    /// the graph therefore answers "which way did I come" without a second round trip.
    /// </summary>
    public IReadOnlyList<string> Path { get; init; } = [];

    /// <summary>Gets the zone the character is in after the action, or <see langword="null"/> on a region map.</summary>
    public string? ZoneId { get; init; }

    /// <summary>Gets the region the character is in after the action.</summary>
    public string? RegionId { get; init; }

    /// <summary>Gets the location slug when the destination is a <c>Location</c> node.</summary>
    public string? LocationSlug { get; init; }

    /// <summary>
    /// Gets the node the destination *declared* as this hop's arrival — the exit node's target, or the destination
    /// map's entry node — which is where the character would have stood before the edge-location rule. It equals
    /// <see cref="NodeId"/> whenever no road was resolved, so a client that highlighted the declared arrival keeps a
    /// node to highlight.
    /// </summary>
    public string? ArrivalNodeId { get; init; }

    /// <summary>
    /// Gets the location the character landed on because its own road leaves toward the map they came from, or
    /// <see langword="null"/> when the landing is the declared arrival (a region board, a one-way road into the
    /// zone, or a road this character may not see).
    /// </summary>
    public string? EdgeLocationSlug { get; init; }

    /// <summary>
    /// Gets the SignalR group the character is now scoped to. It equals the shared zone scope for a public
    /// location, and the run's own scope when the location is instanced, so the hub knows whether to move
    /// the connection between groups.
    /// </summary>
    public string? ZoneGroup { get; init; }

    /// <summary>
    /// Gets the instance run the character is now inside, or <see langword="null"/> for the shared zone.
    /// </summary>
    public Guid? ZoneInstanceId { get; init; }

    /// <summary>
    /// Gets the rooms this run has already cleared. Empty for a public arrival, so the client can render
    /// "what is left here" without a second call.
    /// </summary>
    public IReadOnlyList<string> ClearedLocations { get; init; } = [];

    /// <summary>Gets the location's content type key, such as <c>locations</c> or <c>dungeons</c>.</summary>
    public string? LocationTypeKey { get; init; }

    /// <summary>Gets a value indicating whether the arrived location is a dungeon room.</summary>
    public bool IsDungeonLocation { get; init; }

    /// <summary>Gets a value indicating whether entering the location should create a private copy for the party.</summary>
    public bool IsInstanced { get; init; }

    /// <summary>Gets a value indicating whether a dead character in this zone resurrects at this location.</summary>
    public bool IsSafeRespawn { get; init; }

    /// <summary>Gets the level this place expects, or <see langword="null"/> when it sets no expectation.</summary>
    public int? RecommendedLevel { get; init; }

    /// <summary>Gets the arriving character's level, so the client can render the comparison.</summary>
    public int YourLevel { get; init; }

    /// <summary>
    /// Gets the advisory wording for a character below <see cref="RecommendedLevel"/>, or <see langword="null"/>.
    /// It is a warning, never a refusal: the character has already arrived.
    /// </summary>
    public string? LevelWarning { get; init; }

    /// <summary>Gets hidden locations newly discovered by the passive skill-check sweep.</summary>
    public IReadOnlyList<ZoneLocationEntry> PassiveDiscoveries { get; init; } = [];

    /// <summary>Gets the live enemies present at the arrived location.</summary>
    public IReadOnlyList<SpawnedEnemySummary> SpawnedEnemies { get; init; } = [];

    /// <summary>
    /// Gets content problems that affected this arrival — for example a spawn pool that references no known actors.
    /// Surface them to the player; they mean an operator has content to fix.
    /// </summary>
    public IReadOnlyList<string> ContentWarnings { get; init; } = [];
}

/// <summary>
/// Handles <see cref="TravelToNodeHubCommand"/> by validating the selected node against the
/// current map graph, resolving exit destinations, persisting the new map/node on both the
/// character and active session, and running zone arrival effects (passive discovery and rosters).
/// </summary>
public class TravelToNodeHubCommandHandler
    : IRequestHandler<TravelToNodeHubCommand, TravelToNodeHubResult>
{
    private const string PassiveCheckType = "skill_check_passive";

    private readonly IMapGraphRepository _mapRepo;
    private readonly ICharacterRepository _characterRepo;
    private readonly ICharacterUnlockedLocationRepository _unlockedRepo;
    private readonly IPlayerSessionRepository _sessionRepo;
    private readonly IZoneRepository _zoneRepo;
    private readonly IZoneLocationRepository _locationRepo;
    private readonly LocationRosterReader _rosters;
    private readonly IZoneInstanceService _instances;
    private readonly ILogger<TravelToNodeHubCommandHandler> _logger;

    /// <summary>Initializes a new instance of <see cref="TravelToNodeHubCommandHandler"/>.</summary>
    /// <param name="mapRepo">Map graph repository.</param>
    /// <param name="characterRepo">Character repository.</param>
    /// <param name="unlockedRepo">Character discovery repository.</param>
    /// <param name="sessionRepo">Active player-session repository.</param>
    /// <param name="zoneRepo">Zone catalog repository used to resolve the destination region.</param>
    /// <param name="locationRepo">Zone-location repository used for discovery and rosters.</param>
    /// <param name="rosters">Reader that returns the destination's live roster, spawning it on first contact.</param>
    /// <param name="instances">Instance-run service, used when the destination location is instanced.</param>
    /// <param name="logger">Logger for diagnostic output.</param>
    public TravelToNodeHubCommandHandler(
        IMapGraphRepository mapRepo,
        ICharacterRepository characterRepo,
        ICharacterUnlockedLocationRepository unlockedRepo,
        IPlayerSessionRepository sessionRepo,
        IZoneRepository zoneRepo,
        IZoneLocationRepository locationRepo,
        LocationRosterReader rosters,
        IZoneInstanceService instances,
        ILogger<TravelToNodeHubCommandHandler> logger)
    {
        _mapRepo = mapRepo;
        _characterRepo = characterRepo;
        _unlockedRepo = unlockedRepo;
        _sessionRepo = sessionRepo;
        _zoneRepo = zoneRepo;
        _locationRepo = locationRepo;
        _rosters = rosters;
        _instances = instances;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<TravelToNodeHubResult> Handle(
        TravelToNodeHubCommand request,
        CancellationToken cancellationToken)
    {
        if (request.CharacterId == Guid.Empty)
            return Fail("Character ID cannot be empty");
        if (string.IsNullOrWhiteSpace(request.MapId))
            return Fail("Map ID cannot be empty");
        if (string.IsNullOrWhiteSpace(request.NodeId))
            return Fail("Node ID cannot be empty");

        var character = await _characterRepo.GetByIdAsync(request.CharacterId, cancellationToken);
        if (character is null)
            return Fail($"Character '{request.CharacterId}' was not found");

        var map = await _mapRepo.GetMapAsync(request.MapId, cancellationToken);
        if (map is null)
            return Fail($"Map '{request.MapId}' was not found");

        // The journey starts where the character stands, which is not necessarily the board they asked for: a
        // destination two boards away is a route, not a refusal. Without a recorded position the requested board's
        // entry node is where the character is placed, exactly as before.
        var originMap = map;
        if (!string.IsNullOrWhiteSpace(character.CurrentMapId) &&
            !string.Equals(character.CurrentMapId, map.Id, StringComparison.OrdinalIgnoreCase))
        {
            var standingOn = await _mapRepo.GetMapAsync(character.CurrentMapId, cancellationToken);
            if (standingOn is null)
                return Fail($"Character's current map '{character.CurrentMapId}' was not found");

            originMap = standingOn;
        }

        var currentNodeId = string.IsNullOrWhiteSpace(character.CurrentNodeId)
            ? originMap.EntryNodeId
            : character.CurrentNodeId;

        if (string.IsNullOrWhiteSpace(currentNodeId))
            return Fail("Character has no valid position on this map");

        var currentNode = FindNode(originMap, currentNodeId);
        if (currentNode is null)
            return Fail($"Current node '{currentNodeId}' does not exist on map '{originMap.Id}'");

        var selectedNode = FindNode(map, request.NodeId);
        if (selectedNode is null)
            return Fail($"Node '{request.NodeId}' does not exist on map '{map.Id}'");

        var unlockedSlugs = await _unlockedRepo.GetUnlockedSlugsAsync(
            request.CharacterId,
            cancellationToken);

        // A door is a destination like any other, and its own gate is the one the character would face standing on
        // it. The route exempts the requested node from the passage rule and the arrival below gates the node the
        // crossing *lands* on, so without this a hidden door would be walked through and only the far side judged —
        // its IsHidden/UnlockType never consulted. A plain location destination keeps that arrival check, which is
        // what still lets a character walk back to the staged camp they were placed on.
        if (!string.IsNullOrWhiteSpace(selectedNode.TargetMapId) &&
            !TravelRoutePlanner.IsVisible(selectedNode, unlockedSlugs, currentNode.Id))
        {
            return Fail(DescribeUnreachableDestination(selectedNode));
        }

        if (string.IsNullOrWhiteSpace(selectedNode.TargetMapId) &&
            string.Equals(originMap.Id, map.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(selectedNode.Id, currentNode.Id, StringComparison.OrdinalIgnoreCase))
        {
            // Re-entering where you already stand is a real case — the party action does it — so this
            // branch reports the same facts as an arrival rather than a bare acknowledgement.
            var hereZoneId = map.MapType == MapType.Zone ? map.OwnerId : null;
            var hereZone = string.IsNullOrWhiteSpace(hereZoneId) ? null : await _zoneRepo.GetByIdAsync(hereZoneId);
            var hereLocationSlug = selectedNode.NodeType == MapNodeType.Location ? selectedNode.RefId : null;
            var hereLocation = string.IsNullOrWhiteSpace(hereLocationSlug)
                ? null
                : await _locationRepo.GetBySlugAsync(hereLocationSlug);
            var (hereRecommended, hereWarning) = EvaluateGate(character.Level, hereLocation, hereZone);
            var (hereInstanceId, hereGroup) = await ResolveScopeAsync(
                hereZoneId,
                hereZone,
                hereLocation,
                request.ZoneGroup,
                request.CharacterId,
                character.DifficultyMode,
                cancellationToken);

            return new TravelToNodeHubResult
            {
                Success = true,
                MapId = map.Id,
                NodeId = selectedNode.Id,
                NodeType = selectedNode.NodeType.ToString(),
                MapChanged = false,
                Message = $"Already at {selectedNode.DisplayName}.",
                Path = [selectedNode.Id],
                ZoneId = hereZoneId,
                LocationSlug = hereLocationSlug,
                ArrivalNodeId = selectedNode.Id,
                ZoneGroup = hereGroup,
                ZoneInstanceId = hereInstanceId,
                LocationTypeKey = hereLocation?.TypeKey,
                IsDungeonLocation = string.Equals(hereLocation?.TypeKey, "dungeons", StringComparison.OrdinalIgnoreCase),
                IsInstanced = hereLocation?.IsInstanced ?? false,
                IsSafeRespawn = hereLocation?.IsSafeRespawn ?? false,
                RecommendedLevel = hereRecommended,
                YourLevel = character.Level,
                LevelWarning = hereWarning,
            };
        }

        // One route, from where the character stands to the node they asked for. A single hop is the degenerate case
        // of the same search: the planner follows the graph's traversable edges in their declared direction and
        // stops at the first node the character may not pass. It never teleports, never takes a shortcut and never
        // reorders the graph — a multi-hop journey is a sequence of legal edges or it is a refusal.
        var route = await new TravelRoutePlanner(
                _mapRepo,
                _locationRepo,
                _instances,
                unlockedSlugs,
                request.CharacterId)
            .PlanAsync(originMap, currentNode, map, selectedNode, cancellationToken);

        if (route.Outcome == TravelRouteOutcome.Blocked)
            return Fail(TravelRefusal.Blocked(selectedNode.DisplayName, route.Blocker!));

        if (route.Outcome == TravelRouteOutcome.NoPath)
            return Fail(TravelRefusal.NoPath(currentNode.DisplayName, selectedNode.DisplayName));

        var path = route.Waypoints.Select(waypoint => waypoint.Node.Id).ToList();

        var destinationMap = map;
        var destinationNode = selectedNode;
        var declaredArrivalNode = selectedNode;
        var edgeLocationSlug = (string?)null;
        var mapChanged = !string.Equals(originMap.Id, map.Id, StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(selectedNode.TargetMapId))
        {
            var targetMap = await _mapRepo.GetMapAsync(selectedNode.TargetMapId, cancellationToken);
            if (targetMap is null)
                return Fail($"Destination map '{selectedNode.TargetMapId}' is not available");

            var targetNodeId = string.IsNullOrWhiteSpace(selectedNode.TargetNodeId)
                ? targetMap.EntryNodeId
                : selectedNode.TargetNodeId;

            if (string.IsNullOrWhiteSpace(targetNodeId))
                return Fail($"Destination map '{targetMap.Id}' has no arrival node");

            var targetNode = FindNode(targetMap, targetNodeId);
            if (targetNode is null)
                return Fail($"Destination node '{targetNodeId}' does not exist on map '{targetMap.Id}'");

            // A character entering a zone walks in on the road that leaves it, so the landing is the location the
            // destination's own connection row departs from, toward the map the traveller came from — not the node
            // a door declares. A door names the zone's default ingress, which is where a character is *placed*; a
            // traveller who landed there would stand inside the zone having skipped the road they came in on, and
            // the map would light up a place they did not walk to. Entering a region is unchanged: a region board
            // is one node and that node is the landing.
            var landedOnRoad = EdgeLanding.Resolve(
                targetMap,
                map,
                candidate => TravelRoutePlanner.IsVisible(candidate, unlockedSlugs, currentNodeId: null));

            var arrival = landedOnRoad ?? targetNode;

            destinationMap = targetMap;
            destinationNode = arrival;
            declaredArrivalNode = targetNode;
            edgeLocationSlug = landedOnRoad?.RefId;
            mapChanged = true;
            path.Add(arrival.Id);
        }

        // The visibility gate belongs to the node actually landed on. It used to run against the declared target
        // only, which is why a zone whose default ingress is a hidden staging point (Crestfall's camp) refused every
        // traveller coming in from the region board, even though the road in is a public square. The destination is
        // deliberately exempt from the route's passage rule — a character may walk to the staged camp they were
        // placed on, exactly as they may re-enter the node they already occupy.
        if (!TravelRoutePlanner.IsVisible(destinationNode, unlockedSlugs, currentNode.Id))
            return Fail(DescribeUnreachableDestination(destinationNode));

        var zoneId = destinationMap.MapType == MapType.Zone
            ? destinationMap.OwnerId
            : null;

        var zone = string.IsNullOrWhiteSpace(zoneId) ? null : await _zoneRepo.GetByIdAsync(zoneId);

        var regionId = destinationMap.MapType == MapType.Region
            ? destinationMap.OwnerId
            : zone?.RegionId;

        var locationSlug = destinationNode.NodeType == MapNodeType.Location
            ? destinationNode.RefId
            : null;

        // Read once here so the arrival payload and the roster share a single lookup, and so a dangling
        // node reference is reported in one place instead of two.
        var location = string.IsNullOrWhiteSpace(locationSlug)
            ? null
            : await _locationRepo.GetBySlugAsync(locationSlug);

        var (recommendedLevel, levelWarning) = EvaluateGate(character.Level, location, zone);
        var (instanceId, effectiveGroup) = await ResolveScopeAsync(
            zoneId,
            zone,
            location,
            request.ZoneGroup,
            request.CharacterId,
            character.DifficultyMode,
            cancellationToken);

        await _characterRepo.UpdateMapPositionAsync(
            request.CharacterId,
            destinationMap.Id,
            destinationNode.Id,
            zoneId,
            locationSlug,
            cancellationToken);

        await _sessionRepo.UpdateMapPositionAsync(
            request.CharacterId,
            destinationMap.Id,
            destinationNode.Id,
            zoneId,
            regionId);

        var discoveries = destinationMap.MapType == MapType.Zone &&
                          destinationNode.NodeType == MapNodeType.Location &&
                          zoneId is not null
            ? await RunPassiveDiscoveryAsync(
                request.CharacterId,
                zoneId,
                unlockedSlugs,
                cancellationToken)
            : [];

        var (spawnedEnemies, contentWarnings) = await EnsureRosterAsync(
            effectiveGroup ?? string.Empty,
            destinationMap,
            destinationNode,
            zoneId,
            location,
            instanceId);

        var clearedLocations = instanceId is Guid run
            ? await _instances.GetClearedLocationsAsync(run, cancellationToken)
            : [];

        _logger.LogInformation(
            "Character {CharacterIdPrefix} travelled {HopCount} hop(s) to {MapId}/{NodeId} (route {Route}, declared arrival {ArrivalNodeId}, road {EdgeLocationSlug}, map changed: {MapChanged})",
            request.CharacterId.ToString()[..8],
            path.Count - 1,
            destinationMap.Id,
            destinationNode.Id,
            string.Join(" → ", path),
            declaredArrivalNode.Id,
            edgeLocationSlug ?? "-",
            mapChanged);

        var message = mapChanged
            ? $"Entered {destinationMap.Name} at {destinationNode.DisplayName}."
            : $"Travelled to {destinationNode.DisplayName}.";

        return new TravelToNodeHubResult
        {
            Success = true,
            MapId = destinationMap.Id,
            NodeId = destinationNode.Id,
            NodeType = destinationNode.NodeType.ToString(),
            MapChanged = mapChanged,
            Message = message,
            Path = path,
            ZoneId = zoneId,
            RegionId = regionId,
            LocationSlug = locationSlug,
            ArrivalNodeId = declaredArrivalNode.Id,
            EdgeLocationSlug = edgeLocationSlug,
            ZoneGroup = effectiveGroup,
            ZoneInstanceId = instanceId,
            ClearedLocations = clearedLocations,
            LocationTypeKey = location?.TypeKey,
            IsDungeonLocation = string.Equals(location?.TypeKey, "dungeons", StringComparison.OrdinalIgnoreCase),
            IsInstanced = location?.IsInstanced ?? false,
            IsSafeRespawn = location?.IsSafeRespawn ?? false,
            RecommendedLevel = recommendedLevel,
            YourLevel = character.Level,
            LevelWarning = levelWarning,
            PassiveDiscoveries = discoveries,
            SpawnedEnemies = spawnedEnemies,
            ContentWarnings = contentWarnings,
        };
    }

    private async Task<(IReadOnlyList<SpawnedEnemySummary> Enemies, IReadOnlyList<string> Warnings)> EnsureRosterAsync(
        string zoneGroup,
        MapGraph destinationMap,
        MapNodeEntry destinationNode,
        string? zoneId,
        ZoneLocationEntry? location,
        Guid? zoneInstanceId)
    {
        if (destinationMap.MapType != MapType.Zone ||
            destinationNode.NodeType != MapNodeType.Location ||
            string.IsNullOrWhiteSpace(destinationNode.RefId) ||
            zoneId is null)
        {
            return ([], []);
        }

        var effectiveZoneGroup = string.IsNullOrWhiteSpace(zoneGroup)
            ? $"zone:{zoneId}"
            : zoneGroup;

        return await _rosters.ReadAsync(
            effectiveZoneGroup,
            destinationNode.RefId,
            location,
            zoneInstanceId);
    }

    private async Task<IReadOnlyList<ZoneLocationEntry>> RunPassiveDiscoveryAsync(
        Guid characterId,
        string zoneId,
        IReadOnlySet<string> alreadyUnlocked,
        CancellationToken cancellationToken)
    {
        var character = await _characterRepo.GetByIdAsync(characterId, cancellationToken);
        if (character is null)
            return [];

        var hiddenLocations = await _locationRepo.GetHiddenByZoneIdAsync(zoneId);
        var discovered = new List<ZoneLocationEntry>();

        foreach (var location in hiddenLocations)
        {
            if (!string.Equals(location.UnlockType, PassiveCheckType, StringComparison.OrdinalIgnoreCase) ||
                alreadyUnlocked.Contains(location.Slug))
            {
                continue;
            }

            var threshold = location.DiscoverThreshold.GetValueOrDefault(int.MaxValue);
            if (character.Level < threshold)
                continue;

            await _unlockedRepo.AddUnlockAsync(
                characterId,
                location.Slug,
                PassiveCheckType,
                cancellationToken);

            discovered.Add(location);

            _logger.LogInformation(
                "Character {CharacterIdPrefix} passively discovered {LocationSlug} (level {Level} >= threshold {Threshold})",
                characterId.ToString()[..8],
                location.Slug,
                character.Level,
                threshold);
        }

        return discovered;
    }

    private static MapNodeEntry? FindNode(MapGraph map, string nodeId) =>
        map.Nodes.FirstOrDefault(node =>
            string.Equals(node.Id, nodeId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Names why the node the character would land on refuses them. A content gate is the legible case — the
    /// character has not earned the quest, item or achievement it names — and the rest fall back to the wording a
    /// hidden destination has always had.
    /// </summary>
    /// <param name="node">The node the arrival would land on.</param>
    /// <returns>The refusal text.</returns>
    private static string DescribeUnreachableDestination(MapNodeEntry node) =>
        UnlockKeyCatalogue.IsContentGated(node.UnlockType) && !string.IsNullOrWhiteSpace(node.UnlockKey)
            ? $"Destination '{node.DisplayName}' is locked behind {node.UnlockType} '{node.UnlockKey}'"
            : $"Destination '{node.DisplayName}' has not been discovered";

    /// <summary>
    /// Resolves which SignalR scope the arrival belongs to. A public location belongs to the shared scope of the
    /// zone that owns it, which is a function of the destination zone and the character's difficulty mode — never of
    /// the group the caller arrived with. An instanced location finds or opens the character's run and returns that
    /// run's scope, which is how two parties end up in the same dungeon without sharing enemies or chat.
    /// </summary>
    /// <param name="zoneId">Zone that owns the destination, or <see langword="null"/> on a region map.</param>
    /// <param name="zone">The zone row, used only to know whether its scope carries the difficulty mode.</param>
    /// <param name="location">Destination location, or <see langword="null"/> when the node is not a location.</param>
    /// <param name="requestedGroup">Group the caller's connection is currently scoped to, unused for a public arrival.</param>
    /// <param name="characterId">Character arriving, used to find or open an instance run.</param>
    /// <param name="difficultyMode">Character's difficulty mode, which a wilderness scope carries.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The instance run (if any) and the scope the arrival belongs to.</returns>
    private async Task<(Guid? InstanceId, string? Group)> ResolveScopeAsync(
        string? zoneId,
        ZoneEntity? zone,
        ZoneLocationEntry? location,
        string requestedGroup,
        Guid characterId,
        string difficultyMode,
        CancellationToken cancellationToken)
    {
        if (location?.IsInstanced == true && !string.IsNullOrWhiteSpace(zoneId))
        {
            var run = await _instances.FindOrCreateAsync(zoneId, characterId, cancellationToken: cancellationToken);
            return (run.Id, run.ZoneGroup);
        }

        if (string.IsNullOrWhiteSpace(zoneId))
            return (null, null);

        // Without the zone row the composed scope is not knowable, so a caller group that names this zone is the best
        // answer available — and the only case where the caller's group is trusted at all.
        if (zone is null &&
            ZoneGroupName.TryParse(requestedGroup, out var fallback) &&
            fallback.BelongsToZone(zoneId))
        {
            return (null, requestedGroup);
        }

        // The destination owns the scope, never the caller. A walk that crosses a zone border used to keep the group
        // of the zone it left — the hub forwards the connection's group and only EnterZone ever sets it — so the
        // destination location's roster was spawned under the previous zone's group, and the same roster ended up
        // split across two groups, of which a client renders only the one it joined. Reusing the caller's group when
        // it merely *names* this zone would keep a bare wilderness scope or a run scope left behind, which splits
        // the roster just as surely; the composed scope is the only form EnterZone produces.
        return (null, ZoneGroupName.ForSharedZone(zone?.Type, zoneId, difficultyMode).Value);
    }

    /// <summary>
    /// D8: the level gates are advisory. The location's own minimum wins over the zone's, and nothing
    /// downstream refuses entry — the wording here is all a client has to show.
    /// </summary>
    private static (int? Recommended, string? Warning) EvaluateGate(
        int characterLevel,
        ZoneLocationEntry? location,
        ZoneEntity? zone)
    {
        int? recommended = location?.MinLevel;
        if (recommended is null or 0)
            recommended = zone?.MinLevel is > 0 ? zone.MinLevel : null;

        var warning = recommended is int level && characterLevel < level
            ? $"This place expects level {level}; you are {characterLevel}."
            : null;

        return (recommended, warning);
    }

    private static TravelToNodeHubResult Fail(string message) =>
        new() { Success = false, ErrorMessage = message };
}

/// <summary>How a planned journey ended.</summary>
internal enum TravelRouteOutcome
{
    /// <summary>Every hop is legal and <see cref="TravelRoute.Waypoints"/> is the route.</summary>
    Found,

    /// <summary>No directed path joins the two nodes, whatever the character is allowed to pass.</summary>
    NoPath,

    /// <summary>A path exists, but a node on it refuses passage; <see cref="TravelRoute.Blocker"/> names it.</summary>
    Blocked,
}

/// <summary>One node a journey stands on, paired with the board that carries it.</summary>
/// <param name="Map">Graph the node lives on.</param>
/// <param name="Node">The node itself.</param>
internal sealed record TravelWaypoint(MapGraph Map, MapNodeEntry Node);

/// <summary>The node that refused passage, and the requirement the character failed there.</summary>
/// <param name="MapId">Board the blocking node lives on.</param>
/// <param name="Node">The blocking node.</param>
/// <param name="Requirement">What the character lacks, phrased as the reason: <c>it is locked behind quest 'x'</c>.</param>
internal sealed record TravelBlocker(string MapId, MapNodeEntry Node, string Requirement);

/// <summary>What a route search found.</summary>
/// <param name="Outcome">Whether a route was found, blocked, or absent.</param>
/// <param name="Waypoints">The route, origin first, when <paramref name="Outcome"/> is <see cref="TravelRouteOutcome.Found"/>.</param>
/// <param name="Blocker">The node that refused the journey, when <paramref name="Outcome"/> is <see cref="TravelRouteOutcome.Blocked"/>.</param>
internal sealed record TravelRoute(
    TravelRouteOutcome Outcome,
    IReadOnlyList<TravelWaypoint> Waypoints,
    TravelBlocker? Blocker);

/// <summary>
/// Where travel can actually arrive on one board, and the sentence the rest of it would be refused with.
/// </summary>
/// <param name="ReachableNodeIds">Ids of the board's nodes a journey from the character's own node may arrive at.</param>
/// <param name="UnreachableReasons">
/// The refusal travel would answer with, keyed by node id, for the visible nodes no legal route reaches.
/// </param>
internal sealed record TravelReachability(
    IReadOnlyList<string> ReachableNodeIds,
    IReadOnlyDictionary<string, string> UnreachableReasons)
{
    /// <summary>
    /// Nothing is marked reachable — what a board the character is not standing on reports, because travel from it
    /// cannot be planned.
    /// </summary>
    internal static TravelReachability None { get; } =
        new([], new Dictionary<string, string>(StringComparer.Ordinal));
}

/// <summary>
/// The two sentences a refused journey is reported with.
/// </summary>
/// <remarks>
/// Shared with <c>GetMapGraphHubCommandHandler</c> on purpose: the map explains a disabled control with the same
/// words the walk refuses with, so a player reads one refusal, not two versions of it.
/// </remarks>
internal static class TravelRefusal
{
    /// <summary>A route exists, but a node on it will not let the character pass.</summary>
    /// <param name="destinationName">Display name of the node being travelled to.</param>
    /// <param name="blocker">The node that refused passage, and the requirement that failed there.</param>
    /// <returns>The refusal text.</returns>
    internal static string Blocked(string destinationName, TravelBlocker blocker) =>
        $"The path to '{destinationName}' is blocked at " +
        $"'{blocker.Node.DisplayName}': {blocker.Requirement}.";

    /// <summary>No directed route joins the two nodes, whatever the character is allowed to pass.</summary>
    /// <param name="originName">Display name of the node the character stands on.</param>
    /// <param name="destinationName">Display name of the node being travelled to.</param>
    /// <returns>The refusal text.</returns>
    internal static string NoPath(string originName, string destinationName) =>
        $"There is no path from '{originName}' to '{destinationName}'";
}

/// <summary>
/// Plans a journey over the derived map graph: a breadth-first route from the character's own node to the requested
/// node, following traversable edges in their declared direction and applying the arrival rule to every door.
/// </summary>
/// <remarks>
/// <para>
/// A single hop is the degenerate case of this search, not a second implementation: the route is one edge, the
/// passage rules run against the destination, and the caller's landing logic is unchanged.
/// </para>
/// <para>
/// Passage is refused — never silently rerouted, and never trimmed to the last legal node — at the first node the
/// character may not stand on: a place locked behind a quest, item or achievement they have not earned, a hidden
/// place they have not discovered, and an instanced place they hold no open run in. The destination itself is exempt
/// from that rule; it keeps the arrival's own visibility check, which is also what lets a character walk back to the
/// staged camp they were placed on. When the only route to a destination crosses a refused node the refusal names
/// both the node and the requirement, so gating stays legible.
/// </para>
/// <para>
/// The search is iterative, visits every node at most once, and caps a route at the number of nodes the boards it
/// has loaded carry, so a cyclic or hand-edited graph cannot turn a walk into a loop.
/// </para>
/// </remarks>
internal sealed class TravelRoutePlanner
{
    private readonly IMapGraphRepository _maps;
    private readonly IZoneLocationRepository _locations;
    private readonly IZoneInstanceService _instances;
    private readonly IReadOnlySet<string> _unlocked;
    private readonly Guid _characterId;

    // Boards load lazily as the search crosses doors, and a missing board is cached too: a door that names one must
    // not be re-read every time the search meets it.
    private readonly Dictionary<string, MapGraph?> _boards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ZoneLocationEntry?> _catalog = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _enrolled = new(StringComparer.Ordinal);

    /// <summary>Initializes a new planner for one journey.</summary>
    /// <param name="maps">Map graph repository the boards are read through.</param>
    /// <param name="locations">Zone-location catalog, read for the instanced flag on a node's location.</param>
    /// <param name="instances">Instance-run service, asked whether the character holds a run at a room.</param>
    /// <param name="unlockedSlugs">Location slugs the character has unlocked.</param>
    /// <param name="characterId">Character making the journey.</param>
    internal TravelRoutePlanner(
        IMapGraphRepository maps,
        IZoneLocationRepository locations,
        IZoneInstanceService instances,
        IReadOnlySet<string> unlockedSlugs,
        Guid characterId)
    {
        _maps = maps;
        _locations = locations;
        _instances = instances;
        _unlocked = unlockedSlugs;
        _characterId = characterId;
    }

    /// <summary>
    /// Whether the character may see a node: everything unhidden, plus a hidden place they have unlocked, plus the
    /// node they already occupy.
    /// </summary>
    /// <param name="node">Node being judged.</param>
    /// <param name="unlockedSlugs">Location slugs the character has unlocked.</param>
    /// <param name="currentNodeId">Node the character stands on, which they may always see.</param>
    /// <returns><see langword="true"/> when the node is visible to the character.</returns>
    internal static bool IsVisible(
        MapNodeEntry node,
        IReadOnlySet<string> unlockedSlugs,
        string? currentNodeId)
    {
        if (!node.IsHidden)
            return true;

        if (!string.IsNullOrWhiteSpace(currentNodeId) &&
            string.Equals(node.Id, currentNodeId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return node.RefId is not null && unlockedSlugs.Contains(node.RefId);
    }

    /// <summary>Plans the route from the character's node to the requested node.</summary>
    /// <param name="originMap">Board the character stands on.</param>
    /// <param name="originNode">Node the character stands on.</param>
    /// <param name="destinationMap">Board the requested node lives on.</param>
    /// <param name="destinationNode">Node being travelled to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The route, or the reason there is none.</returns>
    internal async Task<TravelRoute> PlanAsync(
        MapGraph originMap,
        MapNodeEntry originNode,
        MapGraph destinationMap,
        MapNodeEntry destinationNode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(originMap);
        ArgumentNullException.ThrowIfNull(originNode);
        ArgumentNullException.ThrowIfNull(destinationMap);
        ArgumentNullException.ThrowIfNull(destinationNode);

        var start = new TravelWaypoint(originMap, originNode);
        var goalKey = Key(destinationMap.Id, destinationNode.Id);

        Remember(originMap.Id, originMap);
        Remember(destinationMap.Id, destinationMap);

        // The journey the character may actually walk.
        var route = await SearchAsync(start, goalKey, allowBlocked: false, cancellationToken);
        if (route is not null)
            return new TravelRoute(TravelRouteOutcome.Found, route, null);

        // No legal route. Walk the same graph without the passage rules to find the node that refuses the journey,
        // so the refusal names it and its requirement instead of reporting a wall as a missing road.
        var unguarded = await SearchAsync(start, goalKey, allowBlocked: true, cancellationToken);
        if (unguarded is null)
            return new TravelRoute(TravelRouteOutcome.NoPath, [], null);

        for (var index = 1; index < unguarded.Count - 1; index++)
        {
            var step = unguarded[index];
            var requirement = await RefusalAsync(step, cancellationToken);
            if (requirement is not null)
                return new TravelRoute(
                    TravelRouteOutcome.Blocked,
                    unguarded,
                    new TravelBlocker(step.Map.Id, step.Node, requirement));
        }

        return new TravelRoute(TravelRouteOutcome.NoPath, [], null);
    }

    /// <summary>Breadth-first walk of the graph, optionally honouring the passage rules.</summary>
    /// <param name="start">Node the journey begins on.</param>
    /// <param name="goalKey">Key of the node being travelled to.</param>
    /// <param name="allowBlocked">Whether nodes that refuse passage may be crossed, for locating the refusal.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The shortest route, or <see langword="null"/> when no route exists.</returns>
    private async Task<List<TravelWaypoint>?> SearchAsync(
        TravelWaypoint start,
        string goalKey,
        bool allowBlocked,
        CancellationToken cancellationToken)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { Key(start.Map.Id, start.Node.Id) };
        var queue = new Queue<List<TravelWaypoint>>();
        queue.Enqueue([start]);

        while (queue.Count > 0)
        {
            var path = queue.Dequeue();

            // A route may not be longer than the boards carry nodes: a journey that revisits a node is not a
            // journey, and the cap bounds a graph somebody edited into a cycle.
            if (path.Count > NodeCount())
                continue;

            foreach (var next in await SuccessorsAsync(path[^1], cancellationToken))
            {
                var key = Key(next.Map.Id, next.Node.Id);

                if (string.Equals(key, goalKey, StringComparison.Ordinal))
                {
                    // Breadth-first: the first sight of the destination is a shortest route to it.
                    return [.. path, next];
                }

                if (!visited.Add(key))
                    continue;

                if (!allowBlocked && await RefusalAsync(next, cancellationToken) is not null)
                    continue;

                queue.Enqueue([.. path, next]);
            }
        }

        return null;
    }

    /// <summary>
    /// The nodes one step away: every traversable edge leaving the node in its declared direction, plus the landing
    /// a door leads to when the node crosses maps.
    /// </summary>
    /// <param name="here">Node the walk stands on.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The nodes reachable from <paramref name="here"/> in one hop.</returns>
    private async Task<IReadOnlyList<TravelWaypoint>> SuccessorsAsync(
        TravelWaypoint here,
        CancellationToken cancellationToken)
    {
        var next = new List<TravelWaypoint>();

        foreach (var edge in here.Map.Edges)
        {
            if (!edge.IsTraversable ||
                !string.Equals(edge.FromNodeId, here.Node.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var reached = FindNode(here.Map, edge.ToNodeId);
            if (reached is not null)
                next.Add(new TravelWaypoint(here.Map, reached));
        }

        if (!string.IsNullOrWhiteSpace(here.Node.TargetMapId))
        {
            var target = await MapAsync(here.Node.TargetMapId, cancellationToken);
            var landing = target is null ? null : LandingIn(target, here.Map, here.Node);
            if (target is not null && landing is not null)
                next.Add(new TravelWaypoint(target, landing));
        }

        return next;
    }

    /// <summary>
    /// The node a door lands a traveller on inside the map it leads to: the road that leaves toward where they came
    /// from, or the door's declared arrival when no road applies. This is the same rule the arrival itself applies —
    /// planning a route through a different node would route the character through a place they never stand on.
    /// </summary>
    /// <param name="target">Graph being entered.</param>
    /// <param name="source">Graph being left.</param>
    /// <param name="door">Node declaring the crossing.</param>
    /// <returns>The landing node, or <see langword="null"/> when the door declares nothing the target carries.</returns>
    private MapNodeEntry? LandingIn(MapGraph target, MapGraph source, MapNodeEntry door)
    {
        var declaredId = string.IsNullOrWhiteSpace(door.TargetNodeId) ? target.EntryNodeId : door.TargetNodeId;
        var declared = string.IsNullOrWhiteSpace(declaredId) ? null : FindNode(target, declaredId);
        if (declared is null)
            return null;

        return EdgeLanding.Resolve(target, source, candidate => IsVisible(candidate, _unlocked, currentNodeId: null))
               ?? declared;
    }

    /// <summary>
    /// Why the character may not pass a node, or <see langword="null"/> when they may. A content-gated place names
    /// the gate; a merely hidden one reports that it has not been discovered; an instanced place asks whether the
    /// character holds an open run inside it, because a room nobody is running is not a road.
    /// </summary>
    /// <param name="waypoint">Node being judged.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The requirement that failed, or <see langword="null"/> when passage is allowed.</returns>
    private async Task<string?> RefusalAsync(TravelWaypoint waypoint, CancellationToken cancellationToken)
    {
        var node = waypoint.Node;

        if (node.IsHidden && !IsVisible(node, _unlocked, currentNodeId: null))
        {
            return UnlockKeyCatalogue.IsContentGated(node.UnlockType) && !string.IsNullOrWhiteSpace(node.UnlockKey)
                ? $"it is locked behind {node.UnlockType} '{node.UnlockKey}'"
                : "it has not been discovered";
        }

        if (node.NodeType != MapNodeType.Location || string.IsNullOrWhiteSpace(node.RefId))
            return null;

        var location = await LocationAsync(node.RefId);
        if (location?.IsInstanced != true)
            return null;

        var enrolledKey = $"{location.ZoneId}/{location.Slug}";
        if (!_enrolled.TryGetValue(enrolledKey, out var enrolled))
        {
            var run = await _instances.FindResumableAsync(
                location.ZoneId,
                location.Slug,
                _characterId,
                cancellationToken);

            enrolled = run is not null;
            _enrolled[enrolledKey] = enrolled;
        }

        return enrolled ? null : "it is an instanced location the character has no open run inside";
    }

    /// <summary>
    /// Walks the graph once from the character's own node and reports every node of <paramref name="board"/> the
    /// walk may arrive at, plus the refusal travel would answer with for the rest.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the same search <see cref="PlanAsync"/> runs, run once instead of once per destination: breadth-first
    /// over traversable edges in their declared direction, continuing past a node only when
    /// <see cref="RefusalAsync"/> lets the character stand on it. A node one step beyond a node the walk passed is
    /// reachable even when that node itself refuses passage, because a destination is exempt from the passage rule
    /// exactly as it is in <see cref="PlanAsync"/>; only the nodes a journey walks <em>through</em> have to be legal.
    /// </para>
    /// <para>
    /// A visible node the walk never reaches is then asked about with <see cref="PlanAsync"/>, so the reason it is
    /// refused is the sentence travel itself would give — never a second, client-side guess at why.
    /// </para>
    /// </remarks>
    /// <param name="board">Board whose nodes are reported, normally the one the character stands on.</param>
    /// <param name="origin">Node the character stands on.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The reachable node ids and the refusal wording for the rest.</returns>
    internal async Task<TravelReachability> ReachabilityAsync(
        MapGraph board,
        MapNodeEntry origin,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(origin);

        Remember(board.Id, board);

        var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { origin.Id };
        var visited = new HashSet<string>(StringComparer.Ordinal) { Key(board.Id, origin.Id) };
        var queue = new Queue<TravelWaypoint>();
        queue.Enqueue(new TravelWaypoint(board, origin));

        while (queue.Count > 0)
        {
            var here = queue.Dequeue();

            foreach (var next in await SuccessorsAsync(here, cancellationToken))
            {
                // A successor of a node the walk stands on is a destination travel may name, so it is reachable even
                // though the walk only continues through the ones that pass. Only visible ones belong in the answer:
                // the map that carries this set never draws a node the character cannot see.
                if (string.Equals(next.Map.Id, board.Id, StringComparison.OrdinalIgnoreCase) &&
                    IsVisible(next.Node, _unlocked, origin.Id))
                {
                    reachable.Add(next.Node.Id);
                }

                if (!visited.Add(Key(next.Map.Id, next.Node.Id)))
                    continue;

                if (await RefusalAsync(next, cancellationToken) is not null)
                    continue;

                queue.Enqueue(next);
            }
        }

        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var node in board.Nodes)
        {
            if (reachable.Contains(node.Id) || !IsVisible(node, _unlocked, origin.Id))
                continue;

            // The authoritative answer for one node, so the reason is travel's own sentence.
            var route = await PlanAsync(board, origin, board, node, cancellationToken);

            if (route.Outcome == TravelRouteOutcome.Found)
            {
                reachable.Add(node.Id);
                continue;
            }

            reasons[node.Id] = route.Outcome == TravelRouteOutcome.Blocked
                ? TravelRefusal.Blocked(node.DisplayName, route.Blocker!)
                : TravelRefusal.NoPath(origin.DisplayName, node.DisplayName);
        }

        // The node the character stands on is not a destination; the walk starts there.
        reachable.Remove(origin.Id);

        return new TravelReachability([.. reachable], reasons);
    }

    /// <summary>Reads a board, caching the miss as well as the hit.</summary>
    /// <param name="mapId">Board identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The board, or <see langword="null"/> when it is not there.</returns>
    private async Task<MapGraph?> MapAsync(string mapId, CancellationToken cancellationToken)
    {
        if (_boards.TryGetValue(mapId, out var known))
            return known;

        var map = await _maps.GetMapAsync(mapId, cancellationToken);
        Remember(mapId, map);
        return map;
    }

    /// <summary>Reads a location's catalog row, caching the miss as well as the hit.</summary>
    /// <param name="slug">Location slug.</param>
    /// <returns>The location, or <see langword="null"/> when the catalog has no row for it.</returns>
    private async Task<ZoneLocationEntry?> LocationAsync(string slug)
    {
        if (_catalog.TryGetValue(slug, out var known))
            return known;

        var location = await _locations.GetBySlugAsync(slug);
        _catalog[slug] = location;
        return location;
    }

    private void Remember(string mapId, MapGraph? map) => _boards[mapId] = map;

    /// <summary>How many nodes the boards loaded so far carry — the longest route the graph can possibly hold.</summary>
    /// <returns>The node count across every loaded board.</returns>
    private int NodeCount() => _boards.Values.Where(map => map is not null).Sum(map => map!.Nodes.Count);

    private static string Key(string mapId, string nodeId) => $"{mapId}\u001f{nodeId}";

    private static MapNodeEntry? FindNode(MapGraph map, string nodeId) =>
        map.Nodes.FirstOrDefault(node =>
            string.Equals(node.Id, nodeId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Resolves the road a traveller comes in on: the location whose own connection row leaves the destination toward
/// the map the traveller came from.
/// </summary>
/// <remarks>
/// <para>
/// The derivation in <c>MapGraphSeeder</c> draws a zone's road out as a door plus a walk edge from the location the
/// row leaves from (<c>zone:&lt;zone&gt;:location:&lt;slug&gt;</c> → <c>zone:&lt;zone&gt;:exit:zone:&lt;target&gt;</c>
/// or <c>…:exit:region:&lt;target&gt;</c>). The same edge read backwards is the row that leads back to the origin, so
/// the landing needs no connection-table repository: the graph already carries it.
/// </para>
/// <para>
/// The rule deliberately returns <see langword="null"/> rather than guessing — the caller then keeps the destination's
/// declared arrival — for a region board (one node, nothing to walk in on), for a one-way road into the zone (no row
/// leaves toward the origin), and for a road the character may not see. A hidden road keeps its existing visibility
/// behaviour: it is a landing only for a character whose unlocks already let them stand there, exactly as
/// <c>TravelToNodeHubCommand</c> judges any hidden destination.
/// </para>
/// <para>
/// Shared with <see cref="GetMapGraphHubCommandHandler"/> on purpose: the map the client draws has to name the node
/// travel actually lands on, or the map and the world disagree again.
/// </para>
/// </remarks>
internal static class EdgeLanding
{
    /// <summary>Finds the location that leads out of <paramref name="destination"/> toward <paramref name="source"/>.</summary>
    /// <param name="destination">Graph being entered. Only a zone board has roads a character walks in on.</param>
    /// <param name="source">Graph being left, whose owner slug names the origin zone or region.</param>
    /// <param name="isVisible">Whether the character may stand on the candidate location.</param>
    /// <returns>The landing location node, or <see langword="null"/> when the declared arrival stands.</returns>
    internal static MapNodeEntry? Resolve(
        MapGraph destination,
        MapGraph source,
        Func<MapNodeEntry, bool> isVisible)
    {
        if (destination.MapType != MapType.Zone)
            return null;

        MapNodeType doorType;
        MapEdgeType edgeType;

        switch (source.MapType)
        {
            case MapType.Zone:
                doorType = MapNodeType.ZoneExit;
                edgeType = MapEdgeType.ExitToZone;
                break;
            case MapType.Region:
                doorType = MapNodeType.RegionExit;
                edgeType = MapEdgeType.ExitToRegion;
                break;
            default:
                // An interior board's roads are rooms, not zone borders; there is no edge location to resolve.
                return null;
        }

        var doorsLeavingForTheOrigin = destination.Nodes
            .Where(node =>
                node.NodeType == doorType &&
                string.Equals(node.RefId, source.OwnerId, StringComparison.Ordinal))
            .Select(node => node.Id)
            .ToHashSet(StringComparer.Ordinal);

        if (doorsLeavingForTheOrigin.Count == 0)
            return null;

        var nodesById = destination.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);

        var landing = destination.Edges
            .Where(edge =>
            {
                if (edge.EdgeType != edgeType ||
                    !edge.IsTraversable ||
                    edge.IsHidden ||
                    !doorsLeavingForTheOrigin.Contains(edge.ToNodeId))
                {
                    return false;
                }

                return nodesById.TryGetValue(edge.FromNodeId, out var origin) && origin.NodeType == MapNodeType.Location;
            })
            .Select(edge => nodesById[edge.FromNodeId])
            // More than one road may leave a zone toward the same neighbour. Pick the board's first by the order the
            // derivation gives it, so the same journey always lands in the same place.
            .OrderBy(node => node.SortOrder)
            .ThenBy(node => node.Id, StringComparer.Ordinal)
            .FirstOrDefault();

        return landing is not null && isVisible(landing) ? landing : null;
    }
}
