using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RealmEngine.Shared.Abstractions;
using RealmEngine.Shared.Models;
using RealmEngine.Shared.Services;
using Veldrath.Contracts.Chat;
using Veldrath.Contracts.Connection;
using Veldrath.Contracts.Map;
using Veldrath.Server.Data;
using Veldrath.Server.Data.Entities;
using Veldrath.Server.Data.Repositories;
using Veldrath.Server.Features.Auth;
using Veldrath.Server.Features.Characters;
using Veldrath.Server.Features.Characters.Chests;
using Veldrath.Server.Features.Characters.Combat;
using Veldrath.Server.Features.Characters.Harvesting;
using Veldrath.Server.Features.Characters.Npcs;
using Veldrath.Server.Features.Characters.Queries;
using Veldrath.Server.Features.LevelUp;
using Veldrath.Server.Features.Map;
using Veldrath.Server.Features.Party;
using Veldrath.Server.Features.Quest;
using Veldrath.Server.Features.Shop;
using Veldrath.Server.Features.Zones;
using Veldrath.Server.Services;
using Veldrath.Server.Settings;

namespace Veldrath.Server.Hubs;

/// <summary>
/// Real-time game hub. Clients must connect with a valid JWT (passed as query-string
/// <c>access_token</c> parameter, which the JWT middleware picks up from the request).
/// 
/// Flow:
///   1. Client connects (JWT validated automatically). Joins the account-level broadcast group.
///   2. Client calls <see cref="SelectCharacter"/> to attach a character (enforces single active instance).
///   3. Client calls <see cref="EnterZone"/> to join a zone SignalR group.
///   4. All players in the zone receive <c>PlayerEntered</c> / <c>PlayerLeft</c> broadcasts.
///   5. All connections for the same account receive <c>CharacterStatusChanged</c> broadcasts.
/// </summary>
[Authorize]
public class GameHub : Hub
{
    private readonly ILogger<GameHub> _logger;
    private readonly ICharacterRepository _characterRepo;
    private readonly IZoneRepository _zoneRepo;
    private readonly IRegionRepository _regionRepo;
    private readonly IPlayerSessionRepository _playerSessionRepo;
    private readonly IActiveCharacterTracker _activeCharacters;
    private readonly ISender _mediator;
    private readonly IMapGraphRepository _mapRepo;
    private readonly IOptions<VersionCompatibilitySettings> _versionOptions;
    private readonly UserManager<PlayerAccount> _userManager;
    private readonly IOptions<ModerationOptions> _modOptions;
    private readonly ApplicationDbContext _db;
    private readonly IAfkTracker _afk;
    private readonly ICombatSessionStore _sessions;
    private readonly IEnemyInstanceStore _enemies;
    private readonly Veldrath.Server.Features.Zones.IZoneInstanceService? _zoneInstances;
    private readonly IRandomSource _random;
    private readonly IZoneLocationRepository? _locations;
    private readonly IZoneLobbyResolver? _lobbies;
    private readonly IAccountAccessReader? _accounts;

    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Said when a run the character was inside is gone, on the respawn path and on the reconnect path alike: one
    /// sentence, so the two cannot drift into describing the same event two ways.
    /// </summary>
    private const string ExpiredInstanceMessage =
        "The instance you were in has closed. You wake in the shared zone.";

    /// <summary>
    /// Said when the run is gone but the zone's lobby is hidden from this character, so the saved node stands: the
    /// wake could not happen, and a player who is not where they logged out deserves the reason rather than silence.
    /// </summary>
    private const string LockedLobbyMessage =
        "The instance you were in has closed. You wake where you logged out; this zone's safe haven is not yet open to you.";

    /// <summary>Initializes a new instance of <see cref="GameHub"/>.</summary>
    public GameHub(
        ILogger<GameHub> logger,
        ICharacterRepository characterRepo,
        IZoneRepository zoneRepo,
        IRegionRepository regionRepo,
        IPlayerSessionRepository playerSessionRepo,
        IActiveCharacterTracker activeCharacters,
        ISender mediator,
        IMapGraphRepository mapRepo,
        IOptions<VersionCompatibilitySettings> versionOptions,
        UserManager<PlayerAccount> userManager,
        IOptions<ModerationOptions> modOptions,
        ApplicationDbContext db,
        IAfkTracker afk,
        ICombatSessionStore sessions,
        IEnemyInstanceStore enemies,
        Veldrath.Server.Features.Zones.IZoneInstanceService? zoneInstances = null,
        IRandomSource? randomSource = null,
        IZoneLocationRepository? locations = null,
        IZoneLobbyResolver? lobbies = null,
        IAccountAccessReader? accounts = null)
    {
        _logger = logger;
        _characterRepo = characterRepo;
        _zoneRepo = zoneRepo;
        _regionRepo = regionRepo;
        _playerSessionRepo = playerSessionRepo;
        _activeCharacters = activeCharacters;
        _mediator = mediator;
        _mapRepo = mapRepo;
        _versionOptions = versionOptions;
        _userManager = userManager;
        _modOptions = modOptions;
        _db = db;
        _afk = afk;
        _sessions = sessions;
        _enemies = enemies;
        _zoneInstances = zoneInstances;
        _random = randomSource ?? SystemRandomSource.Shared;
        _locations = locations;
        _lobbies = lobbies;
        _accounts = accounts;
    }

    public override async Task OnConnectedAsync()
    {
        var accountId = GetAccountId();

        // Ban check — reject the connection before it joins any groups.
        var user = await _userManager.FindByIdAsync(accountId.ToString());
        if (user is not null && user.IsBanned &&
            (user.BannedUntil is null || user.BannedUntil > DateTimeOffset.UtcNow))
        {
            var banMsg = user.BannedUntil.HasValue
                ? $"Your account is banned until {user.BannedUntil:u}. Reason: {user.BanReason}"
                : $"Your account is permanently banned. Reason: {user.BanReason}";
            await Clients.Caller.SendAsync("OnKicked", new KickedPayload(banMsg));
            Context.Abort();
            return;
        }

        Context.Items["AccountId"] = accountId;

        // Join the per-account group so this connection receives CharacterStatusChanged broadcasts
        await Groups.AddToGroupAsync(Context.ConnectionId, AccountGroup(accountId));

        // Resolve server version from the assembly (Major.Minor only — patch carries no protocol meaning)
        var v = GetType().Assembly.GetName().Version ?? new Version(0, 1);
        var serverVersion = $"{v.Major}.{v.Minor}";
        var minCompatible = _versionOptions.Value.MinCompatibleClientVersion;

        _logger.LogInformation("Client connected: {ConnectionId} (server v{ServerVersion}, minClient v{MinCompat})",
            Context.ConnectionId, serverVersion, minCompatible);

        await Clients.Caller.SendAsync("ServerInfo",
            new ServerInfoPayload(Context.ConnectionId, serverVersion, minCompatible));

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var characterId = _activeCharacters.GetCharacterForConnection(Context.ConnectionId);

        if (exception is null)
        {
            // ── Clean disconnect (explicit sign-out, navigation away) ──
            // Release immediately — the user intended to leave.
            _activeCharacters.Release(Context.ConnectionId);

            if (characterId.HasValue)
            {
                // A clean leave ends the fight immediately; only an unexpected drop gets the grace window.
                await _sessions.RemoveAsync(characterId.Value);
                _afk.TryClear(characterId.Value, out _);
            }

            if (characterId.HasValue && Context.Items.TryGetValue("AccountId", out var aid) && aid is Guid accountId)
            {
                await Clients.Group(AccountGroup(accountId)).SendAsync("CharacterStatusChanged", new
                {
                    CharacterId = characterId.Value,
                    IsOnline = false,
                });
            }

            await LeaveCurrentZoneAsync(Context.ConnectionId, notifyPeers: true);
        }
        else
        {
            // ── Unexpected disconnect (page refresh, network drop, browser close) ──
            // Mark the claim as "disconnecting" but do NOT release it yet.
            // The player has 30 seconds to reconnect with the same character.
            if (characterId.HasValue)
            {
                _activeCharacters.MarkDisconnecting(characterId.Value);

                // Suspend the fight instead of ending it: the row keeps its turn state until the grace window
                // expires and the respawn sweeper prunes it. AFK is ephemeral, so it simply goes away.
                await _sessions.MarkDisconnectedAsync(characterId.Value);
                _afk.TryClear(characterId.Value, out _);

                var capturedCharId = characterId.Value;
                var capturedConnId = Context.ConnectionId;

                // Schedule cleanup after grace period.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(30));
                    var currentHolder = _activeCharacters.GetCharacterForConnection(capturedConnId);
                    if (currentHolder == capturedCharId)
                    {
                        _activeCharacters.Release(capturedConnId);
                    }
                });
            }

