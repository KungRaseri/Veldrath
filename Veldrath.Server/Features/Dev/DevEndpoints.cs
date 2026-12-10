using System.Text.Json;
using MediatR;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;
using Veldrath.Contracts.Content;
using Veldrath.Contracts.Zones;
using Veldrath.Server.Data;
using Veldrath.Server.Data.Entities;
using Veldrath.Server.Data.Repositories;
using Veldrath.Server.Features.Auth;
using Veldrath.Server.Features.LevelUp;
using Veldrath.Server.Features.Quest;

namespace Veldrath.Server.Features.Dev;

/// <summary>Minimal-API endpoint registrations for developer-only tooling.</summary>
/// <remarks>
/// This group has two independent gates. The named <c>admin.debug</c> permission
/// (<see cref="Permissions.DebugAccess"/>) decides who may use the tooling, and each handler's
/// environment check decides whether the tooling exists at all: outside <c>Development</c> and
/// <c>Test</c> every route answers <c>403 Forbidden</c> whoever holds the grant.
/// <para>
/// The permission is a policy generated from <see cref="Permissions.All"/> in
/// <c>AuthSetup.AddAuthorizationPolicies</c>, so the group names the permission rather than a role:
/// the seeded <see cref="Roles.Developer"/> and <see cref="Roles.Admin"/> roles carry it by default,
/// and an explicitly granted per-account claim works the same way. Keep both gates — dropping the
/// environment check would leave character-moving tooling reachable on a deployed server, and
/// dropping the permission would let any signed-in player move and level any character.
/// </para>
/// </remarks>
public static class DevEndpoints
{
    /// <summary>Maps all developer tooling endpoints onto <paramref name="app"/>.</summary>
    public static IEndpointRouteBuilder MapDevEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/dev")
            .WithTags("dev")
            .RequireAuthorization(Permissions.DebugAccess);

        // Returns all zones, including dev-only sandbox zones hidden from the public API.
        group.MapGet("/zones", async (
            IZoneRepository zones,
            IWebHostEnvironment env) =>
        {
            if (!IsDevEnvironment(env))
                return Results.Problem(
                    title: "Dev endpoints are not available.",
                    statusCode: StatusCodes.Status403Forbidden);

            var all = await zones.GetAllIncludingDevAsync();
            return Results.Ok(all.Select(z => new ZoneDto(
                z.Id, z.Name, z.Description, z.Type.ToString(),
                z.MinLevel, z.MaxPlayers, z.IsStarter,
                OnlinePlayers: 0, z.RegionId, z.HasInn, z.HasMerchant)));
        });

        // Returns details of a single zone, including dev-only zones not visible in the public API.
        group.MapGet("/zones/{id}", async (
            string id,
            ApplicationDbContext db,
            IWebHostEnvironment env) =>
        {
            if (!IsDevEnvironment(env))
                return Results.Problem(
                    title: "Dev endpoints are not available.",
                    statusCode: StatusCodes.Status403Forbidden);

            var zone = await db.Zones.FirstOrDefaultAsync(z => z.Id == id);
            if (zone is null)
                return Results.NotFound(new { Message = $"Zone '{id}' not found." });

            return Results.Ok(new ZoneDto(zone.Id, zone.Name, zone.Description, zone.Type.ToString(),
                zone.MinLevel, zone.MaxPlayers, zone.IsStarter, OnlinePlayers: 0,
                zone.RegionId, zone.HasInn, zone.HasMerchant));
        });

        // Returns ALL locations in a zone, including hidden ones. For dev inspection only.
        group.MapGet("/zones/{id}/locations", async (
            string id,
            ApplicationDbContext db,
            IZoneLocationRepository locationRepo,
            IWebHostEnvironment env) =>
        {
            if (!IsDevEnvironment(env))
                return Results.Problem(
                    title: "Dev endpoints are not available.",
                    statusCode: StatusCodes.Status403Forbidden);

            var zone = await db.Zones.FirstOrDefaultAsync(z => z.Id == id);
            if (zone is null)
                return Results.NotFound(new { Message = $"Zone '{id}' not found." });

            var locations = await locationRepo.GetAllByZoneIdAsync(id);
            return Results.Ok(locations.Select(ToLocationDto));
        });

