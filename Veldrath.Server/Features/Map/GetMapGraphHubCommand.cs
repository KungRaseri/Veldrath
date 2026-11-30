using MediatR;
using Microsoft.Extensions.Logging;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;
using Veldrath.Contracts.Map;
using Veldrath.Server.Data.Repositories;
using Veldrath.Server.Features.Zones;

namespace Veldrath.Server.Features.Map;

/// <summary>
/// Returns the map graph the character is currently on, or a specific requested map,
/// with hidden nodes and edges filtered by the character's discovery state, and the
/// nodes the travel planner can actually reach from where the character stands.
/// </summary>
/// <param name="CharacterId">Character requesting the map.</param>
/// <param name="MapId">Optional map to load; defaults to the character's current map.</param>
public record GetMapGraphHubCommand(Guid CharacterId, string? MapId = null)
    : IRequest<GetMapGraphHubResult>;

/// <summary>Result returned by <see cref="GetMapGraphHubCommandHandler"/>.</summary>
public record GetMapGraphHubResult
{
    /// <summary>Gets a value indicating whether the map was loaded.</summary>
    public bool Success { get; init; }

    /// <summary>Gets the failure reason when <see cref="Success"/> is <see langword="false"/>.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Gets the filtered map graph, or <see langword="null"/> on failure.</summary>
    public MapGraphDto? Map { get; init; }

    /// <summary>Gets the node the character occupies on the returned map, when known.</summary>
    public string? CurrentNodeId { get; init; }

    /// <summary>
    /// Gets the ids of the other nodes on <see cref="Map"/> a travel request from <see cref="CurrentNodeId"/> can
    /// actually arrive at. The node the character stands on is not listed: the walk starts there.
    /// </summary>
    /// <remarks>
    /// The travel planner's own answer, not the client's guess from edges: a node two or more walks away is listed
    /// when a legal route joins it to the character's node, and a node whose only route crosses a locked,
    /// undiscovered or run-less instanced place is not. Empty when the returned map is not the one the character
    /// stands on, because travel from it cannot be planned.
    /// </remarks>
    public IReadOnlyList<string> ReachableNodeIds { get; init; } = [];

