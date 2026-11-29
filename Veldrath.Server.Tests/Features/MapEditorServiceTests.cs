using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RealmEngine.Data.Persistence;
using RealmEngine.Data.Seeders;
using Veldrath.Contracts.Map;
using Veldrath.Server.Features.Content;

namespace Veldrath.Server.Tests.Features;

/// <summary>
/// Covers the Foundry map editor's write path against the real seeded catalog, in-memory. The interesting
/// saves are the ones that must be <em>refused</em>: a stranded dungeon room, an exit to nowhere, and a stale
/// copy of the graph.
/// </summary>
public class MapEditorServiceTests
{
    private const string HalrowMapId = "zone:the-halrow";

    /// <summary>An editor: may write any map, which is what `content.manage` grants.</summary>
    private static readonly MapCaller Editor = new(Guid.NewGuid(), CanManageAny: true, CanReview: true);

    private static async Task<(ContentDbContext Db, MapEditorService Editor)> SeededAsync()
    {
        var db = new ContentDbContext(
            new DbContextOptionsBuilder<ContentDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);

        await ZoneLocationsSeeder.SeedAsync(db);
        await ZoneLocationsConnectionSeeder.SeedAsync(db);
        await MapGraphSeeder.SeedAsync(db);

        return (db, new MapEditorService(db, NullLogger<MapEditorService>.Instance));
    }

    /// <summary>Gives a graph a way out, pointing at a seeded region entry, so it can be approved.</summary>
    private static MapGraphDto WithAWayOut(MapGraphDto graph) =>
        graph with
        {
            Nodes =
            [
                .. graph.Nodes,
                new MapNodeDto(
                    $"{graph.Id}:exit",
                    graph.Id,
                    "RegionExit",
                    "cinderplain",
                    "Exit to Cinderplain",
                    string.Empty,
                    null,
                    graph.Nodes.Count,
                    0,
                    false,
                    true,
                    "region:cinderplain",
                    "region:cinderplain",
                    false,
                    null,
                    null,
                    null,
                    (graph.Nodes.Count * 10) + 10),
            ],
        };

    private static MapGraphDto WithNode(
        MapGraphDto graph,
        string nodeId,
        Func<MapNodeDto, MapNodeDto> change) =>
        graph with
        {
            Nodes = graph.Nodes.Select(node => node.Id == nodeId ? change(node) : node).ToList(),
        };

    /// <summary>
    /// A minimal zone graph — an entry node and a reachable way out — used as the candidate a preview is asked
    /// about. Its owner slug is distinctive so it cannot be mistaken for seeded content.
    /// </summary>
    private static MapGraphDto CandidateExitingTo(string mapId, string targetMapId, string targetNodeId)
    {
        var entryNodeId = $"{mapId}:entry";
        var exitNodeId = $"{mapId}:exit";

        return new MapGraphDto(
            mapId,
            "Zone",
            "preview-probe",
            "Preview Probe",
            string.Empty,
            entryNodeId,
            [
                new MapNodeDto(
                    entryNodeId, mapId, "EntryPoint", null, "Arrival", string.Empty, null, 0, 0,
                    true, false, null, null, false, null, null, null, 0),
                new MapNodeDto(
                    exitNodeId, mapId, "ZoneExit", null, "Way out", string.Empty, null, 1, 0,
                    false, true, targetMapId, targetNodeId, false, null, null, null, 10),
            ],
            [
                new MapEdgeDto(Guid.NewGuid(), mapId, entryNodeId, exitNodeId, "East", "Walk", null, true, false),
            ]);
    }