            // Still leave the zone group and notify peers — the character
            // appears to leave, but the claim is held for reconnection.
            await LeaveCurrentZoneAsync(Context.ConnectionId, notifyPeers: true);
        }

        _logger.LogInformation(
            "Client disconnected: {ConnectionId} (hasException: {HasException})",
            Context.ConnectionId, exception is not null);
        await base.OnDisconnectedAsync(exception);
    }

    // Character selection
    /// <summary>
    /// Attach a character to this connection. Must be called before <see cref="EnterZone"/>.
    /// Only one active connection may hold a given character at a time; attempting to claim
    /// an already-active character sends a <c>CharacterAlreadyActive</c> message and returns.
    /// </summary>
    public async Task SelectCharacter(Guid characterId)
    {
        var accountId = GetAccountId();
        var character = await _characterRepo.GetByIdAsync(characterId);

        if (character is null)
        {
            await Clients.Caller.SendAsync("Error", "Character not found");
            return;
        }

        if (character.AccountId != accountId)
        {
            await Clients.Caller.SendAsync("Error", "Character does not belong to this account");
            return;
        }

        // Enforce single active instance per character across all connections
        if (!_activeCharacters.TryClaim(characterId, Context.ConnectionId))
        {
            await Clients.Caller.SendAsync("CharacterAlreadyActive", characterId);
            _logger.LogWarning(
                "Character {CharacterName} ({CharacterId}) is already active; rejected duplicate claim from {ConnectionId}",
                character.Name, characterId, Context.ConnectionId);
            return;
        }

        Context.Items["CharacterId"] = character.Id;
        Context.Items["CharacterName"] = character.Name;
        Context.Items["CurrentZoneId"] = character.CurrentZoneId;
        Context.Items["DifficultyMode"] = character.DifficultyMode;

        // Coming back from a disconnect clears the away flag and resumes any fight the grace window kept alive.
        _afk.TryClear(character.Id, out _);
        await _sessions.MarkConnectedAsync(character.Id, CancellationToken.None);

        // Start the character on the region map — derive region from last known zone, then fall back to the seeded starter region
        var zone = string.IsNullOrEmpty(character.CurrentZoneId) ? null : await _zoneRepo.GetByIdAsync(character.CurrentZoneId);
        var starterRegion = zone is null ? await _regionRepo.GetStarterAsync() : null;
        if (zone is null && starterRegion is null)
        {
            await Clients.Caller.SendAsync("Error", "No starter region is configured on this server");
            return;
        }
        var regionId = zone?.RegionId ?? starterRegion!.Id;
        Context.Items["CurrentRegionId"] = regionId;

        // Ensure the character has a map/node position. Characters start on the region map — but the zone location
        // survives the projection: this write re-points the node at the region entry, so the slug is all that still
        // says where inside the zone the character stood, and EnterZone needs it to put them back there.
        var regionGraph = await _mapRepo.GetMapForRegionAsync(regionId);
        if (!string.IsNullOrWhiteSpace(regionGraph?.Id) &&
            !string.IsNullOrWhiteSpace(regionGraph.EntryNodeId))
        {
            await _characterRepo.UpdateMapPositionAsync(
                character.Id,
                regionGraph.Id,
                regionGraph.EntryNodeId,
                zoneId: null,
                locationSlug: string.IsNullOrWhiteSpace(character.CurrentZoneId)
                    ? null
                    : character.CurrentZoneLocationSlug);
        }

        // A3: a character who has not finished the tutorial is placed on the authored tutorial start location with
        // the tutorial quest already accepted, so the first screen has a goal instead of an empty journal.
        var tutorial = await _mediator.Send(new PrepareTutorialHubCommand(character.Id));
        if (tutorial is null)
        {
            // A missing handoff result must never block a login — but it is loud, not silent.
            _logger.LogError(
                "Tutorial handoff returned no result for character {CharacterId}; continuing without onboarding",
                character.Id);
        }
        else
        {
            if (tutorial.Placed)
            {
                character.CurrentZoneId = tutorial.ZoneId ?? character.CurrentZoneId;
                character.CurrentZoneLocationSlug = tutorial.LocationSlug;
                Context.Items["CurrentZoneId"] = character.CurrentZoneId;
            }

            if (!string.IsNullOrWhiteSpace(tutorial.Warning))
                await Clients.Caller.SendAsync("SystemMessage", tutorial.Warning);
        }

        // Remove any stale session left by an earlier disconnect that did not clean up
        var staleRegionSession = await _playerSessionRepo.GetByCharacterIdAsync(character.Id);
        if (staleRegionSession is not null)
            await _playerSessionRepo.RemoveAsync(staleRegionSession);

        // Resume at the character's last known node instead of the region's arrival node.
        var resumeNodeId = ResolveResumeNodeId(
            regionGraph?.Nodes.Select(node => node.Id),
            character.CurrentNodeId,
            regionGraph?.EntryNodeId);

        // Create a region-map session (ZoneId = null means on the region map, not inside a zone)
        try
        {
            await _playerSessionRepo.AddAsync(new PlayerSession
            {
                CharacterId = character.Id,
                CharacterName = character.Name,
                ConnectionId = Context.ConnectionId,
                RegionId = regionId,
                ZoneId = null,
                CurrentMapId = regionGraph?.Id ?? character.CurrentMapId,
                CurrentNodeId = resumeNodeId,
            });
        }
        catch (DbUpdateException ex)
        {
            // The unique index on PlayerSessions.CharacterId catches the case where a row for this character appeared
            // between our stale-session sweep and this insert. Translate the constraint into the same refusal the
            // tracker produces, instead of surfacing a 500. (Full multi-instance claim fencing — where a second
            // instance must not sweep a live session it did not create — is backplane work, not D4's scope.)
            _activeCharacters.Release(Context.ConnectionId);
            _logger.LogWarning(
                ex,
                "Character {CharacterId} already has a live session; refusing the claim from {ConnectionId}",
                character.Id,
                Context.ConnectionId);
            await Clients.Caller.SendAsync("CharacterAlreadyActive", character.Id);
            return;
        }

        // Join the per-region broadcast group for RegionPlayerMoved broadcasts
        await Groups.AddToGroupAsync(Context.ConnectionId, RegionGroup(regionId));

        _logger.LogInformation(
            "Character {CharacterName} ({CharacterId}) selected by {ConnectionId}",
            character.Name, character.Id, Context.ConnectionId);

        // Broadcast to all connections in this account's group (including other open clients)
        await Clients.Group(AccountGroup(accountId)).SendAsync("CharacterStatusChanged", new
        {
            CharacterId = characterId,
            IsOnline = true,
        });

        // Deserialise the attributes blob so the client can seed the HUD immediately
        var initAttrs = JsonSerializer.Deserialize<Dictionary<string, int>>(
            string.IsNullOrWhiteSpace(character.Attributes) ? "{}" : character.Attributes)
            ?? new Dictionary<string, int>();
        var initMaxHealth = initAttrs.GetValueOrDefault("MaxHealth", character.Level * 10);
        var initMaxMana = initAttrs.GetValueOrDefault("MaxMana", character.Level * 5);

        // Deserialise learned ability slugs so the client can render ability buttons immediately.
        var learnedAbilities = JsonSerializer.Deserialize<List<string>>(
            string.IsNullOrWhiteSpace(character.AbilitiesBlob) ? "[]" : character.AbilitiesBlob)
            ?? [];

        // Resolve those slugs against the power catalog so the client renders names, costs and effects
        // instead of identifiers. A catalog failure must not cost the player their selection: the
        // powers come back empty and the client falls back to naming the slugs it knows.
        IReadOnlyList<LearnedPowerDto> learnedPowers = [];
        try
        {
            learnedPowers = await _mediator.Send(new GetLearnedPowersQuery(learnedAbilities));
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to resolve learned powers for character {CharacterId}; selecting without power details.",
                character.Id);
        }

        // Skill progress lives in the attributes blob as Skill_{id}_XP keys. Resolve the catalog
        // names so the sheet renders skills rather than storage keys.
        IReadOnlyList<CharacterSkillDto> skills = [];
        try
        {
            skills = await _mediator.Send(new GetCharacterSkillsQuery(character.Attributes));
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to resolve skills for character {CharacterId}; selecting without skill progress.",
                character.Id);
        }

        // Deserialise the equipment blob so starter gear renders in the equipment panel
        // immediately, without waiting for the player to open the inventory overlay.
        var equippedItems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(character.EquipmentBlob) && character.EquipmentBlob != "{}")
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(character.EquipmentBlob, _jsonOptions);
                if (parsed is not null)
                    equippedItems = new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex,
                    "Failed to deserialise equipment blob for character {CharacterId}; treating as empty.",
                    character.Id);
            }
        }

        await Clients.Caller.SendAsync("CharacterSelected", new
        {
            character.Id,
            character.Name,
            character.ClassName,
            character.Level,
            character.Experience,
            character.CurrentZoneId,
            RegionId = regionId,
            CurrentMapId = regionGraph?.Id ?? character.CurrentMapId,
            CurrentNodeId = resumeNodeId,
            CurrentHealth = initAttrs.GetValueOrDefault("CurrentHealth", initMaxHealth),
            MaxHealth = initMaxHealth,
            CurrentMana = initAttrs.GetValueOrDefault("CurrentMana", initMaxMana),
            MaxMana = initMaxMana,
            Gold = initAttrs.GetValueOrDefault("Gold", 0),
            UnspentAttributePoints = initAttrs.GetValueOrDefault("UnspentAttributePoints", 0),
            Strength = initAttrs.GetValueOrDefault("Strength", 10),
            Dexterity = initAttrs.GetValueOrDefault("Dexterity", 10),
            Constitution = initAttrs.GetValueOrDefault("Constitution", 10),
            Intelligence = initAttrs.GetValueOrDefault("Intelligence", 10),
            Wisdom = initAttrs.GetValueOrDefault("Wisdom", 10),
            Charisma = initAttrs.GetValueOrDefault("Charisma", 10),
            LearnedAbilities = learnedAbilities,
            LearnedPowers = learnedPowers,
            Skills = skills,
            SelectedAt = DateTimeOffset.UtcNow,
            Equipment = equippedItems,
        });

        // Re-send the fight snapshot when the grace window kept it alive, so the client re-renders from server state
        // rather than assuming the encounter ended.
        await ResumeCombatIfAnyAsync(character.Id);
    }

    /// <summary>
    /// Re-sends the combat snapshot for a fight that survived a disconnect, or closes it when the grace window
    /// expired (the respawn sweeper may also have pruned it) so the client is never left in a phantom fight.
    /// </summary>
    /// <param name="characterId">Character id.</param>
    /// <returns>A task that completes when the client has been told.</returns>
    private async Task ResumeCombatIfAnyAsync(Guid characterId)
    {
        var session = await _sessions.TryGetAsync(characterId);
        if (session is null)
        {
            return;
        }

        var enemy = await _enemies.TryGetAsync(session.EnemyId);
        if (enemy is null || !enemy.IsAlive)
        {
            await _sessions.RemoveAsync(characterId);
            await Clients.Caller.SendAsync("SystemMessage", "Your fight ended while you were away.");
            return;
        }

        var abilityNames = enemy.Template.Abilities
            .Select(ability => string.IsNullOrWhiteSpace(ability.DisplayName) ? ability.Name : ability.DisplayName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();

        await Clients.Caller.SendAsync("CombatStarted", new
        {
            CharacterId = characterId,
            EnemyId = enemy.Id,
            EnemyName = enemy.Name,
            EnemyArchetypeSlug = enemy.ArchetypeSlug,
            EnemyTier = CombatHelpers.ResolveTier(enemy.Template),
            EnemyArchetypeTypeKey = CombatHelpers.ResolveTypeKey(enemy.Template),
            EnemyLevel = enemy.Level,
            EnemyCurrentHealth = enemy.CurrentHealth,
            EnemyMaxHealth = enemy.MaxHealth,
            EnemyAbilityNames = abilityNames,
        });

        await BroadcastCombatSnapshotAsync(characterId);

        await Clients.Caller.SendAsync("SystemMessage", $"Your fight with {enemy.Name} resumed.");
    }

    /// <summary>
    /// The <c>CombatEnded</c> reason for a fight another character finished.
    /// </summary>
    /// <remarks>
    /// A fight is shared — one enemy row, one combat session per engaged character — so the killing blow releases
    /// every session pointed at it. This is not a defeat: the character is still standing and lost nothing, and the
    /// client keeps its own turn's summary instead of inventing a loss from an ending it did not cause.
    /// </remarks>
    private const string SharedKillReason = "shared kill";

    /// <summary>
    /// Tells the caller that the fight is over because they died.
    /// </summary>
    /// <remarks>
    /// Fleeing already ends a fight with <c>CombatEnded</c>; a death ends it just as surely, but the shell
    /// only closes the combat panel when it hears this event. Without it the defeated player keeps a panel
    /// for a fight the server has already dropped, and the map never renders again.
    /// </remarks>
    /// <param name="characterId">The character whose fight ended.</param>
    /// <param name="reason">Client-facing reason, the same vocabulary the flee path uses.</param>
    private async Task SendCombatEndedAsync(Guid characterId, string reason)
    {
        await Clients.Caller.SendAsync("CombatEnded", new { CharacterId = characterId, Reason = reason });
    }

    /// <summary>
    /// Ends the fight for every other character the kill released, not only the one that landed it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The enemy row is one instance and every engaged character holds a session pointed at it, so
    /// <c>CombatHelpers.DistributeRewardsAsync</c> removing the sessions of an enemy removes all of them. That is
    /// correct — the enemy is dead — but only the killer's turn reports it. Everyone else used to keep a combat
    /// panel for a fight the server no longer had: the next Defend, Attack or ability was answered
    /// "Not in combat" and the panel stayed up with a live enemy portrait for the rest of the session.
    /// </para>
    /// <para>
    /// Each released character is addressed through the connection its player session names, the same way kill
    /// objectives reach a party member. A character with no session row is offline in the reconnect window; its
    /// session is gone with the enemy, so there is nothing to tell and nothing to resume.
    /// </para>
    /// </remarks>
    /// <param name="releasedCharacterIds">The characters whose combat sessions the kill released.</param>
    /// <param name="killerId">The caller's character, which gets its own victory turn instead.</param>
    private async Task EndReleasedFightsAsync(IReadOnlyList<Guid> releasedCharacterIds, Guid killerId)
    {
        foreach (var releasedId in releasedCharacterIds.Distinct())
        {
            if (releasedId == killerId) continue;

            try
            {
                var playerSession = await _playerSessionRepo.GetByCharacterIdAsync(releasedId);
                if (playerSession is null || string.IsNullOrEmpty(playerSession.ConnectionId))
                {
                    _logger.LogDebug(
                        "A shared kill released character {CharacterIdPrefix}'s session while they were offline",
                        releasedId.ToString()[..8]);
                    continue;
                }

                await Clients.Client(playerSession.ConnectionId)
                    .SendAsync("CombatEnded", new { CharacterId = releasedId, Reason = SharedKillReason });
            }
            catch (Exception ex)
            {
                // The kill and its rewards are already committed; closing someone else's panel is a courtesy that
                // must not turn a successful kill into a failed turn.
                _logger.LogWarning(
                    ex,
                    "Could not tell character {CharacterIdPrefix} that another character killed their enemy",
                    releasedId.ToString()[..8]);
            }
        }
    }

    /// <summary>
    /// Broadcasts the shared state of the caller's fight — the enemy and everyone who has hit it —
    /// to the zone group, or back to the caller when they are not in a zone.
    /// </summary>
    /// <remarks>
    /// This is the only combat event the whole location receives, and it deliberately carries no
    /// rewards: per-character XP and gold stay on the caller-only <c>CombatTurn</c>. A missing
    /// session or enemy is a normal end-of-fight race, so it stays silent.
    /// </remarks>
    /// <param name="characterId">The character whose fight to snapshot.</param>
    private async Task BroadcastCombatSnapshotAsync(Guid characterId)
    {
        try
        {
            var session = await _sessions.TryGetAsync(characterId);
            if (session is null)
                return;

            var snapshot = await _mediator.Send(new GetCombatSnapshotQuery(session.EnemyId));
            if (snapshot is null)
                return;

            if (TryGetCurrentZoneGroup(out var zoneGroup))
                await Clients.Group(zoneGroup).SendAsync("CombatParticipants", snapshot);
            else
                await Clients.Caller.SendAsync("CombatParticipants", snapshot);
        }
        catch (Exception ex)
        {
            // A snapshot is a view of the fight, never the fight itself: failing to build one must
            // not roll back a turn that has already resolved.
            _logger.LogError(ex, "Failed to broadcast the combat snapshot for {CharacterId}.", characterId);
        }
    }

    /// <summary>
    /// Returns the set of character IDs that are currently active (i.e. claimed by any connection).
    /// Used by the character select screen to show which characters are already in use.
    /// </summary>
    public Task<IEnumerable<Guid>> GetActiveCharacters() =>
        Task.FromResult(_activeCharacters.GetActiveCharacterIds().AsEnumerable());

    // Party

    /// <summary>
    /// Creates a party led by the caller's active character and joins its broadcast group. Refuses when the character
    /// is already grouped, with the same message the tracker and the database produce.
    /// </summary>
    public async Task CreateParty()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before CreateParty");
            return;
        }

        try
        {
            var result = await _mediator.Send(new CreatePartyHubCommand(characterId));
            if (!result.Success || result.Party is null)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to create party");
                return;
            }

            await Groups.AddToGroupAsync(Context.ConnectionId, PartyGroup(result.Party.PartyId));
            await Clients.Caller.SendAsync("PartyUpdated", result.Party);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in CreateParty for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to create party");
        }
    }

    /// <summary>
    /// Removes the caller from their party. The remaining members get a fresh snapshot; when the last member leaves,
    /// they are told the party disbanded.
    /// </summary>
    public async Task LeaveParty()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before LeaveParty");
            return;
        }

        try
        {
            var result = await _mediator.Send(new LeavePartyHubCommand(characterId));
            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to leave party");
                return;
            }

            if (result.PartyId is { } leftPartyId)
            {
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, PartyGroup(leftPartyId));
            }

            if (result.PartyDisbanded)
            {
                if (result.PartyId is { } disbandedId)
                {
                    await Clients.Group(PartyGroup(disbandedId)).SendAsync("PartyDisbanded", new { PartyId = disbandedId });
                }

                await Clients.Caller.SendAsync("PartyUpdated", null);
                return;
            }

            if (result.Party is not null)
            {
                await Clients.Group(PartyGroup(result.Party.PartyId)).SendAsync("PartyUpdated", result.Party);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in LeaveParty for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to leave party");
        }
    }

    /// <summary>Removes another character from the caller's party. The leader is the only one allowed to do this.</summary>
    /// <param name="targetCharacterId">Character to remove.</param>
    public async Task KickPartyMember(Guid targetCharacterId)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before KickPartyMember");
            return;
        }

        try
        {
            var result = await _mediator.Send(new KickPartyMemberHubCommand(characterId, targetCharacterId));
            if (!result.Success || result.Party is null)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to remove party member");
                return;
            }

            await Clients.Group(PartyGroup(result.Party.PartyId)).SendAsync("PartyUpdated", result.Party);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in KickPartyMember for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to remove party member");
        }
    }

    /// <summary>
    /// Sends the caller their party snapshot, or <see langword="null"/> when they are solo. Called on login, so being
    /// solo is a normal answer rather than an error.
    /// </summary>
    public async Task GetParty()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetParty");
            return;
        }

        try
        {
            var result = await _mediator.Send(new GetPartyHubQuery(characterId));
            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to read party");
                return;
            }

            if (result.Party is not null)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, PartyGroup(result.Party.PartyId));
            }

            await Clients.Caller.SendAsync("PartyUpdated", result.Party);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in GetParty for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to read party");
        }
    }

    /// <summary>Invites a character, by name, to the caller's party.</summary>
    /// <param name="targetCharacterName">Name of the character to invite.</param>
    public async Task InviteToParty(string targetCharacterName)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before InviteToParty");
            return;
        }

        try
        {
            var result = await _mediator.Send(
                new InviteToPartyHubCommand(characterId, targetCharacterName ?? string.Empty));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to invite that character");
                return;
            }

            await Clients.Caller.SendAsync("PartyUpdated", result.Party);
            await NotifyInviteeAsync(result.InvitedCharacterId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in InviteToParty for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to invite that character");
        }
    }

    /// <summary>
    /// Accepts a pending invite, joins the party's broadcast group and sends every member the new snapshot.
    /// </summary>
    /// <param name="partyId">Party being joined.</param>
    public async Task AcceptPartyInvite(Guid partyId)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before AcceptPartyInvite");
            return;
        }

        try
        {
            var result = await _mediator.Send(new AcceptPartyInviteHubCommand(characterId, partyId));
            if (!result.Success || result.Party is null)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to join the party");
                return;
            }

            await Groups.AddToGroupAsync(Context.ConnectionId, PartyGroup(result.Party.PartyId));
            await Clients.Group(PartyGroup(result.Party.PartyId)).SendAsync("PartyUpdated", result.Party);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in AcceptPartyInvite for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to join the party");
        }
    }

    /// <summary>Declines a pending invite and asks the caller to refresh its invite list.</summary>
    /// <param name="partyId">Party being declined.</param>
    public async Task DeclinePartyInvite(Guid partyId)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before DeclinePartyInvite");
            return;
        }

        try
        {
            var result = await _mediator.Send(new DeclinePartyInviteHubCommand(characterId, partyId));
            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to decline the invite");
                return;
            }

            await Clients.Caller.SendAsync("PartyInvitesChanged", new { PartyId = (Guid?)partyId });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in DeclinePartyInvite for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to decline the invite");
        }
    }

    /// <summary>
    /// Nudges the invitee's connection to refresh its invite list. Invites are deliberately not pushed as payloads:
    /// the client re-reads them through <see cref="GetParty"/>, so an offline invitee and a reconnecting one follow
    /// exactly the same path.
    /// </summary>
    /// <param name="invitedCharacterId">Character that was invited, if any.</param>
    private async Task NotifyInviteeAsync(Guid? invitedCharacterId)
    {
        if (invitedCharacterId is not { } targetId)
        {
            return;
        }

        var session = await _playerSessionRepo.GetByCharacterIdAsync(targetId);
        if (session is null)
        {
            // Offline: they will see the invite when GetParty runs at login.
            return;
        }

        await Clients.Client(session.ConnectionId).SendAsync("PartyInvitesChanged", new { PartyId = (Guid?)null });
    }

    private static string PartyGroup(Guid partyId) => $"party:{partyId}";

    // Zone management
    /// <summary>
    /// Join a zone. Broadcasts <c>PlayerEntered</c> to all existing members of the zone,
    /// and sends <c>ZoneEntered</c> (current occupants) back to the caller.
    /// Re-entering the zone the character was already inside resumes them at their saved node, and — when that
    /// node is an instanced location whose run is still open — back inside that run. When the run has been swept,
    /// they wake in the zone's safe location instead and are told why; a lobby that is closed to this character
    /// leaves them on the saved node, and the same one-line message says so.
    /// </summary>
    public async Task EnterZone(string zoneId)
    {
        if (!TryGetCharacterId(out var characterId) || !TryGetCharacterName(out var characterName))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before EnterZone");
            return;
        }

        var zone = await _zoneRepo.GetByIdAsync(zoneId);
        if (zone is null)
        {
            await Clients.Caller.SendAsync("Error", $"Zone '{zoneId}' does not exist");
            return;
        }

        var zoneGraph = await _mapRepo.GetMapForZoneAsync(zoneId);
        var character = await _characterRepo.GetByIdAsync(characterId);

        // Re-entering the zone the character is already in happens on every login, so resume the saved
        // node and location instead of snapping back to the zone's arrival node.
        var resumingHere = character is not null
            && string.Equals(character.CurrentZoneId, zoneId, StringComparison.OrdinalIgnoreCase);

        var resumeNodeId = ResolveResumeNodeId(
            zoneGraph?.Nodes.Select(node => node.Id),
            resumingHere ? character!.CurrentNodeId : null,
            zoneGraph?.EntryNodeId);

        var resumeLocationSlug = resumingHere ? character!.CurrentZoneLocationSlug : null;

        // A login re-projects the character onto the region map (`SelectCharacter`), which re-points CurrentNodeId at
        // the region entry and leaves the zone location slug as the only record of where inside the zone they stood —
        // a respawn at the safe location is exactly that case. Resolve the slug back to its node, or every reload
        // would wake the player at the zone's arrival node instead of the location the server left them on.
        var savedLocationNode = resumingHere && zoneGraph is not null &&
                                !string.IsNullOrWhiteSpace(resumeLocationSlug)
            ? zoneGraph.Nodes.FirstOrDefault(node =>
                node.NodeType == MapNodeType.Location &&
                string.Equals(node.RefId, resumeLocationSlug, StringComparison.OrdinalIgnoreCase))
            : null;

        if (savedLocationNode is not null)
            resumeNodeId = savedLocationNode.Id;

        // Leave current zone first (if in one)
        await LeaveCurrentZoneAsync(Context.ConnectionId, notifyPeers: true);

        // Remove only genuinely stale sessions for this character (from a previous disconnect that
        // didn't clean up). If the session belongs to a different live connection, SelectCharacter
        // would have already rejected this attempt via IActiveCharacterTracker.
        var stale = await _playerSessionRepo.GetByCharacterIdAsync(characterId);
        if (stale is not null && stale.ConnectionId != Context.ConnectionId)
            await _playerSessionRepo.RemoveAsync(stale);

        // Resume the run, not a stored pointer: the session row — and the pointer with it — left when the
        // connection dropped, so nothing on disk remembers the run. The run itself survives while anyone is
        // still inside it, and after the last member leaves for the disconnect grace their departure started,
        // keyed by the party (or the solo character) — so asking for the character's open run at the location
        // they stood on is what puts a reconnecting player back inside their attempt.
        ZoneInstance? resumedRun = null;
        if (resumingHere && _zoneInstances is not null && !string.IsNullOrWhiteSpace(resumeLocationSlug))
        {
            var candidate = await _zoneInstances.FindResumableAsync(zoneId, resumeLocationSlug, characterId);

            // A run swept between the lookup and the join must not be re-entered: joining only accepts an open
            // run and reports anything else, so the character stays in the shared zone rather than in a group
            // nothing else will ever join.
            if (candidate is not null && await _zoneInstances.JoinAsync(candidate.Id, characterId))
                resumedRun = candidate;
        }

        // A run that emptied while the character was away cannot have them back, and the room they stood on is
        // only a room in the shared zone now — nobody else's roster, no enemies of its own. The plan's reconnect
        // rule is that they wake in the dungeon's lobby and are told why, so move the resume point there instead
        // of dropping them into a room whose instance is gone. No lobby (or a room that was never instanced)
        // keeps the saved node: a login must not fail over a place to stand. A lobby this character cannot use is
        // the one degraded case that still speaks — the resolver's message says why they stayed put.
        var wake = resumingHere && resumedRun is null
            ? await ResolveSweptInstanceLobbyAsync(zoneId, characterId, resumeLocationSlug, zoneGraph)
            : null;

        if (wake is { NodeId: { } wakeNodeId, Slug: { } wakeSlug })
        {
            resumeNodeId = wakeNodeId;
            resumeLocationSlug = wakeSlug;
        }

        // Create new session
        var session = new PlayerSession
        {
            CharacterId = characterId,
            CharacterName = characterName,
            ConnectionId = Context.ConnectionId,
            RegionId = zone.RegionId,
            ZoneId = zoneId,
            CurrentMapId = zoneGraph?.Id,
            CurrentNodeId = resumeNodeId,
            ZoneInstanceId = resumedRun?.Id,
        };
        await _playerSessionRepo.AddAsync(session);

        // Persist last-known zone and map position on the character row.
        if (zoneGraph is not null && !string.IsNullOrWhiteSpace(resumeNodeId))
        {
            await _characterRepo.UpdateMapPositionAsync(
                characterId,
                zoneGraph.Id,
                resumeNodeId!,
                zoneId,
                resumeLocationSlug);
        }
        else
        {
            await _characterRepo.UpdateCurrentZoneAsync(characterId, zoneId);
        }

        Context.Items["CurrentZoneId"] = zoneId;
        Context.Items["CurrentMapId"] = zoneGraph?.Id;
        Context.Items["CurrentNodeId"] = resumeNodeId;

        // Compute and store the zone group name based on zone type and difficulty. A resumed run already owns
        // its scope — the group its other members are in — so re-composing the shared name here would put the
        // character next to their party in the map and nowhere near them in chat, enemies or loot.
        var difficultyMode = CurrentDifficultyMode();
        var zoneGroup = resumedRun?.ZoneGroup ?? ZoneGroupName.ForSharedZone(zone.Type, zoneId, difficultyMode).Value;
        Context.Items["CurrentZoneGroupName"] = zoneGroup;
        Context.Items["CurrentZoneInstanceId"] = resumedRun?.Id;

        // Join SignalR group
        await Groups.AddToGroupAsync(Context.ConnectionId, zoneGroup);

        // Announce arrival to other players already in zone
        await Clients.OthersInGroup(zoneGroup).SendAsync("PlayerEntered", new
        {
            CharacterId = characterId,
            CharacterName = characterName,
            ZoneId = zoneId,
        });

        // The arrival's snapshot is the hub's one ZoneEntered payload, so its occupant list is read the same way a
        // walk's and a respawn wake's are: the caller's own scope. The run pointer above is already written, so the
        // read selects the scope this connection just joined.
        await SendZoneSnapshotAsync(zone, zoneGraph?.Id, resumeNodeId);

        _logger.LogInformation("Character {Name} entered zone {ZoneId}", characterName, zoneId);

        // The wake-up is only half the reconnect: the plan promises the player is told why they are not where
        // they logged out, in the same words the respawn path uses for the same event. A lobby they cannot use is
        // still an event worth one sentence — they keep the saved node either way.
        if (wake?.Message is { } wakeMessage)
            await Clients.Caller.SendAsync("SystemMessage", wakeMessage);
    }

    /// <summary>Voluntarily leave the current zone.</summary>
    public async Task LeaveZone()
    {
        await LeaveCurrentZoneAsync(Context.ConnectionId, notifyPeers: true);
        await Clients.Caller.SendAsync("ZoneLeft");
    }

    // Text map graph API
    /// <summary>
    /// Returns the caller's current region/zone graph, or a specific map when <paramref name="mapId"/>
    /// is supplied, with hidden nodes and edges filtered by discovery state.
    /// Sends <c>MapGraphReceived</c> to the caller on success.
    /// </summary>
    /// <param name="mapId">Optional map to load; defaults to the character's current map.</param>
    public async Task GetMapGraph(string? mapId)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetMapGraph");
            return;
        }

        try
        {
            var result = await _mediator.Send(new GetMapGraphHubCommand(characterId, mapId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to load map graph");
                return;
            }

            await Clients.Caller.SendAsync("MapGraphReceived", result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in GetMapGraph for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to load map graph");
        }
    }

    /// <summary>
    /// Moves the caller's active character to the requested node by planning a route over the map graph,
    /// resolving exit transitions, and reporting the route it walked. Sends <c>NodeTraveled</c> to the caller
    /// on success.
    /// </summary>
    /// <param name="request">Target map and node identifiers.</param>
    public async Task TravelToNode(TravelToNodeHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before TravelToNode");
            return;
        }

        var currentMapId = Context.Items.TryGetValue("CurrentMapId", out var map) && map is string walkMap
            ? walkMap
            : null;

        // The stored group names the map the connection is standing on, because EnterZone sets the two together.
        // A request for a different map is a move between maps, and the destination's zone owns the scope: forwarding
        // this group would hand the handler the zone being left, whose roster then got spawned at the destination.
        var zoneGroup = string.Equals(currentMapId, request.MapId, StringComparison.OrdinalIgnoreCase)
                        && TryGetCurrentZoneGroup(out var groupName)
            ? groupName
            : string.Empty;

        try
        {
            var result = await _mediator.Send(new TravelToNodeHubCommand(
                characterId,
                request.MapId,
                request.NodeId,
                zoneGroup));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to travel to node");
                return;
            }

            // An instanced destination moves the connection into the run's own group, which is what keeps
            // two parties' enemies, loot and chat apart while they clear the same dungeon. Walking in or out of
            // a run inside one zone is exactly that move, so it is also a change of neighbours.
            var scopeChanged = await ApplyArrivalGroupAsync(
                result.ZoneGroup, result.ZoneInstanceId, result.ZoneId);

            await Clients.Caller.SendAsync("NodeTraveled", result);

            // A walk can cross a zone boundary, and NodeTraveled carries only the zone id: without the zone
            // snapshot that follows, the client keeps showing the zone it just left. The same snapshot is owed
            // when the zone stays the same and the scope changes: the occupant list belongs to the scope, and
            // only the snapshot rewrites it.
            await SyncArrivedZoneAsync(result, scopeChanged);

            // Failsafe reporting: content debt the player just walked into is said out loud, not silently swallowed.
            foreach (var warning in result.ContentWarnings)
            {
                await Clients.Caller.SendAsync("SystemMessage", warning);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in TravelToNode for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to travel to node");
        }
    }

    /// <summary>
    /// Enters a named location inside the caller's zone through the shared location-entry command.
    /// Sends <c>NodeTraveled</c> with the arrival so the client moves exactly as it does when walking,
    /// and reports content problems the arrival uncovered.
    /// </summary>
    /// <param name="request">Zone and location to enter.</param>
    public async Task EnterLocation(EnterZoneLocationHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before EnterLocation");
            return;
        }

        var currentZoneId = Context.Items.TryGetValue("CurrentZoneId", out var zone) && zone is string here
            ? here
            : null;

        // Same rule as a walk: the group describes the zone the connection is in, so it may only be forwarded for a
        // location in that zone. A client asking for a location elsewhere hands the destination's scope to the
        // handler instead of this one.
        var zoneGroup = string.Equals(currentZoneId, request.ZoneId, StringComparison.OrdinalIgnoreCase)
                        && TryGetCurrentZoneGroup(out var groupName)
            ? groupName
            : string.Empty;

        try
        {
            var result = await _mediator.Send(new EnterZoneLocationHubCommand(
                characterId,
                request.ZoneId,
                request.LocationSlug,
                zoneGroup));

            if (!result.Success || result.Arrival is null)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to enter location");
                return;
            }

            // Entering an instanced room is the same group move a walk makes, so it is announced and snapshotted
            // the same way: the arrival's own scope answers who is here, and "here" may be a run inside the zone
            // the caller already stood in.
            var scopeChanged = await ApplyArrivalGroupAsync(
                result.Arrival.ZoneGroup, result.Arrival.ZoneInstanceId, result.Arrival.ZoneId);

            await Clients.Caller.SendAsync("NodeTraveled", result.Arrival);

            await SyncArrivedZoneAsync(result.Arrival, scopeChanged);

            // What grows here, what is waiting to be opened, and who is here to talk to. A safe location answers
            // with empty lists, which the client renders as nothing.
            await SendLocationNodesAsync(characterId);
            await SendLocationChestsAsync(characterId);
            await SendLocationNpcsAsync(characterId);

            foreach (var warning in result.Arrival.ContentWarnings)
            {
                await Clients.Caller.SendAsync("SystemMessage", warning);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in EnterLocation for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to enter location");
        }
    }

    /// <summary>
    /// Sends the caller the enemy roster standing at the node their character already occupies, so a resumed
    /// session renders the room it is in instead of an empty one. Sends <c>LocationRoster</c> to the caller.
    /// </summary>
    /// <remarks>
    /// The roster is otherwise only ever delivered inside a travel result, which is why a login inside a location
    /// had nothing to render until the next move. This is a read, not a move: it spawns the cohort on first contact
    /// exactly as walking in does, and it takes the position from the character row rather than from the caller —
    /// after a swept run the resume point is the zone's lobby, and only the server knows that.
    /// </remarks>
    public async Task GetLocationRoster()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetLocationRoster");
            return;
        }

        if (!TryGetCurrentZoneGroup(out var zoneGroup))
        {
            await Clients.Caller.SendAsync("Error", "EnterZone must be called before GetLocationRoster");
            return;
        }

        // The scope the connection is actually rendering under. A resumed run owns its own group and its run id,
        // and reading the roster under the shared zone name would spawn a second cohort nobody in the run can see.
        var instanceId = Context.Items.TryGetValue("CurrentZoneInstanceId", out var rawInstance) && rawInstance is Guid run
            ? run
            : (Guid?)null;

        try
        {
            var result = await _mediator.Send(new GetLocationRosterHubCommand(characterId, zoneGroup, instanceId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to read the location roster");
                return;
            }

            await Clients.Caller.SendAsync("LocationRoster", new
            {
                result.LocationSlug,
                result.SpawnedEnemies,
            });

            foreach (var warning in result.ContentWarnings)
            {
                await Clients.Caller.SendAsync("SystemMessage", warning);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in GetLocationRoster for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to read the location roster");
        }
    }

    // Character progression
    /// <summary>
    /// Spend a character's unallocated attribute points.
    /// Validates character ownership via <see cref="IActiveCharacterTracker"/> before dispatching
    /// to the MediatR pipeline. Sends <c>AttributePointsAllocated</c> to the zone group
    /// (or the caller only when not in a zone) on success.
    /// </summary>
    /// <param name="allocations">
    /// Map of attribute name (e.g. <c>"Strength"</c>) to the number of points to spend.
    /// All values must be positive integers.
    /// </param>
    public async Task AllocateAttributePoints(Dictionary<string, int> allocations)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before AllocateAttributePoints");
            return;
        }

        try
        {
            var result = await _mediator.Send(new AllocateAttributePointsHubCommand
            {
                CharacterId = characterId,
                Allocations = allocations,
            });

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to allocate attribute points");
                return;
            }

            var payload = new
            {
                CharacterId = characterId,
                result.PointsSpent,
                result.RemainingPoints,
                result.NewAttributes,
            };

            if (TryGetCurrentZoneGroup(out var zoneGroup))
                await Clients.Group(zoneGroup).SendAsync("AttributePointsAllocated", payload);
            else
                await Clients.Caller.SendAsync("AttributePointsAllocated", payload);

            _logger.LogInformation(
                "Character {CharacterId} allocated {Points} attribute points; {Remaining} remaining",
                characterId, result.PointsSpent, result.RemainingPoints);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in AllocateAttributePoints for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to allocate attribute points");
        }
    }

    // Rest / Recovery
    /// <summary>
    /// Rest at an inn or rest point, restoring the caller's active character to full health
    /// and mana in exchange for a gold cost stored in the character's attributes blob.
    /// Broadcasts <c>CharacterRested</c> to the zone group (or the caller only when not in a zone)
    /// on success, and sends <c>Error</c> on validation failure or handler error.
    /// </summary>
    /// <param name="request">Request DTO containing the location ID and optional gold cost.</param>
    public async Task RestAtLocation(RestAtLocationHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before RestAtLocation");
            return;
        }

        try
        {
            var result = await _mediator.Send(new RestAtLocationHubCommand
            {
                CharacterId = characterId,
                LocationId = request.LocationId,
                CostInGold = request.CostInGold,
            });

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to rest at location");
                return;
            }

            var payload = new
            {
                CharacterId = characterId,
                LocationId = request.LocationId,
                result.CurrentHealth,
                result.MaxHealth,
                result.CurrentMana,
                result.MaxMana,
                result.GoldRemaining,
            };

            if (TryGetCurrentZoneGroup(out var zoneGroup))
                await Clients.Group(zoneGroup).SendAsync("CharacterRested", payload);
            else
                await Clients.Caller.SendAsync("CharacterRested", payload);

            _logger.LogInformation(
                "Character {CharacterId} rested at {LocationId}; HP {Hp}/{MaxHp}, MP {Mp}/{MaxMp}, gold remaining {Gold}",
                characterId, request.LocationId, result.CurrentHealth, result.MaxHealth,
                result.CurrentMana, result.MaxMana, result.GoldRemaining);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in RestAtLocation for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to process rest at location");
        }
    }

    /// <summary>
    /// Activate an ability for the caller's active character, consuming mana and optionally
    /// restoring health for healing abilities.
    /// Validates character ownership via <see cref="IActiveCharacterTracker"/> before dispatching
    /// to the MediatR pipeline. Sends <c>AbilityUsed</c> to the zone group
    /// (or the caller only when not in a zone) on success.
    /// </summary>
    /// <param name="abilityId">
    /// ID of the ability to activate (e.g. <c>"fireball"</c>, <c>"heal"</c>).
    /// Ability IDs that contain <c>"heal"</c> (case-insensitive) also restore hit points.
    /// </param>
    public async Task UseAbility(string abilityId)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before UseAbility");
            return;
        }

        try
        {
            var result = await _mediator.Send(new UseAbilityHubCommand
            {
                CharacterId = characterId,
                AbilityId = abilityId,
            });

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to use ability");
                return;
            }

            var payload = new
            {
                CharacterId = characterId,
                result.AbilityId,
                result.ManaCost,
                result.RemainingMana,
                result.HealthRestored,
            };

            if (TryGetCurrentZoneGroup(out var zoneGroup))
                await Clients.Group(zoneGroup).SendAsync("AbilityUsed", payload);
            else
                await Clients.Caller.SendAsync("AbilityUsed", payload);

            _logger.LogInformation(
                "Character {CharacterId} used ability {AbilityId}; {Mana} mana remaining, {Heal} HP restored",
                characterId, abilityId, result.RemainingMana, result.HealthRestored);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in UseAbility for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to use ability");
        }
    }

    /// <summary>
    /// Equips or unequips an item in a named slot for the caller's active character.
    /// Broadcasts <c>ItemEquipped</c> to the zone group (or back to the caller when not in a zone).
    /// Pass <see langword="null"/> as <paramref name="itemRef"/> to clear the slot.
    /// </summary>
    /// <param name="request">Slot name and item-reference slug (or null to unequip).</param>
    public async Task EquipItem(EquipItemHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before EquipItem");
            return;
        }

        try
        {
            var result = await _mediator.Send(new EquipItemHubCommand
            {
                CharacterId = characterId,
                Slot = request.Slot,
                ItemRef = request.ItemRef,
            });

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to equip item");
                return;
            }

            // Refresh the bag/equipment snapshot so the client can remove the newly equipped
            // item from the bag list and update the equipment panel in one step.
            GetInventoryHubResult? snapshot = null;
            try
            {
                snapshot = await _mediator.Send(new GetInventoryHubCommand(characterId));
            }
            catch (Exception ex)
            {
                // The equip itself succeeded; a failed snapshot should not turn it into an error.
                _logger.LogWarning(
                    ex,
                    "Failed to build inventory snapshot after equipping for character {CharacterId}",
                    characterId);
            }

            var snapshotValid = snapshot is { Success: true };

            var payload = new
            {
                CharacterId = characterId,
                result.Slot,
                result.ItemRef,
                result.AllEquippedItems,
                result.ClearedSlots,
                Equipped = snapshotValid
                    ? snapshot!.Equipped
                    : new Dictionary<string, InventoryItemView>(StringComparer.OrdinalIgnoreCase),
            };

            if (TryGetCurrentZoneGroup(out var zoneGroup))
                await Clients.Group(zoneGroup).SendAsync("ItemEquipped", payload);
            else
                await Clients.Caller.SendAsync("ItemEquipped", payload);

            // Inventory contents are private to the caller; only send the refreshed snapshot to them.
            // Do not force the inventory overlay open — the player may be equipping from another panel.
            if (snapshotValid)
                await SendInventorySnapshotAsync(characterId, snapshot!, openOverlay: false);

            _logger.LogInformation(
                "Character {CharacterId} {Action} '{ItemRef}' in slot {Slot}",
                characterId,
                request.ItemRef is null ? "cleared" : "equipped",
                request.ItemRef ?? "(none)",
                result.Slot);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in EquipItem for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to equip item");
        }
    }

    /// <summary>
    /// Speaks to a person standing with the active character: answers with one of their own lines and advances
    /// <c>talk:<slug></c> objectives.
    /// </summary>
    /// <remarks>
    /// The slug is the archetype slug the placement row names, which is also the speaker key the dialogue catalog
    /// uses — so the same string identifies who is here, what they say, and what the quest is waiting for.
    /// </remarks>
    /// <param name="npcSlug">Archetype slug of the person being spoken to.</param>
    public async Task TalkToNpc(string npcSlug)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before TalkToNpc");
            return;
        }

        if (string.IsNullOrWhiteSpace(npcSlug))
        {
            await Clients.Caller.SendAsync("Error", "An NPC slug is required.");
            return;
        }

        try
        {
            var result = await _mediator.Send(new TalkToNpcHubCommand(characterId, npcSlug.Trim()));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "They do not answer.");
                return;
            }

            await Clients.Caller.SendAsync("NpcTalked", result);
            await AdvanceQuestObjectivesAsync(characterId, QuestObjectiveKinds.Talk, result.NpcSlug);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error talking to '{NpcSlug}' for character {CharacterId}", npcSlug, characterId);
            await Clients.Caller.SendAsync("Error", "They do not answer.");
        }
    }

    /// <summary>
    /// Sends the people standing in the caller's current location as <c>LocationNpcs</c>.
    /// </summary>
    public async Task GetLocationNpcs()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetLocationNpcs");
            return;
        }

        await SendLocationNpcsAsync(characterId);
    }

    /// <summary>Sends <c>LocationNpcs</c> to the caller, or an empty list when the read fails.</summary>
    /// <param name="characterId">The character whose location to read.</param>
    private async Task SendLocationNpcsAsync(Guid characterId)
    {
        IReadOnlyList<LocationNpcDto> npcs;
        try
        {
            npcs = await _mediator.Send(new GetLocationNpcsHubCommand(characterId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list the people at the location of {CharacterId}.", characterId);
            npcs = [];
        }

        await Clients.Caller.SendAsync("LocationNpcs", new { Npcs = npcs });
    }

    /// <summary>
    /// Reads the conversation a placed person offers, with every option already evaluated against the caller's
    /// character. Sends <c>NpcDialogue</c> to the caller.
    /// </summary>
    /// <remarks>
    /// Availability is decided here rather than in the browser: the payload carries each option with <c>Enabled</c>
    /// and a <c>BlockedReason</c>, so a disabled button and a server refusal are the same computation and the panel
    /// never guesses what the character is allowed to do.
    /// </remarks>
    /// <param name="request">Speaker slug and, optionally, the entry to show.</param>
    public async Task GetNpcDialogue(NpcDialogueHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetNpcDialogue");
            return;
        }

        if (request is null || string.IsNullOrWhiteSpace(request.NpcSlug))
        {
            await Clients.Caller.SendAsync("Error", "An NPC slug is required.");
            return;
        }

        try
        {
            var result = await _mediator.Send(
                new GetNpcDialogueHubCommand(characterId, request.NpcSlug.Trim(), Blank(request.EntrySlug)));

            if (!result.Success || result.Dialogue is null)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "They have nothing to say.");
                return;
            }

            await Clients.Caller.SendAsync("NpcDialogue", result.Dialogue);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading dialogue from '{NpcSlug}' for character {CharacterId}",
                request.NpcSlug, characterId);
            await Clients.Caller.SendAsync("Error", "They have nothing to say.");
        }
    }

    /// <summary>
    /// Takes one choice in a conversation, applies what it grants and sends <c>NpcOptionChosen</c> to the caller.
    /// </summary>
    /// <remarks>
    /// The bag, the journal and the gold total are refreshed from the server after a choice that changed anything,
    /// because a snapshot pushed only when the panel asks would leave the HUD showing the state from before the
    /// conversation.
    /// </remarks>
    /// <param name="request">Speaker slug, option key and, optionally, the entry the option belongs to.</param>
    public async Task ChooseNpcOption(NpcOptionHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before ChooseNpcOption");
            return;
        }

        if (request is null || string.IsNullOrWhiteSpace(request.NpcSlug) || string.IsNullOrWhiteSpace(request.OptionKey))
        {
            await Clients.Caller.SendAsync("Error", "An NPC slug and an option key are required.");
            return;
        }

        try
        {
            var result = await _mediator.Send(
                new ChooseNpcOptionHubCommand(
                    characterId,
                    request.NpcSlug.Trim(),
                    request.OptionKey.Trim(),
                    Blank(request.EntrySlug)));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "They do not answer.");
                return;
            }

            await Clients.Caller.SendAsync("NpcOptionChosen", result);

            // Dialogue gold is awarded server-side through AddGoldHubCommand rather than written by the hub, so the
            // new total is announced from the handler's figures rather than left for the client to infer from the
            // Applied line.
            if (result.GoldAwarded > 0 && result.NewGoldTotal is int dialogueGoldTotal)
            {
                await Clients.Caller.SendAsync("GoldChanged",
                    new
                    {
                        CharacterId = characterId,
                        GoldAdded = result.GoldAwarded,
                        NewGoldTotal = dialogueGoldTotal,
                        Source = $"Dialogue:{result.SpeakerSlug}",
                    });
            }

            if (result.Applied.Count > 0)
            {
                await TrySendInventorySnapshotAsync(characterId);
                await GetQuestLog();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error choosing '{OptionKey}' from '{NpcSlug}' for character {CharacterId}",
                request.OptionKey, request.NpcSlug, characterId);
            await Clients.Caller.SendAsync("Error", "They do not answer.");
        }
    }

    /// <summary>Treats a blank string from a client the same as an absent one.</summary>
    /// <param name="value">Value sent by the client.</param>
    /// <returns>The trimmed value, or null when it carries nothing.</returns>
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Crafts an item from a catalog recipe: the materials are consumed, the output is added to the
    /// bag and the recipe's skill experience is awarded. Broadcasts <c>ItemCrafted</c> to the zone
    /// group (or back to the caller when not in a zone).
    /// </summary>
    /// <param name="recipeSlug">The slug of the recipe to craft (e.g. <c>"iron-longsword"</c>).</param>
    public async Task CraftItem(string recipeSlug)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before CraftItem");
            return;
        }

        try
        {
            var result = await _mediator.Send(new CraftItemHubCommand(characterId, recipeSlug));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to craft item");
                return;
            }

            if (!string.IsNullOrWhiteSpace(result.ItemRef))
                await AdvanceQuestObjectivesAsync(characterId, QuestObjectiveKinds.Craft, result.RecipeSlug);

            var payload = new
            {
                CharacterId = characterId,
                result.RecipeSlug,
                result.RecipeName,
                result.ItemRef,
                result.OutputQuantity,
                result.ConsumedMaterials,
                result.SkillId,
                result.SkillXp,
            };

            if (TryGetCurrentZoneGroup(out var zoneGroup))
                await Clients.Group(zoneGroup).SendAsync("ItemCrafted", payload);
            else
                await Clients.Caller.SendAsync("ItemCrafted", payload);

            // Crafting is the server-side skill-experience path, so the award is announced here rather than
            // left for the client to infer from the delta: the progress figures are the server's own.
            if (result.SkillXp > 0 && !string.IsNullOrEmpty(result.SkillId))
            {
                var skillPayload = new
                {
                    CharacterId = characterId,
                    SkillId = result.SkillId,
                    TotalXp = result.SkillTotalXp,
                    CurrentRank = result.SkillRank,
                    RankedUp = result.SkillRankedUp,
                    XpIntoRank = result.SkillTotalXp % AwardSkillXpHubCommandHandler.XpPerRank,
                    XpToNextRank = AwardSkillXpHubCommandHandler.XpPerRank,
                };

                if (TryGetCurrentZoneGroup(out var skillZoneGroup))
                    await Clients.Group(skillZoneGroup).SendAsync("SkillXpGained", skillPayload);
                else
                    await Clients.Caller.SendAsync("SkillXpGained", skillPayload);
            }

            // The bag and the recipe list both changed, so the caller re-reads what it can now make.
            await SendCraftableRecipesAsync(characterId);

            _logger.LogInformation(
                "Character {CharacterId} crafted {Quantity}x '{ItemRef}' from '{RecipeSlug}'.",
                characterId, result.OutputQuantity, result.ItemRef, result.RecipeSlug);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in CraftItem for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to craft item");
        }
    }

    /// <summary>
    /// Sends the caller the recipes their character could craft, with material availability and the
    /// reason each unavailable recipe is unavailable.
    /// </summary>
    public async Task GetCraftableRecipes()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetCraftableRecipes");
            return;
        }

        await SendCraftableRecipesAsync(characterId);
    }

    /// <summary>Sends <c>CraftableRecipes</c> to the caller, or an empty list when the read fails.</summary>
    /// <param name="characterId">The character whose bag and skill ranks to read.</param>
    private async Task SendCraftableRecipesAsync(Guid characterId)
    {
        IReadOnlyList<CraftableRecipeDto> recipes;
        try
        {
            recipes = await _mediator.Send(new GetCraftableRecipesQuery(characterId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build the craft list for {CharacterId}.", characterId);
            recipes = [];
        }

        await Clients.Caller.SendAsync("CraftableRecipes", new { Recipes = recipes });
    }

    /// <summary>
    /// Sends the resource nodes standing in the caller's current location as <c>LocationNodes</c>.
    /// </summary>
    public async Task GetLocationNodes()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetLocationNodes");
            return;
        }

        await SendLocationNodesAsync(characterId);
    }

    /// <summary>
    /// Harvests one resource node: the yield lands in the bag, <c>collect</c> objectives advance by what
    /// arrived, and the node's remaining health comes back with the refreshed list.
    /// </summary>
    /// <param name="request">The node to harvest; the character comes from the connection.</param>
    public async Task HarvestNode(HarvestNodeRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before HarvestNode");
            return;
        }

        if (request is null || string.IsNullOrWhiteSpace(request.NodeId))
        {
            await Clients.Caller.SendAsync("Error", "A node id is required.");
            return;
        }

        try
        {
            var result = await _mediator.Send(new HarvestNodeHubCommand(characterId, request.NodeId.Trim()));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Nothing came away this time.");
            }
            else
            {
                // Both the slug and the full reference are advanced: content objectives are authored with
                // slugs, while the loot table hands back "@items/general:glowcap-mushroom". The kill path
                // makes the same allowance for archetype slugs versus display names.
                foreach (var material in result.Materials)
                {
                    var slug = material.ItemRef[(material.ItemRef.LastIndexOf(':') + 1)..];
                    await AdvanceQuestObjectivesAsync(characterId, "collect", slug);
                    await AdvanceQuestObjectivesAsync(characterId, "collect", material.ItemRef);
                }

                await TrySendInventorySnapshotAsync(characterId);
                await Clients.Caller.SendAsync("Harvested", result);
            }

            // A failed attempt can still have moved the node (depletion), so the list is refreshed either way.
            await SendLocationNodesAsync(characterId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error harvesting node {NodeId} for character {CharacterId}", request.NodeId, characterId);
            await Clients.Caller.SendAsync("Error", "Failed to harvest that resource.");
        }
    }

    /// <summary>Sends <c>LocationNodes</c> to the caller, or an empty list when the read fails.</summary>
    /// <param name="characterId">The character whose location to read.</param>
    private async Task SendLocationNodesAsync(Guid characterId)
    {
        IReadOnlyList<LocationNodeDto> nodes;
        try
        {
            nodes = await _mediator.Send(new GetLocationNodesHubCommand(characterId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list the resource nodes at the location of {CharacterId}.", characterId);
            nodes = [];
        }

        await Clients.Caller.SendAsync("LocationNodes", new { Nodes = nodes });
    }

    /// <summary>
    /// Sends the unopened chests standing in the caller's current location as <c>LocationChests</c>.
    /// </summary>
    public async Task GetLocationChests()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetLocationChests");
            return;
        }

        await SendLocationChestsAsync(characterId);
    }

    /// <summary>
    /// Opens one chest: the loot lands in the bag and the emptied chest is announced to everyone standing there.
    /// </summary>
    /// <remarks>
    /// The chest is shared, so the broadcast is what keeps a party's panel honest — one player opening it makes it
    /// disappear for the others. Only the opener receives the loot, which is rolled per open by design.
    /// </remarks>
    /// <param name="request">The chest to open; the character comes from the connection.</param>
    public async Task OpenChest(OpenChestRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before OpenChest");
            return;
        }

        if (request is null || request.ChestId == Guid.Empty)
        {
            await Clients.Caller.SendAsync("Error", "A chest id is required.");
            return;
        }

        try
        {
            var result = await _mediator.Send(new OpenChestHubCommand(characterId, request.ChestId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "The chest would not open.");
            }
            else
            {
                await TrySendInventorySnapshotAsync(characterId);

                // The zone gets the loot and the emptied list, not the opener's purse: NewGoldTotal stays on
                // the in-process result and is announced to the opener alone, below.
                var chestOpened = new
                {
                    result.Success,
                    result.ChestId,
                    result.DisplayName,
                    result.Items,
                    result.Gold,
                    result.Message,
                    result.RemainingChests,
                };

                if (TryGetCurrentZoneGroup(out var zoneGroup))
                    await Clients.Group(zoneGroup).SendAsync("ChestOpened", chestOpened);
                else
                    await Clients.Caller.SendAsync("ChestOpened", chestOpened);

                // The award is announced from the server's own total so the client's gold stat cannot drift;
                // gold is private, so this goes to the opener rather than the zone the loot went to.
                if (result.Gold > 0 && result.NewGoldTotal is int newGoldTotal)
                {
                    await Clients.Caller.SendAsync("GoldChanged",
                        new
                        {
                            CharacterId = characterId,
                            GoldAdded = result.Gold,
                            NewGoldTotal = newGoldTotal,
                            Source = "Chest",
                        });
                }
            }

            // A failed open can still have moved the list (someone else won), so it is re-sent either way.
            await SendLocationChestsAsync(characterId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error opening chest {ChestId} for character {CharacterId}", request.ChestId, characterId);
            await Clients.Caller.SendAsync("Error", "Failed to open that chest.");
        }
    }

    /// <summary>Sends <c>LocationChests</c> to the caller, or an empty list when the read fails.</summary>
    /// <param name="characterId">The character whose location to read.</param>
    private async Task SendLocationChestsAsync(Guid characterId)
    {
        IReadOnlyList<LocationChestDto> chests;
        try
        {
            chests = await _mediator.Send(new GetLocationChestsHubCommand(characterId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list the chests at the location of {CharacterId}.", characterId);
            chests = [];
        }

        await Clients.Caller.SendAsync("LocationChests", new { Chests = chests });
    }

    /// <summary>
    /// Enter a dungeon zone by slug, looking up the dungeon via the zone catalog.
    /// Broadcasts <c>DungeonEntered</c> to the zone group (or back to the caller when not in a zone).
    /// </summary>
    /// <param name="dungeonSlug">The slug / zone ID of the dungeon (e.g. <c>"dungeon-grotto"</c>).</param>
    public async Task EnterDungeon(string dungeonSlug)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before EnterDungeon");
            return;
        }

        try
        {
            var result = await _mediator.Send(new EnterDungeonHubCommand(characterId, dungeonSlug));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to enter dungeon");
                return;
            }

            var payload = new
            {
                CharacterId = characterId,
                DungeonId = result.DungeonId,
                DungeonSlug = dungeonSlug,
                result.LocationSlug,
                result.RecommendedLevel,
                result.YourLevel,
                result.LevelWarning,
            };

            // The caller always learns the gate figures. Peers only hear about the arrival, never the gate.
            await Clients.Caller.SendAsync("DungeonEntered", payload);

            if (TryGetCurrentZoneGroup(out var zoneGroup))
                await Clients.OthersInGroup(zoneGroup).SendAsync("PlayerEntered", payload);

            _logger.LogInformation(
                "Character {CharacterId} entered dungeon {DungeonId}",
                characterId, result.DungeonId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in EnterDungeon for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to enter dungeon");
        }
    }

    /// <summary>Visits the merchant shop at the current zone.</summary>
    /// <param name="request">Request containing the zone ID to visit.</param>
    public async Task VisitShop(VisitShopHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before VisitShop");
            return;
        }

        try
        {
            var result = await _mediator.Send(new VisitShopHubCommand(characterId, request.ZoneId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to visit shop");
                return;
            }

            await Clients.Caller.SendAsync("ShopVisited", new
            {
                CharacterId = characterId,
                ZoneId = result.ZoneId,
                ZoneName = result.ZoneName,
            });

            _logger.LogInformation(
                "Character {CharacterId} visited shop at zone {ZoneId}",
                characterId, result.ZoneId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in VisitShop for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to visit shop");
        }
    }

    /// <summary>
    /// Returns the DB-driven item catalog for the current zone's merchant shop.
    /// Sends <c>ShopCatalog</c> to the caller on success.
    /// </summary>
    public async Task GetShopCatalog()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetShopCatalog");
            return;
        }

        var zoneId = Context.Items.TryGetValue("CurrentZoneId", out var z) && z is string s ? s : string.Empty;

        try
        {
            var result = await _mediator.Send(new GetShopCatalogHubCommand(characterId, zoneId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to load shop catalog");
                return;
            }

            await Clients.Caller.SendAsync("ShopCatalog", new
            {
                ZoneId = zoneId,
                Catalog = result.Items.Select(item => new
                {
                    Slug = item.ItemRef,
                    Name = item.DisplayName,
                    Rarity = RealmEngine.Shared.Models.ItemRarity.Common,
                    Price = item.BuyPrice,
                }),
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in GetShopCatalog for zone {ZoneId}", zoneId);
            await Clients.Caller.SendAsync("Error", "Failed to load shop catalog");
        }
    }

    /// <summary>
    /// Purchases one unit of an item from the current zone's merchant.
    /// Sends <c>ItemPurchased</c> to the caller on success.
    /// </summary>
    /// <param name="itemRef">The item slug to purchase.</param>
    public async Task BuyItem(string itemRef)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before BuyItem");
            return;
        }

        var zoneId = Context.Items.TryGetValue("CurrentZoneId", out var z) && z is string s ? s : string.Empty;

        try
        {
            var result = await _mediator.Send(new BuyItemHubCommand(characterId, zoneId, itemRef));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to buy item");
                return;
            }

            await Clients.Caller.SendAsync("ItemPurchased", new
            {
                CharacterId = characterId,
                result.ItemRef,
                result.GoldSpent,
                result.RemainingGold,
            });

            await TrySendInventorySnapshotAsync(characterId);
            await AdvanceQuestObjectivesAsync(characterId, "collect", itemRef);

            _logger.LogInformation(
                "Character {CharacterId} bought '{ItemRef}' for {Gold} gold",
                characterId, itemRef, result.GoldSpent);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in BuyItem for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to buy item");
        }
    }

    /// <summary>
    /// Sells one unit of an item from the character's inventory to the current zone's merchant.
    /// Sends <c>ItemSold</c> to the caller on success.
    /// </summary>
    /// <param name="itemRef">The item slug to sell.</param>
    public async Task SellItem(string itemRef)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before SellItem");
            return;
        }

        var zoneId = Context.Items.TryGetValue("CurrentZoneId", out var z) && z is string s ? s : string.Empty;

        try
        {
            var result = await _mediator.Send(new SellItemHubCommand(characterId, zoneId, itemRef));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to sell item");
                return;
            }

            await Clients.Caller.SendAsync("ItemSold", new
            {
                CharacterId = characterId,
                result.ItemRef,
                result.GoldReceived,
                result.NewGoldTotal,
            });

            await TrySendInventorySnapshotAsync(characterId);

            _logger.LogInformation(
                "Character {CharacterId} sold '{ItemRef}' for {Gold} gold",
                characterId, itemRef, result.GoldReceived);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in SellItem for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to sell item");
        }
    }

    /// <summary>
    /// Drops one unit of an item from the character's inventory (permanently removes it).
    /// Sends <c>ItemDropped</c> to the caller on success.
    /// </summary>
    /// <param name="itemRef">The item slug to drop.</param>
    public async Task DropItem(string itemRef)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before DropItem");
            return;
        }

        try
        {
            var result = await _mediator.Send(new DropItemHubCommand(characterId, itemRef));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to drop item");
                return;
            }

            await Clients.Caller.SendAsync("ItemDropped", new
            {
                CharacterId = characterId,
                result.ItemRef,
                result.RemainingQuantity,
            });

            await TrySendInventorySnapshotAsync(characterId);

            _logger.LogInformation(
                "Character {CharacterId} dropped '{ItemRef}'; {Remaining} remaining",
                characterId, itemRef, result.RemainingQuantity);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in DropItem for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to drop item");
        }
    }

    /// <summary>
    /// Sends the items lying on the ground at the caller's current location via <c>GroundItemsChanged</c>.
    /// </summary>
    public async Task GetGroundItems()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetGroundItems");
            return;
        }

        var result = await _mediator.Send(new GetGroundItemsHubCommand(characterId));
        if (!result.Success)
        {
            await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to load ground items");
            return;
        }

        await Clients.Caller.SendAsync("GroundItemsChanged", new { CharacterId = characterId, Items = result.Items });
    }

    /// <summary>
    /// Drops one unit of a bag item onto the ground and broadcasts <c>GroundItemsChanged</c> to the zone.
    /// </summary>
    /// <param name="itemRef">Item-reference slug to drop.</param>
    public async Task DropItemToGround(string itemRef)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before DropItemToGround");
            return;
        }

        try
        {
            var result = await _mediator.Send(new DropItemToGroundHubCommand(characterId, itemRef));
            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to drop item");
                return;
            }

            if (TryGetCurrentZoneGroup(out var zoneGroup))
                await Clients.Group(zoneGroup).SendAsync("GroundItemsChanged", new { CharacterId = characterId, ItemRef = itemRef, Items = result.Items });
            else
                await Clients.Caller.SendAsync("GroundItemsChanged", new { CharacterId = characterId, ItemRef = itemRef, Items = result.Items });

            await TrySendInventorySnapshotAsync(characterId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in DropItemToGround for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to drop item");
        }
    }

    /// <summary>
    /// Picks up a ground item at the caller's location and broadcasts the new ground state to the zone.
    /// </summary>
    /// <param name="groundItemId">Ground-item identifier.</param>
    public async Task PickUpGroundItem(Guid groundItemId)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before PickUpGroundItem");
            return;
        }

        try
        {
            var result = await _mediator.Send(new PickUpGroundItemHubCommand(characterId, groundItemId));
            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to pick up item");
                return;
            }

            if (TryGetCurrentZoneGroup(out var zoneGroup))
                await Clients.Group(zoneGroup).SendAsync("GroundItemsChanged", new { CharacterId = characterId, ItemRef = result.ItemRef, Items = result.Items });
            else
                await Clients.Caller.SendAsync("GroundItemsChanged", new { CharacterId = characterId, ItemRef = result.ItemRef, Items = result.Items });

            await TrySendInventorySnapshotAsync(characterId);
            await AdvanceQuestObjectivesAsync(characterId, "collect", result.ItemRef);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in PickUpGroundItem for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to pick up item");
        }
    }

    /// <summary>
    /// Consumes one unit of a usable item (potion, elixir) and sends <c>ItemUsed</c> with the resulting
    /// health/mana values, followed by a caller-only inventory snapshot.
    /// </summary>
    /// <param name="itemRef">Item-reference slug to consume.</param>
    public async Task UseItem(string itemRef)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before UseItem");
            return;
        }

        try
        {
            var result = await _mediator.Send(new UseItemHubCommand
            {
                CharacterId = characterId,
                ItemRef = itemRef,
            });

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to use item");
                return;
            }

            await Clients.Caller.SendAsync("ItemUsed", new
            {
                CharacterId = characterId,
                result.ItemRef,
                result.RemainingQuantity,
                result.CurrentHealth,
                result.MaxHealth,
                result.CurrentMana,
                result.MaxMana,
                result.Message,
            });

            await TrySendInventorySnapshotAsync(characterId);

            _logger.LogInformation(
                "Character {CharacterId} used '{ItemRef}'; {Remaining} remaining",
                characterId, result.ItemRef, result.RemainingQuantity);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in UseItem for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to use item");
        }
    }

    /// <summary>
    /// Loads the quest log for the current character and sends <c>QuestLogReceived</c> to the caller.
    /// </summary>
    public async Task GetQuestLog()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetQuestLog");
            return;
        }

        try
        {
            var result = await _mediator.Send(new GetQuestLogHubCommand(characterId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to load quest log");
                return;
            }

            await Clients.Caller.SendAsync("QuestLogReceived", new
            {
                CharacterId = characterId,
                Quests = result.Quests,
                result.Available,
            });

            _logger.LogInformation(
                "Quest log sent to character {CharacterId}: {Count} entries",
                characterId, result.Quests.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in GetQuestLog for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to load quest log");
        }
    }

    /// <summary>
    /// Accepts a catalog quest into the character's journal and sends the updated journal back.
    /// </summary>
    /// <param name="slug">Quest slug.</param>
    public async Task AcceptQuest(string slug)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before AcceptQuest");
            return;
        }

        var result = await _mediator.Send(new AcceptQuestHubCommand(characterId, slug));
        if (!result.Success)
        {
            await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to accept quest");
            return;
        }

        await Clients.Caller.SendAsync("QuestLogReceived", new { CharacterId = characterId, result.Quests });
    }

    /// <summary>
    /// Abandons an active quest and sends the updated journal back.
    /// </summary>
    /// <param name="slug">Quest slug.</param>
    public async Task AbandonQuest(string slug)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before AbandonQuest");
            return;
        }

        var result = await _mediator.Send(new AbandonQuestHubCommand(characterId, slug));
        if (!result.Success)
        {
            await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to abandon quest");
            return;
        }

        await Clients.Caller.SendAsync("QuestLogReceived", new { CharacterId = characterId, result.Quests });
    }

    /// <summary>
    /// Turns in a completed quest, grants its gold/experience rewards through the existing commands, announces the
    /// item rewards the handler already wrote into the bag, and broadcasts <c>QuestTurnedIn</c>.
    /// </summary>
    /// <param name="slug">Quest slug.</param>
    public async Task TurnInQuest(string slug)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before TurnInQuest");
            return;
        }

        var result = await _mediator.Send(new TurnInQuestHubCommand(characterId, slug));
        if (!result.Success)
        {
            await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to turn in quest");
            return;
        }

        if (result.GoldReward > 0)
        {
            var goldResult = await _mediator.Send(new AddGoldHubCommand
            {
                CharacterId = characterId,
                Amount = result.GoldReward,
            });

            // Quest gold is awarded through AddGoldHubCommand rather than written by the hub, so the purse is
            // announced from the handler's own figures rather than from the reward the toast names: GoldChanged
            // carries the total the server actually stored, and gold is private, so it goes to the caller alone.
            if (goldResult.Success && goldResult.GoldAdded > 0)
            {
                await Clients.Caller.SendAsync("GoldChanged",
                    new
                    {
                        CharacterId = characterId,
                        GoldAdded = goldResult.GoldAdded,
                        NewGoldTotal = goldResult.NewGoldTotal,
                        Source = $"Quest:{result.Slug}",
                    });
            }
        }

        if (result.XpReward > 0)
        {
            var xpResult = await _mediator.Send(new GainExperienceHubCommand
            {
                CharacterId = characterId,
                Amount = result.XpReward,
                Source = "Quest",
            });

            if (xpResult.Success)
            {
                // The award is server-side only now, so the turn-in is what tells the client what it paid. The
                // payload carries the re-derived pools too: a level-up raises MaxHealth/MaxMana, and without them
                // the sheet would keep drawing the old bar until the next character load. The banked attribute
                // points ride along for the same reason — the allocation panel budgets from them, so a level that
                // banks points has to enable it without a re-select.
                await Clients.Caller.SendAsync("ExperienceGained", new
                {
                    CharacterId = characterId,
                    xpResult.NewLevel,
                    xpResult.NewExperience,
                    xpResult.LeveledUp,
                    xpResult.LeveledUpTo,
                    xpResult.MaxHealth,
                    xpResult.CurrentHealth,
                    xpResult.MaxMana,
                    xpResult.CurrentMana,
                    xpResult.UnspentAttributePoints,
                    Source = "Quest",
                });

                if (xpResult.LeveledUp)
                {
                    // Both level values are advanced so a reach_level objective completes whichever one content names.
                    await AdvanceQuestObjectivesAsync(characterId, QuestObjectiveKinds.ReachLevel, xpResult.NewLevel.ToString());
                    await AdvanceQuestObjectivesAsync(characterId, QuestObjectiveKinds.ReachLevel, xpResult.LeveledUpTo.ToString());
                }
            }
        }

        await Clients.Caller.SendAsync("QuestTurnedIn", new
        {
            CharacterId = characterId,
            result.Slug,
            result.GoldReward,
            result.XpReward,
            result.Rewards,
            result.Quests,
        });

        // The handler writes the item rewards straight into the bag the shell reads, so the turn-in is also what
        // refreshes it: without this snapshot the potions would sit on the server until the next inventory event.
        if (result.Rewards.Count > 0)
        {
            await TrySendInventorySnapshotAsync(characterId);
        }

        _logger.LogInformation(
            "Character {CharacterId} turned in quest '{Slug}' (+{Gold} gold, +{Xp} xp, +{ItemStacks} item stack(s))",
            characterId, result.Slug, result.GoldReward, result.XpReward, result.Rewards.Count);
    }

    /// <summary>
    /// Best-effort quest objective advance for game events (kill / collect / visit). A failure here
    /// must never break the action that triggered it.
    /// </summary>
    /// <param name="characterId">Character whose journal to advance.</param>
    /// <param name="kind">Objective kind (<c>kill</c>, <c>collect</c>, <c>visit</c>).</param>
    /// <param name="key">Enemy, item or location identifier.</param>
    private Task AdvanceQuestObjectivesAsync(Guid characterId, string kind, string? key) =>
        AdvanceQuestObjectiveAsync(characterId, kind, key, Context.ConnectionId);

    /// <summary>
    /// Advances a quest objective for one character and pushes the refreshed journal to
    /// <paramref name="connectionId"/> when that connection is known.
    /// </summary>
    /// <param name="characterId">Character whose journal to advance.</param>
    /// <param name="kind">Objective kind (<c>kill</c>, <c>collect</c>, <c>visit</c>).</param>
    /// <param name="key">Enemy, item or location identifier.</param>
    /// <param name="connectionId">Connection to notify, or <see langword="null"/> to write the journal silently.</param>
    private async Task AdvanceQuestObjectiveAsync(Guid characterId, string kind, string? key, string? connectionId)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        try
        {
            var result = await _mediator.Send(new AdvanceQuestObjectivesHubCommand(characterId, kind, key));
            if (!result.Success || result.QuestsChanged == 0 || string.IsNullOrEmpty(connectionId)) return;

            await Clients.Client(connectionId).SendAsync("QuestLogReceived", new
            {
                CharacterId = characterId,
                result.Quests,
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to advance quest objectives ({Kind}:{Key}) for character {CharacterId}",
                kind, key, characterId);
        }
    }

    /// <summary>
    /// Advances the kill objective for each character the caller credits with a kill. Both a melee blow and an
    /// ability blow credit every participant of a shared fight, not only the one that landed the killing blow, and
    /// both the archetype slug and the display name are advanced: content objectives are authored with slugs, while
    /// older journals may hold names.
    /// </summary>
    /// <remarks>
    /// The set is the one the winning death transition reported, so a shared kill advances each participant once.
    /// A caller whose stale copy also saw the enemy die arrives here with no ids, because the winner already
    /// credited everyone.
    /// </remarks>
    /// <param name="enemyArchetypeSlug">The defeated enemy's archetype slug, or <see langword="null"/> when unknown.</param>
    /// <param name="enemyName">The defeated enemy's display name, or <see langword="null"/> when unknown.</param>
    /// <param name="participantIds">Characters the caller credits with the kill; empty when it lost the death transition.</param>
    /// <param name="killerId">Character whose connection definitely exists (the caller).</param>
    private async Task AdvanceKillObjectivesAsync(
        string? enemyArchetypeSlug,
        string? enemyName,
        IEnumerable<Guid> participantIds,
        Guid killerId)
    {
        string?[] keys = [enemyArchetypeSlug, enemyName];

        foreach (var participantId in participantIds.Distinct())
        {
            string? connectionId = Context.ConnectionId;
            if (participantId != killerId)
            {
                var session = await _playerSessionRepo.GetByCharacterIdAsync(participantId);
                connectionId = session?.ConnectionId;
            }

            // The journal matches keys OrdinalIgnoreCase, so the slug and the display name collapse when they
            // differ only by case (cinderling/Cinderling): dedupe the same way or one kill advances the
            // objective twice.
            foreach (var key in keys.Where(key => !string.IsNullOrWhiteSpace(key))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                // A legacy journal naming the display name keeps progressing; say so once per kill at Debug level.
                if (!string.Equals(key, enemyArchetypeSlug, StringComparison.OrdinalIgnoreCase))
                    _logger.LogDebug(
                        "Advancing a legacy display-name kill objective '{Key}' for character {CharacterId}; content should use the archetype slug",
                        key, participantId);

                await AdvanceQuestObjectiveAsync(participantId, QuestObjectiveKinds.Kill, key, connectionId);
            }
        }
    }

    /// <summary>
    /// Moves the active character to a specific location within their current zone.
    /// Broadcasts <c>LocationEntered</c> to the zone group including available connections.
    /// Broadcasts <c>ZoneLocationUnlocked</c> to the caller for each passively discovered hidden location.
    /// </summary>
    /// <param name="request">Request containing the slug of the target zone location.</param>
    public async Task NavigateToLocation(NavigateToLocationHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before NavigateToLocation");
            return;
        }

        var zoneId = Context.Items.TryGetValue("CurrentZoneId", out var z) && z is string s ? s : string.Empty;
        var zoneGroupForNav = TryGetCurrentZoneGroup(out var zg) ? zg : string.Empty;

        try
        {
            var result = await _mediator.Send(new NavigateToLocationHubCommand(characterId, request.LocationSlug, zoneId, zoneGroupForNav));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to navigate to location");
                return;
            }

            var payload = new
            {
                CharacterId = characterId,
                LocationSlug = result.LocationSlug,
                LocationDisplayName = result.LocationDisplayName,
                TypeKey = result.TypeKey,
                SpawnedEnemies = result.SpawnedEnemies.Select(e => new
                {
                    e.Id,
                    e.Name,
                    e.Level,
                    e.CurrentHealth,
                    e.MaxHealth,
                }),
            };

            if (TryGetCurrentZoneGroup(out var zoneGroup))
                await Clients.Group(zoneGroup).SendAsync("LocationEntered", payload);
            else
                await Clients.Caller.SendAsync("LocationEntered", payload);

            await AdvanceQuestObjectivesAsync(characterId, "visit", result.LocationSlug);

            // Failsafe reporting: content debt the player just walked into is said out loud, not silently swallowed.
            foreach (var warning in result.ContentWarnings)
            {
                await Clients.Caller.SendAsync("SystemMessage", warning);
            }

            // Notify the caller about each passively discovered location.
            foreach (var discovery in result.PassiveDiscoveries)
            {
                await Clients.Caller.SendAsync("ZoneLocationUnlocked", new
                {
                    CharacterId = characterId,
                    LocationSlug = discovery.Slug,
                    LocationDisplayName = discovery.DisplayName,
                    TypeKey = discovery.TypeKey,
                    UnlockSource = "skill_check_passive",
                });
            }

            _logger.LogInformation(
                "Character {CharacterId} navigated to {LocationSlug} in zone {ZoneId}",
                characterId, result.LocationSlug, zoneId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in NavigateToLocation for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to navigate to location");
        }
    }

    /// <summary>
    /// Explicitly unlocks a hidden zone location for the active character.
    /// Broadcasts <c>ZoneLocationUnlocked</c> to the caller on success.
    /// </summary>
    /// <param name="request">Request containing the location slug and unlock source.</param>
    public async Task UnlockZoneLocation(UnlockZoneLocationHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before UnlockZoneLocation");
            return;
        }

        try
        {
            var result = await _mediator.Send(new UnlockZoneLocationHubCommand(characterId, request.LocationSlug, request.UnlockSource));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to unlock location");
                return;
            }

            if (!result.WasAlreadyUnlocked)
            {
                await Clients.Caller.SendAsync("ZoneLocationUnlocked", new
                {
                    CharacterId = characterId,
                    LocationSlug = result.LocationSlug,
                    LocationDisplayName = result.LocationDisplayName,
                    TypeKey = result.TypeKey,
                    UnlockSource = request.UnlockSource,
                });
            }

            _logger.LogInformation(
                "Character {CharacterId} unlocked location {LocationSlug} via {UnlockSource}",
                characterId, result.LocationSlug, request.UnlockSource);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in UnlockZoneLocation for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to unlock location");
        }
    }

    /// <summary>
    /// Performs an active area search in the character's current zone, rolling for hidden locations
    /// with <c>UnlockType = "skill_check_active"</c>.
    /// Broadcasts <c>AreaSearched</c> to the caller with the roll result and any discoveries.
    /// Broadcasts <c>ZoneLocationUnlocked</c> to the caller for each newly found location.
    /// </summary>
    public async Task SearchArea()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before SearchArea");
            return;
        }

        var zoneId = Context.Items.TryGetValue("CurrentZoneId", out var z) && z is string s ? s : string.Empty;

        if (string.IsNullOrEmpty(zoneId))
        {
            await Clients.Caller.SendAsync("Error", "EnterZone must be called before SearchArea");
            return;
        }

        try
        {
            var result = await _mediator.Send(new SearchAreaHubCommand(characterId, zoneId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Search failed");
                return;
            }

            await Clients.Caller.SendAsync("AreaSearched", new
            {
                CharacterId = characterId,
                result.RollValue,
                result.AnyFound,
                Discovered = result.Discovered.Select(d => new { d.Slug, d.DisplayName, d.TypeKey }),
            });

            foreach (var discovery in result.Discovered)
            {
                await Clients.Caller.SendAsync("ZoneLocationUnlocked", new
                {
                    CharacterId = characterId,
                    LocationSlug = discovery.Slug,
                    LocationDisplayName = discovery.DisplayName,
                    TypeKey = discovery.TypeKey,
                    UnlockSource = "skill_check_active",
                });
            }

            _logger.LogInformation(
                "Character {CharacterId} searched area in zone {ZoneId} — roll {Roll}, found {Count}",
                characterId, zoneId, result.RollValue, result.Discovered.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in SearchArea for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Area search failed");
        }
    }

    /// <summary>Fetches the active character's inventory and sends it back to the caller as <c>InventoryLoaded</c>.</summary>
    public async Task GetInventory()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before GetInventory");
            return;
        }

        try
        {
            var result = await _mediator.Send(new GetInventoryHubCommand(characterId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to load inventory");
                return;
            }

            await SendInventorySnapshotAsync(characterId, result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in GetInventory for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to load inventory");
        }
    }

    // Combat

    /// <summary>
    /// Initiates combat between the active character and a live enemy at the current location.
    /// Broadcasts <c>CombatStarted</c> to the caller and <c>EnemyEngaged</c> to the zone group.
    /// </summary>
    /// <param name="request">Request containing the location slug and enemy instance ID.</param>
    public async Task EngageEnemy(EngageEnemyHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before EngageEnemy");
            return;
        }

        var zoneGroup = TryGetCurrentZoneGroup(out var zg) ? zg : string.Empty;
        var locationSlug = Context.Items.TryGetValue("CurrentLocationSlug", out var ls) && ls is string lss ? lss : request.LocationSlug;

        try
        {
            var result = await _mediator.Send(
                new EngageEnemyHubCommand(characterId, zoneGroup, locationSlug, request.EnemyId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Failed to engage enemy");
                return;
            }

            await Clients.Caller.SendAsync("CombatStarted", new
            {
                CharacterId = characterId,
                result.EnemyId,
                result.EnemyName,
                result.EnemyArchetypeSlug,
                result.EnemyTier,
                result.EnemyArchetypeTypeKey,
                result.EnemyLevel,
                result.EnemyCurrentHealth,
                result.EnemyMaxHealth,
                result.EnemyAbilityNames,
            });

            await BroadcastCombatSnapshotAsync(characterId);

            if (!string.IsNullOrEmpty(zoneGroup))
            {
                await Clients.OthersInGroup(zoneGroup).SendAsync("EnemyEngaged", new
                {
                    CharacterId = characterId,
                    result.EnemyId,
                    result.EnemyName,
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in EngageEnemy for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Failed to engage enemy");
        }
    }

    /// <summary>
    /// Performs a basic melee attack against the active character's engaged enemy.
    /// Broadcasts <c>CombatTurn</c> to the caller — followed by <c>CombatEnded</c> when the player is
    /// defeated — and, on enemy death, <c>EnemyDefeated</c> to the zone group.
    /// </summary>
    public async Task AttackEnemy()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before AttackEnemy");
            return;
        }

        try
        {
            var result = await _mediator.Send(new AttackEnemyHubCommand(characterId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Attack failed");
                return;
            }

            await Clients.Caller.SendAsync("CombatTurn", new
            {
                Action = "attack",
                result.PlayerDamage,
                result.EnemyRemainingHealth,
                result.EnemyDefeated,
                result.EnemyDamage,
                result.EnemyAbilityUsed,
                result.PlayerRemainingHealth,
                result.PlayerDefeated,
                result.PlayerHardcoreDeath,
                result.GoldLost,
                result.XpLost,
                result.XpEarned,
                result.GoldEarned,
                // A levelling reward banks the remainder and rewrites the pools server-side, so the turn carries
                // the result: a client that only added XpEarned would keep the old level beside a bar that had
                // already crossed its threshold. Null on a turn that paid no experience.
                NewLevel = result.Progression?.NewLevel,
                NewExperience = result.Progression?.NewExperience,
                LeveledUp = result.Progression?.LeveledUp,
                MaxHealth = result.Progression?.MaxHealth,
                CurrentHealth = result.Progression?.CurrentHealth,
                MaxMana = result.Progression?.MaxMana,
                CurrentMana = result.Progression?.CurrentMana,
                UnspentAttributePoints = result.Progression?.UnspentAttributePoints,
                // Loot is a consequence of the kill, so it travels with the same turn the client narrates.
                result.ItemsDropped,
            });

            await BroadcastCombatSnapshotAsync(characterId);

            if (result.PlayerDefeated)
                await SendCombatEndedAsync(characterId, "defeated");

            if (result.EnemyDefeated)
            {
                // The same enemy row can hold several fights; this kill released all of them, and only this
                // connection is about to hear about it from its own turn.
                await EndReleasedFightsAsync(result.ReleasedCombatCharacterIds, characterId);

                await AdvanceKillObjectivesAsync(
                    result.EnemyArchetypeSlug,
                    result.EnemyName,
                    result.ParticipantIds,
                    characterId);

                if (TryGetCurrentZoneGroup(out var zoneGroup))
                {
                    await Clients.OthersInGroup(zoneGroup).SendAsync("EnemyDefeated", new
                    {
                        CharacterId = characterId,
                    });
                }

                // A cleared room is a run-wide fact: everyone inside needs the progress, not just the killer.
                await BroadcastLocationClearedAsync(
                    characterId,
                    result.ClearedInstanceId,
                    result.ClearedLocationSlug,
                    result.FirstClearOfRun,
                    result.FirstClearForCharacter,
                    result.UnlockedLocationSlugs);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in AttackEnemy for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Attack failed");
        }
    }

    /// <summary>
    /// Puts the active character in a defending stance for the current combat turn, reducing incoming damage.
    /// Broadcasts <c>CombatTurn</c> to the caller, then <c>CombatEnded</c> when the stance does not save them.
    /// </summary>
    public async Task DefendAction()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before DefendAction");
            return;
        }

        try
        {
            var result = await _mediator.Send(new DefendActionHubCommand(characterId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Defend failed");
                return;
            }

            await Clients.Caller.SendAsync("CombatTurn", new
            {
                Action = "defend",
                result.EnemyDamage,
                result.EnemyAbilityUsed,
                result.PlayerRemainingHealth,
                result.PlayerDefeated,
                result.PlayerHardcoreDeath,
                result.GoldLost,
                result.XpLost,
            });

            await BroadcastCombatSnapshotAsync(characterId);

            if (result.PlayerDefeated)
                await SendCombatEndedAsync(characterId, "defeated");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in DefendAction for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Defend failed");
        }
    }

    /// <summary>
    /// Attempts to flee from active combat (50% success chance).
    /// On success, broadcasts <c>CombatEnded</c> to the caller.
    /// On failure, broadcasts <c>CombatTurn</c> with the enemy counter-attack result, followed by
    /// <c>CombatEnded</c> when that counter-attack kills the player.
    /// </summary>
    public async Task FleeFromCombat()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before FleeFromCombat");
            return;
        }

        try
        {
            var result = await _mediator.Send(new FleeFromCombatHubCommand(characterId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Flee failed");
                return;
            }

            if (result.Fled)
            {
                await Clients.Caller.SendAsync("CombatEnded", new { CharacterId = characterId, Reason = "fled" });
            }
            else
            {
                await Clients.Caller.SendAsync("CombatTurn", new
                {
                    Action = "flee_failed",
                    result.EnemyDamage,
                    result.EnemyAbilityUsed,
                    result.PlayerRemainingHealth,
                    result.PlayerDefeated,
                    result.PlayerHardcoreDeath,
                    result.GoldLost,
                    result.XpLost,
                });

                await BroadcastCombatSnapshotAsync(characterId);

                // A failed escape can be the blow that kills: the fight ends here too, not only on a clean flee.
                if (result.PlayerDefeated)
                    await SendCombatEndedAsync(characterId, "defeated");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in FleeFromCombat for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Flee failed");
        }
    }

    /// <summary>
    /// Activates a named ability in combat, dealing damage or restoring health before the enemy counter-attacks.
    /// Broadcasts <c>CombatTurn</c> to the caller, <c>CombatEnded</c> when the counter-attack kills, and
    /// <c>EnemyDefeated</c> to the zone group on kill.
    /// </summary>
    /// <param name="request">Request containing the ability ID to use.</param>
    public async Task UseAbilityInCombat(UseAbilityInCombatHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before UseAbilityInCombat");
            return;
        }

        try
        {
            var result = await _mediator.Send(new UseAbilityInCombatHubCommand(characterId, request.AbilityId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Ability use failed");
                return;
            }

            await Clients.Caller.SendAsync("CombatTurn", new
            {
                Action = "ability",
                result.AbilityId,
                result.AbilityDamage,
                result.HealthRestored,
                result.ManaCost,
                result.PlayerRemainingMana,
                result.EnemyRemainingHealth,
                result.EnemyDefeated,
                result.EnemyDamage,
                result.EnemyAbilityUsed,
                result.PlayerRemainingHealth,
                result.PlayerDefeated,
                result.PlayerHardcoreDeath,
                result.GoldLost,
                result.XpLost,
                result.XpEarned,
                result.GoldEarned,
                // Same reason as AttackEnemy: a levelling kill reports where the award left the character.
                NewLevel = result.Progression?.NewLevel,
                NewExperience = result.Progression?.NewExperience,
                LeveledUp = result.Progression?.LeveledUp,
                MaxHealth = result.Progression?.MaxHealth,
                CurrentHealth = result.Progression?.CurrentHealth,
                MaxMana = result.Progression?.MaxMana,
                CurrentMana = result.Progression?.CurrentMana,
                UnspentAttributePoints = result.Progression?.UnspentAttributePoints,
                // Loot is a consequence of the kill, so an ability kill reports it on the same turn a melee kill
                // does — without it the client never re-reads the bag the drop landed in.
                result.ItemsDropped,
            });

            await BroadcastCombatSnapshotAsync(characterId);

            if (result.PlayerDefeated)
                await SendCombatEndedAsync(characterId, "defeated");

            if (result.EnemyDefeated)
            {
                // Same as a melee kill: the ability's killing blow ended every fight pointed at this enemy.
                await EndReleasedFightsAsync(result.ReleasedCombatCharacterIds, characterId);

                // An ability kill is a kill: it advances the same slug-plus-legacy keys a melee kill does, for the
                // same credited participants, so content authored against kill:<archetype-slug> progresses whichever
                // blow landed and whoever of the shared fight landed it.
                await AdvanceKillObjectivesAsync(
                    result.EnemyArchetypeSlug,
                    result.EnemyName,
                    result.ParticipantIds,
                    characterId);

                if (TryGetCurrentZoneGroup(out var zoneGroup))
                {
                    await Clients.OthersInGroup(zoneGroup).SendAsync("EnemyDefeated", new
                    {
                        CharacterId = characterId,
                    });
                }

                // And it clears the room the same way: a room emptied by a fireball unlocks what a sword would.
                await BroadcastLocationClearedAsync(
                    characterId,
                    result.ClearedInstanceId,
                    result.ClearedLocationSlug,
                    result.FirstClearOfRun,
                    result.FirstClearForCharacter,
                    result.UnlockedLocationSlugs);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in UseAbilityInCombat for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Ability use failed");
        }
    }

    /// <summary>
    /// Respawns the active character after death in normal mode.
    /// Restores a portion of HP and full mana; broadcasts <c>CharacterRespawned</c> to the caller.
    /// </summary>
    /// <remarks>
    /// The run the connection points at is handed to the command, which reads that one row and decides whether the
    /// character keeps it and where inside it they wake. This method acts on that single decision — the group is left
    /// alone when the run was kept, and moved to the shared scope when it was not — so a run that changes state
    /// mid-respawn cannot leave the character healed in one place and reachable in another.
    /// </remarks>
    public async Task Respawn()
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before Respawn");
            return;
        }

        var suppliedInstanceId =
            Context.Items.TryGetValue("CurrentZoneInstanceId", out var rawInstance) && rawInstance is Guid run
                ? run
                : (Guid?)null;

        try
        {
            var result = await _mediator.Send(new RespawnHubCommand(characterId, suppliedInstanceId));

            if (!result.Success)
            {
                await Clients.Caller.SendAsync("Error", result.ErrorMessage ?? "Respawn failed");
                return;
            }

            // A run the command did not retain cannot receive the character: they wake in the shared zone and are
            // told why, rather than being left in a group nobody else can join. The command's read already answered
            // the run-state question, so this moves the scope without asking it again.
            if (suppliedInstanceId is not null && result.RetainedZoneInstanceId != suppliedInstanceId)
                await LeaveRunScopeAsync(characterId);

            await Clients.Caller.SendAsync("CharacterRespawned", new
            {
                CharacterId = characterId,
                result.CurrentHealth,
                result.CurrentMana,
                result.LocationSlug,
                result.LocationDisplayName,
                result.SicknessExpiresAt,
            });

            // Degraded respawns are said out loud: the player is somewhere for a reason they can read.
            if (!string.IsNullOrWhiteSpace(result.Warning))
                await Clients.Caller.SendAsync("SystemMessage", result.Warning);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in Respawn for character {CharacterId}", characterId);
            await Clients.Caller.SendAsync("Error", "Respawn failed");
        }
    }

    // Helpers

    /// <summary>
    /// Broadcasts <c>LocationCleared</c> to the zone group when a killing blow cleared the room it died in, and
    /// tells the killer about every hidden location the clear revealed.
    /// </summary>
    /// <remarks>
    /// Both death paths report a clear through this one method — a melee blow and an ability blow are the same event
    /// to a run — so a change to the payload cannot reach one and miss the other.
    /// </remarks>
    /// <param name="characterId">The character whose killing blow cleared the room.</param>
    /// <param name="instanceId">The run the room belonged to, or <see langword="null"/> for a shared-zone room.</param>
    /// <param name="locationSlug">The room that was cleared, or <see langword="null"/> when nothing was.</param>
    /// <param name="firstClearOfRun">Whether this kill is what cleared the room in the run.</param>
    /// <param name="firstClearForCharacter">Whether the character had ever cleared the room before.</param>
    /// <param name="unlockedLocationSlugs">The hidden locations this clear made visible to the character.</param>
    private async Task BroadcastLocationClearedAsync(
        Guid characterId,
        Guid? instanceId,
        string? locationSlug,
        bool firstClearOfRun,
        bool firstClearForCharacter,
        IReadOnlyList<string> unlockedLocationSlugs)
    {
        if (locationSlug is null || !TryGetCurrentZoneGroup(out var clearGroup)) return;

        await Clients.Group(clearGroup).SendAsync("LocationCleared", new
        {
            CharacterId = characterId,
            InstanceId = instanceId,
            LocationSlug = locationSlug,
            FirstClearOfRun = firstClearOfRun,
            FirstClearForCharacter = firstClearForCharacter,
            UnlockedLocationSlugs = unlockedLocationSlugs,
        });

        foreach (var unlocked in unlockedLocationSlugs)
        {
            await Clients.Caller.SendAsync(
                "SystemMessage",
                $"Clearing the way has revealed something: {unlocked}.");
        }
    }

    private async Task LeaveCurrentZoneAsync(string connectionId, bool notifyPeers)
    {
        var session = await _playerSessionRepo.GetByConnectionIdAsync(connectionId);
        if (session is null) return;

        var zoneId = session.ZoneId;
        var characterId = session.CharacterId;
        var characterName = session.CharacterName;
        var instanceId = session.ZoneInstanceId;

        await _playerSessionRepo.RemoveAsync(session);

        // The run stays open — the rest of the party may still be inside — but this character's
        // participation is closed so credit and the emptiness check both see the departure.
        if (instanceId is not null && _zoneInstances is not null)
            await _zoneInstances.LeaveAsync(instanceId.Value, characterId);

        // Player is on the region map — only leave the region group, no zone cleanup needed
        if (zoneId is null)
        {
            if (Context.Items.TryGetValue("CurrentRegionId", out var rid) && rid is string regionMapId)
                await Groups.RemoveFromGroupAsync(connectionId, RegionGroup(regionMapId));
            return;
        }

        // Use the stored group name so Wilderness players leave the correct difficulty-scoped group.
        var groupName = Context.Items.TryGetValue("CurrentZoneGroupName", out var gn) && gn is string gs
            ? gs
            : $"zone:{zoneId}";
        await Groups.RemoveFromGroupAsync(connectionId, groupName);

        if (notifyPeers)
        {
            await Clients.Group(groupName).SendAsync("PlayerLeft", new
            {
                CharacterId = characterId,
                CharacterName = characterName,
                ZoneId = zoneId,
            });
        }

        _logger.LogInformation("Character {Name} left zone {ZoneId}", characterName, zoneId);
    }

    // ── Utility ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the server's current UTC timestamp in Unix milliseconds.
    /// Used by the client to measure round-trip latency (ping).
    /// </summary>
    public Task<long> Ping() =>
        Task.FromResult(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    // ── Chat ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Refuses the caller's chat send when the account is inside an active mute, and tells the caller why.
    /// </summary>
    /// <remarks>
    /// This is the one mute gate behind every direct sender — zone, party, global, whisper and the
    /// slash-command entry point — so a channel cannot be added without it by accident. It runs after the
    /// caller's character/zone prerequisites and before routing, party or target lookup, so a muted account
    /// never reaches a recipient. Only the caller is told; nothing is broadcast and no other player learns
    /// that the sender is muted.
    /// </remarks>
    /// <returns><see langword="true"/> when the caller is muted and the send must stop.</returns>
    private async Task<bool> RefuseIfMutedAsync()
    {
        // The persisted account mute is the authority: a permanent mute has no expiry, and a temporary one
        // stops blocking as soon as its UTC expiry passes.
        var account = await _userManager.FindByIdAsync(GetAccountId().ToString());
        if (account is null || !account.IsMuted ||
            (account.MutedUntil is not null && account.MutedUntil <= DateTimeOffset.UtcNow))
            return false;

        var until = account.MutedUntil.HasValue ? $" until {account.MutedUntil:u}" : string.Empty;
        await Clients.Caller.SendAsync("SystemMessage",
            $"You are muted{until}. Reason: {account.MuteReason ?? "No reason given."}");
        return true;
    }

    /// <summary>
    /// Broadcasts a chat message to all players currently in the caller's zone.
    /// </summary>
    /// <param name="request">The message payload.</param>
    public async Task SendZoneMessage(SendZoneChatMessageHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId) || !TryGetCharacterName(out var characterName))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before SendZoneMessage");
            return;
        }

        if (await RefuseIfMutedAsync())
            return;

        if (string.IsNullOrWhiteSpace(request.Message))
            return;

        var dto = new ChatMessageHubDto(
            CharacterId: characterId,
            Channel: "Zone",
            Sender: characterName,
            Message: request.Message.Trim(),
            Timestamp: DateTimeOffset.UtcNow);

        if (TryGetCurrentZoneGroup(out var zoneGroup))
            await Clients.Group(zoneGroup).SendAsync("ReceiveChatMessage", dto);
        else
            await Clients.Caller.SendAsync("ReceiveChatMessage", dto);
    }

    /// <summary>
    /// Sends a chat message to the caller's party and nobody else. A character with no party is told so, rather
    /// than having the message disappear into a group that does not exist.
    /// </summary>
    /// <param name="request">The message payload.</param>
    public async Task SendPartyMessage(SendZoneChatMessageHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId) || !TryGetCharacterName(out var characterName))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before SendPartyMessage");
            return;
        }

        if (await RefuseIfMutedAsync())
            return;

        if (string.IsNullOrWhiteSpace(request.Message))
            return;

        // The party's id is the only thing needed here; GetParty already owns that read (and purges dead invites).
        var result = await _mediator.Send(new GetPartyHubQuery(characterId));
        if (!result.Success || result.Party is null)
        {
            await Clients.Caller.SendAsync("Error", "You are not in a party.");
            return;
        }

        var dto = new ChatMessageHubDto(
            CharacterId: characterId,
            Channel: "Party",
            Sender: characterName,
            Message: request.Message.Trim(),
            Timestamp: DateTimeOffset.UtcNow);

        await Clients.Group(PartyGroup(result.Party.PartyId)).SendAsync("ReceiveChatMessage", dto);
    }

    /// <summary>
    /// Broadcasts a chat message to all connected players across all zones.
    /// </summary>
    /// <param name="request">The message payload.</param>
    public async Task SendGlobalMessage(SendGlobalChatMessageHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId) || !TryGetCharacterName(out var characterName))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before SendGlobalMessage");
            return;
        }

        // Mute check — blocked callers cannot broadcast globally.
        if (await RefuseIfMutedAsync())
            return;

        if (string.IsNullOrWhiteSpace(request.Message))
            return;

        var dto = new ChatMessageHubDto(
            CharacterId: characterId,
            Channel: "Global",
            Sender: characterName,
            Message: request.Message.Trim(),
            Timestamp: DateTimeOffset.UtcNow);

        await Clients.All.SendAsync("ReceiveChatMessage", dto);
    }

    /// <summary>
    /// Sends a private whisper message from the caller to a specific online character.
    /// Delivers the message to the target and echoes it back to the sender.
    /// </summary>
    /// <param name="request">Target character name and message text.</param>
    public async Task SendWhisper(SendWhisperHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId) || !TryGetCharacterName(out var senderName))
        {
            await Clients.Caller.SendAsync("Error", "SelectCharacter must be called before SendWhisper");
            return;
        }

        // Mute check — blocked callers cannot send whispers.
        if (await RefuseIfMutedAsync())
            return;

        if (string.IsNullOrWhiteSpace(request.Message) || string.IsNullOrWhiteSpace(request.TargetCharacterName))
            return;

        var targetSession = await _playerSessionRepo.GetByCharacterNameAsync(request.TargetCharacterName);
        if (targetSession is null)
        {
            await Clients.Caller.SendAsync("Error", $"Player '{request.TargetCharacterName}' is not online.");
            return;
        }

        var dto = new ChatMessageHubDto(
            CharacterId: characterId,
            Channel: "Whisper",
            Sender: senderName,
            Message: request.Message.Trim(),
            Timestamp: DateTimeOffset.UtcNow);

        await Clients.Client(targetSession.ConnectionId).SendAsync("ReceiveChatMessage", dto);

        // Echo to sender so they see their own whisper in the chat log
        var echoDto = dto with { CharacterId = Guid.Empty, Sender = $"To {request.TargetCharacterName}" };
        await Clients.Caller.SendAsync("ReceiveChatMessage", echoDto);
    }

    /// <summary>
    /// The selected character's difficulty mode, defaulting to <c>normal</c> the way the scope name does when the
    /// caller never recorded one.
    /// </summary>
    /// <returns>The difficulty mode the character's shared scope is composed from.</returns>
    private string CurrentDifficultyMode() =>
        Context.Items.TryGetValue("DifficultyMode", out var stored)
        && stored is string mode
        && !string.IsNullOrWhiteSpace(mode)
            ? mode
            : "normal";

    /// <summary>
    /// Reads the sessions standing beside the caller in their own scope of <paramref name="zoneId"/>: the run's
    /// members while the caller is inside an instance run, otherwise the zone's shared occupants on the caller's
    /// side of the difficulty split.
    /// </summary>
    /// <remarks>
    /// This is the one read behind every roster the hub shows a connection — the snapshot <see cref="EnterZone"/>
    /// sends on arrival, the one <see cref="SyncArrivedZoneAsync"/> sends after a walk, and <c>/who</c>. The zone's
    /// whole population (<see cref="IPlayerSessionRepository.GetByZoneIdAsync"/>) is what the public zone counts
    /// publish, and naming it to a character advertises reach they do not have: a party inside an instance run and
    /// a character in the other wilderness difficulty shard are both in SignalR groups this connection can neither
    /// see nor chat with. The pair that selects the shared scope is the pair that composed the group the connection
    /// joined, so the roster always names the players actually in the caller's room.
    /// </remarks>
    /// <param name="zoneId">Zone the caller stands in.</param>
    /// <param name="zoneType">
    /// Type of that zone, or <see langword="null"/> when the catalog does not know it. A zone without a declared
    /// type declares no difficulty split either, so its shared scope is read whole and only the run dimension
    /// narrows the list.
    /// </param>
    /// <returns>The sessions in the caller's own scope.</returns>
    private async Task<List<PlayerSession>> ReadOwnScopeAsync(string zoneId, ZoneType? zoneType) =>
        await ReadOwnScopeAsync(zoneId, () => Task.FromResult(zoneType));

    /// <summary>
    /// Reads the sessions standing beside the caller in their own scope of <paramref name="zoneId"/>, resolving the
    /// zone type only when the shared scope is read.
    /// </summary>
    /// <remarks>
    /// The run dimension alone selects a run's roster, so a caller that has to fetch the zone type from the catalog
    /// passes it as a resolver rather than pay for a read the answer cannot use.
    /// </remarks>
    /// <param name="zoneId">Zone the caller stands in.</param>
    /// <param name="resolveZoneType">Resolves the zone's type, or <see langword="null"/> when the catalog has no row.</param>
    /// <returns>The sessions in the caller's own scope.</returns>
    private async Task<List<PlayerSession>> ReadOwnScopeAsync(string zoneId, Func<Task<ZoneType?>> resolveZoneType)
    {
        var instanceId = Context.Items.TryGetValue("CurrentZoneInstanceId", out var instance) && instance is Guid run
            ? run
            : (Guid?)null;

        if (instanceId is { } currentRun)
            return await _playerSessionRepo.GetByZoneInstanceAsync(currentRun);

        var zoneType = await resolveZoneType();

        return await _playerSessionRepo.GetOnSharedZoneAsync(
            zoneId,
            ZoneGroupName.SharedScopeDifficulty(zoneType, CurrentDifficultyMode()));
    }

    private bool TryGetCurrentZoneGroup([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? groupName)
    {
        if (Context.Items.TryGetValue("CurrentZoneGroupName", out var val) && val is string s)
        {
            groupName = s;
            return true;
        }
        groupName = null;
        return false;
    }

    /// <summary>
    /// Clears the character's run when it cannot take them — purged, emptied, or no longer theirs — so a resurrection
    /// lands in the shared zone instead of a group nothing else will ever join.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Waking out of a gone run is a scope change inside one zone — the same event as walking out of it — so it owes
    /// the same two things <see cref="ApplyArrivalGroupAsync"/> and <see cref="SyncArrivedZoneAsync"/> give a walk:
    /// the <c>PlayerLeft</c>/<c>PlayerEntered</c> pair, and a <c>ZoneEntered</c> snapshot. The client rewrites its
    /// occupant list only from a snapshot, so without one it kept the run's roster: players it can no longer see,
    /// chat with or fight beside.
    /// </para>
    /// <para>
    /// The group joined is the character's own shard, not the bare zone. In a wilderness zone the shared scope is
    /// <c>zone:{zoneId}_{difficulty}</c>, so composing it without the difficulty puts the character in a group nobody
    /// else is in — their <c>PlayerEntered</c> never reaches their shard, and the shard's chat and roster never reach
    /// them. The pair used here is the pair <see cref="ZoneGroupName.ForSharedZone"/> composes names from and
    /// <see cref="ReadOwnScopeAsync(string, ZoneType?)"/> reads rosters with, so the group and the snapshot agree.
    /// </para>
    /// <para>
    /// Whether the run can take the character was already decided: the respawn command read that one row and reported
    /// whether it retained it, so this method does not ask again. A second read here could only disagree with the read
    /// the heal was based on.
    /// </para>
    /// </remarks>
    /// <param name="characterId">Character whose scope is being moved.</param>
    private async Task LeaveRunScopeAsync(Guid characterId)
    {
        var zoneId = Context.Items.TryGetValue("CurrentZoneId", out var zone)
                     && zone is string id
                     && !string.IsNullOrWhiteSpace(id)
            ? id
            : null;
        var zoneEntity = zoneId is null ? null : await _zoneRepo.GetByIdAsync(zoneId);

        await ApplyArrivalGroupAsync(
            zoneId is null
                ? null
                : ZoneGroupName.ForSharedZone(zoneEntity?.Type, zoneId, CurrentDifficultyMode()).Value,
            null,
            zoneId);

        // The run being left is the one the connection is pointing at, so the wake always changes the scope, and the
        // snapshot is owed whenever there is a zone to describe. The character row is where the respawn handler
        // recorded the node they woke on, so the snapshot describes where they now stand.
        if (zoneEntity is not null)
        {
            var character = await _characterRepo.GetByIdAsync(characterId);
            await SendZoneSnapshotAsync(zoneEntity, character?.CurrentMapId, character?.CurrentNodeId);
        }

        await Clients.Caller.SendAsync(
            "SystemMessage",
            ExpiredInstanceMessage);
    }

    /// <summary>
    /// Brings the caller's zone state in line with an arrival that crossed a zone boundary, or walked out
    /// onto the region map, or changed scope inside the zone it was already standing in. The name, the inn
    /// and merchant flags and the occupant list all belong to the zone; a walk is as much an arrival as
    /// <see cref="EnterZone"/>, so it sends the same snapshot.
    /// </summary>
    /// <remarks>
    /// A scope change inside one zone is invisible to the zone id and visible only in the roster: a room of
    /// the shared zone and a room of an instance run are two different SignalR groups holding two different
    /// sets of players. The client rewrites its occupant list only from a zone snapshot, so staying silent
    /// there left both sides holding characters they can no longer reach. <see cref="ApplyArrivalGroupAsync"/>
    /// has already moved the group and recorded the run by the time this runs, so the read below describes the
    /// scope the character now stands in.
    /// </remarks>
    /// <param name="result">Successful arrival, whose zone is authoritative after the move.</param>
    /// <param name="scopeChanged">
    /// Whether the arrival changed the group or run the connection is reachable in, which is the one kind of
    /// arrival inside a zone that still changes what the snapshot describes.
    /// </param>
    private async Task SyncArrivedZoneAsync(TravelToNodeHubResult result, bool scopeChanged)
    {
        var currentZoneId = Context.Items.TryGetValue("CurrentZoneId", out var current) && current is string id
            ? id
            : null;

        var crossedZone = !string.Equals(currentZoneId, result.ZoneId, StringComparison.OrdinalIgnoreCase);

        if (!crossedZone && !scopeChanged)
            return;

        if (crossedZone)
        {
            Context.Items["CurrentZoneId"] = result.ZoneId;
            Context.Items["CurrentMapId"] = result.MapId;
            Context.Items["CurrentNodeId"] = result.NodeId;
        }

        // Stepping onto the region map leaves every zone behind; the client clears its banner from the
        // arrival instead, because a zone snapshot would have nothing to say.
        if (string.IsNullOrWhiteSpace(result.ZoneId))
            return;

        var zone = await _zoneRepo.GetByIdAsync(result.ZoneId!);
        if (zone is null)
            return;

        await SendZoneSnapshotAsync(zone, result.MapId, result.NodeId);
    }

    /// <summary>
    /// Sends the caller the snapshot of the zone they now stand in: the zone's identity and flags, the map node they
    /// occupy, and the occupants of their own scope.
    /// </summary>
    /// <remarks>
    /// This is the one <c>ZoneEntered</c> payload, so every path that moves a connection — the <see cref="EnterZone"/>
    /// arrival, a walk that crossed a border or changed scope (<see cref="SyncArrivedZoneAsync"/>), and the respawn
    /// that woke out of a run which no longer exists (<see cref="LeaveRunScopeAsync"/>) — describes the zone
    /// the same way. The occupant list is <see cref="ReadOwnScopeAsync(string, ZoneType?)"/>, which names the players
    /// in the scope the connection actually joined: the run's members inside a run, and the caller's own difficulty
    /// shard otherwise. The zone's whole population would name a party mid-delve and the characters in the other
    /// wilderness shard, whom the connection can neither see nor chat with.
    /// </remarks>
    /// <param name="zone">Zone the caller stands in.</param>
    /// <param name="mapId">Map the caller stands on, or <see langword="null"/> when nothing records which.</param>
    /// <param name="nodeId">Node the caller occupies, or <see langword="null"/> when nothing records which.</param>
    private async Task SendZoneSnapshotAsync(Zone zone, string? mapId, string? nodeId)
    {
        var occupants = (await ReadOwnScopeAsync(zone.Id, zone.Type))
            .Select(s => new { s.CharacterId, s.CharacterName, s.EnteredAt });

        await Clients.Caller.SendAsync("ZoneEntered", new
        {
            zone.Id,
            zone.Name,
            zone.Description,
            ZoneType = zone.Type.ToString(),
            CurrentMapId = mapId,
            CurrentNodeId = nodeId,
            Occupants = occupants,
            HasInn = zone.HasInn,
            HasMerchant = zone.HasMerchant,
        });
    }

    /// <summary>
    /// Moves the connection into the group the arrival belongs to when that differs from where it was,
    /// announces the move to both the audience being left and the one being joined, and records the run on the
    /// session so the run-scoped reads — chests, floor loot, participation — follow the character. A public
    /// arrival keeps the shared zone scope and simply clears any run pointer. The pointer is re-established on a
    /// reconnect the same way an arrival establishes it: by looking up the character's still-open run, because
    /// the session row it is written to does not survive the disconnect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Walking from the shared zone into an instanced room of the same zone — or back out of it — changes the
    /// SignalR group without changing the zone, so nothing else in the arrival path notices it. The group is the
    /// audience, which is why the move speaks: without <c>PlayerLeft</c> the members it leaves behind keep the
    /// character in their roster until their own next arrival, and without <c>PlayerEntered</c> the members it
    /// joins never learn about them at all.
    /// </para>
    /// <para>
    /// Walking out of a run is a departure like the disconnect's, so it goes through the same
    /// <see cref="IZoneInstanceService.LeaveAsync"/>: participation closes and the run's emptiness grace starts
    /// at the walk-out. Without that, a run held for longer than the grace was swept on the first tick after the
    /// last member walked into the zone's shared rooms, and the walk back opened a fresh attempt instead of
    /// resuming this one.
    /// </para>
    /// </remarks>
    /// <param name="zoneGroup">Scope the arrival belongs to, or <see langword="null"/> when unchanged.</param>
    /// <param name="instanceId">Run the character is now inside, or <see langword="null"/> for the shared zone.</param>
    /// <param name="zoneId">
    /// Zone the arrival is in, or <see langword="null"/> to keep the zone already recorded. Only the departure and
    /// entry announcements carry it, so a walk that crosses a border names the zone it left to the old group and
    /// the zone it joined to the new one.
    /// </param>
    /// <returns>
    /// Whether the arrival changed the scope the connection is reachable in — a different group, or a different
    /// run. The caller uses it to decide whether an arrival that stayed inside one zone still owes a snapshot.
    /// </returns>
    private async Task<bool> ApplyArrivalGroupAsync(string? zoneGroup, Guid? instanceId, string? zoneId = null)
    {
        // Read before the overwrite below: the run being left is the only record of which departure this is.
        var previousInstanceId =
            Context.Items.TryGetValue("CurrentZoneInstanceId", out var previous) && previous is Guid left
                ? left
                : (Guid?)null;

        // The zone the connection stands in before this arrival moves it, which is the one the group it is
        // leaving belongs to. Recorded here because SyncArrivedZoneAsync overwrites it after the move.
        var departedZoneId = Context.Items.TryGetValue("CurrentZoneId", out var standing) && standing is string standingZone
            ? standingZone
            : null;

        var scopeChanged = previousInstanceId != instanceId;

        if (!string.IsNullOrWhiteSpace(zoneGroup))
        {
            var current = Context.Items.TryGetValue("CurrentZoneGroupName", out var value) && value is string existing
                ? existing
                : null;

            if (!string.Equals(current, zoneGroup, StringComparison.Ordinal))
            {
                scopeChanged = true;

                if (!string.IsNullOrWhiteSpace(current))
                    await Groups.RemoveFromGroupAsync(Context.ConnectionId, current!);

                await Groups.AddToGroupAsync(Context.ConnectionId, zoneGroup!);
                Context.Items["CurrentZoneGroupName"] = zoneGroup;

                // The move is only visible to the two audiences if it speaks: the members left behind keep a
                // roster they can no longer reach, and the members joined never learn the character is here.
                await AnnounceScopeMoveAsync(current, zoneGroup!, departedZoneId, zoneId ?? departedZoneId);
            }
        }

        Context.Items["CurrentZoneInstanceId"] = instanceId;

        if (TryGetCharacterId(out var characterId))
        {
            // A different run, or no run at all, means this arrival left the previous one. `LeaveAsync` refreshes
            // the grace only for a run that is still Open, so the path that clears an already-closed run — the
            // respawn onto the shared zone — stays a no-op, and walking between two rooms of the same run never
            // reports a departure.
            if (previousInstanceId is not null && previousInstanceId != instanceId && _zoneInstances is not null)
                await _zoneInstances.LeaveAsync(previousInstanceId.Value, characterId);

            await _playerSessionRepo.SetZoneInstanceAsync(characterId, instanceId);
        }

        return scopeChanged;
    }

    /// <summary>
    /// Tells the group the caller left and the group the caller joined that the character moved between them.
    /// A scope change inside one zone is otherwise completely silent — the zone is unchanged, so nothing in
    /// the arrival path speaks — and both sides keep a roster they can no longer reach.
    /// </summary>
    /// <param name="departedGroup">Group the connection was reachable in, or <see langword="null"/> if it had none.</param>
    /// <param name="joinedGroup">Group the connection is reachable in now.</param>
    /// <param name="departedZoneId">Zone the departed group belongs to.</param>
    /// <param name="joinedZoneId">Zone the joined group belongs to.</param>
    private async Task AnnounceScopeMoveAsync(
        string? departedGroup,
        string joinedGroup,
        string? departedZoneId,
        string? joinedZoneId)
    {
        if (!TryGetCharacterId(out var characterId) || !TryGetCharacterName(out var characterName))
            return;

        if (!string.IsNullOrWhiteSpace(departedGroup))
            await Clients.Group(departedGroup!).SendAsync("PlayerLeft", new
            {
                CharacterId = characterId,
                CharacterName = characterName,
                ZoneId = departedZoneId,
            });

        // OthersInGroup, not Group: the caller is already a member and does not need to be told about itself.
        await Clients.OthersInGroup(joinedGroup).SendAsync("PlayerEntered", new
        {
            CharacterId = characterId,
            CharacterName = characterName,
            ZoneId = joinedZoneId,
        });
    }

    private static string AccountGroup(Guid accountId) => $"account:{accountId}";

    private static string RegionGroup(string regionId) => $"region:{regionId}";

    // ── Chat + Commands ───────────────────────────────────────────────────────

    /// <summary>
    /// Sends a chat message to all players in the caller's current zone, or processes a
    /// slash-command if the message begins with <c>/</c>.
    /// The caller must have an active character selected and be inside a zone.
    /// Muted players are silently rejected. AFK status is cleared on normal chat.
    /// </summary>
    /// <param name="request">The chat message or slash-command.</param>
    public async Task SendChatMessage(ChatMessageHubRequest request)
    {
        if (!TryGetCharacterId(out var characterId))
        {
            await Clients.Caller.SendAsync("Error", "Select a character before chatting.");
            return;
        }
        if (!TryGetCurrentZoneGroup(out var zoneGroup))
        {
            await Clients.Caller.SendAsync("Error", "Enter a zone before chatting.");
            return;
        }

        // Mute check — reject silently if still within the mute window.
        if (await RefuseIfMutedAsync())
            return;

        var maxLen = _modOptions.Value.MaxChatMessageLength;
        var text = request.Message?.Trim() ?? string.Empty;
        if (text.Length == 0) return;
        if (text.Length > maxLen) text = text[..maxLen];

        if (text.StartsWith('/'))
        {
            await HandleChatCommandAsync(text, characterId, zoneGroup);
            return;
        }

        // Clear AFK status when sending a normal chat message.
        if (_afk.TryClear(characterId, out _))
        {
            TryGetCharacterName(out var selfName);
            await Clients.Group(zoneGroup).SendAsync("ReceiveChatMessage",
                new ChatMessageHubDto(characterId, "Zone", selfName, "* is no longer AFK *", DateTimeOffset.UtcNow));
        }

        TryGetCharacterName(out var senderName);

        await Clients.Group(zoneGroup).SendAsync("ReceiveChatMessage",
            new ChatMessageHubDto(characterId, "Zone", senderName, text, DateTimeOffset.UtcNow));
    }

    private async Task HandleChatCommandAsync(string raw, Guid characterId, string zoneGroup)
    {
        var parts = raw[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;

        var cmd = parts[0].ToLowerInvariant();

        switch (cmd)
        {
            // ── Universal ──────────────────────────────────────────────────
            case "help":
                {
                    var callerPermissions = Context.User?.Claims
                        .Where(c => c.Type == "permission")
                        .Select(c => c.Value)
                        ?? [];
                    await Clients.Caller.SendAsync("SystemMessage", BuildHelpText(callerPermissions));
                    return;
                }

            // ── Player utilities ───────────────────────────────────────────
            case "who":
                {
                    var zoneIdForWho = Context.Items.TryGetValue("CurrentZoneId", out var zObj) && zObj is string z ? z : null;
                    if (zoneIdForWho is null) { await Clients.Caller.SendAsync("SystemMessage", "You are not in a zone."); return; }

                    // The list names the players standing beside the caller, not the zone's population, so it comes
                    // from the same scope read the arrival snapshots use: the run's members inside a run, otherwise
                    // the shared occupants on the caller's side of the difficulty split. The zone type is what
                    // declares that split; a zone the catalog does not know has none. Inside a run the type is not
                    // consulted at all, so it is resolved lazily rather than fetched on every invocation.
                    var sessions = await ReadOwnScopeAsync(
                        zoneIdForWho,
                        async () => (await _zoneRepo.GetByIdAsync(zoneIdForWho))?.Type);
                    var names = sessions.Count == 0
                        ? "No players in this zone."
                        : string.Join(", ", sessions.Select(s => s.CharacterName));
                    await Clients.Caller.SendAsync("SystemMessage", $"Players here: {names}");
                    return;
                }

            case "w":
            case "whisper":
                {
                    if (parts.Length < 3)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /whisper <characterName> <message>");
                        return;
                    }
                    var targetName = parts[1];
                    var whisperText = string.Join(' ', parts[2..]);
                    var targetSession = await _playerSessionRepo.GetByCharacterNameAsync(targetName);
                    if (targetSession is null)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", $"'{targetName}' is not online.");
                        return;
                    }
                    TryGetCharacterName(out var whisperSenderName);
                    var whisperPayload = new WhisperPayload(characterId, whisperSenderName, whisperText);
                    await Clients.Client(targetSession.ConnectionId).SendAsync("OnWhisper", whisperPayload);
                    await Clients.Caller.SendAsync("OnWhisper",
                        new WhisperPayload(characterId, $"[To {targetName}]", whisperText));
                    // Auto-reply if target is AFK.
                    if (_afk.TryGet(targetSession.CharacterId, out var afkMsg))
                    {
                        await Clients.Caller.SendAsync("OnWhisper",
                            new WhisperPayload(targetSession.CharacterId, targetName,
                                $"[AFK] {afkMsg ?? "I am AFK."}"));
                    }
                    return;
                }

            case "emote":
                {
                    if (parts.Length < 2)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /emote <action>");
                        return;
                    }
                    TryGetCharacterName(out var emoteName);
                    var action = string.Join(' ', parts[1..]);
                    await Clients.Group(zoneGroup).SendAsync("OnEmote",
                        new EmotePayload(characterId, emoteName, action));
                    return;
                }

            case "roll":
                {
                    var max = 100;
                    if (parts.Length >= 2 && int.TryParse(parts[1], out var parsed) && parsed > 1)
                        max = parsed;
                    TryGetCharacterName(out var rollerName);
                    var result = _random.Next(1, max + 1);
                    await Clients.Group(zoneGroup).SendAsync("ReceiveChatMessage",
                        new ChatMessageHubDto(characterId, "Zone", rollerName,
                            $"* rolled {result} (1-{max}) *", DateTimeOffset.UtcNow));
                    return;
                }

            case "afk":
                {
                    TryGetCharacterName(out var afkName);
                    // Toggle: calling /afk while already AFK clears the status.
                    if (_afk.TryClear(characterId, out _))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You are no longer AFK.");
                        await Clients.Group(zoneGroup).SendAsync("ReceiveChatMessage",
                            new ChatMessageHubDto(characterId, "Zone", afkName, "* is no longer AFK *", DateTimeOffset.UtcNow));
                        return;
                    }
                    var reason = parts.Length >= 2 ? string.Join(' ', parts[1..]) : null;
                    _afk.Set(characterId, reason);
                    var display = reason is not null ? $"AFK: {reason}" : "AFK";
                    await Clients.Caller.SendAsync("SystemMessage", $"You are now {display}.");
                    await Clients.Group(zoneGroup).SendAsync("ReceiveChatMessage",
                        new ChatMessageHubDto(characterId, "Zone", afkName,
                            $"* is now {display} *", DateTimeOffset.UtcNow));
                    return;
                }

            case "ignore":
                {
                    if (parts.Length < 2)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /ignore <characterName>");
                        return;
                    }
                    // Look up by online session first, then fall back to DB for offline characters.
                    var ignoreSession = await _playerSessionRepo.GetByCharacterNameAsync(parts[1]);
                    Guid ignoreCharId;
                    string ignoreCharName;
                    if (ignoreSession is not null)
                    {
                        ignoreCharId = ignoreSession.CharacterId;
                        ignoreCharName = ignoreSession.CharacterName;
                    }
                    else
                    {
                        var ignoreChar = await _characterRepo.GetByNameAsync(parts[1]);
                        if (ignoreChar is null)
                        {
                            await Clients.Caller.SendAsync("SystemMessage", $"Character '{parts[1]}' not found.");
                            return;
                        }
                        ignoreCharId = ignoreChar.Id;
                        ignoreCharName = ignoreChar.Name;
                    }
                    // Send the payload so the client can toggle ignore locally.
                    await Clients.Caller.SendAsync("CharacterIgnored",
                        new CharacterIgnoredPayload(ignoreCharId, ignoreCharName));
                    return;
                }

            case "report":
                {
                    if (parts.Length < 3)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /report <characterName> <reason>");
                        return;
                    }
                    var reportTargetName = parts[1];
                    var reportReason = string.Join(' ', parts[2..]);
                    var reportTargetSession = await _playerSessionRepo.GetByCharacterNameAsync(reportTargetName);
                    if (reportTargetSession is null)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", $"'{reportTargetName}' is not online.");
                        return;
                    }
                    TryGetCharacterName(out var reporterName);
                    _db.PlayerReports.Add(new PlayerReport
                    {
                        ReporterCharacterId = characterId,
                        ReporterName = reporterName,
                        TargetCharacterId = reportTargetSession.CharacterId,
                        TargetName = reportTargetName,
                        Reason = reportReason,
                        SubmittedAt = DateTimeOffset.UtcNow,
                    });
                    await _db.SaveChangesAsync();
                    await Clients.Caller.SendAsync("SystemMessage",
                        $"Report submitted against '{reportTargetName}'. Thank you.");
                    return;
                }

            // ── Admin commands ─────────────────────────────────────────────
            case "announce":
                {
                    if (!CallerHasPermission(Permissions.SendAnnouncements))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to send announcements.");
                        return;
                    }
                    var announcement = string.Join(' ', parts[1..]);
                    if (string.IsNullOrWhiteSpace(announcement))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /announce <message>");
                        return;
                    }
                    await Clients.All.SendAsync("OnAnnouncement", new AnnouncementPayload(announcement, "info"));
                    return;
                }

            case "kick":
                {
                    if (!CallerHasPermission(Permissions.KickPlayers))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to kick players.");
                        return;
                    }
                    if (parts.Length < 2 || !Guid.TryParse(parts[1], out var kickCharId))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /kick <characterId>");
                        return;
                    }
                    var kickSession = await _playerSessionRepo.GetByCharacterIdAsync(kickCharId);
                    if (kickSession is null)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Character not found or not online.");
                        return;
                    }
                    await Clients.Client(kickSession.ConnectionId).SendAsync("OnKicked",
                        new KickedPayload("You have been kicked by a moderator."));
                    await Clients.Caller.SendAsync("SystemMessage", $"Kick sent to character {kickCharId}.");
                    return;
                }

            case "warn":
                {
                    if (!CallerHasPermission(Permissions.WarnPlayers))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to warn players.");
                        return;
                    }
                    if (parts.Length < 2 || !Guid.TryParse(parts[1], out var warnCharId))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /warn <characterId> [reason]");
                        return;
                    }
                    var warnSession = await _playerSessionRepo.GetByCharacterIdAsync(warnCharId);
                    if (warnSession is null)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Character not found or not online.");
                        return;
                    }
                    var warnReason = parts.Length >= 3 ? string.Join(' ', parts[2..]) : "Warned by moderator.";
                    var warnChar = await _characterRepo.GetByIdAsync(warnCharId);
                    if (warnChar is null)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Character not found.");
                        return;
                    }
                    var warnAccount = await _userManager.FindByIdAsync(warnChar.AccountId.ToString());
                    if (warnAccount is null)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Account not found.");
                        return;
                    }
                    warnAccount.WarnCount++;
                    var threshold = _modOptions.Value.AutoBanWarnThreshold;
                    var autoBanned = false;
                    if (warnAccount.WarnCount >= threshold)
                    {
                        warnAccount.IsBanned = true;
                        warnAccount.BannedUntil = null;
                        warnAccount.BanReason = $"Auto-banned after {warnAccount.WarnCount} warnings.";
                        autoBanned = true;
                    }
                    var warnUpdate = await _userManager.UpdateAsync(warnAccount);
                    if (!warnUpdate.Succeeded)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "The warning could not be recorded.");
                        return;
                    }
                    // A ban written here has to stop the next hub call in this process, so the cached account
                    // snapshot is dropped only after Identity reports the update succeeded.
                    if (autoBanned && _accounts is not null)
                        await _accounts.EvictAsync(warnAccount.Id, Context.ConnectionAborted);
                    await Clients.Client(warnSession.ConnectionId).SendAsync("OnWarned",
                        new WarnedPayload(warnReason, warnAccount.WarnCount));
                    if (warnAccount.IsBanned)
                    {
                        await Clients.Client(warnSession.ConnectionId).SendAsync("OnKicked",
                            new KickedPayload(warnAccount.BanReason!));
                    }
                    await Clients.Caller.SendAsync("SystemMessage",
                        $"Warning {warnAccount.WarnCount}/{threshold} issued to {warnSession.CharacterName}." +
                        (warnAccount.IsBanned ? " Player auto-banned." : string.Empty));
                    return;
                }

            case "mute":
                {
                    if (!CallerHasPermission(Permissions.MutePlayers))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to mute players.");
                        return;
                    }
                    if (parts.Length < 2 || !Guid.TryParse(parts[1], out var muteCharId))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /mute <characterId> [minutes] [reason]");
                        return;
                    }
                    var muteSession = await _playerSessionRepo.GetByCharacterIdAsync(muteCharId);
                    if (muteSession is null)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Character not found or not online.");
                        return;
                    }
                    int? muteDuration = null;
                    var muteReasonStart = 2;
                    if (parts.Length >= 3 && int.TryParse(parts[2], out var muteMinutes))
                    {
                        muteDuration = muteMinutes;
                        muteReasonStart = 3;
                    }
                    var muteReason = parts.Length > muteReasonStart
                        ? string.Join(' ', parts[muteReasonStart..])
                        : "Muted by moderator.";
                    var muteChar = await _characterRepo.GetByIdAsync(muteCharId);
                    if (muteChar is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found."); return; }
                    var muteAccount = await _userManager.FindByIdAsync(muteChar.AccountId.ToString());
                    if (muteAccount is null) { await Clients.Caller.SendAsync("SystemMessage", "Account not found."); return; }
                    muteAccount.IsMuted = true;
                    muteAccount.MuteReason = muteReason;
                    muteAccount.MutedUntil = muteDuration.HasValue
                        ? DateTimeOffset.UtcNow.AddMinutes(muteDuration.Value)
                        : null;
                    await _userManager.UpdateAsync(muteAccount);
                    await Clients.Client(muteSession.ConnectionId).SendAsync("OnMuted",
                        new MutedPayload(muteReason, muteAccount.MutedUntil));
                    await Clients.Caller.SendAsync("SystemMessage",
                        $"{muteSession.CharacterName} has been muted." +
                        (muteDuration.HasValue ? $" ({muteDuration}m)" : " (permanent)"));
                    return;
                }

            case "tp":
                {
                    if (!CallerHasPermission(Permissions.TeleportPlayers))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to teleport players.");
                        return;
                    }
                    if (parts.Length < 3 || !Guid.TryParse(parts[1], out var tpCharId))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /tp <characterId> <zoneId>");
                        return;
                    }
                    var tpZoneId = parts[2];
                    var tpSession = await _playerSessionRepo.GetByCharacterIdAsync(tpCharId);
                    if (tpSession is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found or not online."); return; }
                    var tpZone = await _zoneRepo.GetByIdAsync(tpZoneId);
                    if (tpZone is null) { await Clients.Caller.SendAsync("SystemMessage", $"Zone '{tpZoneId}' not found."); return; }
                    await Clients.Client(tpSession.ConnectionId).SendAsync("OnTeleported",
                        new TeleportedPayload(tpZoneId, tpZone.Name));
                    await Clients.Caller.SendAsync("SystemMessage",
                        $"Teleported {tpSession.CharacterName} to {tpZone.Name}.");
                    return;
                }

            case "summon":
                {
                    if (!CallerHasPermission(Permissions.TeleportPlayers))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to summon players.");
                        return;
                    }
                    if (parts.Length < 2 || !Guid.TryParse(parts[1], out var summonCharId))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /summon <characterId>");
                        return;
                    }
                    var summonSession = await _playerSessionRepo.GetByCharacterIdAsync(summonCharId);
                    if (summonSession is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found or not online."); return; }
                    TryGetCharacterName(out var summonerName);
                    if (!Context.Items.TryGetValue("CurrentZoneId", out var currentZoneObj) || currentZoneObj is not string currentZoneId)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You must be in a zone to summon.");
                        return;
                    }
                    await Clients.Client(summonSession.ConnectionId).SendAsync("OnSummoned",
                        new SummonedPayload(summonerName, currentZoneId));
                    await Clients.Caller.SendAsync("SystemMessage",
                        $"Summoned {summonSession.CharacterName} to your location.");
                    return;
                }

            case "give":
                {
                    if (!CallerHasPermission(Permissions.GiveItems))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to give items.");
                        return;
                    }
                    if (parts.Length < 3 || !Guid.TryParse(parts[1], out var giveCharId))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /give <characterId> <itemSlug> [quantity]");
                        return;
                    }
                    var giveSlug = parts[2];
                    var giveQty = parts.Length >= 4 && int.TryParse(parts[3], out var q) && q > 0 ? q : 1;
                    var giveSession = await _playerSessionRepo.GetByCharacterIdAsync(giveCharId);
                    if (giveSession is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found or not online."); return; }
                    var giveChar = await _characterRepo.GetByIdAsync(giveCharId);
                    if (giveChar is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found."); return; }

                    var inventory = ParseInventory(giveChar.InventoryBlob);
                    var existing = inventory.FirstOrDefault(i =>
                        string.Equals(i.ItemRef, giveSlug, StringComparison.OrdinalIgnoreCase) && i.Durability is null);
                    if (existing is not null)
                    {
                        var idx = inventory.IndexOf(existing);
                        inventory[idx] = existing with { Quantity = existing.Quantity + giveQty };
                    }
                    else
                    {
                        inventory.Add(new InventoryItemDto(giveSlug, giveQty, null));
                    }
                    giveChar.InventoryBlob = JsonSerializer.Serialize(inventory);
                    await _characterRepo.UpdateAsync(giveChar);

                    TryGetCharacterName(out var giverUsername);
                    await Clients.Client(giveSession.ConnectionId).SendAsync("OnItemReceived",
                        new ItemReceivedPayload(giveSlug, giveQty, giverUsername));
                    await Clients.Caller.SendAsync("SystemMessage",
                        $"Gave {giveQty}x '{giveSlug}' to {giveSession.CharacterName}.");
                    return;
                }

            case "setgold":
                {
                    if (!CallerHasPermission(Permissions.GiveItems))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to set gold.");
                        return;
                    }
                    if (parts.Length < 3 || !Guid.TryParse(parts[1], out var goldCharId) || !int.TryParse(parts[2], out var goldAmount) || goldAmount < 0)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /setgold <characterId> <amount>");
                        return;
                    }
                    var goldSession = await _playerSessionRepo.GetByCharacterIdAsync(goldCharId);
                    if (goldSession is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found or not online."); return; }
                    var goldChar = await _characterRepo.GetByIdAsync(goldCharId);
                    if (goldChar is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found."); return; }

                    var goldAttrs = ParseAttrs(goldChar.Attributes);
                    var previousGold = goldAttrs.TryGetValue("Gold", out var existingGold) ? existingGold : 0;
                    goldAttrs["Gold"] = goldAmount;
                    goldChar.Attributes = JsonSerializer.Serialize(goldAttrs);
                    await _characterRepo.UpdateAsync(goldChar);

                    // The client's GoldChanged handler reads goldAdded/newGoldTotal; a GM set is a diff rather
                    // than an award, but the payload has to match that contract or the target's stat goes undefined.
                    await Clients.Client(goldSession.ConnectionId).SendAsync("GoldChanged",
                        new
                        {
                            CharacterId = goldCharId,
                            GoldAdded = goldAmount - previousGold,
                            NewGoldTotal = goldAmount,
                            Source = "Admin",
                        });
                    await Clients.Caller.SendAsync("SystemMessage",
                        $"Set gold to {goldAmount} for {goldSession.CharacterName}.");
                    return;
                }

            case "sethealth":
                {
                    if (!CallerHasPermission(Permissions.GiveItems))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to set health.");
                        return;
                    }
                    if (parts.Length < 3 || !Guid.TryParse(parts[1], out var hpCharId) || !int.TryParse(parts[2], out var hpAmount) || hpAmount < 0)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /sethealth <characterId> <amount>");
                        return;
                    }
                    var hpSession = await _playerSessionRepo.GetByCharacterIdAsync(hpCharId);
                    if (hpSession is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found or not online."); return; }
                    var hpChar = await _characterRepo.GetByIdAsync(hpCharId);
                    if (hpChar is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found."); return; }

                    var hpAttrs = ParseAttrs(hpChar.Attributes);
                    var maxHealth = hpAttrs.GetValueOrDefault("MaxHealth", hpChar.Level * 10);
                    var clamped = Math.Clamp(hpAmount, 0, maxHealth);
                    hpAttrs["CurrentHealth"] = clamped;
                    hpChar.Attributes = JsonSerializer.Serialize(hpAttrs);
                    await _characterRepo.UpdateAsync(hpChar);

                    // The client's DamageTaken handler reads damage/currentHP/maxHP/isDead; this is the only
                    // remaining sender of the event, so its payload has to match that contract exactly. IsDead is
                    // what lets a GM heal clear the death banner instead of leaving it stuck until a reload.
                    await Clients.Client(hpSession.ConnectionId).SendAsync("DamageTaken",
                        new { CharacterId = hpCharId, damage = 0, currentHP = clamped, maxHP = maxHealth, isDead = clamped == 0, Source = "Admin" });
                    await Clients.Caller.SendAsync("SystemMessage",
                        $"Set health to {clamped}/{maxHealth} for {hpSession.CharacterName}.");
                    return;
                }

            case "ban":
                {
                    if (!CallerHasPermission(Permissions.BanPlayers))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to ban players.");
                        return;
                    }
                    if (parts.Length < 2 || !Guid.TryParse(parts[1], out var banCharId))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /ban <characterId> [reason]");
                        return;
                    }
                    var banReason = parts.Length >= 3 ? string.Join(' ', parts[2..]) : "Banned by an administrator.";
                    var banChar = await _characterRepo.GetByIdAsync(banCharId);
                    if (banChar is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found."); return; }
                    var banAccount = await _userManager.FindByIdAsync(banChar.AccountId.ToString());
                    if (banAccount is null) { await Clients.Caller.SendAsync("SystemMessage", "Account not found."); return; }
                    banAccount.IsBanned = true;
                    banAccount.BannedUntil = null;
                    banAccount.BanReason = banReason;
                    var banUpdate = await _userManager.UpdateAsync(banAccount);
                    if (!banUpdate.Succeeded)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "The ban could not be recorded.");
                        return;
                    }
                    // Evict only after the ban is persisted, so the next hub call reads it instead of the cached
                    // pre-ban snapshot. An in-flight read cannot reinsert the old state: eviction waits on the
                    // same per-account gate the fill holds.
                    if (_accounts is not null)
                        await _accounts.EvictAsync(banAccount.Id, Context.ConnectionAborted);
                    var banSession = await _playerSessionRepo.GetByCharacterIdAsync(banCharId);
                    if (banSession is not null)
                        await Clients.Client(banSession.ConnectionId).SendAsync("OnKicked", new KickedPayload(banReason));
                    await Clients.Caller.SendAsync("SystemMessage", $"{banChar.Name} has been permanently banned.");
                    return;
                }

            case "suspend":
                {
                    if (!CallerHasPermission(Permissions.SuspendPlayers))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to suspend players.");
                        return;
                    }
                    if (parts.Length < 3 || !Guid.TryParse(parts[1], out var suspCharId) || !int.TryParse(parts[2], out var suspHours) || suspHours < 1)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /suspend <characterId> <hours> [reason]");
                        return;
                    }
                    var suspReason = parts.Length >= 4 ? string.Join(' ', parts[3..]) : "Suspended by an administrator.";
                    var suspChar = await _characterRepo.GetByIdAsync(suspCharId);
                    if (suspChar is null) { await Clients.Caller.SendAsync("SystemMessage", "Character not found."); return; }
                    var suspAccount = await _userManager.FindByIdAsync(suspChar.AccountId.ToString());
                    if (suspAccount is null) { await Clients.Caller.SendAsync("SystemMessage", "Account not found."); return; }
                    suspAccount.IsBanned = true;
                    suspAccount.BannedUntil = DateTimeOffset.UtcNow.AddHours(suspHours);
                    suspAccount.BanReason = suspReason;
                    var suspUpdate = await _userManager.UpdateAsync(suspAccount);
                    if (!suspUpdate.Succeeded)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "The suspension could not be recorded.");
                        return;
                    }
                    // Same rule as /ban: the next hub call in this process must observe the suspension.
                    if (_accounts is not null)
                        await _accounts.EvictAsync(suspAccount.Id, Context.ConnectionAborted);
                    var suspSession = await _playerSessionRepo.GetByCharacterIdAsync(suspCharId);
                    if (suspSession is not null)
                        await Clients.Client(suspSession.ConnectionId).SendAsync("OnKicked", new KickedPayload(suspReason));
                    await Clients.Caller.SendAsync("SystemMessage",
                        $"{suspChar.Name} suspended for {suspHours}h. Expires: {suspAccount.BannedUntil:u}");
                    return;
                }

            case "lookup":
                {
                    if (!CallerHasPermission(Permissions.ViewPlayers))
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to look up players.");
                        return;
                    }
                    if (parts.Length < 2)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", "Usage: /lookup <characterName>");
                        return;
                    }
                    var lookupChar = await _characterRepo.GetByNameAsync(parts[1]);
                    if (lookupChar is null)
                    {
                        await Clients.Caller.SendAsync("SystemMessage", $"Character '{parts[1]}' not found.");
                        return;
                    }
                    var lookupAccount = await _userManager.FindByIdAsync(lookupChar.AccountId.ToString());
                    if (lookupAccount is null) { await Clients.Caller.SendAsync("SystemMessage", "Account not found."); return; }
                    var lookupSession = await _playerSessionRepo.GetByCharacterIdAsync(lookupChar.Id);
                    var onlineStatus = lookupSession is not null ? $"Online (zone: {lookupSession.ZoneId ?? "region map"})" : "Offline";
                    var banStatus = lookupAccount.IsBanned
                        ? (lookupAccount.BannedUntil.HasValue ? $"Suspended until {lookupAccount.BannedUntil:u}" : "Permanently banned")
                        : "Not banned";
                    var muteStatus = lookupAccount.IsMuted
                        ? (lookupAccount.MutedUntil.HasValue ? $"Muted until {lookupAccount.MutedUntil:u}" : "Permanently muted")
                        : "Not muted";
                    var info =
                        $"Character: {lookupChar.Name} (ID: {lookupChar.Id})\n" +
                        $"Account:   {lookupAccount.UserName} (ID: {lookupAccount.Id})\n" +
                        $"Status:    {onlineStatus}\n" +
                        $"Warnings:  {lookupAccount.WarnCount}\n" +
                        $"Ban:       {banStatus}\n" +
                        $"Mute:      {muteStatus}";
                    await Clients.Caller.SendAsync("SystemMessage", info);
                    return;
                }

            case "event":
                if (!CallerHasPermission(Permissions.RunEvents))
                {
                    await Clients.Caller.SendAsync("SystemMessage", "You do not have permission to run events.");
                    return;
                }
                await Clients.Caller.SendAsync("SystemMessage",
                    "Game events are not yet implemented. This command is a stub.");
                return;

            default:
                await Clients.Caller.SendAsync("SystemMessage", $"Unknown command '/{cmd}'. Type /help for a list of commands.");
                return;
        }
    }

    private bool CallerHasPermission(string permission)
        => Context.User?.HasClaim("permission", permission) == true;

    /// <summary>
    /// Returns the list of chat slash-commands available to the caller based on their current permissions.
    /// Does not require the caller to be in a zone.
    /// </summary>
    /// <returns>A filtered list of <see cref="ChatCommandInfoDto"/> the caller may execute.</returns>
    public Task<List<ChatCommandInfoDto>> GetChatCommands()
    {
        if (!TryGetCharacterId(out _))
            return Task.FromResult<List<ChatCommandInfoDto>>([]);

        var callerPermissions = Context.User?.Claims
            .Where(c => c.Type == "permission")
            .Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? [];

        return Task.FromResult(
            AllChatCommands
                .Where(cmd => cmd.RequiredPermission is null
                           || callerPermissions.Contains(cmd.RequiredPermission))
                .ToList());
    }

    /// <summary>Master list of every chat slash-command with its metadata. Used by <see cref="GetChatCommands"/> and <see cref="BuildHelpText"/>.</summary>
    private static readonly IReadOnlyList<ChatCommandInfoDto> AllChatCommands =
    [
        new("help",    "/help",                                    "Show available commands",                         null),
        new("who",     "/who",                                     "List players in your zone",                       null),
        new("w",       "/w <name> <message>",                      "Send a private whisper",                          null),
        new("whisper", "/whisper <name> <message>",                "Send a private whisper (long form)",              null),
        new("emote",   "/emote <action>",                          "Perform an emote visible to your zone",           null),
        new("roll",    "/roll [max]",                              "Roll a random number (default 1-100)",            null),
        new("afk",     "/afk [reason]",                           "Toggle AFK status (repeat to clear)",             null),
        new("ignore",  "/ignore <name>",                          "Toggle ignore for a player (client-side filter)", null),
        new("report",  "/report <name> <reason>",                 "Report a player to moderators",                   null),
        new("announce","/announce <message>",                     "Broadcast a server announcement",                 Permissions.SendAnnouncements),
        new("kick",    "/kick <characterId>",                     "Disconnect a player",                             Permissions.KickPlayers),
        new("warn",    "/warn <characterId> [reason]",            "Issue a warning to a player",                     Permissions.WarnPlayers),
        new("mute",    "/mute <characterId> [min] [reason]",      "Mute a player",                                   Permissions.MutePlayers),
        new("ban",     "/ban <characterId> [reason]",             "Permanently ban a player account",                Permissions.BanPlayers),
        new("suspend", "/suspend <characterId> <hours> [reason]", "Temporarily suspend a player account",            Permissions.SuspendPlayers),
        new("lookup",  "/lookup <characterName>",                 "Look up player account details",                  Permissions.ViewPlayers),
        new("tp",      "/tp <characterId> <zoneId>",             "Teleport a player to a zone",                     Permissions.TeleportPlayers),
        new("summon",  "/summon <characterId>",                   "Summon a player to your zone",                    Permissions.TeleportPlayers),
        new("give",    "/give <characterId> <slug> [qty]",       "Give an item to a player",                        Permissions.GiveItems),
        new("setgold", "/setgold <characterId> <amount>",        "Set a player's gold",                             Permissions.GiveItems),
        new("sethealth","/sethealth <characterId> <amount>",     "Set a player's health",                           Permissions.GiveItems),
        new("event",   "/event <name> [args]",                   "Trigger a game event (stub)",                     Permissions.RunEvents),
    ];

    private static string BuildHelpText(IEnumerable<string> effectivePermissions)
    {
        var perms = effectivePermissions as ISet<string>
            ?? effectivePermissions.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var lines = AllChatCommands
            .Where(cmd => cmd.RequiredPermission is null || perms.Contains(cmd.RequiredPermission))
            .Select(cmd =>
            {
                var suffix = cmd.RequiredPermission is not null ? $"  [{cmd.RequiredPermission}]" : string.Empty;
                return $"  {cmd.Usage,-38}{cmd.Description}{suffix}";
            });

        return "Available commands:\n" + string.Join('\n', lines);
    }

    /// <summary>
    /// Best-effort inventory/equipment refresh after a shop or drop transaction. A failed
    /// snapshot must not turn a successful transaction into an error.
    /// </summary>
    private async Task TrySendInventorySnapshotAsync(Guid characterId)
    {
        try
        {
            var snapshot = await _mediator.Send(new GetInventoryHubCommand(characterId));
            if (snapshot is { Success: true })
                await SendInventorySnapshotAsync(characterId, snapshot, openOverlay: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to build inventory snapshot after a transaction for character {CharacterId}",
                characterId);
        }
    }

    /// <summary>
    /// Chooses the node a character resumes at: their persisted node when it still exists on the graph
    /// being sent, otherwise the graph's entry node.
    /// </summary>
    /// <param name="nodeIds">Node ids of the graph being sent, or <see langword="null"/> when unavailable.</param>
    /// <param name="savedNodeId">The character's last known node.</param>
    /// <param name="fallbackNodeId">The graph's entry node.</param>
    /// <returns>The node the client should mark as current.</returns>
    private static string? ResolveResumeNodeId(
        IEnumerable<string>? nodeIds,
        string? savedNodeId,
        string? fallbackNodeId)
    {
        if (string.IsNullOrWhiteSpace(savedNodeId))
            return fallbackNodeId;

        // With no graph to validate against, trust the saved node — it is the character's real position.
        if (nodeIds is null)
            return savedNodeId;

        return nodeIds.Contains(savedNodeId, StringComparer.OrdinalIgnoreCase)
            ? savedNodeId
            : fallbackNodeId;
    }

    /// <summary>
    /// Where a character whose instanced run is gone wakes, and what to tell them. <see langword="null"/> means the
    /// room they stood on was never instanced, the zone has no lobby this character can use, or that lobby has no
    /// node on the zone's own map — all of which keep the saved position.
    /// </summary>
    /// <param name="NodeId">The lobby's node on the zone graph, or <see langword="null"/> to keep the saved node.</param>
    /// <param name="Slug">The lobby's location slug, written beside the node.</param>
    /// <param name="Message">The single sentence the player is told, or <see langword="null"/> for a silent stay.</param>
    private readonly record struct SweptRunWake(string? NodeId, string? Slug, string? Message);

    /// <summary>
    /// Resolves the zone's lobby — its safe-respawn location — as the place to wake a character whose instanced
    /// run is gone, or <see langword="null"/> when the room they stood on was never instanced, the zone has no
    /// safe location, or that location has no node on the zone's own map.
    /// </summary>
    /// <param name="zoneId">Zone the character is resuming into.</param>
    /// <param name="characterId">Character reconnecting, whose hidden-location unlocks decide the lobby.</param>
    /// <param name="locationSlug">Location the character stood on when their connection dropped.</param>
    /// <param name="zoneGraph">The zone's map graph, which owns the node the lobby stands on.</param>
    /// <returns>The lobby's node and slug, or <see langword="null"/> to keep the saved position.</returns>
    private async Task<SweptRunWake?> ResolveSweptInstanceLobbyAsync(
        string zoneId,
        Guid characterId,
        string? locationSlug,
        MapGraph? zoneGraph)
    {
        // Both halves are registered in the server's container; a hub built without them (some tests) has no
        // catalogue to ask, so it keeps the saved position rather than moving the character on a guess.
        if (_locations is null || _lobbies is null || zoneGraph is null || string.IsNullOrWhiteSpace(locationSlug))
            return null;

        // Only an instanced room has a run behind it. Everywhere else the shared scope is where the character
        // belongs anyway, so there is nothing to explain and nowhere of ours to move them.
        var stoodOn = await _locations.GetBySlugAsync(locationSlug);
        if (stoodOn is not { IsInstanced: true } ||
            !string.Equals(stoodOn.ZoneId, zoneId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // The lobby is the zone's safe location — the same rule the respawn uses, resolved the same way, so a hidden
        // lobby the character has unlocked is reachable instead of silently turning this wake into a no-op.
        var resolution = await _lobbies.ResolveAsync(zoneId, characterId);

        switch (resolution.Status)
        {
            case ZoneLobbyStatus.Resolved when resolution.Lobby is { } lobby:
                var node = zoneGraph.Nodes.FirstOrDefault(candidate =>
                    candidate.NodeType == MapNodeType.Location &&
                    string.Equals(candidate.RefId, lobby.Slug, StringComparison.OrdinalIgnoreCase));

                if (node is null)
                {
                    _logger.LogError(
                        "Zone {ZoneId} has no map node for its safe respawn location {LocationSlug}; character {CharacterIdPrefix} keeps the saved node after their run was swept",
                        zoneId, lobby.Slug, characterId.ToString()[..8]);
                    return null;
                }

                _logger.LogInformation(
                    "Character {CharacterIdPrefix} woke in {LocationSlug} of zone {ZoneId} after their instanced run was swept",
                    characterId.ToString()[..8], lobby.Slug, zoneId);
                return new SweptRunWake(node.Id, lobby.Slug, ExpiredInstanceMessage);

            case ZoneLobbyStatus.NotUnlocked when resolution.LockedLobby is { } locked:
                // The zone authored a lobby, but this character cannot see it. Say so: the wake keeps the saved node,
                // and a player left silently on a node whose run is gone has no way to understand why.
                _logger.LogError(
                    "Zone {ZoneId} has a hidden safe respawn location {LocationSlug} that character {CharacterIdPrefix} has not unlocked; the swept-run wake keeps the saved node",
                    zoneId, locked.Slug, characterId.ToString()[..8]);
                return new SweptRunWake(null, null, LockedLobbyMessage);

            default:
                _logger.LogError(
                    "Zone {ZoneId} has no lobby a swept-run wake can use for character {CharacterIdPrefix} ({Status}); keeping the saved node",
                    zoneId, characterId.ToString()[..8], resolution.Status);
                return null;
        }
    }

    private async Task SendInventorySnapshotAsync(
        Guid characterId,
        GetInventoryHubResult result,
        bool openOverlay = true)
    {
        // Items carries every owned item (equipped ones flagged) and Equipped is the slot → item
        // map the character sheet renders; both are flat, string-typed views.
        await Clients.Caller.SendAsync("InventoryLoaded", new
        {
            CharacterId = characterId,
            Items = result.Items,
            Equipped = result.Equipped,
            OpenOverlay = openOverlay,
        });
    }

    private static List<InventoryItemDto> ParseInventory(string blob)
    {
        if (string.IsNullOrWhiteSpace(blob) || blob == "[]") return [];
        try { return JsonSerializer.Deserialize<List<InventoryItemDto>>(blob, _jsonOptions) ?? []; }
        catch { return []; }
    }

    private static Dictionary<string, int> ParseAttrs(string blob)
    {
        if (string.IsNullOrWhiteSpace(blob) || blob == "{}") return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, int>>(blob, _jsonOptions) ?? []; }
        catch { return []; }
    }

    private Guid GetAccountId()
    {
        var value = Context.User?.FindFirstValue(JwtRegisteredClaimNames.Sub)
                 ?? Context.User?.FindFirstValue(ClaimTypes.NameIdentifier)
                 ?? throw new InvalidOperationException("Account ID claim missing from JWT.");
        return Guid.Parse(value);
    }

    private bool TryGetCharacterId(out Guid id)
    {
        if (Context.Items.TryGetValue("CharacterId", out var val) && val is Guid g)
        {
            id = g;
            return true;
        }
        id = default;
        return false;
    }

    private bool TryGetCharacterName(out string name)
    {
        if (Context.Items.TryGetValue("CharacterName", out var val) && val is string s)
        {
            name = s;
            return true;
        }
        name = string.Empty;
        return false;
    }

}

