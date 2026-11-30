using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Veldrath.Contracts.Content;
using Veldrath.Server.Data;
using Veldrath.Server.Data.Entities;
using Veldrath.Server.Features.Auth;
using Veldrath.Server.Features.Dev;
using Veldrath.Server.Features.LevelUp;
using Veldrath.Server.Features.Quest;
using Veldrath.Server.Tests.Infrastructure;

namespace Veldrath.Server.Tests.Features;

[Collection("Integration")]
[Trait("Category", "Integration")]
public class DevEndpointTests(WebAppFactory factory)
{
    private readonly HttpClient _client = factory.CreateClient();

    // Helper — register + login, return bearer token. The dev group requires admin.debug, so the default
    // caller holds the seeded Developer role, which carries it. Tests that prove a denial ask for an
    // ordinary account (or a permission-only one) instead.
    private async Task<string> GetTokenAsync(string username)
    {
        return (await factory.CreateAccountTokenAsync(username, Roles.Developer)).Token;
    }

    // Helper — authenticate as an account with no role and no permission: an ordinary player.
    private async Task<string> GetOrdinaryTokenAsync(string username)
    {
        return (await factory.CreateAccountTokenAsync(username)).Token;
    }

    /// <summary>
    /// Mints a token for an account that holds <c>admin.debug</c> as a direct user claim and no role at all.
    /// </summary>
    /// <remarks>
    /// This is the proof that the group authorizes on the permission rather than on a role name: no role in
    /// <see cref="Roles"/> grants anything here, only the claim the caller granted explicitly.
    /// </remarks>
    /// <param name="username">Username of the account to create.</param>
    /// <returns>A bearer token whose caller holds <see cref="Permissions.DebugAccess"/>.</returns>
    private async Task<string> GetPermissionOnlyTokenAsync(string username)
    {
        var (_, accountId) = await factory.CreateAccountTokenAsync(username);

        using (var scope = factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<PlayerAccount>>();
            var user = await userManager.FindByNameAsync(username);
            user.Should().NotBeNull($"the test account {username} should exist");

            var added = await userManager.AddClaimAsync(
                user!,
                new Claim(RolePermissionResolver.PermissionClaimType, Permissions.DebugAccess));
            added.Succeeded.Should().BeTrue(string.Join("; ", added.Errors.Select(e => e.Description)));
        }

        // The access snapshot is cached per account in the shared fixture host; the grant must be visible now.
        AccountProvisioningService.Invalidate(accountId);

        return (await factory.CreateAccountTokenAsync(username)).Token;
    }

    // Helper — register, login, create a character, return (token, characterId).
    private async Task<(string Token, Guid CharacterId)> RegisterWithCharacterAsync(string username)
    {
        var token = await GetTokenAsync(username);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var create = await _client.PostAsJsonAsync("/api/characters",
            new { Name = $"Dev_{username}", ClassName = "Warrior" });

        var character = await create.Content.ReadFromJsonAsync<CharacterDto>();
        return (token, character!.Id);
    }

    // ─── GET /api/dev/zones ──────────────────────────────────────────────────

