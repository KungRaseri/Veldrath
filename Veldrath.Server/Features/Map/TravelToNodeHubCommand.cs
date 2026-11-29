using MediatR;
using Microsoft.Extensions.Logging;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;
using Veldrath.Server.Data.Entities;
using Veldrath.Server.Data.Repositories;
using Veldrath.Server.Features.Zones;
using ZoneEntity = Veldrath.Server.Data.Entities.Zone;

namespace Veldrath.Server.Features.Map;

/// <summary>
/// Moves a character to an adjacent node on their current map, or through an exit node to
/// the linked destination map. Validates visibility, adjacency, and destination availability.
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

        if (!string.IsNullOrWhiteSpace(character.CurrentMapId) &&
            !string.Equals(character.CurrentMapId, map.Id, StringComparison.OrdinalIgnoreCase))
        {
            return Fail("Character is not on the requested map");
        }

        var currentNodeId = string.IsNullOrWhiteSpace(character.CurrentNodeId)
            ? map.EntryNodeId
            : character.CurrentNodeId;

        if (string.IsNullOrWhiteSpace(currentNodeId))
            return Fail("Character has no valid position on this map");

        var currentNode = FindNode(map, currentNodeId);
        if (currentNode is null)
            return Fail($"Current node '{currentNodeId}' does not exist on map '{map.Id}'");

        var selectedNode = FindNode(map, request.NodeId);
        if (selectedNode is null)
            return Fail($"Node '{request.NodeId}' does not exist on map '{map.Id}'");

        var unlockedSlugs = await _unlockedRepo.GetUnlockedSlugsAsync(
            request.CharacterId,
            cancellationToken);

        if (!IsVisible(selectedNode, unlockedSlugs, currentNode.Id))
            return Fail($"Node '{selectedNode.DisplayName}' has not been discovered");

        if (string.IsNullOrWhiteSpace(selectedNode.TargetMapId) &&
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

        if (!string.Equals(selectedNode.Id, currentNode.Id, StringComparison.OrdinalIgnoreCase))
        {
            var edges = await _mapRepo.GetOutgoingEdgesAsync(
                map.Id,
                currentNode.Id,
                cancellationToken);

            var adjacent = edges.Any(edge =>
                edge.IsTraversable &&
                string.Equals(edge.ToNodeId, selectedNode.Id, StringComparison.OrdinalIgnoreCase));

            if (!adjacent)
                return Fail($"There is no direct path from '{currentNode.DisplayName}' to '{selectedNode.DisplayName}'");
        }

        var destinationMap = map;
        var destinationNode = selectedNode;
        var declaredArrivalNode = selectedNode;
        var edgeLocationSlug = (string?)null;
        var mapChanged = false;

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
                candidate => IsVisible(candidate, unlockedSlugs, currentNodeId: null));

            var arrival = landedOnRoad ?? targetNode;

            // The visibility gate belongs to the node actually landed on. It used to run against the declared
            // target only, which is why a zone whose default ingress is a hidden staging point (Crestfall's camp)
            // refused every traveller coming in from the region board, even though the road in is a public square.
            if (!IsVisible(arrival, unlockedSlugs, currentNodeId: null))
                return Fail($"Destination '{arrival.DisplayName}' has not been discovered");

            destinationMap = targetMap;
            destinationNode = arrival;
            declaredArrivalNode = targetNode;
            edgeLocationSlug = landedOnRoad?.RefId;
            mapChanged = true;
        }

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
            "Character {CharacterIdPrefix} travelled to {MapId}/{NodeId} (declared arrival {ArrivalNodeId}, road {EdgeLocationSlug}, map changed: {MapChanged})",
            request.CharacterId.ToString()[..8],
            destinationMap.Id,
            destinationNode.Id,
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

    private static bool IsVisible(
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