/// <summary>Request DTO sent by the client when calling <see cref="GameHub.RestAtLocation"/>.</summary>
/// <param name="LocationId">ID of the inn or rest-point location.</param>
/// <param name="CostInGold">Gold deducted for the rest (default: 10).</param>
public record RestAtLocationHubRequest(string LocationId, int CostInGold = 10);

/// <summary>Request DTO sent by the client when calling <see cref="GameHub.EquipItem"/>.</summary>
/// <param name="Slot">
/// Slot name (e.g. <c>"MainHand"</c>, <c>"Head"</c>). Optional: when omitted or empty the server
/// derives the slot from the item's catalog type, which is what the bag's Equip action does.
/// Required when <paramref name="ItemRef"/> is <see langword="null"/> (unequip).
/// </param>
/// <param name="ItemRef">Item-reference slug to equip, or <see langword="null"/> to clear the slot.</param>
public record EquipItemHubRequest(string? Slot, string? ItemRef);

/// <summary>Request DTO sent by the client when calling <see cref="GameHub.VisitShop"/>.</summary>
/// <param name="ZoneId">ID of the zone whose merchant to visit.</param>
public record VisitShopHubRequest(string ZoneId);

/// <summary>Request DTO sent by the client when calling <see cref="GameHub.NavigateToLocation"/>.</summary>
/// <param name="LocationSlug">Slug of the target zone location (e.g. <c>"fenwick-market"</c>).</param>
public record NavigateToLocationHubRequest(string LocationSlug);