    [Fact]
    public async Task GetDevZones_WithoutAuth_Returns401()
    {
        using var anonClient = factory.CreateClient();
        var response = await anonClient.GetAsync("/api/dev/zones");
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetDevZones_WithAuth_IncludesPlaygroundZone()
    {
        var token = await GetTokenAsync("DevZones_User1");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var zones = await _client.GetFromJsonAsync<ZoneDto[]>("/api/dev/zones");

        zones.Should().NotBeNull();
        zones!.Should().Contain(z => z.Id == "playground");
    }

    [Fact]
    public async Task GetDevZones_WithAuth_ContainsAllPublicZonesPlusPlayground()
    {
        var token = await GetTokenAsync("DevZones_User2");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var devZones = await _client.GetFromJsonAsync<ZoneDto[]>("/api/dev/zones");
        var publicZones = await _client.GetFromJsonAsync<ZoneDto[]>("/api/zones");

        // Dev list should have all public zones plus at least the playground.
        devZones!.Length.Should().BeGreaterThan(publicZones!.Length);
        devZones.Should().Contain(z => z.Id == "playground");
    }

    [Fact]
    public async Task GetDevZones_WithOnlyTheDebugPermission_IsAllowed()
    {
        var token = await GetPermissionOnlyTokenAsync("DevZones_PermissionOnly");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var zones = await _client.GetFromJsonAsync<ZoneDto[]>("/api/dev/zones");

        zones.Should().NotBeNull();
        zones!.Should().Contain(z => z.Id == "playground");
    }

    // ─── The permission gate ─────────────────────────────────────────────────

    /// <summary>
    /// Every route in the group, denied to an ordinary authenticated player in the environment that admits
    /// the tooling, with the two writes leaving the character untouched.
    /// </summary>
    /// <remarks>
    /// The environment check is no longer the whole gate: in <c>Test</c> the routes exist, so the only thing
    /// that can refuse this caller is the group's <c>admin.debug</c> requirement. Running the writes against a
    /// real character is what makes the assertion about state, not just about a status code.
    /// </remarks>
    [Fact]
    public async Task DevEndpoints_OrdinaryAuthenticatedAccount_AreForbiddenAndWriteNothing()
    {
        var token = await GetOrdinaryTokenAsync("DevDenied_Ordinary");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var create = await client.PostAsJsonAsync("/api/characters",
            new { Name = "DevDenied_Hero", ClassName = "Warrior" });
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var character = await create.Content.ReadFromJsonAsync<CharacterDto>();
        character.Should().NotBeNull();

        var before = await ReadStoredCharacterAsync(character!.Id);

        var zones = await client.GetAsync("/api/dev/zones");
        var zone = await client.GetAsync("/api/dev/zones/playground");
        var locations = await client.GetAsync("/api/dev/zones/playground/locations");
        var teleport = await client.PostAsJsonAsync("/api/dev/teleport",
            new { CharacterId = character.Id, ZoneId = "playground" });
        var experience = await client.PostAsJsonAsync("/api/dev/experience",
            new { CharacterId = character.Id, Amount = 100 });

        zones.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the group requires admin.debug");
        zone.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        locations.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        teleport.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        experience.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var after = await ReadStoredCharacterAsync(character.Id);
        after.Should().Be(before, "a denied write must leave the character exactly as it was");
    }

    /// <summary>Reads the stored fields a refused dev write would have changed.</summary>
    /// <param name="characterId">Character to read.</param>
    /// <returns>Zone, location and experience as the database holds them.</returns>
    private async Task<(string Zone, string? Location, long Experience)> ReadStoredCharacterAsync(Guid characterId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var character = await db.Characters.AsNoTracking().SingleAsync(c => c.Id == characterId);
        return (character.CurrentZoneId, character.CurrentZoneLocationSlug, character.Experience);
    }

    // ─── GET /api/zones — public list must never expose playground ───────────

    [Fact]
    public async Task GetPublicZones_NeverReturnsPlaygroundZone()
    {
        var zones = await _client.GetFromJsonAsync<ZoneDto[]>("/api/zones");

        zones.Should().NotContain(z => z.Id == "playground");
    }

    // ─── POST /api/dev/teleport ──────────────────────────────────────────────

    [Fact]
    public async Task Teleport_WithoutAuth_Returns401()
    {
        using var anonClient = factory.CreateClient();
        var response = await anonClient.PostAsJsonAsync("/api/dev/teleport",
            new { CharacterId = Guid.NewGuid(), ZoneId = "playground" });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Teleport_UnknownCharacter_Returns404()
    {
        var token = await GetTokenAsync("DevTeleport_404Char");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _client.PostAsJsonAsync("/api/dev/teleport",
            new { CharacterId = Guid.NewGuid(), ZoneId = "playground" });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Teleport_UnknownZone_Returns404()
    {
        var (_, characterId) = await RegisterWithCharacterAsync("DevTeleport_404Zone");

        var response = await _client.PostAsJsonAsync("/api/dev/teleport",
            new { CharacterId = characterId, ZoneId = "zone-that-does-not-exist" });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Teleport_ValidRequest_Returns200WithUpdatedZone()
    {
        var (token, characterId) = await RegisterWithCharacterAsync("DevTeleport_Happy");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _client.PostAsJsonAsync("/api/dev/teleport",
            new { CharacterId = characterId, ZoneId = "playground" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<TeleportResult>();
        result!.CharacterId.Should().Be(characterId);
        result.ZoneId.Should().Be("playground");
        result.ZoneName.Should().Be("Dev Playground");
    }

    [Fact]
    public async Task Teleport_ValidRequest_PersistsNewZoneOnCharacter()
    {
        var (token, characterId) = await RegisterWithCharacterAsync("DevTeleport_Persist");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        await _client.PostAsJsonAsync("/api/dev/teleport",
            new { CharacterId = characterId, ZoneId = "playground" });

        // Verify the character's CurrentZoneId was updated by fetching the character list.
        var characters = await _client.GetFromJsonAsync<CharacterDto[]>("/api/characters");
        var character = characters!.Single(c => c.Id == characterId);
        character.CurrentZoneId.Should().Be("playground");
    }

    /// <summary>
    /// A teleport survives the next login: the tutorial handoff must not stage the character back at the camp.
    /// </summary>
    /// <remarks>
    /// <c>GameHub.SelectCharacter</c> runs the tutorial handoff on every login of a character that has not started it,
    /// and that handoff places the character on the tutorial start location. A dev teleport is an explicit operator
    /// placement, so it records the handoff's marker; without it the next login reverts the move and a caller that
    /// teleported a character in order to test a zone is handed a character standing in Crestfall. The assertion is
    /// the handoff's own outcome rather than the blob alone: a second run must skip and leave the teleported zone.
    /// </remarks>
    [Fact]
    public async Task Teleport_SurvivesTheTutorialHandoffOnTheNextLogin()
    {
        var (token, characterId) = await RegisterWithCharacterAsync("DevTeleport_Tutorial");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var teleport = await _client.PostAsJsonAsync("/api/dev/teleport",
            new { CharacterId = characterId, ZoneId = "the-droveway" });
        teleport.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<ISender>();
        var tutorial = await mediator.Send(new PrepareTutorialHubCommand(characterId));

        tutorial.Skipped.Should().BeTrue("a character an operator has placed has already been onboarded");
        tutorial.Placed.Should().BeFalse();

        var characters = await _client.GetFromJsonAsync<CharacterDto[]>("/api/characters");
        characters!.Single(c => c.Id == characterId).CurrentZoneId.Should().Be("the-droveway");
    }

    // ─── POST /api/dev/experience ────────────────────────────────────────────

    [Fact]
    public async Task Experience_WithoutAuth_Returns401()
    {
        using var anonClient = factory.CreateClient();
        var response = await anonClient.PostAsJsonAsync("/api/dev/experience",
            new { CharacterId = Guid.NewGuid(), Amount = 100 });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Experience_NonPositiveAward_Returns400()
    {
        var (token, characterId) = await RegisterWithCharacterAsync("DevExperience_Zero");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _client.PostAsJsonAsync("/api/dev/experience",
            new { CharacterId = characterId, Amount = 0 });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Experience_AwardsLevel_AndRecomputesTheDerivedPools()
    {
        var (token, characterId) = await RegisterWithCharacterAsync("DevExperience_Happy");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _client.PostAsJsonAsync("/api/dev/experience",
            new { CharacterId = characterId, Amount = 100, Source = "Test" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<GainExperienceHubResult>();
        result!.Success.Should().BeTrue();
        result.NewLevel.Should().Be(2);
        result.LeveledUp.Should().BeTrue();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var stored = await db.Characters.AsNoTracking().SingleAsync(c => c.Id == characterId);

        stored.Level.Should().Be(2);
        var attributes = JsonSerializer.Deserialize<Dictionary<string, int>>(stored.Attributes)!;
        // The character was created through POST /api/characters, which writes the engine formulas (Con 10 at level 1
        // → 105 health, 53 mana). The award applies the warrior class curve creation encodes — 120 health and 20 mana
        // at level 1, +12/+2 per level — and the stored pool is the floor: level 2 gives 132 health while the 53 mana
        // stays, because the class curve alone would clamp it back to 22.
        attributes["MaxHealth"].Should().Be(132);
        attributes["MaxMana"].Should().Be(53);
        attributes["MaxHealth"].Should().Be(result.MaxHealth);
        attributes["MaxMana"].Should().Be(result.MaxMana);
    }

    // ─── GET /api/dev/zones/{id} ─────────────────────────────────────────────

    [Fact]
    public async Task GetDevZone_WithoutAuth_Returns401()
    {
        using var anonClient = factory.CreateClient();
        var response = await anonClient.GetAsync("/api/dev/zones/playground");
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetDevZone_WithAuth_ReturnsZoneDetails()
    {
        var token = await GetTokenAsync("DevZone_Detail_User1");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _client.GetAsync("/api/dev/zones/playground");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var zone = await response.Content.ReadFromJsonAsync<ZoneDto>();
        zone!.Id.Should().Be("playground");
        zone.Name.Should().Be("Dev Playground");
    }

    [Fact]
    public async Task GetDevZone_UnknownZone_Returns404()
    {
        var token = await GetTokenAsync("DevZone_Detail_404");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _client.GetAsync("/api/dev/zones/zone-that-does-not-exist");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ─── GET /api/dev/zones/{id}/locations ──────────────────────────────────

    [Fact]
    public async Task GetDevZoneLocations_WithoutAuth_Returns401()
    {
        using var anonClient = factory.CreateClient();
        var response = await anonClient.GetAsync("/api/dev/zones/playground/locations");
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetDevZoneLocations_WithAuth_ReturnsAllLocations()
    {
        var token = await GetTokenAsync("DevZoneLoc_All_User1");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var locations = await _client.GetFromJsonAsync<ZoneLocationDto[]>("/api/dev/zones/playground/locations");

        // 13 seeded playground locations (8 visible + 5 hidden)
        locations.Should().NotBeNull();
        locations!.Length.Should().Be(13);
    }

    [Fact]
    public async Task GetDevZoneLocations_IncludesHiddenLocations()
    {
        var token = await GetTokenAsync("DevZoneLoc_Hidden_User1");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var locations = await _client.GetFromJsonAsync<ZoneLocationDto[]>("/api/dev/zones/playground/locations");

        locations!.Should().Contain(l => l.IsHidden);
        locations.Count(l => l.IsHidden).Should().Be(5);
    }

    // ─── POST /api/dev/teleport with LocationSlug ────────────────────────────

    [Fact]
    public async Task Teleport_WithLocationSlug_SetsLocationOnCharacter()
    {
        var (token, characterId) = await RegisterWithCharacterAsync("DevTeleport_Slug");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _client.PostAsJsonAsync("/api/dev/teleport",
            new { CharacterId = characterId, ZoneId = "playground", LocationSlug = "playground-clearing" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<TeleportResult>();
        result!.ZoneId.Should().Be("playground");
        result.LocationSlug.Should().Be("playground-clearing");

        // Verify persistence
        var characters = await _client.GetFromJsonAsync<CharacterDto[]>("/api/characters");
        characters!.Single(c => c.Id == characterId).CurrentZoneLocationSlug.Should().Be("playground-clearing");
    }

    // ─── Environment gate under Production ───────────────────────────────────

    [Fact]
    public async Task DevEndpoints_UnderProduction_AreUnreachableEvenForAnAuthorizedCaller()
    {
        // The shared fixture runs in "Test", which the gate admits. Proving the endpoints are
        // unreachable in production needs a host that is neither Development nor Test.
        await using var production = new ProductionWebAppFactory();
        var (token, accountId) = await production.CreateAccountTokenAsync("DevProd_User");

        // Give the caller the exact permission the group requires, so a 403 below proves the environment
        // refused an otherwise-authorized caller rather than that RBAC was missing.
        using (var scope = production.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<PlayerAccount>>();
            var user = await userManager.FindByIdAsync(accountId.ToString());
            user.Should().NotBeNull("the production host must have created the test caller");

            var granted = await userManager.AddClaimAsync(
                user!,
                new Claim(RolePermissionResolver.PermissionClaimType, Permissions.DebugAccess));
            granted.Succeeded.Should().BeTrue(
                $"the production test caller must hold admin.debug: {string.Join("; ", granted.Errors.Select(e => e.Description))}");

            (await userManager.GetClaimsAsync(user!)).Should().Contain(
                c => c.Type == RolePermissionResolver.PermissionClaimType && c.Value == Permissions.DebugAccess,
                "the setup grant has to be visible before the first request, or the 403 is not about the environment");
        }

        // The production host had no earlier request for this account, but drop any snapshot just in case.
        AccountProvisioningService.Invalidate(accountId);

        using var anonymous = production.CreateClient();
        (await anonymous.GetAsync("/api/dev/zones")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var authenticated = production.CreateClient();
        authenticated.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var zones = await authenticated.GetAsync("/api/dev/zones");
        var zone = await authenticated.GetAsync("/api/dev/zones/playground");
        var locations = await authenticated.GetAsync("/api/dev/zones/playground/locations");
        var teleport = await authenticated.PostAsJsonAsync("/api/dev/teleport",
            new { CharacterId = Guid.NewGuid(), ZoneId = "playground" });
        var experience = await authenticated.PostAsJsonAsync("/api/dev/experience",
            new { CharacterId = Guid.NewGuid(), Amount = 100 });

        // The grant opens the group; the environment check is what refuses it.
        zones.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        zone.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        locations.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        teleport.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        experience.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await zones.Content.ReadAsStringAsync()).Should().Contain("Dev endpoints are not available.");
    }
}
