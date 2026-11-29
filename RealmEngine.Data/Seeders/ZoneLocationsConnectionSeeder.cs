using Microsoft.EntityFrameworkCore;
using RealmEngine.Data.Entities;
using RealmEngine.Data.Persistence;

namespace RealmEngine.Data.Seeders;

/// <summary>
/// Seeds the <see cref="ZoneLocationConnection"/> rows the map graph is derived from.
/// </summary>
/// <remarks>
/// <para>
/// This table is the world's travel record: which locations are adjacent, and which of them leave the zone
/// (toward a neighbouring zone or the region board). <see cref="MapGraphSeeder"/> reads it and derives every
/// walk and door from these rows, so a road that no row declares does not exist on the map — and a road the
/// map needs has to be added here rather than special-cased in the seeder.
/// </para>
/// <para>
/// Bidirectional travel is two rows, one per direction, exactly as <see cref="ZoneLocationConnection"/> documents.
/// A zone's own region is not written here: <c>Zone.RegionId</c> already records it, and the map graph derives
/// that door from the column instead of duplicating it as a row.
/// </para>
/// </remarks>
public static class ZoneLocationsConnectionSeeder
{
    /// <summary>Seeds every zone location connection row (idempotent, per row).</summary>
    /// <param name="db">Content database context.</param>
    public static async Task SeedAsync(ContentDbContext db)
    {
        // Idempotency is per row, not per batch. The server runs this seeder on every start against a persistent
        // content database, and the location and quest seeders merge by slug — so a database seeded before a
        // connection row existed has to gain it on the next run. A whole-batch guard ("skip if any row exists")
        // silently skipped exactly that case on every install that had ever been seeded.
        var existing = (await db.ZoneLocationConnections.AsNoTracking().ToListAsync())
            .Select(ConnectionKey)
            .ToHashSet(StringComparer.Ordinal);

        var missing = GetConnections()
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

    /// <summary>One directed walk from <paramref name="from"/> to <paramref name="to"/>.</summary>
    private static ZoneLocationConnection Walk(string from, string to) => new()
    {
        FromLocationSlug = from,
        ToLocationSlug = to,
        ConnectionType = "walk",
    };

    /// <summary>Both directions of a walk between two locations.</summary>
    private static ZoneLocationConnection[] Walks(string first, string second) =>
        [Walk(first, second), Walk(second, first)];

    /// <summary>One directed departure from a location to a neighbouring zone.</summary>
    private static ZoneLocationConnection Exit(string from, string toZone) => new()
    {
        FromLocationSlug = from,
        ToZoneId = toZone,
        ConnectionType = "exit",
    };

    /// <summary>One directed departure from a location to a region board.</summary>
    private static ZoneLocationConnection RegionExit(string from, string toRegion) => new()
    {
        FromLocationSlug = from,
        ToRegionId = toRegion,
        ConnectionType = "region_exit",
    };

    private static ZoneLocationConnection[] GetConnections() =>
    [
        // ── aldenmere (greymoor) ───────────────────────────────────────────────
        ..Walks("ironhollow-keep", "aldenmere-marketplace"),
        ..Walks("aldenmere-marketplace", "grey-cup"),
        // The keep's cellars are the way down to the barrow network; the market opens east onto the moor,
        // and the waytown road runs on into Varenmark.
        Exit("aldenmere-marketplace", "barrow-deeps"),
        Exit("aldenmere-marketplace", "pale-moor"),
        RegionExit("ironhollow-keep", "varenmark"),

        // ── ashfields (cinderplain) ────────────────────────────────────────────
        ..Walks("obsidian-grove", "scorched-battlefield"),
        // The shrine is hidden until its quest is done; the battlefield is the open ground around it.
        ..Walks("obsidian-grove", "ash-shrine"),
        // Both roads off the ash plains leave from the battlefield at the eastern edge.
        Exit("scorched-battlefield", "skarhold"),
        Exit("scorched-battlefield", "smoldering-reach"),
        RegionExit("scorched-battlefield", "greymoor"),

        // ── ashlen-wood (varenmark) ────────────────────────────────────────────
        ..Walks("old-clearing", "wood-road"),
        // The oak is behind a passive skill check; the track to the Droveway leaves from it.
        ..Walks("wood-road", "strangled-oak"),
        Exit("wood-road", "crestfall"),
        Exit("strangled-oak", "the-droveway"),
        Exit("old-clearing", "grevenmire"),

        // ── barrow-deeps (greymoor) ────────────────────────────────────────────
        ..Walks("deeps-entrance", "ancestor-vault"),
        ..Walks("ancestor-vault", "relic-chamber"),
        // Past the deepest vault the burial network climbs into the Cinderplain.
        RegionExit("ancestor-vault", "cinderplain"),

        // ── crestfall (varenmark) ──────────────────────────────────────────────
        // Tutorial staging (one-way): the camp is where a character wakes and the road out of it is walked
        // once. A return road would make the staging point a permanent piece of Crestfall's walk graph, which
        // is exactly what hiding the location is meant to avoid.
        Walk("first-light-camp", "crestfall-square"),
        ..Walks("crestfall-square", "aurelian-market"),
        ..Walks("crestfall-square", "hearthbound-inn"),
        ..Walks("crestfall-square", "low-quarter"),
        ..Walks("aurelian-market", "hearthbound-inn"),
        // Three old drove roads meet in the town: north from the square, west from the market, east past the low
        // quarter. One road per origin node, because a node can only carry four cardinal edges on the board.
        RegionExit("crestfall-square", "varenmark"),
        Exit("aurelian-market", "ashlen-wood"),
        Exit("low-quarter", "the-droveway"),

        // ── drowning-pits (varenmark) ──────────────────────────────────────────
        ..Walks("pit-descent", "flooded-workings"),
        ..Walks("flooded-workings", "deepest-chamber"),

        // ── grevenmire (varenmark) ─────────────────────────────────────────────
        ..Walks("sunken-estate", "mire-crossing"),
        ..Walks("mire-crossing", "bone-hollow"),
        // The crossing is the only dry ground: every road out of the mire leaves from it.
        Exit("mire-crossing", "crestfall"),
        Exit("mire-crossing", "ashlen-wood"),
        // The way down into the pits is in the estate's cellars, not out on the crossing.
        Exit("sunken-estate", "drowning-pits"),

        // ── kaldrek-maw (cinderplain) ──────────────────────────────────────────
        ..Walks("maw-descent", "fire-ancients-chamber"),
        ..Walks("fire-ancients-chamber", "kaldreks-heart"),
        Exit("maw-descent", "smoldering-reach"),

        // ── pale-moor (greymoor) ───────────────────────────────────────────────
        ..Walks("moorstone-cairns", "ashveil-highlands"),
        ..Walks("moorstone-cairns", "shifting-waymark"),
        // The cairns are the one waymark in the moor that stays put, so both roads leave from them.
        Exit("moorstone-cairns", "aldenmere"),
        Exit("moorstone-cairns", "soddenfen"),
        // The coast road climbs over the highlands, and the way home to Greymoor runs beside it.
        RegionExit("ashveil-highlands", "saltcliff"),
        RegionExit("ashveil-highlands", "greymoor"),

        // ── playground (dev sandbox, varenmark) ────────────────────────────────
        // One representative location per mechanic, wired so each gate can be reached and tested. Nothing
        // outside the zone points here: the sandbox is entered by command, never by walking.
        ..Walks("playground-square", "playground-clearing"),
        ..Walks("playground-square", "playground-npc-hall"),
        ..Walks("playground-clearing", "playground-grove"),
        ..Walks("playground-clearing", "playground-forge"),
        ..Walks("playground-clearing", "playground-dungeon-gate"),
        ..Walks("playground-grove", "playground-hidden-achievement"),
        ..Walks("playground-dungeon-gate", "playground-hidden-active"),
        ..Walks("playground-dungeon-gate", "playground-hidden-item"),
        ..Walks("playground-dungeon-gate", "playground-hidden-quest"),
        ..Walks("playground-forge", "playground-hidden-skill"),
        ..Walks("playground-forge", "playground-shop"),
        ..Walks("playground-npc-hall", "playground-tavern"),

        // ── saltcliff-heights (saltcliff) ──────────────────────────────────────
        ..Walks("clifftop-ruins", "gull-rider-camp"),
        ..Walks("clifftop-ruins", "storm-watch-peak"),
        Exit("clifftop-ruins", "tolvaren"),

        // ── skarhold (cinderplain) ─────────────────────────────────────────────
        ..Walks("forge-quarter", "caldera-market"),
        ..Walks("caldera-market", "ashbrand-lodge"),
        Exit("caldera-market", "ashfields"),

        // ── smoldering-reach (cinderplain) ─────────────────────────────────────
        ..Walks("pyreling-den", "vent-fields"),
        ..Walks("pyreling-den", "lava-bridge"),
        Exit("vent-fields", "kaldrek-maw"),

        // ── soddenfen (greymoor) ───────────────────────────────────────────────
        ..Walks("fenland-crossing", "submerged-ruins"),
        Exit("fenland-crossing", "pale-moor"),

        // ── sunken-name (saltcliff) ────────────────────────────────────────────
        ..Walks("drowned-threshold", "flooded-throne-room"),
        ..Walks("flooded-throne-room", "tidelocked-vault"),
        // The north current runs out of the drowned city and along the Greymoor coast.
        RegionExit("drowned-threshold", "greymoor"),

        // ── the-droveway (varenmark) ───────────────────────────────────────────
        ..Walks("weathered-waypost", "drove-road"),
        ..Walks("drove-road", "sunken-fields"),
        // The cattle track's own roads: back to Crestfall, on to the Halrow estate, and north into Greymoor.
        // The Wood turning is behind the hidden sunken fields, which is the mirror of the wood's own track.
        Exit("weathered-waypost", "crestfall"),
        Exit("drove-road", "the-halrow"),
        Exit("sunken-fields", "ashlen-wood"),
        RegionExit("weathered-waypost", "greymoor"),

        // ── the-halrow (varenmark) ─────────────────────────────────────────────
        ..Walks("halrow-threshold", "rootbound-cellars"),
        ..Walks("rootbound-cellars", "collapsed-vault"),

        // ── tidewrack-flats (saltcliff) ────────────────────────────────────────
        ..Walks("bone-strand", "wrack-shore"),
        ..Walks("bone-strand", "tidal-grotto"),
        Exit("bone-strand", "tolvaren"),

        // ── tolvaren (saltcliff) ───────────────────────────────────────────────
        ..Walks("tolvaren-harbour", "cliff-road-market"),
        ..Walks("tolvaren-harbour", "saltcrow-inn"),
        // The cliff road climbs to the Heights from the market, and the salt stair drops from the harbour to the
        // drowned city and its flats. The market also carries the road home to Saltcliff.
        Exit("cliff-road-market", "saltcliff-heights"),
        RegionExit("cliff-road-market", "saltcliff"),
        Exit("tolvaren-harbour", "sunken-name"),
        Exit("tolvaren-harbour", "tidewrack-flats"),
    ];
}