    /// <summary>
    /// Gets the refusal travel would answer with, keyed by node id, for the nodes on <see cref="Map"/> that are
    /// visible but not reachable.
    /// </summary>
    /// <remarks>
    /// The wording is the sentence <c>TravelToNode</c> itself refuses with, so a disabled travel control can explain
    /// itself without a second copy of the passage rules in the client.
    /// </remarks>
    public IReadOnlyDictionary<string, string> UnreachableReasons { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets summaries for every active map.</summary>
    public IReadOnlyList<MapSummaryDto> AvailableMaps { get; init; } = [];
}

/// <summary>
/// Handles <see cref="GetMapGraphHubCommand"/> by resolving the character's current map,
/// loading the graph from <see cref="IMapGraphRepository"/>, removing hidden nodes and
/// edges unless the character has unlocked the referenced location, and asking the travel
/// planner which of the visible nodes the character can actually walk to.
/// </summary>
public class GetMapGraphHubCommandHandler
    : IRequestHandler<GetMapGraphHubCommand, GetMapGraphHubResult>
{
    private readonly IMapGraphRepository _mapRepo;
    private readonly ICharacterRepository _characterRepo;
    private readonly ICharacterUnlockedLocationRepository _unlockedRepo;
    private readonly IZoneLocationRepository _locationRepo;
    private readonly IZoneInstanceService _instances;
    private readonly ILogger<GetMapGraphHubCommandHandler> _logger;

    /// <summary>Initializes a new instance of <see cref="GetMapGraphHubCommandHandler"/>.</summary>
    /// <param name="mapRepo">Map graph repository.</param>
    /// <param name="characterRepo">Character repository.</param>
    /// <param name="unlockedRepo">Character discovery repository.</param>
    /// <param name="locationRepo">Zone-location catalog, read for the instanced flag on a node's location.</param>
    /// <param name="instances">Instance-run service, asked whether the character holds a run at a room.</param>
    /// <param name="logger">Logger for diagnostic output.</param>
    public GetMapGraphHubCommandHandler(
        IMapGraphRepository mapRepo,
        ICharacterRepository characterRepo,
        ICharacterUnlockedLocationRepository unlockedRepo,
        IZoneLocationRepository locationRepo,
        IZoneInstanceService instances,
        ILogger<GetMapGraphHubCommandHandler> logger)
    {
        _mapRepo = mapRepo;
        _characterRepo = characterRepo;
        _unlockedRepo = unlockedRepo;
        _locationRepo = locationRepo;
        _instances = instances;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<GetMapGraphHubResult> Handle(
        GetMapGraphHubCommand request,
        CancellationToken cancellationToken)
    {
        if (request.CharacterId == Guid.Empty)
            return Fail("Character ID cannot be empty");

        var character = await _characterRepo.GetByIdAsync(request.CharacterId, cancellationToken);
        if (character is null)
            return Fail($"Character '{request.CharacterId}' was not found");

        var mapId = request.MapId;
        if (string.IsNullOrWhiteSpace(mapId))
            mapId = character.CurrentMapId;

        if (string.IsNullOrWhiteSpace(mapId))
        {
            var currentZoneMap = await _mapRepo.GetMapForZoneAsync(
                character.CurrentZoneId,
                cancellationToken);
            mapId = currentZoneMap?.Id;
        }

        if (string.IsNullOrWhiteSpace(mapId))
            return Fail("No map is associated with the character's current zone");

        var graph = await _mapRepo.GetMapAsync(mapId, cancellationToken);
        if (graph is null)
            return Fail($"Map '{mapId}' was not found");

        var unlockedSlugs = await _unlockedRepo.GetUnlockedSlugsAsync(
            request.CharacterId,
            cancellationToken);

        var currentNodeId = string.Equals(
            character.CurrentMapId,
            graph.Id,
            StringComparison.OrdinalIgnoreCase)
            ? character.CurrentNodeId
            : graph.EntryNodeId;

        var visibleNodes = graph.Nodes
            .Where(node => IsVisible(node, unlockedSlugs, currentNodeId))
            .ToList();

        // A door's target is the node travel lands on, so it has to be the road as well: the handler lands an
        // entering character on the edge location (the destination's own row toward where they came from), and a
        // graph that still named the zone's default ingress would light up a place the character did not walk to.
        // The shape is unchanged — only the value of `TargetNodeId` follows the rule travel uses.
        var destinationGraphs = new Dictionary<string, MapGraph?>(StringComparer.Ordinal);

        async Task<MapNodeEntry> WithLandingAsync(MapNodeEntry node)
        {
            if (node.NodeType is not (MapNodeType.ZoneExit or MapNodeType.Zone) ||
                string.IsNullOrWhiteSpace(node.TargetMapId))
            {
                return node;
            }

            if (!destinationGraphs.TryGetValue(node.TargetMapId, out var destination))
            {
                destination = await _mapRepo.GetMapAsync(node.TargetMapId, cancellationToken);
                destinationGraphs[node.TargetMapId] = destination;
            }

            if (destination is null || destination.MapType != MapType.Zone)
                return node;

            var landing = EdgeLanding.Resolve(
                destination,
                graph,
                candidate => IsVisible(candidate, unlockedSlugs, currentNodeId: null));

            return landing is null ? node : node with { TargetNodeId = landing.Id };
        }

        var landedNodes = new List<MapNodeEntry>(visibleNodes.Count);
        foreach (var node in visibleNodes)
            landedNodes.Add(await WithLandingAsync(node));

        var visibleNodeIds = new HashSet<string>(
            landedNodes.Select(node => node.Id),
            StringComparer.OrdinalIgnoreCase);

        var visibleEdges = graph.Edges
            .Where(edge => !edge.IsHidden)
            .Where(edge =>
                visibleNodeIds.Contains(edge.FromNodeId) &&
                visibleNodeIds.Contains(edge.ToNodeId))
            .ToList();

        // Reachability is the travel planner's own answer, computed here so the map and the walk cannot disagree about
        // which nodes are open. It is only meaningful on the board the character actually stands on: a board they are
        // browsing reports its entry node as `currentNodeId`, while travel from it would start at the character's real
        // position, which this graph does not describe.
        var standsOnReturnedMap = string.IsNullOrWhiteSpace(character.CurrentMapId) ||
            string.Equals(character.CurrentMapId, graph.Id, StringComparison.OrdinalIgnoreCase);

        var originNode = string.IsNullOrWhiteSpace(currentNodeId)
            ? null
            : graph.Nodes.FirstOrDefault(node =>
                string.Equals(node.Id, currentNodeId, StringComparison.OrdinalIgnoreCase));

        var reachability = standsOnReturnedMap && originNode is not null
            ? await new TravelRoutePlanner(
                    _mapRepo,
                    _locationRepo,
                    _instances,
                    unlockedSlugs,
                    request.CharacterId)
                .ReachabilityAsync(graph, originNode, cancellationToken)
            : TravelReachability.None;

        var summaries = (await _mapRepo.GetMapsAsync(cancellationToken))
            .Select(ToSummary)
            .ToList();

        _logger.LogDebug(
            "Returning map {MapId} for character {CharacterIdPrefix}: {NodeCount} nodes, {EdgeCount} edges, " +
            "{ReachableCount} reachable",
            graph.Id,
            request.CharacterId.ToString()[..8],
            visibleNodes.Count,
            visibleEdges.Count,
            reachability.ReachableNodeIds.Count);

        return new GetMapGraphHubResult
        {
            Success = true,
            Map = new MapGraphDto(
                graph.Id,
                graph.MapType.ToString(),
                graph.OwnerId,
                graph.Name,
                graph.Description,
                graph.EntryNodeId,
                landedNodes.Select(ToNodeDto).ToList(),
                visibleEdges.Select(ToEdgeDto).ToList()),
            CurrentNodeId = currentNodeId,
            ReachableNodeIds = reachability.ReachableNodeIds,
            UnreachableReasons = reachability.UnreachableReasons,
            AvailableMaps = summaries,
        };
    }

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

    private static MapNodeDto ToNodeDto(MapNodeEntry node) =>
        new(
            node.Id,
            node.MapId,
            node.NodeType.ToString(),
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
            node.SortOrder);

    private static MapEdgeDto ToEdgeDto(MapEdgeEntry edge) =>
        new(
            edge.Id,
            edge.MapId,
            edge.FromNodeId,
            edge.ToNodeId,
            edge.Direction.ToString(),
            edge.EdgeType.ToString(),
            edge.Label,
            edge.IsTraversable,
            edge.IsHidden);

    private static MapSummaryDto ToSummary(MapSummary summary) =>
        new(
            summary.Id,
            summary.MapType.ToString(),
            summary.OwnerId,
            summary.Name,
            summary.Description,
            summary.EntryNodeId,
            summary.NodeCount,
            summary.EdgeCount);

    private static GetMapGraphHubResult Fail(string message) =>
        new() { Success = false, ErrorMessage = message };
}