    [Fact]
    public async Task CreateDraftAsync_MakesAnInactiveMapWithOneEntryNode()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var (map, error) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "draft-zone", "Draft Zone"),
            Guid.NewGuid());

        error.Should().BeNull();
        map!.Id.Should().Be("zone:draft-zone");
        map.IsActive.Should().BeFalse("a new map is a draft until a reviewer approves it");
        map.Nodes.Should().ContainSingle(node => node.IsEntryPoint);
        map.EntryNodeId.Should().Be("zone:draft-zone:entry");
    }

    [Fact]
    public async Task CreateDraftAsync_RequiresAnExistingLocationForAnInterior()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var (missing, error) = await editor.CreateDraftAsync(
            new MapCreateRequest("Interior", "no-such-location", "Nowhere"),
            Guid.NewGuid());

        missing.Should().BeNull();
        error.Should().Contain("No location with slug");

        // A region or a zone map defines its owner; an interior hangs off a location that already exists.
        var locationSlug = await db.ZoneLocations.Select(location => location.Slug).FirstAsync();
        var (map, createdError) = await editor.CreateDraftAsync(
            new MapCreateRequest("Interior", locationSlug, "The Cellar"),
            Guid.NewGuid());

        createdError.Should().BeNull();
        map!.Id.Should().Be($"interior:{locationSlug}");
    }

    [Fact]
    public async Task CreateDraftAsync_RefusesAnOwnerThatAlreadyHasAMap()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var (map, error) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "the-halrow", "Another Halrow"),
            Guid.NewGuid());

        map.Should().BeNull();
        error.Should().Contain("already");
    }

    [Fact]
    public async Task SubmitAsync_RefusesAGraphWithErrors()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        await editor.CreateDraftAsync(new MapCreateRequest("Zone", "draft-zone", "Draft Zone"), Guid.NewGuid());
        var map = await db.Maps.SingleAsync(candidate => candidate.Id == "zone:draft-zone");
        map.EntryNodeId = "zone:draft-zone:ghost";
        await db.SaveChangesAsync();

        var result = await editor.SubmitAsync("zone:draft-zone", Editor);

        result.Success.Should().BeFalse();
        result.Status.Should().Be("invalid");
        result.Issues.Should().Contain(issue => issue.Code == "entry_not_found");
    }

    [Fact]
    public async Task ReviewAsync_ApprovesASubmittedMapAndRecordsTheApprovedVersion()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var reviewer = Guid.NewGuid();
        await editor.CreateDraftAsync(new MapCreateRequest("Zone", "draft-zone", "Draft Zone"), Guid.NewGuid());

        // A draft saves with no way out — that is how a zone gets built — but approval refuses it, so give it
        // the exit an author would add before submitting.
        var draft = (await editor.GetAsync("zone:draft-zone", Editor))!;
        (await editor.SaveAsync(draft.Id, WithAWayOut(draft), draft.Version, Editor)).Success.Should().BeTrue();

        (await editor.SubmitAsync("zone:draft-zone", Editor)).Success.Should().BeTrue();

        var result = await editor.ReviewAsync("zone:draft-zone", reviewer, new MapReviewRequest(true));

        result.Response.Success.Should().BeTrue();
        var map = await db.Maps.SingleAsync(candidate => candidate.Id == "zone:draft-zone");
        map.IsActive.Should().BeTrue();
        map.ApprovedVersion.Should().Be(map.Version);
        map.ApprovedByAccountId.Should().Be(reviewer);
    }

    [Fact]
    public async Task ReviewAsync_RefusesAMapThatWasNeverSubmitted()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        await editor.CreateDraftAsync(new MapCreateRequest("Zone", "draft-zone", "Draft Zone"), Guid.NewGuid());

        var result = (await editor.ReviewAsync("zone:draft-zone", Guid.NewGuid(), new MapReviewRequest(true)))
            .Response;

        result.Success.Should().BeFalse();
        result.Status.Should().Be("conflict");
        result.Message.Should().Contain("submitted");
    }

    [Fact]
    public async Task ReviewAsync_RejectionKeepsTheNotesOnTheMapAndClearsTheSubmission()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        await editor.CreateDraftAsync(new MapCreateRequest("Zone", "draft-zone", "Draft Zone"), Guid.NewGuid());
        await editor.SubmitAsync("zone:draft-zone", Editor);

        var outcome = await editor.ReviewAsync(
            "zone:draft-zone",
            Guid.NewGuid(),
            new MapReviewRequest(false, "Room 3 has no exit."));

        outcome.Response.Success.Should().BeTrue();

        var map = await db.Maps.SingleAsync(candidate => candidate.Id == "zone:draft-zone");
        map.IsActive.Should().BeFalse();
        map.SubmittedAt.Should().BeNull("a rejected map is a draft again");
        map.LastReviewNotes.Should().Be("Room 3 has no exit.");
        map.LastReviewedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task DeactivateAsync_RefusesAMapOtherNodesStillExitTo()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var result = await editor.DeactivateAsync("region:varenmark");

        result.Success.Should().BeFalse();
        result.Status.Should().Be("conflict");
        result.Message.Should().Contain("still exit here");
    }

    [Fact]
    public async Task DeleteDraftAsync_RefusesALiveMap()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var result = await editor.DeleteDraftAsync(HalrowMapId, Editor);

        result.Success.Should().BeFalse();
        result.Status.Should().Be("conflict");
    }

    [Fact]
    public async Task GetTargetsAsync_ListsEveryReferenceAPickerNeeds()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var targets = await editor.GetTargetsAsync(Editor);

        targets.Maps.Should().Contain(option => option.Id == HalrowMapId);
        targets.Zones.Should().Contain(option => option.Id == "the-halrow");
        targets.Regions.Should().Contain(option => option.Id == "varenmark");
        targets.Locations.Should().Contain(option => option.Id == "halrow-threshold");
        targets.Nodes.Should().Contain(option => option.Id == "zone:the-halrow:location:halrow-threshold" && option.IsEntryPoint);
    }

    [Fact]
    public async Task GetTargets_OmitsAStrangersDraftMapAndItsNodes()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var authorId = Guid.NewGuid();
        var (draft, draftError) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "strangers-draft", "A Stranger's Draft"), authorId);
        draftError.Should().BeNull();
        var (published, publishedError) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "strangers-published", "A Stranger's Published Zone"), authorId);
        publishedError.Should().BeNull();

        // The same author, with one draft still hidden and one map already live: the picker must follow the flag,
        // not the author.
        db.Maps.Single(map => map.Id == published!.Id).IsActive = true;
        await db.SaveChangesAsync();

        var stranger = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);
        var targets = await editor.GetTargetsAsync(stranger);

        targets.Maps.Should().NotContain(option => option.Id == draft!.Id);
        targets.Zones.Should().NotContain(option => option.Id == "strangers-draft");
        targets.Nodes.Should().NotContain(option => option.Id == $"{draft!.Id}:entry");

        targets.Maps.Should().Contain(option => option.Id == published!.Id);
        targets.Zones.Should().Contain(option => option.Id == "strangers-published");
        targets.Nodes.Should().Contain(option => option.Id == $"{published!.Id}:entry");
    }

    [Fact]
    public async Task GetTargets_IncludesTheCallersOwnDraft()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var authorId = Guid.NewGuid();
        var (draft, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "my-own-draft", "My Own Draft"), authorId);

        var author = new MapCaller(authorId, CanManageAny: false, CanReview: false);
        var targets = await editor.GetTargetsAsync(author);

        targets.Maps.Should().Contain(option => option.Id == draft!.Id);
        targets.Zones.Should().Contain(option => option.Id == "my-own-draft");
        targets.Nodes.Should().Contain(option => option.Id == $"{draft!.Id}:entry");
    }

    [Fact]
    public async Task GetTargets_IncludesEveryDraft_ForAReviewer()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var (draft, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "someone-elses-draft", "Someone Else's Draft"), Guid.NewGuid());

        var reviewer = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: true);
        var targets = await editor.GetTargetsAsync(reviewer);

        targets.Maps.Should().Contain(option => option.Id == draft!.Id);
        targets.Nodes.Should().Contain(option => option.Id == $"{draft!.Id}:entry");
    }

    [Fact]
    public async Task ListAsync_ReturnsEverySeededMapWithItsVersion()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var maps = await editor.ListAsync(Editor);

        maps.Should().HaveCount(23);
        maps.Should().OnlyContain(map => map.Version >= 1);
        maps.Select(map => map.Id).Should().Contain(HalrowMapId);
    }

    [Fact]
    public async Task GetAsync_ReturnsTheWholeGraph()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var graph = await editor.GetAsync(HalrowMapId, Editor);

        graph.Should().NotBeNull();
        graph!.Nodes.Should().Contain(node => node.Id == "zone:the-halrow:location:halrow-threshold");
        graph.Nodes.Should().Contain(node => node.RefId == "halrow-threshold");
        graph.Edges.Should().NotBeEmpty();
    }

    [Fact]
    public async Task SaveAsync_RenamesANodeAndBumpsTheVersion()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var graph = (await editor.GetAsync(HalrowMapId, Editor))!;
        var renamed = WithNode(graph, "zone:the-halrow:location:halrow-threshold", node =>
            node with { DisplayName = "The Threshold of Roots" });

        var result = await editor.SaveAsync(HalrowMapId, renamed, graph.Version, Editor);

        result.Success.Should().BeTrue();
        result.Status.Should().Be("ok");
        result.Version.Should().Be(graph.Version + 1);

        var reloaded = (await editor.GetAsync(HalrowMapId, Editor))!;
        reloaded.Version.Should().Be(result.Version);
        reloaded.Nodes.Should().Contain(node => node.DisplayName == "The Threshold of Roots");
    }

    [Fact]
    public async Task SaveAsync_RefusesAStaleVersion()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var graph = (await editor.GetAsync(HalrowMapId, Editor))!;

        var result = await editor.SaveAsync(HalrowMapId, graph, expectedVersion: 99, Editor);

        result.Success.Should().BeFalse();
        result.Status.Should().Be("conflict");
        result.Version.Should().Be(graph.Version);
    }

    /// <summary>
    /// Creates a draft authored by <paramref name="author"/> and then makes it live, which is what approval does.
    /// </summary>
    private static async Task<MapGraphDto> LiveMapOwnedByAsync(
        ContentDbContext db,
        MapEditorService editor,
        MapCaller author,
        string ownerId)
    {
        var (draft, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", ownerId, "A Live Zone"),
            author.AccountId);

        var row = await db.Maps.SingleAsync(map => map.Id == draft!.Id);
        row.IsActive = true;
        await db.SaveChangesAsync();

        return draft!;
    }

    [Fact]
    public async Task SaveAsync_RefusesALiveMapForItsAuthor()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        // The author, not an editor: the account whose edit would reach players unapproved.
        var author = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);
        var draft = await LiveMapOwnedByAsync(db, editor, author, "authored-live-zone");
        var renamed = draft with { Name = "Renamed While Live" };

        var result = await editor.SaveAsync(draft.Id, renamed, draft.Version, author);

        result.Success.Should().BeFalse("gameplay reads the active map's stored graph, so a save would ship it");
        result.Status.Should().Be("conflict");
        result.Version.Should().Be(draft.Version, "a refused save does not bump the stored version");

        var stored = await db.Maps.SingleAsync(map => map.Id == draft.Id);
        stored.Name.Should().Be("A Live Zone", "the refused edit must not be persisted");
        stored.Version.Should().Be(draft.Version);
    }

    [Fact]
    public async Task SaveAsync_StillSavesALiveMapForAReviewer()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        // A reviewer who owns the map: `SeesEveryDraft` is the escape hatch, because deactivating is their call.
        var reviewer = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: true);
        var draft = await LiveMapOwnedByAsync(db, editor, reviewer, "reviewed-live-zone");

        var result = await editor.SaveAsync(draft.Id, WithAWayOut(draft), draft.Version, reviewer);

        result.Success.Should().BeTrue("a reviewer may take a map out of play, so the refusal is not theirs");
        result.Status.Should().Be("ok");
        result.Version.Should().Be(draft.Version + 1);
    }

    [Fact]
    public async Task SaveAsync_StillSavesADraft()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var author = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);
        var (draft, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "authored-draft-zone", "An Unapproved Zone"),
            author.AccountId);

        var result = await editor.SaveAsync(draft!.Id, WithAWayOut(draft), draft.Version, author);

        result.Success.Should().BeTrue("a draft is not in the game, so editing it is the point of the portal");
        result.Status.Should().Be("ok");
        result.Version.Should().Be(draft.Version + 1);
    }

    [Fact]
    public async Task SaveAsync_RefusalNamesTheReason()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var author = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);
        var draft = await LiveMapOwnedByAsync(db, editor, author, "explained-live-zone");

        var result = await editor.SaveAsync(draft.Id, draft with { Name = "Explained" }, draft.Version, author);

        // The client renders this sentence verbatim, so it has to name the reason. Retirement is not one:
        // most live maps are referenced by other maps' nodes and cannot be deactivated, so recommending it
        // would send the author down a path that cannot work until map revisions exist.
        result.Message.Should().Be(
            $"Map '{draft.Id}' is live. Authors cannot save changes to live maps until map revisions are supported.");
        result.Message.Should().NotContain("conflict");
    }

    [Fact]
    public async Task SaveAsync_RefusesAGraphThatLeavesADungeonRoomWithoutAWayOut()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var graph = (await editor.GetAsync(HalrowMapId, Editor))!;
        var exitNode = graph.Nodes.Single(node => node.Id.EndsWith("exit:region:varenmark", StringComparison.Ordinal));
        var stranded = graph with
        {
            Nodes = graph.Nodes.Where(node => node.Id != exitNode.Id).ToList(),
            Edges = graph.Edges
                .Where(edge => edge.FromNodeId != exitNode.Id && edge.ToNodeId != exitNode.Id)
                .ToList(),
        };

        var result = await editor.SaveAsync(HalrowMapId, stranded, graph.Version, Editor);

        result.Success.Should().BeFalse();
        result.Status.Should().Be("invalid");
        result.Issues.Should().Contain(issue => issue.Code == "map_without_exit" && issue.Severity == "Error");
    }

    [Fact]
    public async Task SaveAsync_RefusesAnExitToAMapThatDoesNotExist()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var graph = (await editor.GetAsync(HalrowMapId, Editor))!;
        var exitNode = graph.Nodes.Single(node => node.Id.EndsWith("exit:region:varenmark", StringComparison.Ordinal));
        var broken = WithNode(graph, exitNode.Id, node => node with { TargetMapId = "region:nowhere" });

        var result = await editor.SaveAsync(HalrowMapId, broken, graph.Version, Editor);

        result.Success.Should().BeFalse();
        result.Status.Should().Be("invalid");
        result.Issues.Should().Contain(issue => issue.Code == "target_map_unknown");
    }

    [Fact]
    public async Task SaveAsync_RefusesAGraphWhoseIdDoesNotMatchTheRoute()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var graph = (await editor.GetAsync(HalrowMapId, Editor))!;
        var mismatched = graph with { Id = "zone:crestfall" };

        var result = await editor.SaveAsync(HalrowMapId, mismatched, graph.Version, Editor);

        result.Success.Should().BeFalse();
        result.Status.Should().Be("invalid");
        result.Issues.Should().Contain(issue => issue.Code == "request_invalid");
    }

    [Fact]
    public async Task ValidateAsync_ReportsTheIssuesASaveWouldRefuseOnWithoutWriting()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var graph = (await editor.GetAsync(HalrowMapId, Editor))!;
        var exitNode = graph.Nodes.Single(node => node.Id.EndsWith("exit:region:varenmark", StringComparison.Ordinal));
        var broken = WithNode(graph, exitNode.Id, node => node with { TargetNodeId = "ghost" });

        var result = await editor.ValidateAsync(HalrowMapId, broken, Editor);

        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Code == "target_node_unknown");

        var stored = await editor.GetAsync(HalrowMapId, Editor);
        stored!.Version.Should().Be(graph.Version);
    }

    [Fact]
    public async Task ValidateAsync_AcceptsAValidGraphWithoutBumpingTheVersion()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var graph = (await editor.GetAsync(HalrowMapId, Editor))!;

        var result = await editor.ValidateAsync(HalrowMapId, graph, Editor);

        result.IsValid.Should().BeTrue();
        result.Issues.Should().NotContain(issue => issue.Severity == "Error");

        var stored = await editor.GetAsync(HalrowMapId, Editor);
        stored!.Version.Should().Be(graph.Version);
    }

    [Fact]
    public async Task ValidateAsync_ReportsAMismatchedIdAsARequestProblem()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var graph = (await editor.GetAsync(HalrowMapId, Editor))!;

        var result = await editor.ValidateAsync(HalrowMapId, graph with { Id = "zone:crestfall" }, Editor);

        result.IsValid.Should().BeFalse();
        result.Issues.Should().ContainSingle(issue => issue.Code == "request_invalid");
    }

    [Fact]
    public async Task ValidateAsync_AnswersAHiddenDraftTargetExactlyLikeAnAbsentOne()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var (hidden, hiddenError) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "private-draft-target", "A Private Draft"),
            Guid.NewGuid());
        hiddenError.Should().BeNull();

        var stranger = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);
        var candidate = CandidateExitingTo("zone:preview-probe", hidden!.Id, $"{hidden.Id}:entry");

        var whileHidden = await editor.ValidateAsync(candidate.Id, candidate, stranger);

        // Delete the row: the only difference between the two passes is whether the inaccessible draft exists.
        db.Maps.Remove(await db.Maps.SingleAsync(map => map.Id == hidden.Id));
        await db.SaveChangesAsync();

        var whenAbsent = await editor.ValidateAsync(candidate.Id, candidate, stranger);

        whileHidden.IsValid.Should().BeFalse();
        whileHidden.Issues.Should().Contain(issue => issue.Code == "target_map_unknown");

        // The same answer, issue for issue: an ordinary account cannot tell another author's draft from a map
        // that was never written, which is the whole point of scoping the preview.
        whenAbsent.Should().BeEquivalentTo(whileHidden);
        whenAbsent.Issues.Should().OnlyContain(issue => issue.MapId == null || issue.MapId == candidate.Id);
    }

    [Fact]
    public async Task ValidateAsync_KeepsTheCallersOwnDraftAValidTarget()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var author = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);
        var (own, ownError) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "my-own-target", "My Own Target"),
            author.AccountId);
        ownError.Should().BeNull();

        var candidate = CandidateExitingTo("zone:my-own-candidate", own!.Id, $"{own.Id}:entry");
        var result = await editor.ValidateAsync(candidate.Id, candidate, author);

        result.IsValid.Should().BeTrue("the author may read the draft they are pointing at");
        result.Issues.Should().NotContain(issue => issue.Code == "target_map_unknown");
    }

    [Fact]
    public async Task ValidateAsync_KeepsALiveMapAValidTargetForAnyCaller()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var (live, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "live-target-zone", "A Live Zone"),
            Guid.NewGuid());
        var liveMap = live!;
        var row = await db.Maps.SingleAsync(map => map.Id == liveMap.Id);
        row.IsActive = true;
        await db.SaveChangesAsync();

        var stranger = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);
        var candidate = CandidateExitingTo("zone:live-target-candidate", liveMap.Id, $"{liveMap.Id}:entry");
        var result = await editor.ValidateAsync(candidate.Id, candidate, stranger);

        result.IsValid.Should().BeTrue("a live map is public, so it is a target for everyone");
        result.Issues.Should().NotContain(issue => issue.Code == "target_map_unknown");
    }

    [Fact]
    public async Task ValidateAsync_AcceptsADraftTheCallerMayReviewAsATarget()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var (draft, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "reviewable-draft", "A Reviewable Draft"),
            Guid.NewGuid());

        var candidate = CandidateExitingTo("zone:reviewer-candidate", draft!.Id, $"{draft.Id}:entry");

        var reviewer = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: true);
        var reviewed = await editor.ValidateAsync(candidate.Id, candidate, reviewer);

        reviewed.IsValid.Should().BeTrue("a reviewer reads every draft, so it is a target for them");
        reviewed.Issues.Should().NotContain(issue => issue.Code == "target_map_unknown");

        // The same candidate for an ordinary account: the draft is not theirs, so it is not in their world.
        var stranger = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);
        var scoped = await editor.ValidateAsync(candidate.Id, candidate, stranger);

        scoped.IsValid.Should().BeFalse();
        scoped.Issues.Should().Contain(issue => issue.Code == "target_map_unknown");
    }

    [Fact]
    public async Task ValidateAsync_StillReportsAnUnknownNodeOnAVisibleMap()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var author = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);
        var (own, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "node-check-target", "Node Check Target"),
            author.AccountId);

        // Visible target, absent node: the rule that keeps a typo out of a pickable exit still applies.
        var candidate = CandidateExitingTo("zone:node-check-candidate", own!.Id, $"{own.Id}:ghost");
        var result = await editor.ValidateAsync(candidate.Id, candidate, author);

        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Code == "target_node_unknown");
    }

    [Fact]
    public async Task ValidateAsync_ValidatesAnUnsavedCandidateFromItsOwnNodes()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        // Nothing is stored under this id, and the exit points back into the submitted graph: a validate-before-
        // create has to judge the graph it was handed, which is what makes a self-reference resolvable at all.
        var candidate = CandidateExitingTo(
            "zone:unsaved-preview",
            "zone:unsaved-preview",
            "zone:unsaved-preview:entry");
        var author = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);

        var result = await editor.ValidateAsync(candidate.Id, candidate, author);

        result.IsValid.Should().BeTrue();
        result.Issues.Should().NotContain(issue =>
            issue.Code == "target_map_unknown" || issue.Code == "target_node_unknown");
    }

    [Fact]
    public async Task ValidateAsync_JudgesACandidateForAHiddenIdFromTheSubmittedGraph()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var (hidden, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "stored-private-draft", "Stored Private Draft"),
            Guid.NewGuid());

        // The candidate reuses the hidden map's id and exits to a node that exists only on the stored row the
        // caller cannot read. The submitted graph is the world, so that node is unknown.
        var entryNodeId = $"{hidden!.Id}:arrival";
        var exitNodeId = $"{hidden.Id}:exit";
        var candidate = new MapGraphDto(
            hidden.Id,
            "Zone",
            "preview-probe",
            "Preview Probe",
            string.Empty,
            entryNodeId,
            [
                new MapNodeDto(
                    entryNodeId, hidden.Id, "EntryPoint", null, "Arrival", string.Empty, null, 0, 0,
                    true, false, null, null, false, null, null, null, 0),
                new MapNodeDto(
                    exitNodeId, hidden.Id, "ZoneExit", null, "Way out", string.Empty, null, 1, 0,
                    false, true, hidden.Id, $"{hidden.Id}:entry", false, null, null, null, 10),
            ],
            [
                new MapEdgeDto(Guid.NewGuid(), hidden.Id, entryNodeId, exitNodeId, "East", "Walk", null, true, false),
            ]);

        var stranger = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);
        var result = await editor.ValidateAsync(candidate.Id, candidate, stranger);

        result.IsValid.Should().BeFalse("the stored row's entry node is not part of the submitted graph");
        result.Issues.Should().Contain(issue => issue.Code == "target_node_unknown");
        result.Issues.Should().NotContain(issue => issue.Code == "target_map_unknown");
    }

    [Fact]
    public async Task ValidateAsync_DoesNotAttributeASiblingsCrossMapErrorToTheCandidate()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var callerAccount = Guid.NewGuid();
        var caller = new MapCaller(callerAccount, CanManageAny: false, CanReview: false);

        // Someone else's hidden draft, which the caller's own map exits to. Visibility removes it from the
        // caller's world, and the sibling's exit is what used to surface as a cross-map error on this pass.
        var (hidden, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "hidden-neighbour", "Hidden Neighbour"),
            Guid.NewGuid());

        var (own, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "own-neighbour", "Own Neighbour"),
            callerAccount);

        var ownGraph = (await editor.GetAsync(own!.Id, caller))!;
        var neighbourExit = new MapNodeDto(
            $"{own.Id}:exit",
            own.Id,
            "ZoneExit",
            null,
            "A collaborator's door",
            string.Empty,
            null,
            1,
            0,
            false,
            true,
            hidden!.Id,
            $"{hidden.Id}:entry",
            false,
            null,
            null,
            null,
            10);
        var saved = await editor.SaveAsync(
            own.Id,
            ownGraph with { Nodes = [.. ownGraph.Nodes, neighbourExit] },
            ownGraph.Version,
            caller);
        saved.Success.Should().BeTrue("the whole catalog knows the hidden map, so the author's save is accepted");

        var candidate = CandidateExitingTo("zone:own-candidate", $"{own.Id}", $"{own.Id}:entry");
        var result = await editor.ValidateAsync(candidate.Id, candidate, caller);

        result.IsValid.Should().BeTrue(
            "a sibling's broken exit is the sibling's issue; only this candidate's graph is reported");
        result.Issues.Should().NotContain(issue => issue.Code == "target_map_unknown");
        result.Issues.Should().OnlyContain(issue => issue.MapId == null || issue.MapId == candidate.Id);
    }

    [Fact]
    public async Task GetAsync_CompactsSparseAuthoredCoordinates()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        // The seeded region graph is authored on a scattered grid — x=2 beside x=34, y=14 beside y=36. Those
        // numbers are an ordering, not a distance, and rendering them literally made the canvas thousands of
        // pixels wide for six nodes.
        var graph = (await editor.GetAsync("region:cinderplain", Editor))!;

        var columns = graph.Nodes.Select(node => node.LayoutX).OfType<int>().Distinct().Order().ToList();
        var rows = graph.Nodes.Select(node => node.LayoutY).OfType<int>().Distinct().Order().ToList();

        columns.Should().Equal(Enumerable.Range(0, columns.Count), "every used column collapses onto the next");
        rows.Should().Equal(Enumerable.Range(0, rows.Count), "every used row collapses onto the next");
        // The shape survives: the entry sits left of the zone it leads to, which is what the author drew.
        var entry = graph.Nodes.Single(node => node.IsEntryPoint);
        var firstZone = graph.Nodes.First(node => node.NodeType == "Zone");
        entry.LayoutX.Should().BeLessThan(firstZone.LayoutX!.Value);
    }

    [Fact]
    public async Task ListAsync_ShowsLiveMapsToEveryoneAndDraftsOnlyToTheirAuthor()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var author = Guid.NewGuid();
        var (draft, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "draft-zone", "Draft Zone"),
            author);
        var stranger = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);

        (await editor.ListAsync(stranger)).Should().NotContain(
            map => map.Id == draft!.Id,
            "a draft is not part of the public portal");

        var own = (await editor.ListAsync(new MapCaller(author, false, false)))
            .Single(map => map.Id == draft!.Id);
        own.CanEdit.Should().BeTrue("the author may write their own map");

        // A live map is public whatever its author, and a stranger still cannot write it.
        var live = await db.Maps.SingleAsync(map => map.Id == HalrowMapId);
        live.IsActive = true;
        await db.SaveChangesAsync();

        var strangerView = await editor.ListAsync(stranger);
        strangerView.Should().Contain(map => map.Id == HalrowMapId);
        strangerView.Single(map => map.Id == HalrowMapId).CanEdit.Should().BeFalse();
    }

    [Fact]
    public async Task GetAsync_HidesADraftFromAStrangerAndMarksTheAuthorsOwnEditable()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var author = Guid.NewGuid();
        var (draft, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "hidden-zone", "Hidden Zone"),
            author);

        (await editor.GetAsync(draft!.Id, new MapCaller(Guid.NewGuid(), false, false))).Should().BeNull();
        (await editor.GetAsync(draft.Id, Editor)).Should().NotBeNull();

        var own = await editor.GetAsync(draft.Id, new MapCaller(author, false, false));
        own!.CanEdit.Should().BeTrue();
    }

    [Fact]
    public async Task GetAsync_StillHidesAStrangersDraft()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var (draft, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "stranger-hidden-zone", "Stranger Hidden Zone"), Guid.NewGuid());

        // Pins the answer after the check moved into `MapCaller.CanSee`: the same read, the same null.
        (await editor.GetAsync(draft!.Id, new MapCaller(Guid.NewGuid(), false, false))).Should().BeNull();

        // And the path the predicate adds: reviewing is enough on its own, without managing content.
        (await editor.GetAsync(draft.Id, new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: true)))
            .Should().NotBeNull();
    }

    [Fact]
    public async Task SaveAndDelete_RefuseAMapCreatedByAnotherAccount()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var author = Guid.NewGuid();
        var (draft, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "guarded-zone", "Guarded Zone"),
            author);
        var stranger = new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false);

        var save = await editor.SaveAsync(draft!.Id, draft, draft.Version, stranger);
        save.Success.Should().BeFalse();
        save.Status.Should().Be("forbidden");

        var delete = await editor.DeleteDraftAsync(draft.Id, stranger);
        delete.Success.Should().BeFalse();
        delete.Status.Should().Be("forbidden");

        // The author gets past ownership; the graph then has to satisfy the world validator on its own.
        (await editor.SaveAsync(draft.Id, draft, draft.Version, new MapCaller(author, false, false)))
            .Status.Should().NotBe("forbidden");
        (await editor.DeleteDraftAsync(draft.Id, new MapCaller(author, false, false)))
            .Success.Should().BeTrue();
    }

    [Fact]
    public async Task SubmitAsync_RefusesAMapSubmittedByAStranger()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var (draft, _) = await editor.CreateDraftAsync(
            new MapCreateRequest("Zone", "submit-zone", "Submit Zone"),
            Guid.NewGuid());

        var refused = await editor.SubmitAsync(
            draft!.Id,
            new MapCaller(Guid.NewGuid(), CanManageAny: false, CanReview: false));

        refused.Status.Should().Be("forbidden");
    }

    [Fact]
    public async Task SaveAsync_ReturnsNotFoundForAnUnknownMap()
    {
        var (db, editor) = await SeededAsync();
        await using var _ = db;

        var graph = (await editor.GetAsync(HalrowMapId, Editor))!;

        var result = await editor.SaveAsync("zone:nowhere", graph with { Id = "zone:nowhere" }, 1, Editor);

        result.Success.Should().BeFalse();
        result.Status.Should().Be("not_found");
    }
}