        // Teleports the given character to the given zone by updating CurrentZoneId.
        group.MapPost("/teleport", async (
            TeleportRequest request,
            ApplicationDbContext db,
            IZoneLocationRepository locationRepo,
            IWebHostEnvironment env) =>
        {
            if (!IsDevEnvironment(env))
                return Results.Problem(
                    title: "Dev endpoints are not available.",
                    statusCode: StatusCodes.Status403Forbidden);

            var character = await db.Characters.FirstOrDefaultAsync(c => c.Id == request.CharacterId);
            if (character is null)
                return Results.NotFound(new { Message = $"Character '{request.CharacterId}' not found." });

            var zone = await db.Zones.FirstOrDefaultAsync(z => z.Id == request.ZoneId);
            if (zone is null)
                return Results.NotFound(new { Message = $"Zone '{request.ZoneId}' not found." });

            character.CurrentZoneId = zone.Id;

            if (request.LocationSlug is not null)
            {
                var location = await locationRepo.GetBySlugAsync(request.LocationSlug);
                if (location is null || !location.ZoneId.Equals(zone.Id, StringComparison.OrdinalIgnoreCase))
                    return Results.NotFound(new { Message = $"Location '{request.LocationSlug}' not found in zone '{zone.Id}'." });
                character.CurrentZoneLocationSlug = location.Slug;
            }
            else
            {
                character.CurrentZoneLocationSlug = null; // clear location within zone on teleport
            }

            // The tutorial handoff runs on every login of a character that has not started it
            // (`GameHub.SelectCharacter` → `PrepareTutorialHubCommand`) and stages that character on the tutorial start
            // location. A teleport is an explicit placement by an operator, so without the handoff's own one-time
            // marker this endpoint would be silently undone by the very login it is preparing for: the character walks
            // in at First Light Camp instead of the zone it was moved to, and the map the caller was moved for never
            // appears. Recording the handoff is what makes "teleport this character to X" hold on the next login.
            character.Attributes = MarkTutorialHandedOff(character.Attributes);

            await db.SaveChangesAsync();

            return Results.Ok(new TeleportResult(character.Id, zone.Id, zone.Name, character.CurrentZoneLocationSlug));
        });

        // Awards experience through the same command a quest turn-in pays through. This exists so a journey spec
        // can prepare a level-appropriate character without a client-callable progression bypass: the game hub
        // deliberately exposes no gain-experience method, and this endpoint is unreachable outside Development/Test.
        group.MapPost("/experience", async (
            ExperienceRequest request,
            ISender mediator,
            IWebHostEnvironment env) =>
        {
            if (!IsDevEnvironment(env))
                return Results.Problem(
                    title: "Dev endpoints are not available.",
                    statusCode: StatusCodes.Status403Forbidden);

            var result = await mediator.Send(new GainExperienceHubCommand
            {
                CharacterId = request.CharacterId,
                Amount = request.Amount,
                Source = request.Source ?? "Dev",
            });

            return result.Success
                ? Results.Ok(result)
                : Results.BadRequest(new { error = result.ErrorMessage });
        });

        return app;
    }

    private static ZoneLocationDto ToLocationDto(ZoneLocationEntry e) =>
        new(e.Slug, e.DisplayName, e.TypeKey, e.ZoneId, e.RarityWeight, e.MinLevel, e.MaxLevel, e.IsHidden);

    /// <summary>
    /// Records the tutorial handoff's one-time marker on the character's attribute blob.
    /// </summary>
    /// <remarks>
    /// The marker is the key <see cref="PrepareTutorialHubCommandHandler.StartedAttributeKey"/> reads, so the endpoint
    /// and the handoff share what "already onboarded" means. They do not share the parsing code: this method copies
    /// <c>PrepareTutorialHubCommandHandler.ParseAttrs</c> instead of calling it, so the two can drift and a change to
    /// the blob shape has to be made in both places. A blob that is absent, empty or malformed is replaced rather
    /// than rejected: the teleport is the operation being performed, and a broken attributes blob is not a reason to
    /// refuse it.
    /// </remarks>
    /// <param name="blob">Raw attributes blob as the character row holds it.</param>
    /// <returns>The blob with the handoff marker set.</returns>
    private static string MarkTutorialHandedOff(string? blob)
    {
        var attrs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(blob) && blob != "{}")
        {
            try
            {
                attrs = JsonSerializer.Deserialize<Dictionary<string, int>>(blob) ?? attrs;
            }
            catch (JsonException)
            {
                // A malformed blob comes back as the marker alone; the character keeps playing either way.
            }
        }

        attrs[PrepareTutorialHubCommandHandler.StartedAttributeKey] = 1;
        return JsonSerializer.Serialize(attrs);
    }

    private static bool IsDevEnvironment(IWebHostEnvironment env) =>
        env.IsDevelopment() || env.IsEnvironment("Test");
}

/// <summary>Request body for the <c>POST /api/dev/teleport</c> endpoint.</summary>
/// <param name="CharacterId">The unique identifier of the character to teleport.</param>
/// <param name="ZoneId">The slug of the destination zone.</param>
/// <param name="LocationSlug">Optional slug of a specific location within the zone to land on.</param>
public record TeleportRequest(Guid CharacterId, string ZoneId, string? LocationSlug = null);

/// <summary>Request body for the <c>POST /api/dev/experience</c> endpoint.</summary>
/// <param name="CharacterId">The unique identifier of the character to advance.</param>
/// <param name="Amount">Experience to award. Must be positive.</param>
/// <param name="Source">Optional label recorded with the award; defaults to <c>"Dev"</c>.</param>
public record ExperienceRequest(Guid CharacterId, int Amount, string? Source = null);

/// <summary>Response body returned by the <c>POST /api/dev/teleport</c> endpoint.</summary>
/// <param name="CharacterId">The character that was teleported.</param>
/// <param name="ZoneId">The zone the character was moved to.</param>
/// <param name="ZoneName">The display name of the destination zone.</param>
/// <param name="LocationSlug">The specific location within the zone, or <see langword="null"/> if no location was requested.</param>
public record TeleportResult(Guid CharacterId, string ZoneId, string ZoneName, string? LocationSlug = null);
