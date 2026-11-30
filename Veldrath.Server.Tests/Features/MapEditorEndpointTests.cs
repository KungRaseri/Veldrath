using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RealmEngine.Data.Persistence;
using RealmEngine.Data.Seeders;
using Veldrath.Contracts.Map;
using Veldrath.Server.Data;
using Veldrath.Server.Data.Entities;
using Veldrath.Server.Tests.Infrastructure;

namespace Veldrath.Server.Tests.Features;

/// <summary>
/// HTTP-level tests for the map authoring endpoints.
/// </summary>
/// <remarks>
/// The group used to require <c>content.manage</c> for reads as well, which made the read-only Foundry view
/// unreachable for a Reviewer. That split, and the validate-only endpoint that must never write, are the two
/// things a service-level test cannot prove.
/// </remarks>
[Collection("Integration")]
[Trait("Category", "Integration")]
public class MapEditorEndpointTests(WebAppFactory factory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private async Task<HttpClient> AuthedClientAsync(string username, params string[] roles)
    {
        var (token, _) = await factory.CreateAccountTokenAsync(username, roles);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>Seeds the authored graphs when the content database is empty and returns one with nodes.</summary>
    private async Task<string> EnsureAMapAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();

        if (!await db.Maps.AnyAsync())
        {
            await ZoneLocationsSeeder.SeedAsync(db);
            await ZoneLocationsConnectionSeeder.SeedAsync(db);
            await MapGraphSeeder.SeedAsync(db);
        }

        return await db.Maps
            .Where(map => map.Nodes.Count > 1)
            .Select(map => map.Id)
            .FirstAsync();
    }

    private static Task<MapGraphDto?> ReadMapAsync(HttpClient client, string mapId) =>
        client.GetFromJsonAsync<MapGraphDto>(
            $"/api/content/maps/{Uri.EscapeDataString(mapId)}",
            Json);

    /// <summary>Gives a graph a way out, pointing at a seeded region entry, so approval will accept it.</summary>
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

    /// <summary>Posts a validate request for the graph's own id, which is what the editor does.</summary>
    /// <param name="client">Caller's client.</param>
    /// <param name="graph">Candidate graph whose id is also the route id.</param>
    /// <returns>The validate response.</returns>
    private static Task<HttpResponseMessage> PostValidateAsync(HttpClient client, MapGraphDto graph) =>
        client.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(graph.Id)}/validate",
            new MapGraphValidationRequest(graph),
            Json);

    /// <summary>
    /// A minimal zone graph — an entry node and a reachable way out — used as the candidate a preview is asked
    /// about. Its owner slug is distinctive so it cannot be mistaken for seeded content.
    /// </summary>
    /// <param name="mapId">Id the candidate claims, and the route id it is posted to.</param>
    /// <param name="targetMapId">Map its exit points at.</param>
    /// <param name="targetNodeId">Node on that map the exit arrives at.</param>
    /// <returns>The candidate graph.</returns>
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

    /// <summary>
    /// Removes the synthetic maps a preview test created, so the shared content database is left as it was
    /// found for every other test in the collection.
    /// </summary>
    /// <param name="mapIds">Ids of the maps to remove.</param>
    private async Task DeleteMapsAsync(params string[] mapIds)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();

        foreach (var mapId in mapIds)
        {
            var map = await db.Maps.SingleOrDefaultAsync(candidate => candidate.Id == mapId);
            if (map is not null) db.Maps.Remove(map);
        }

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Reads_RequireAnAccountButNotAContentPermission()
    {
        using var anonymous = factory.CreateClient();
        (await anonymous.GetAsync("/api/content/maps")).StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized, "the graph carries hidden nodes and unlock keys");

        // The portal is public to signed-in accounts: reading the world graph is not a staff capability.
        using var client = await AuthedClientAsync("MapPlainReader");
        (await client.GetAsync("/api/content/maps")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Reads_AreAllowedForAReviewerWithoutTheWritePermission()
    {
        await EnsureAMapAsync();
        using var client = await AuthedClientAsync("MapCuratorReader", "Curator");

        var response = await client.GetAsync("/api/content/maps");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Targets_ListTheSeededReferencesForAnySignedInAccount()
    {
        await EnsureAMapAsync();

        using var anonymous = factory.CreateClient();
        (await anonymous.GetAsync("/api/content/maps/targets")).StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized);

        using var client = await AuthedClientAsync("MapPlainTargets");
        var targets = await client.GetFromJsonAsync<MapTargetsDto>("/api/content/maps/targets", Json);

        targets!.Maps.Should().NotBeEmpty();
        targets.Zones.Should().NotBeEmpty();
        targets.Locations.Should().NotBeEmpty();
        targets.Regions.Should().NotBeEmpty();
        targets.Nodes.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Get_ReturnsNotFoundForAnUnknownMap()
    {
        using var client = await AuthedClientAsync("MapEditorReader", "ContentEditor");

        var response = await client.GetAsync("/api/content/maps/zone:nowhere");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Validate_IsOpenToAnySignedInAccount()
    {
        var mapId = await EnsureAMapAsync();
        using var plain = await AuthedClientAsync("MapPlainValidator");
        var graph = await ReadMapAsync(plain, mapId);

        var response = await plain.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(mapId)}/validate",
            new MapGraphValidationRequest(graph!),
            Json);

        // Validating answers what a save would say and writes nothing, and the graph it reads is already
        // readable by the same account, so it is not a write permission.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Validate_ReportsAnExitToANodeTheTargetMapDoesNotHave_AndWritesNothing()
    {
        var mapId = await EnsureAMapAsync();
        using var client = await AuthedClientAsync("MapEditorValidator", "ContentEditor");
        var graph = (await ReadMapAsync(client, mapId))!;
        var exit = graph.Nodes.First(node => !string.IsNullOrWhiteSpace(node.TargetMapId));

        var broken = graph with
        {
            Nodes = graph.Nodes
                .Select(node => node.Id == exit.Id ? node with { TargetNodeId = "ghost-node" } : node)
                .ToList(),
        };

        var response = await client.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(mapId)}/validate",
            new MapGraphValidationRequest(broken),
            Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<MapGraphValidationResponse>(Json);
        result!.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Code == "target_node_unknown");

        var stored = await ReadMapAsync(client, mapId);
        stored!.Version.Should().Be(graph.Version, "a validate pass must not write");
        stored.Nodes.Single(node => node.Id == exit.Id).TargetNodeId.Should().Be(exit.TargetNodeId);
    }

    [Fact]
    public async Task Validate_AnswersAPrivateDraftTargetExactlyLikeAnAbsentOne()
    {
        await EnsureAMapAsync();

        // Another author's draft: it is real, but it is not the stranger's to read.
        var (authorToken, _) = await factory.CreateAccountTokenAsync("MapScope_Author");
        using var author = factory.CreateClient();
        author.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authorToken);

        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "scope-hidden-target", "Scope Hidden Target"),
            Json);
        var hidden = (await created.Content.ReadFromJsonAsync<MapGraphDto>(Json))!;

        using var stranger = await AuthedClientAsync("MapScope_Stranger");
        var candidate = CandidateExitingTo("zone:scope-probe", hidden.Id, $"{hidden.Id}:entry");

        try
        {
            var whileHidden = await PostValidateAsync(stranger, candidate);
            var hiddenBody = await whileHidden.Content.ReadAsStringAsync();

            // Delete the row. The only difference between the two passes is whether the inaccessible map exists.
            await DeleteMapsAsync(hidden.Id);

            var whenAbsent = await PostValidateAsync(stranger, candidate);
            var absentBody = await whenAbsent.Content.ReadAsStringAsync();

            whileHidden.StatusCode.Should().Be(HttpStatusCode.OK);
            whenAbsent.StatusCode.Should().Be(HttpStatusCode.OK);

            var result = JsonSerializer.Deserialize<MapGraphValidationResponse>(hiddenBody, Json)!;
            result.IsValid.Should().BeFalse("the target is not one this caller may see");
            result.Issues.Should().Contain(issue => issue.Code == "target_map_unknown");

            absentBody.Should().Be(
                hiddenBody,
                "an ordinary account must not be able to tell another author's draft from a map that does not exist");
        }
        finally
        {
            await DeleteMapsAsync(hidden.Id, candidate.Id);
        }
    }

    [Fact]
    public async Task Validate_KeepsTheCallersOwnDraftAValidTarget()
    {
        await EnsureAMapAsync();

        using var author = await AuthedClientAsync("MapScope_OwnAuthor");
        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "scope-own-target", "Scope Own Target"),
            Json);
        var target = (await created.Content.ReadFromJsonAsync<MapGraphDto>(Json))!;
        var candidate = CandidateExitingTo("zone:scope-own-candidate", target.Id, $"{target.Id}:entry");

        try
        {
            var response = await PostValidateAsync(author, candidate);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var result = (await response.Content.ReadFromJsonAsync<MapGraphValidationResponse>(Json))!;
            result.IsValid.Should().BeTrue("the author may read the draft their exit points at");
            result.Issues.Should().NotContain(issue => issue.Code == "target_map_unknown");

            // A preview writes nothing, which is the contract the editor relies on between keystrokes.
            (await ReadMapAsync(author, target.Id))!.Version.Should().Be(target.Version);
        }
        finally
        {
            await DeleteMapsAsync(target.Id, candidate.Id);
        }
    }

    [Fact]
    public async Task Validate_KeepsALiveMapAValidTargetForAnOrdinaryAccount()
    {
        await EnsureAMapAsync();

        using var author = await AuthedClientAsync("MapScope_LiveAuthor");
        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "scope-live-target", "Scope Live Target"),
            Json);
        var live = (await created.Content.ReadFromJsonAsync<MapGraphDto>(Json))!;

        // Approval is what sets this flag, and a live map is public — so a stranger may point at it.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
            var row = await db.Maps.SingleAsync(map => map.Id == live.Id);
            row.IsActive = true;
            await db.SaveChangesAsync();
        }

        using var stranger = await AuthedClientAsync("MapScope_LiveStranger");
        var candidate = CandidateExitingTo("zone:scope-live-candidate", live.Id, $"{live.Id}:entry");

        try
        {
            var response = await PostValidateAsync(stranger, candidate);
            var result = (await response.Content.ReadFromJsonAsync<MapGraphValidationResponse>(Json))!;

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.IsValid.Should().BeTrue("a live map is in everyone's world");
            result.Issues.Should().NotContain(issue => issue.Code == "target_map_unknown");
        }
        finally
        {
            await DeleteMapsAsync(live.Id, candidate.Id);
        }
    }

    [Fact]
    public async Task Validate_AcceptsADraftForACallerWhoMayReviewIt()
    {
        await EnsureAMapAsync();

        var (authorToken, _) = await factory.CreateAccountTokenAsync("MapScope_ReviewAuthor");
        using var author = factory.CreateClient();
        author.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authorToken);

        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "scope-review-target", "Scope Review Target"),
            Json);
        var draft = (await created.Content.ReadFromJsonAsync<MapGraphDto>(Json))!;
        var candidate = CandidateExitingTo("zone:scope-review-candidate", draft.Id, $"{draft.Id}:entry");

        try
        {
            using var reviewer = await AuthedClientAsync("MapScope_Reviewer", "Curator");
            var reviewed = await PostValidateAsync(reviewer, candidate);
            var reviewedResult = (await reviewed.Content.ReadFromJsonAsync<MapGraphValidationResponse>(Json))!;

            reviewedResult.IsValid.Should().BeTrue("deciding on a draft is the reviewer's job, so they can see it");

            // The same candidate for an ordinary account: the draft is not theirs, so it is not in their world.
            using var stranger = await AuthedClientAsync("MapScope_ReviewStranger");
            var scoped = await PostValidateAsync(stranger, candidate);
            var scopedResult = (await scoped.Content.ReadFromJsonAsync<MapGraphValidationResponse>(Json))!;

            scopedResult.IsValid.Should().BeFalse();
            scopedResult.Issues.Should().Contain(issue => issue.Code == "target_map_unknown");
        }
        finally
        {
            await DeleteMapsAsync(draft.Id, candidate.Id);
        }
    }

    [Fact]
    public async Task Validate_StillReportsAnUnknownNodeOnAVisibleMap()
    {
        await EnsureAMapAsync();

        using var author = await AuthedClientAsync("MapScope_NodeAuthor");
        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "scope-node-target", "Scope Node Target"),
            Json);
        var target = (await created.Content.ReadFromJsonAsync<MapGraphDto>(Json))!;

        // Visible target, absent node: the rule that keeps a typo out of a pickable exit is not a visibility
        // question, so scoping the snapshot must leave it alone.
        var candidate = CandidateExitingTo("zone:scope-node-candidate", target.Id, $"{target.Id}:ghost");

        try
        {
            var response = await PostValidateAsync(author, candidate);
            var result = (await response.Content.ReadFromJsonAsync<MapGraphValidationResponse>(Json))!;

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.IsValid.Should().BeFalse();
            result.Issues.Should().Contain(issue => issue.Code == "target_node_unknown");
        }
        finally
        {
            await DeleteMapsAsync(target.Id, candidate.Id);
        }
    }

    [Fact]
    public async Task Validate_JudgesACandidateForAHiddenIdFromTheSubmittedGraph()
    {
        await EnsureAMapAsync();

        var (authorToken, _) = await factory.CreateAccountTokenAsync("MapScope_HiddenIdAuthor");
        using var author = factory.CreateClient();
        author.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authorToken);

        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "scope-private-id", "Scope Private Id"),
            Json);
        var hidden = (await created.Content.ReadFromJsonAsync<MapGraphDto>(Json))!;

        // The candidate reuses the hidden map's id but names its own entry node, and exits to a node that exists
        // only on the stored row. Visibility removed that row, so the submitted graph is the world.
        var entryNodeId = $"{hidden.Id}:arrival";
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

        using var stranger = await AuthedClientAsync("MapScope_HiddenIdStranger");

        try
        {
            var response = await PostValidateAsync(stranger, candidate);
            var body = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<MapGraphValidationResponse>(body, Json)!;

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            result.IsValid.Should().BeFalse("the stored row's entry node is not part of the submitted graph");
            result.Issues.Should().Contain(issue => issue.Code == "target_node_unknown");
            result.Issues.Should().NotContain(
                issue => issue.Code == "target_map_unknown",
                "the candidate's own id is the map it exits to, and it was submitted");
            body.Should().NotContain("Scope Private Id", "nothing persisted on the hidden row may be echoed back");
        }
        finally
        {
            await DeleteMapsAsync(hidden.Id, candidate.Id);
        }
    }

    [Fact]
    public async Task Validate_RequiresASignedInAccount()
    {
        var candidate = CandidateExitingTo(
            "zone:scope-anon-probe",
            "zone:scope-anon-target",
            "zone:scope-anon-target:entry");

        using var anonymous = factory.CreateClient();
        var response = await PostValidateAsync(anonymous, candidate);

        response.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized,
            "the preview answers questions about the world, so it has to know who is asking");
    }

    [Fact]
    public async Task Save_RefusesAStaleVersion()
    {
        var mapId = await EnsureAMapAsync();
        using var client = await AuthedClientAsync("MapEditorSaver", "ContentEditor");
        var graph = (await ReadMapAsync(client, mapId))!;

        var response = await client.PutAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(mapId)}",
            new MapGraphWriteRequest(graph, graph.Version + 42),
            Json);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Create_OpensADraftForAnySignedInAccount()
    {
        using var anonymous = factory.CreateClient();
        (await anonymous.PostAsJsonAsync(
                "/api/content/maps",
                new MapCreateRequest("Zone", "anon-zone", "Nope"),
                Json))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var plain = await AuthedClientAsync("MapPlainCreator");
        var created = await plain.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "plain-zone", "Plain Zone"),
            Json);

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var draft = await created.Content.ReadFromJsonAsync<MapGraphDto>(Json);
        draft!.IsActive.Should().BeFalse("a new map is a draft");
        draft.CanEdit.Should().BeTrue("the account that created a map is its author");
    }

    [Fact]
    public async Task Save_RefusesAMapCreatedByAnotherAccount()
    {
        var (authorToken, _) = await factory.CreateAccountTokenAsync("MapOwn_Author");
        using var author = factory.CreateClient();
        author.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authorToken);
        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "own-zone", "Own Zone"),
            Json);
        var draft = await created.Content.ReadFromJsonAsync<MapGraphDto>(Json);

        using var stranger = await AuthedClientAsync("MapOwn_Stranger");
        var refused = await stranger.PutAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft!.Id)}",
            new MapGraphWriteRequest(draft with { Name = "Hijacked" }, draft.Version),
            Json);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // The same write succeeds for the author, which is what shows the refusal above was ownership and not
        // the graph.
        var saved = await author.PutAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}",
            new MapGraphWriteRequest(draft with { Name = "Own Zone Renamed" }, draft.Version),
            Json);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadMapAsync(author, draft.Id))!.Name.Should().Be("Own Zone Renamed");
    }

    [Fact]
    public async Task Save_RefusesALiveMapForItsAuthor()
    {
        var (authorToken, _) = await factory.CreateAccountTokenAsync("MapLive_Author");
        using var author = factory.CreateClient();
        author.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authorToken);

        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "live-author-zone", "Live Author Zone"),
            Json);
        var draft = (await created.Content.ReadFromJsonAsync<MapGraphDto>(Json))!;

        // Approval is what sets this flag, and it is the one gameplay reads — so the map is live from here on.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ContentDbContext>();
            var row = await db.Maps.SingleAsync(map => map.Id == draft.Id);
            row.IsActive = true;
            await db.SaveChangesAsync();
        }

        var refused = await author.PutAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}",
            new MapGraphWriteRequest(draft with { Name = "Renamed While Live" }, draft.Version),
            Json);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await refused.Content.ReadFromJsonAsync<MapGraphSaveResponse>(Json);
        body!.Success.Should().BeFalse();
        body.Message.Should().Be(
            $"Map '{draft.Id}' is live. Authors cannot save changes to live maps until map revisions are supported.",
            "the client shows this sentence to the author verbatim");

        // The refused write left the graph players walk alone.
        (await ReadMapAsync(author, draft.Id))!.Name.Should().Be("Live Author Zone");
    }

    [Fact]
    public async Task Delete_RefusesADraftCreatedByAnotherAccount()
    {
        var (authorToken, _) = await factory.CreateAccountTokenAsync("MapDel_Author");
        using var author = factory.CreateClient();
        author.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authorToken);
        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "del-zone", "Del Zone"),
            Json);
        var draft = await created.Content.ReadFromJsonAsync<MapGraphDto>(Json);

        using var stranger = await AuthedClientAsync("MapDel_Stranger");
        (await stranger.DeleteAsync($"/api/content/maps/{Uri.EscapeDataString(draft!.Id)}"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await author.DeleteAsync($"/api/content/maps/{Uri.EscapeDataString(draft.Id)}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetAndList_HideAnotherAccountsDraft_AndMarkTheAuthorsOwnAsEditable()
    {
        var (authorToken, _) = await factory.CreateAccountTokenAsync("MapList_Author");
        using var author = factory.CreateClient();
        author.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authorToken);
        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "list-zone", "List Zone"),
            Json);
        var draft = await created.Content.ReadFromJsonAsync<MapGraphDto>(Json);

        using var stranger = await AuthedClientAsync("MapList_Stranger");
        var strangerList = await stranger.GetFromJsonAsync<List<MapSummaryDto>>("/api/content/maps", Json);
        strangerList!.Should().NotContain(map => map.Id == draft!.Id, "a draft belongs to its author");

        (await stranger.GetAsync($"/api/content/maps/{Uri.EscapeDataString(draft!.Id)}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        var authorList = await author.GetFromJsonAsync<List<MapSummaryDto>>("/api/content/maps", Json);
        authorList!.Single(map => map.Id == draft!.Id).CanEdit.Should().BeTrue();

        // An editor sees every draft, and may write it.
        using var editor = await AuthedClientAsync("MapList_Editor", "ContentEditor");
        var editorList = await editor.GetFromJsonAsync<List<MapSummaryDto>>("/api/content/maps", Json);
        editorList!.Single(map => map.Id == draft!.Id).CanEdit.Should().BeTrue();
        (await editor.GetAsync($"/api/content/maps/{Uri.EscapeDataString(draft.Id)}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Targets_OmitsAStrangersDraftFromTheSerialisedBody()
    {
        var liveMapId = await EnsureAMapAsync();

        using var author = await AuthedClientAsync("MapTargets_Author");
        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "targets-draft-zone", "Targets Draft Zone"),
            Json);
        var draft = (await created.Content.ReadFromJsonAsync<MapGraphDto>(Json))!;

        using var stranger = await AuthedClientAsync("MapTargets_Stranger");
        var body = await stranger.GetStringAsync("/api/content/maps/targets");

        // This one is a response-shape bug: the id, the owner slug and the name of a stranger's draft must all be
        // absent from the payload, not merely unlinked.
        body.Should().NotContain(draft.Id);
        body.Should().NotContain("targets-draft-zone");
        body.Should().NotContain("Targets Draft Zone");
        body.Should().Contain(liveMapId, "live maps are still listed for everyone");
    }

    [Fact]
    public async Task List_ReportsTheVerdictForAMapAwaitingADecision()
    {
        using var author = await AuthedClientAsync("MapQueueVerdict_Author", "ContentEditor");

        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "queue-verdict-zone", "Queue Verdict Zone"),
            Json);
        var submitted = (await created.Content.ReadFromJsonAsync<MapGraphDto>(Json))!;
        (await author.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(submitted.Id)}/submit",
            new { },
            Json)).StatusCode.Should().Be(HttpStatusCode.OK);

        // A second draft nobody submitted, to prove the verdict is scoped to the queue.
        var otherCreated = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "queue-verdict-other", "Queue Verdict Other"),
            Json);
        var draftOnly = (await otherCreated.Content.ReadFromJsonAsync<MapGraphDto>(Json))!;

        var list = (await author.GetFromJsonAsync<List<MapSummaryDto>>("/api/content/maps", Json))!;

        // The queue answers "would approval accept this?" with the rules the decision re-runs, so the review
        // page no longer has to read and validate every row itself.
        var awaiting = list.Single(map => map.Id == submitted.Id);
        awaiting.Review.Should().NotBeNull();
        awaiting.Review!.Status.Should().Be("blocked");
        awaiting.Review.Errors.Should().Be(0, "the missing exit is a warning, and approval still refuses it");
        awaiting.Review.Warnings.Should().BeGreaterThan(0);

        // A draft nobody submitted is not in the queue, so it carries no verdict.
        list.Single(map => map.Id == draftOnly.Id).Review.Should().BeNull();
    }

    [Fact]
    public async Task Review_RequiresTheReviewPermission()
    {
        var mapId = await EnsureAMapAsync();
        using var editor = await AuthedClientAsync("MapEditorReviewer", "ContentEditor");

        var response = await editor.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(mapId)}/review",
            new MapReviewRequest(true),
            Json);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Review_AcceptsAnAdminWithoutTheCuratorRole()
    {
        var (authorToken, _) = await factory.CreateAccountTokenAsync("MapAdminGate_Author", "ContentEditor");
        using var author = factory.CreateClient();
        author.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authorToken);

        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "admin-gate-zone", "Admin Gate Zone"),
            Json);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var draft = await created.Content.ReadFromJsonAsync<MapGraphDto>(Json);

        // A draft saves with no way out; approval refuses it. Add the exit first, as an author would.
        var saved = await author.PutAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft!.Id)}",
            new MapGraphWriteRequest(WithAWayOut(draft!), draft!.Version),
            Json);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);

        var submitted = await author.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}/submit",
            new { },
            Json);
        submitted.StatusCode.Should().Be(HttpStatusCode.OK);

        // Admin holds content.review but is not in the Curator role; the old role policy locked it out of a
        // decision it is otherwise trusted to make.
        var (adminToken, _) = await factory.CreateAccountTokenAsync("MapAdminGate_Admin", "Admin");
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var approved = await admin.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}/review",
            new MapReviewRequest(true),
            Json);

        approved.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TheGate_HoldsFromDraftToApproval()
    {
        var (token, authorAccountId) = await factory.CreateAccountTokenAsync("MapGateReviewer", "Admin", "Curator");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var created = await client.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "gate-zone", "Gate Zone"),
            Json);
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        var draft = await created.Content.ReadFromJsonAsync<MapGraphDto>(Json);
        draft!.IsActive.Should().BeFalse("a new map is a draft");

        var early = await client.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}/review",
            new MapReviewRequest(true),
            Json);
        early.StatusCode.Should().Be(HttpStatusCode.Conflict, "nothing was submitted");

        // A draft saves with no way out; approval refuses it. Add the exit first, as an author would.
        var saved = await client.PutAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}",
            new MapGraphWriteRequest(WithAWayOut(draft), draft.Version),
            Json);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);

        var submitted = await client.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}/submit",
            new { },
            Json);
        submitted.StatusCode.Should().Be(HttpStatusCode.OK);

        var approved = await client.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}/review",
            new MapReviewRequest(true),
            Json);
        approved.StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = await ReadMapAsync(client, draft.Id);
        stored!.IsActive.Should().BeTrue();
        stored.ApprovedVersion.Should().Be(stored.Version);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await db.FoundryNotifications.AnyAsync(notification =>
            notification.Kind == FoundryNotificationKind.MapReview &&
            notification.MapId == draft.Id &&
            notification.RecipientId == authorAccountId))
            .Should()
            .BeTrue("the author is told in the inbox they already use for submission decisions");
    }

    [Fact]
    public async Task Deactivating_A_LiveMap_TellsItsAuthor()
    {
        var (authorToken, authorAccountId) = await factory.CreateAccountTokenAsync(
            "MapRetireAuthor",
            "ContentEditor");
        using var author = factory.CreateClient();
        author.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authorToken);

        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "retire-zone", "Retire Zone"),
            Json);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var draft = await created.Content.ReadFromJsonAsync<MapGraphDto>(Json);

        var saved = await author.PutAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft!.Id)}",
            new MapGraphWriteRequest(WithAWayOut(draft!), draft!.Version),
            Json);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);

        var submitted = await author.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}/submit",
            new { },
            Json);
        submitted.StatusCode.Should().Be(HttpStatusCode.OK);

        var (reviewerToken, _) = await factory.CreateAccountTokenAsync("MapRetireReviewer", "Curator");
        using var reviewer = factory.CreateClient();
        reviewer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reviewerToken);

        var approved = await reviewer.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}/review",
            new MapReviewRequest(true),
            Json);
        approved.StatusCode.Should().Be(HttpStatusCode.OK);

        var retired = await reviewer.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}/deactivate",
            new { },
            Json);
        retired.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var notification = await db.FoundryNotifications.SingleAsync(candidate =>
            candidate.Kind == FoundryNotificationKind.MapReview &&
            candidate.MapId == draft.Id &&
            candidate.RecipientId == authorAccountId &&
            candidate.Message.Contains("retired"));

        // The title is the map's name, not its id: the inbox is read by a person, and the author is the only
        // account that learns a live map left the game.
        notification.Title.Should().Be("Retire Zone");
    }

    [Fact]
    public async Task Rejecting_A_SubmittedMap_TellsItsAuthorWhy()
    {
        var (authorToken, authorAccountId) = await factory.CreateAccountTokenAsync(
            "MapRejectAuthor",
            "ContentEditor");
        using var author = factory.CreateClient();
        author.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authorToken);

        var created = await author.PostAsJsonAsync(
            "/api/content/maps",
            new MapCreateRequest("Zone", "reject-zone", "Reject Zone"),
            Json);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var draft = await created.Content.ReadFromJsonAsync<MapGraphDto>(Json);

        var saved = await author.PutAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft!.Id)}",
            new MapGraphWriteRequest(WithAWayOut(draft!), draft!.Version),
            Json);
        saved.StatusCode.Should().Be(HttpStatusCode.OK);

        var submitted = await author.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}/submit",
            new { },
            Json);
        submitted.StatusCode.Should().Be(HttpStatusCode.OK);

        var (reviewerToken, _) = await factory.CreateAccountTokenAsync("MapRejectReviewer", "Curator");
        using var reviewer = factory.CreateClient();
        reviewer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reviewerToken);

        var rejected = await reviewer.PostAsJsonAsync(
            $"/api/content/maps/{Uri.EscapeDataString(draft.Id)}/review",
            new MapReviewRequest(false, "Add a landmark before the exit."),
            Json);
        rejected.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var notification = await db.FoundryNotifications.SingleAsync(candidate =>
            candidate.Kind == FoundryNotificationKind.MapReview &&
            candidate.MapId == draft.Id &&
            candidate.RecipientId == authorAccountId);

        // A rejection that does not carry the reviewer's note is a dead end: the author cannot guess the fix.
        notification.Title.Should().Be("Reject Zone");
        notification.Message.Should().Contain("Add a landmark before the exit.");
    }
}