/// <summary>Request DTO sent by the client when calling <see cref="GameHub.UnlockZoneLocation"/>.</summary>
/// <param name="LocationSlug">Slug of the hidden location to unlock.</param>
/// <param name="UnlockSource">How the unlock was triggered (e.g. <c>"quest"</c>, <c>"item"</c>, <c>"manual"</c>).</param>
public record UnlockZoneLocationHubRequest(string LocationSlug, string UnlockSource);

/// <summary>Request DTO sent by the client when calling <see cref="GameHub.SendZoneMessage"/>.</summary>
/// <param name="Message">The chat message text. Must not be empty or whitespace.</param>
public record SendZoneChatMessageHubRequest(string Message);

/// <summary>Request DTO sent by the client when calling <see cref="GameHub.SendGlobalMessage"/>.</summary>
/// <param name="Message">The chat message text. Must not be empty or whitespace.</param>
public record SendGlobalChatMessageHubRequest(string Message);

/// <summary>Request DTO sent by the client when calling <see cref="GameHub.SendWhisper"/>.</summary>
/// <param name="TargetCharacterName">The display name of the target character.</param>
/// <param name="Message">The whisper message text. Must not be empty or whitespace.</param>
public record SendWhisperHubRequest(string TargetCharacterName, string Message);

/// <summary>Server-to-client chat message payload for the <c>ReceiveChatMessage</c> event.</summary>
/// <param name="CharacterId">The character who sent the message, or <see cref="Guid.Empty"/> for system messages.</param>
/// <param name="Channel">Chat channel: <c>Zone</c>, <c>Global</c>, <c>Whisper</c>, or <c>System</c>.</param>
/// <param name="Sender">Display name of the character who sent the message.</param>
/// <param name="Message">The message text.</param>
/// <param name="Timestamp">UTC time the message was sent.</param>
public record ChatMessageHubDto(Guid CharacterId, string Channel, string Sender, string Message, DateTimeOffset Timestamp);

/// <summary>Request DTO sent by the client when calling <see cref="GameHub.EngageEnemy"/>.</summary>
/// <param name="LocationSlug">Slug of the current zone location (used as fallback if not stored in context).</param>
/// <param name="EnemyId">Unique instance ID of the enemy to engage.</param>
public record EngageEnemyHubRequest(string LocationSlug, Guid EnemyId);

/// <summary>Request DTO sent by the client when calling <see cref="GameHub.UseAbilityInCombat"/>.</summary>
/// <param name="AbilityId">Identifier of the ability to activate.</param>
public record UseAbilityInCombatHubRequest(string AbilityId);


