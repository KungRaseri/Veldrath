using Microsoft.EntityFrameworkCore;
using RealmEngine.Data.Entities;
using RealmEngine.Data.Persistence;

namespace RealmEngine.Data.Seeders;

/// <summary>
/// Seeds <see cref="ZoneLocationConnection"/> rows for Crestfall into <see cref="ContentDbContext"/>.
/// Connections define valid traversal paths between locations within Crestfall and exits
/// to adjacent zones and the region map.
/// </summary>
public static class ZoneLocationsConnectionSeeder
{
    /// <summary>Seeds all Crestfall zone location connection rows (idempotent).</summary>
    public static async Task SeedAsync(ContentDbContext db)
    {
        await SeedCrestfallConnectionsAsync(db);
    }

    private static async Task SeedCrestfallConnectionsAsync(ContentDbContext db)
    {
        // Idempotency is per row, not per batch. The server runs this seeder on every start against a persistent
        // content database, and the location and quest seeders merge by slug — so a database seeded before a
        // connection row existed has to gain it on the next run. A whole-batch guard ("skip if any Crestfall row
        // exists") silently skipped exactly that case on every install that had ever been seeded.
        var existing = (await db.ZoneLocationConnections.AsNoTracking().ToListAsync())
            .Select(ConnectionKey)
            .ToHashSet(StringComparer.Ordinal);

        var missing = GetCrestfallConnections()
            .Where(connection => !existing.Contains(ConnectionKey(connection)))
            .ToList();

        if (missing.Count == 0) return;

        db.ZoneLocationConnections.AddRange(missing);
        await db.SaveChangesAsync();
    }

    /// <summary>Identifies one connection row by everything that makes it distinct.</summary>
    /// <param name="connection">Connection row to key.</param>
    /// <returns>A stable, comparable key for the row's endpoints and type.</returns>
    private static string ConnectionKey(ZoneLocationConnection connection) =>
        string.Join(
            '|',
            connection.FromLocationSlug,
            connection.ToLocationSlug ?? string.Empty,
            connection.ToZoneId ?? string.Empty,
            connection.ToRegionId ?? string.Empty,
            connection.ConnectionType);

    private static ZoneLocationConnection[] GetCrestfallConnections() =>
    [
        // ── Tutorial staging (one-way) ────────────────────────────────────────

        // first-light-camp → crestfall-square
        // One way on purpose: the camp is where a character wakes and the road out of it is walked once. A return
        // road would make the tutorial staging point a permanent piece of Crestfall's walk graph, which is exactly
        // what hiding the location is meant to avoid. Nothing reads this table at runtime — the graph a player
        // actually walks is the map graph, where `MapGraphSeeder` authors the same one-way hop — so this row is the
        // content record of that road rather than the road itself.
        new ZoneLocationConnection
        {
            FromLocationSlug = "first-light-camp",
            ToLocationSlug   = "crestfall-square",
            ConnectionType   = "walk",
        },

        // ── Intra-zone walks (bidirectional) ──────────────────────────────────

        // crestfall-square ↔ aurelian-market
        new ZoneLocationConnection
        {
            FromLocationSlug = "crestfall-square",
            ToLocationSlug   = "aurelian-market",
            ConnectionType   = "walk",
        },
        new ZoneLocationConnection
        {
            FromLocationSlug = "aurelian-market",
            ToLocationSlug   = "crestfall-square",
            ConnectionType   = "walk",
        },

        // crestfall-square ↔ hearthbound-inn
        new ZoneLocationConnection
        {
            FromLocationSlug = "crestfall-square",
            ToLocationSlug   = "hearthbound-inn",
            ConnectionType   = "walk",
        },
        new ZoneLocationConnection
        {
            FromLocationSlug = "hearthbound-inn",
            ToLocationSlug   = "crestfall-square",
            ConnectionType   = "walk",
        },

        // crestfall-square ↔ low-quarter
        new ZoneLocationConnection
        {
            FromLocationSlug = "crestfall-square",
            ToLocationSlug   = "low-quarter",
            ConnectionType   = "walk",
        },
        new ZoneLocationConnection
        {
            FromLocationSlug = "low-quarter",
            ToLocationSlug   = "crestfall-square",
            ConnectionType   = "walk",
        },

        // aurelian-market ↔ hearthbound-inn (via the square)
        new ZoneLocationConnection
        {
            FromLocationSlug = "aurelian-market",
            ToLocationSlug   = "hearthbound-inn",
            ConnectionType   = "walk",
        },
        new ZoneLocationConnection
        {
            FromLocationSlug = "hearthbound-inn",
            ToLocationSlug   = "aurelian-market",
            ConnectionType   = "walk",
        },

        // ── Cross-zone exits (one-way) ─────────────────────────────────────────

        // crestfall-square → the-droveway (via east road)
        new ZoneLocationConnection
        {
            FromLocationSlug = "crestfall-square",
            ToZoneId         = "the-droveway",
            ConnectionType   = "exit",
        },

        // crestfall-square → ashlen-wood (via west road)
        new ZoneLocationConnection
        {
            FromLocationSlug = "crestfall-square",
            ToZoneId         = "ashlen-wood",
            ConnectionType   = "exit",
        },

        // ── Region map exit (one-way) ─────────────────────────────────────────

        // crestfall-square → varenmark region map (via north road)
        new ZoneLocationConnection
        {
            FromLocationSlug = "crestfall-square",
            ToRegionId       = "varenmark",
            ConnectionType   = "region_exit",
        },
    ];
}
