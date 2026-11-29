using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RealmEngine.Data.Migrations
{
    /// <summary>
    /// Re-derives every seeded map node and edge from <c>ZoneLocation</c>, <c>ZoneLocationConnection</c> and
    /// <c>Zone.RegionId</c> on a content database that was populated by an earlier release, where
    /// <c>MapGraphSeeder</c> has already run and therefore never writes again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>MapGraphSeeder</c> is bootstrap-only: it returns as soon as <c>Maps</c> holds a row
    /// (<c>RealmEngine.Data/Seeders/MapGraphSeeder.cs</c>), and the server migrates the content database before it
    /// seeds (<c>Veldrath.Server/Program.cs</c>). A database seeded before the derivation therefore keeps its
    /// authored topology forever — 23 maps, 149 nodes and 335 edges, including one <c>:entry</c> arrival node per
    /// map and the hand-written walks — while a fresh database gets the derived graph: 23 maps, 147 nodes and 198
    /// edges over 68 active locations and 134 traversable connection rows, with no <c>:entry</c> node at all.
    /// This migration carries the derived graph frozen as literals — it never calls the seeder — and converges an
    /// already-seeded database onto it.
    /// </para>
    /// <para>
    /// It patches only named, live, seed-owned maps: present, <c>IsActive</c>, <c>CreatedByAccountId IS NULL</c>,
    /// and the expected <c>MapType</c>/<c>OwnerId</c>. Absent, inactive and Foundry-authored maps are reported in
    /// the preflight and left exactly as they are, never recreated, reactivated or rewritten; a named map that is
    /// live and seed-owned but carries another type or owner is a different map wearing the same id and aborts.
    /// </para>
    /// <para>
    /// The convergence is a replacement of the authored topology, because that is what the derivation is: of the
    /// 335 authored edges only 23 already fill a derived slot with the same endpoints, type and visibility. So on
    /// each patched map the block removes every node and every edge the derivation does not produce, inserts the
    /// nodes and edges it does produce, and converges the branch it derives — door targets
    /// (<c>TargetMapId</c>/<c>TargetNodeId</c>) and the entry/exit flags. It never chooses a direction: an edge is
    /// inserted at the direction the frozen graph declares, and the stale edge in that slot is removed with the
    /// rest of the authored rows. An equivalent node keeps its text, icon, layout and sort order, and an equivalent
    /// edge slot keeps its own uuid and label.
    /// </para>
    /// <para>
    /// It aborts, atomically, on anything it cannot reconcile by evidence: an internal inconsistency in the frozen
    /// literals, a door that targets a map or landing node that will not exist, a door outside the patched maps
    /// that points at a node this migration deletes, an existing node id worn by a different node (other map, node
    /// type, ref, visibility or unlock semantics), or a frozen edge uuid that already belongs to a different edge.
    /// Everything runs in the transaction Entity Framework opens for the migration, as one PL/pgSQL block, so a
    /// <c>RAISE EXCEPTION</c> rolls the whole patch back and no migration-history row is written.
    /// </para>
    /// <para>
    /// Each map whose rows actually change has <c>Version</c>/<c>UpdatedAt</c> bumped exactly once; activation,
    /// authorship and review fields are not touched. Re-running the block (or restarting the server) is a no-op:
    /// every derived row is already present and no map is bumped a second time. <c>scripts/verify-map-graph-upgrade.sh</c>
    /// is the executable gate for all of the above, and proves an upgraded database ends with the same node ids,
    /// edge slots and counts as a fresh one.
    /// </para>
    /// <para>
    /// <c>Down</c> deliberately deletes nothing: the rows this migration adds or removed may since have been edited
    /// in Foundry, and there is no way to tell a derived row from an authored one. Rolling data back means restoring
    /// the pre-migration backup, or shipping a reviewed compensating migration that restores the authored graph.
    /// Do not apply this to production without those steps: preflight on a restored copy, and quiesce other writers
    /// and instances while it runs.
    /// </para>
    /// </remarks>
    public partial class RedriveMapGraphFromZoneLocations : Migration
    {
        /// <summary>
        /// The guarded patch, in one PL/pgSQL block. Kept in one literal so the verification script can extract and
        /// replay the exact body it documents; see <c>scripts/verify-map-graph-upgrade.sh</c>.
        /// </summary>
        private const string PatchSql = """
            DO $redrive$
            DECLARE
                v_eligible text;
                v_excluded text;
                v_conflicts text;
                v_expected_nodes integer;
                v_expected_edges integer;
                v_inserted_nodes integer := 0;
                v_inserted_edges integer := 0;
                v_deleted_nodes integer := 0;
                v_deleted_edges integer := 0;
                v_updated_nodes integer := 0;
                v_bumped_maps integer := 0;
            BEGIN
                -- A fresh database is the seeder's job. Migrations run before DatabaseSeeder, so an empty "Maps"
                -- table means the derived graph is about to be seeded exactly as the frozen rows below describe.
                IF NOT EXISTS (SELECT 1 FROM "Maps") THEN
                    RAISE NOTICE 'RedriveMapGraphFromZoneLocations: "Maps" is empty, so this migration returns unchanged; the bootstrap seeder creates the derived graph on a fresh database.';
                    RETURN;
                END IF;

                -- Temporary spec objects. They live inside the migration transaction and die with it; the drops make
                -- the block replayable inside one transaction, which is how scripts/verify-map-graph-upgrade.sh
                -- preflights and replays it.
                DROP TABLE IF EXISTS pg_temp._redrive_maps;
                DROP TABLE IF EXISTS pg_temp._redrive_nodes;
                DROP TABLE IF EXISTS pg_temp._redrive_edges;
                DROP TABLE IF EXISTS pg_temp._redrive_eligible;
                DROP TABLE IF EXISTS pg_temp._redrive_doomed;
                DROP TABLE IF EXISTS pg_temp._redrive_before;
                DROP TABLE IF EXISTS pg_temp._redrive_changed;

                CREATE TEMP TABLE _redrive_maps (
                    "MapId" text PRIMARY KEY,
                    "MapType" text NOT NULL,
                    "OwnerId" text NOT NULL,
                    "EntryNodeId" text NOT NULL
                ) ON COMMIT DROP;

                INSERT INTO _redrive_maps ("MapId", "MapType", "OwnerId", "EntryNodeId") VALUES
                    ('region:cinderplain', 'Region', 'cinderplain', 'region:cinderplain'),
                    ('region:greymoor', 'Region', 'greymoor', 'region:greymoor'),
                    ('region:saltcliff', 'Region', 'saltcliff', 'region:saltcliff'),
                    ('region:varenmark', 'Region', 'varenmark', 'region:varenmark'),
                    ('zone:aldenmere', 'Zone', 'aldenmere', 'zone:aldenmere:location:ironhollow-keep'),
                    ('zone:ashfields', 'Zone', 'ashfields', 'zone:ashfields:location:obsidian-grove'),
                    ('zone:ashlen-wood', 'Zone', 'ashlen-wood', 'zone:ashlen-wood:location:old-clearing'),
                    ('zone:barrow-deeps', 'Zone', 'barrow-deeps', 'zone:barrow-deeps:location:deeps-entrance'),
                    ('zone:crestfall', 'Zone', 'crestfall', 'zone:crestfall:location:first-light-camp'),
                    ('zone:drowning-pits', 'Zone', 'drowning-pits', 'zone:drowning-pits:location:pit-descent'),
                    ('zone:grevenmire', 'Zone', 'grevenmire', 'zone:grevenmire:location:sunken-estate'),
                    ('zone:kaldrek-maw', 'Zone', 'kaldrek-maw', 'zone:kaldrek-maw:location:maw-descent'),
                    ('zone:pale-moor', 'Zone', 'pale-moor', 'zone:pale-moor:location:moorstone-cairns'),
                    ('zone:playground', 'Zone', 'playground', 'zone:playground:location:playground-square'),
                    ('zone:saltcliff-heights', 'Zone', 'saltcliff-heights', 'zone:saltcliff-heights:location:clifftop-ruins'),
                    ('zone:skarhold', 'Zone', 'skarhold', 'zone:skarhold:location:forge-quarter'),
                    ('zone:smoldering-reach', 'Zone', 'smoldering-reach', 'zone:smoldering-reach:location:pyreling-den'),
                    ('zone:soddenfen', 'Zone', 'soddenfen', 'zone:soddenfen:location:fenland-crossing'),
                    ('zone:sunken-name', 'Zone', 'sunken-name', 'zone:sunken-name:location:drowned-threshold'),
                    ('zone:the-droveway', 'Zone', 'the-droveway', 'zone:the-droveway:location:weathered-waypost'),
                    ('zone:the-halrow', 'Zone', 'the-halrow', 'zone:the-halrow:location:halrow-threshold'),
                    ('zone:tidewrack-flats', 'Zone', 'tidewrack-flats', 'zone:tidewrack-flats:location:bone-strand'),
                    ('zone:tolvaren', 'Zone', 'tolvaren', 'zone:tolvaren:location:tolvaren-harbour');

                CREATE TEMP TABLE _redrive_nodes (
                    "Id" text PRIMARY KEY,
                    "MapId" text NOT NULL,
                    "NodeType" text NOT NULL,
                    "RefId" text,
                    "DisplayName" text NOT NULL,
                    "Description" text NOT NULL,
                    "IconKey" text,
                    "LayoutX" integer,
                    "LayoutY" integer,
                    "IsEntryPoint" boolean NOT NULL,
                    "IsExitPoint" boolean NOT NULL,
                    "TargetMapId" text,
                    "TargetNodeId" text,
                    "IsHidden" boolean NOT NULL,
                    "UnlockType" text,
                    "UnlockKey" text,
                    "DiscoverThreshold" integer,
                    "SortOrder" integer NOT NULL
                ) ON COMMIT DROP;

                INSERT INTO _redrive_nodes (
                    "Id", "MapId", "NodeType", "RefId", "DisplayName", "Description", "IconKey", "LayoutX",
                    "LayoutY", "IsEntryPoint", "IsExitPoint", "TargetMapId", "TargetNodeId", "IsHidden",
                    "UnlockType", "UnlockKey", "DiscoverThreshold", "SortOrder") VALUES
                    ('region:cinderplain', 'region:cinderplain', 'EntryPoint', 'cinderplain', 'Cinderplain', 'A scorched expanse of ash and cooled lava, where fire-touched creatures and those who work the heat stake their claim.', 'login', 0, 0, true, false, NULL, NULL, false, NULL, NULL, NULL, 0),
                    ('region:cinderplain:exit:greymoor', 'region:cinderplain', 'RegionExit', 'greymoor', 'Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'public', 6, 2, false, true, 'region:greymoor', 'region:greymoor', false, NULL, NULL, NULL, 550),
                    ('region:cinderplain:zone:ashfields', 'region:cinderplain', 'Zone', 'ashfields', 'The Ashfields', 'Grey ash plains stretching to the horizon, dotted with fused obsidian trees and the scorched skulls of fallen armies.', 'map', 4, 0, false, false, 'zone:ashfields', NULL, false, NULL, NULL, NULL, 10),
                    ('region:cinderplain:zone:kaldrek-maw', 'region:cinderplain', 'Zone', 'kaldrek-maw', 'The Maw', 'A vast volcanic vent complex, lair of a fire-bound ancient and the final test of the worthy.', 'map', 6, 0, false, false, 'zone:kaldrek-maw', NULL, false, NULL, NULL, NULL, 20),
                    ('region:cinderplain:zone:skarhold', 'region:cinderplain', 'Zone', 'skarhold', 'Skarhold', 'A forge-city built inside a dormant caldera, where the best smiths in Veldrath ply their trade under sulphur skies.', 'map', 2, 2, false, false, 'zone:skarhold', NULL, false, NULL, NULL, NULL, 30),
                    ('region:cinderplain:zone:smoldering-reach', 'region:cinderplain', 'Zone', 'smoldering-reach', 'The Smoldering Reach', 'A cracked lava field where vents of superheated gas erupt without warning and heat-adapted predators hunt at dusk.', 'map', 4, 2, false, false, 'zone:smoldering-reach', NULL, false, NULL, NULL, NULL, 40),
                    ('region:greymoor', 'region:greymoor', 'EntryPoint', 'greymoor', 'Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'login', 0, 0, true, false, NULL, NULL, false, NULL, NULL, NULL, 0),
                    ('region:greymoor:exit:cinderplain', 'region:greymoor', 'RegionExit', 'cinderplain', 'Cinderplain', 'A scorched expanse of ash and cooled lava, where fire-touched creatures and those who work the heat stake their claim.', 'public', 6, 2, false, true, 'region:cinderplain', 'region:cinderplain', false, NULL, NULL, NULL, 550),
                    ('region:greymoor:exit:saltcliff', 'region:greymoor', 'RegionExit', 'saltcliff', 'Saltcliff', 'Sea cliffs battered by storm winds, home to sailors, smugglers, and the drowned remains of whatever stood here before them.', 'public', 2, 4, false, true, 'region:saltcliff', 'region:saltcliff', false, NULL, NULL, NULL, 560),
                    ('region:greymoor:exit:varenmark', 'region:greymoor', 'RegionExit', 'varenmark', 'Varenmark', 'The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here.', 'public', 4, 4, false, true, 'region:varenmark', 'region:varenmark', false, NULL, NULL, NULL, 570),
                    ('region:greymoor:zone:aldenmere', 'region:greymoor', 'Zone', 'aldenmere', 'Aldenmere', 'A grey-stoned waytown built atop old foundations, known for its mead, its mercenaries, and its many secrets.', 'map', 4, 0, false, false, 'zone:aldenmere', NULL, false, NULL, NULL, NULL, 10),
                    ('region:greymoor:zone:barrow-deeps', 'region:greymoor', 'Zone', 'barrow-deeps', 'The Barrow Deeps', 'A sprawling underground burial network carved through the moorland, where ancestor-beasts guard relics older than the moor above them.', 'map', 6, 0, false, false, 'zone:barrow-deeps', NULL, false, NULL, NULL, NULL, 20),
                    ('region:greymoor:zone:pale-moor', 'region:greymoor', 'Zone', 'pale-moor', 'The Pale Moor', 'Endless fog-blanketed moors where waymarks shift overnight and travellers learn quickly to trust local guides.', 'map', 2, 2, false, false, 'zone:pale-moor', NULL, false, NULL, NULL, NULL, 30),
                    ('region:greymoor:zone:soddenfen', 'region:greymoor', 'Zone', 'soddenfen', 'Soddenfen', 'A waterlogged fenland buzzing with plague insects and half-submerged ruins, avoided by all with good sense.', 'map', 4, 2, false, false, 'zone:soddenfen', NULL, false, NULL, NULL, NULL, 40),
                    ('region:saltcliff', 'region:saltcliff', 'EntryPoint', 'saltcliff', 'Saltcliff', 'Sea cliffs battered by storm winds, home to sailors, smugglers, and the drowned remains of whatever stood here before them.', 'login', 0, 0, true, false, NULL, NULL, false, NULL, NULL, NULL, 0),
                    ('region:saltcliff:exit:greymoor', 'region:saltcliff', 'RegionExit', 'greymoor', 'Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'public', 6, 2, false, true, 'region:greymoor', 'region:greymoor', false, NULL, NULL, NULL, 550),
                    ('region:saltcliff:zone:saltcliff-heights', 'region:saltcliff', 'Zone', 'saltcliff-heights', 'The Saltcliff Heights', 'Wind-blasted clifftops above a sea that never settles, dotted with lighthouse ruins and contested by rival gull-rider clans.', 'map', 4, 0, false, false, 'zone:saltcliff-heights', NULL, false, NULL, NULL, NULL, 10),
                    ('region:saltcliff:zone:sunken-name', 'region:saltcliff', 'Zone', 'sunken-name', 'The Sunken Name', 'The drowned heart of a city no surviving record names, now a flooded ruin accessible only to the brave and the waterproofed.', 'map', 6, 0, false, false, 'zone:sunken-name', NULL, false, NULL, NULL, NULL, 20),
                    ('region:saltcliff:zone:tidewrack-flats', 'region:saltcliff', 'Zone', 'tidewrack-flats', 'The Tidewrack Flats', 'Tide-scoured mudflats littered with shipwreck timber and kelp-draped bones, hunted by scavengers and wading predators.', 'map', 2, 2, false, false, 'zone:tidewrack-flats', NULL, false, NULL, NULL, NULL, 30),
                    ('region:saltcliff:zone:tolvaren', 'region:saltcliff', 'Zone', 'tolvaren', 'Tolvaren', 'A salt-caked port city clinging to the cliff face, its harbour full of storm-worn ships and bold-faced traders.', 'map', 4, 2, false, false, 'zone:tolvaren', NULL, false, NULL, NULL, NULL, 40),
                    ('region:varenmark', 'region:varenmark', 'EntryPoint', 'varenmark', 'Varenmark', 'The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here.', 'login', 0, 0, true, false, NULL, NULL, false, NULL, NULL, NULL, 0),
                    ('region:varenmark:exit:greymoor', 'region:varenmark', 'RegionExit', 'greymoor', 'Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'public', 4, 4, false, true, 'region:greymoor', 'region:greymoor', false, NULL, NULL, NULL, 570),
                    ('region:varenmark:zone:ashlen-wood', 'region:varenmark', 'Zone', 'ashlen-wood', 'The Ashlen Wood', 'Old-growth forest south of Crestfall. The light is wrong here. Animals behave strangely and old clearings refuse to grow back.', 'map', 4, 0, false, false, 'zone:ashlen-wood', NULL, false, NULL, NULL, NULL, 10),
                    ('region:varenmark:zone:crestfall', 'region:varenmark', 'Zone', 'crestfall', 'Crestfall', 'A prosperous crossroads market town where three old drove roads meet. Warm lanterns, merchant stalls, and the last comfortable beds for many miles.', 'map', 6, 0, false, false, 'zone:crestfall', NULL, false, NULL, NULL, NULL, 20),
                    ('region:varenmark:zone:drowning-pits', 'region:varenmark', 'Zone', 'drowning-pits', 'The Drowning Pits', 'Subterranean chambers beneath Grevenmire, half-flooded and ancient. Whatever built this was not building for humans.', 'map', 2, 2, false, false, 'zone:drowning-pits', NULL, false, NULL, NULL, NULL, 30),
                    ('region:varenmark:zone:grevenmire', 'region:varenmark', 'Zone', 'grevenmire', 'Grevenmire', 'Deep boggy country beyond the Ashlen Wood. Half-sunken ruins, fog that does not lift, and a hostility that feels personal.', 'map', 4, 2, false, false, 'zone:grevenmire', NULL, false, NULL, NULL, NULL, 40),
                    ('region:varenmark:zone:the-droveway', 'region:varenmark', 'Zone', 'the-droveway', 'The Droveway', 'An old cattle track heading north from Crestfall. Dry-stone walls, pastures gone to seed, and a quiet that feels like it is waiting for something.', 'map', 6, 2, false, false, 'zone:the-droveway', NULL, false, NULL, NULL, NULL, 50),
                    ('region:varenmark:zone:the-halrow', 'region:varenmark', 'Zone', 'the-halrow', 'The Halrow', 'A buried estate at the end of the Droveway, walls still standing but roof long collapsed. Something has lived in the cellars for a very long time.', 'map', 2, 4, false, false, 'zone:the-halrow', NULL, false, NULL, NULL, NULL, 60),
                    ('zone:aldenmere:exit:region:greymoor', 'zone:aldenmere', 'RegionExit', 'greymoor', 'Road to Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'public', -6, 3, false, true, 'region:greymoor', 'region:greymoor', false, NULL, NULL, NULL, 500),
                    ('zone:aldenmere:exit:region:varenmark', 'zone:aldenmere', 'RegionExit', 'varenmark', 'Road to Varenmark', 'The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here.', 'public', 4, -5, false, true, 'region:varenmark', 'region:varenmark', false, NULL, NULL, NULL, 530),
                    ('zone:aldenmere:exit:zone:barrow-deeps', 'zone:aldenmere', 'ZoneExit', 'barrow-deeps', 'Road to The Barrow Deeps', 'A sprawling underground burial network carved through the moorland, where ancestor-beasts guard relics older than the moor above them.', 'exit_to_app', -6, -3, false, true, 'zone:barrow-deeps', 'zone:barrow-deeps:location:deeps-entrance', false, NULL, NULL, NULL, 510),
                    ('zone:aldenmere:exit:zone:pale-moor', 'zone:aldenmere', 'ZoneExit', 'pale-moor', 'Road to The Pale Moor', 'Endless fog-blanketed moors where waymarks shift overnight and travellers learn quickly to trust local guides.', 'exit_to_app', -2, -7, false, true, 'zone:pale-moor', 'zone:pale-moor:location:moorstone-cairns', false, NULL, NULL, NULL, 520),
                    ('zone:aldenmere:location:aldenmere-marketplace', 'zone:aldenmere', 'Location', 'aldenmere-marketplace', 'Aldenmere Marketplace', 'Aldenmere Marketplace in Aldenmere.', 'place', 4, 0, false, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:aldenmere:location:grey-cup', 'zone:aldenmere', 'Location', 'grey-cup', 'The Grey Cup', 'The Grey Cup in Aldenmere.', 'place', -2, 3, false, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:aldenmere:location:ironhollow-keep', 'zone:aldenmere', 'Location', 'ironhollow-keep', 'Ironhollow Keep', 'Ironhollow Keep in Aldenmere.', 'place', -2, -3, true, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:ashfields:exit:region:cinderplain', 'zone:ashfields', 'RegionExit', 'cinderplain', 'Road to Cinderplain', 'A scorched expanse of ash and cooled lava, where fire-touched creatures and those who work the heat stake their claim.', 'public', -6, 3, false, true, 'region:cinderplain', 'region:cinderplain', false, NULL, NULL, NULL, 500),
                    ('zone:ashfields:exit:region:greymoor', 'zone:ashfields', 'RegionExit', 'greymoor', 'Road to Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'public', -6, -3, false, true, 'region:greymoor', 'region:greymoor', false, NULL, NULL, NULL, 510),
                    ('zone:ashfields:exit:zone:skarhold', 'zone:ashfields', 'ZoneExit', 'skarhold', 'Road to Skarhold', 'A forge-city built inside a dormant caldera, where the best smiths in Veldrath ply their trade under sulphur skies.', 'exit_to_app', -2, -7, false, true, 'zone:skarhold', 'zone:skarhold:location:forge-quarter', false, NULL, NULL, NULL, 520),
                    ('zone:ashfields:exit:zone:smoldering-reach', 'zone:ashfields', 'ZoneExit', 'smoldering-reach', 'Road to The Smoldering Reach', 'A cracked lava field where vents of superheated gas erupt without warning and heat-adapted predators hunt at dusk.', 'exit_to_app', 4, -5, false, true, 'zone:smoldering-reach', 'zone:smoldering-reach:location:pyreling-den', false, NULL, NULL, NULL, 530),
                    ('zone:ashfields:location:ash-shrine', 'zone:ashfields', 'Location', 'ash-shrine', 'The Ash Shrine', 'The Ash Shrine in the Ashfields. Hidden until discovered. Unlock: quest.', 'place', 4, 0, false, false, NULL, NULL, true, 'quest', 'ash-shrine', NULL, 10),
                    ('zone:ashfields:location:obsidian-grove', 'zone:ashfields', 'Location', 'obsidian-grove', 'The Obsidian Grove', 'The Obsidian Grove in the Ashfields.', 'place', -2, 3, true, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:ashfields:location:scorched-battlefield', 'zone:ashfields', 'Location', 'scorched-battlefield', 'The Scorched Battlefield', 'The Scorched Battlefield in the Ashfields.', 'place', -2, -3, false, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:ashlen-wood:exit:region:varenmark', 'zone:ashlen-wood', 'RegionExit', 'varenmark', 'Road to Varenmark', 'The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here.', 'public', -6, 3, false, true, 'region:varenmark', 'region:varenmark', false, NULL, NULL, NULL, 500),
                    ('zone:ashlen-wood:exit:zone:crestfall', 'zone:ashlen-wood', 'ZoneExit', 'crestfall', 'Road to Crestfall', 'A prosperous crossroads market town where three old drove roads meet. Warm lanterns, merchant stalls, and the last comfortable beds for many miles.', 'exit_to_app', 4, -5, false, true, 'zone:crestfall', 'zone:crestfall:location:crestfall-square', false, NULL, NULL, NULL, 530),
                    ('zone:ashlen-wood:exit:zone:grevenmire', 'zone:ashlen-wood', 'ZoneExit', 'grevenmire', 'Road to Grevenmire', 'Deep boggy country beyond the Ashlen Wood. Half-sunken ruins, fog that does not lift, and a hostility that feels personal.', 'exit_to_app', -6, -3, false, true, 'zone:grevenmire', 'zone:grevenmire:location:sunken-estate', false, NULL, NULL, NULL, 510),
                    ('zone:ashlen-wood:exit:zone:the-droveway', 'zone:ashlen-wood', 'ZoneExit', 'the-droveway', 'Road to The Droveway', 'An old cattle track heading north from Crestfall. Dry-stone walls, pastures gone to seed, and a quiet that feels like it is waiting for something.', 'exit_to_app', -2, -7, false, true, 'zone:the-droveway', 'zone:the-droveway:location:weathered-waypost', false, NULL, NULL, NULL, 520),
                    ('zone:ashlen-wood:location:old-clearing', 'zone:ashlen-wood', 'Location', 'old-clearing', 'The Old Clearing', 'The Old Clearing in the Ashlen Wood.', 'place', 4, 0, true, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:ashlen-wood:location:strangled-oak', 'zone:ashlen-wood', 'Location', 'strangled-oak', 'The Strangled Oak', 'The Strangled Oak in the Ashlen Wood. Hidden until discovered. Unlock: skill_check_passive.', 'place', -2, 3, false, false, NULL, NULL, true, 'skill_check_passive', NULL, 5, 20),
                    ('zone:ashlen-wood:location:wood-road', 'zone:ashlen-wood', 'Location', 'wood-road', 'The Wood Road', 'The Wood Road in the Ashlen Wood.', 'place', -2, -3, false, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:barrow-deeps:exit:region:cinderplain', 'zone:barrow-deeps', 'RegionExit', 'cinderplain', 'Road to Cinderplain', 'A scorched expanse of ash and cooled lava, where fire-touched creatures and those who work the heat stake their claim.', 'public', -6, -3, false, true, 'region:cinderplain', 'region:cinderplain', false, NULL, NULL, NULL, 510),
                    ('zone:barrow-deeps:exit:region:greymoor', 'zone:barrow-deeps', 'RegionExit', 'greymoor', 'Road to Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'public', -6, 3, false, true, 'region:greymoor', 'region:greymoor', false, NULL, NULL, NULL, 500),
                    ('zone:barrow-deeps:location:ancestor-vault', 'zone:barrow-deeps', 'Location', 'ancestor-vault', 'The Ancestor Vault', 'The Ancestor Vault in the Barrow Deeps.', 'place', 4, 0, false, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:barrow-deeps:location:deeps-entrance', 'zone:barrow-deeps', 'Location', 'deeps-entrance', 'Deeps Entrance', 'Deeps Entrance in the Barrow Deeps.', 'place', -2, 3, true, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:barrow-deeps:location:relic-chamber', 'zone:barrow-deeps', 'Location', 'relic-chamber', 'The Relic Chamber', 'The Relic Chamber in the Barrow Deeps. Hidden until discovered. Unlock: quest.', 'place', -2, -3, false, false, NULL, NULL, true, 'quest', 'relic-chamber', NULL, 30),
                    ('zone:crestfall:exit:region:varenmark', 'zone:crestfall', 'RegionExit', 'varenmark', 'Road to Varenmark', 'The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here.', 'public', -8, -3, false, true, 'region:varenmark', 'region:varenmark', false, NULL, NULL, NULL, 500),
                    ('zone:crestfall:exit:zone:ashlen-wood', 'zone:crestfall', 'ZoneExit', 'ashlen-wood', 'Road to The Ashlen Wood', 'Old-growth forest south of Crestfall. The light is wrong here. Animals behave strangely and old clearings refuse to grow back.', 'exit_to_app', -5, -8, false, true, 'zone:ashlen-wood', 'zone:ashlen-wood:location:old-clearing', false, NULL, NULL, NULL, 510),
                    ('zone:crestfall:exit:zone:the-droveway', 'zone:crestfall', 'ZoneExit', 'the-droveway', 'Road to The Droveway', 'An old cattle track heading north from Crestfall. Dry-stone walls, pastures gone to seed, and a quiet that feels like it is waiting for something.', 'exit_to_app', 2, -9, false, true, 'zone:the-droveway', 'zone:the-droveway:location:weathered-waypost', false, NULL, NULL, NULL, 520),
                    ('zone:crestfall:location:aurelian-market', 'zone:crestfall', 'Location', 'aurelian-market', 'The Aurelian Market', 'The Aurelian Market in Crestfall.', 'place', 5, 0, false, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:crestfall:location:crestfall-square', 'zone:crestfall', 'Location', 'crestfall-square', 'The Crestfall Square', 'The Crestfall Square in Crestfall.', 'place', 2, 5, false, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:crestfall:location:first-light-camp', 'zone:crestfall', 'Location', 'first-light-camp', 'First Light Camp', 'First Light Camp in Crestfall. Hidden until discovered.', 'place', -4, 3, true, false, NULL, NULL, true, NULL, NULL, NULL, 30),
                    ('zone:crestfall:location:hearthbound-inn', 'zone:crestfall', 'Location', 'hearthbound-inn', 'The Hearthbound Inn', 'The Hearthbound Inn in Crestfall.', 'place', -4, -3, false, false, NULL, NULL, false, NULL, NULL, NULL, 40),
                    ('zone:crestfall:location:low-quarter', 'zone:crestfall', 'Location', 'low-quarter', 'The Low Quarter', 'The Low Quarter in Crestfall.', 'place', 2, -5, false, false, NULL, NULL, false, NULL, NULL, NULL, 50),
                    ('zone:drowning-pits:exit:region:varenmark', 'zone:drowning-pits', 'RegionExit', 'varenmark', 'Road to Varenmark', 'The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here.', 'public', -6, 3, false, true, 'region:varenmark', 'region:varenmark', false, NULL, NULL, NULL, 500),
                    ('zone:drowning-pits:location:deepest-chamber', 'zone:drowning-pits', 'Location', 'deepest-chamber', 'The Deepest Chamber', 'The Deepest Chamber in the Drowning Pits. Hidden until discovered. Unlock: quest.', 'place', 4, 0, false, false, NULL, NULL, true, 'quest', 'deepest-chamber', NULL, 10),
                    ('zone:drowning-pits:location:flooded-workings', 'zone:drowning-pits', 'Location', 'flooded-workings', 'The Flooded Workings', 'The Flooded Workings in the Drowning Pits.', 'place', -2, 3, false, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:drowning-pits:location:pit-descent', 'zone:drowning-pits', 'Location', 'pit-descent', 'The Pit Descent', 'The Pit Descent in the Drowning Pits.', 'place', -2, -3, true, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:grevenmire:exit:region:varenmark', 'zone:grevenmire', 'RegionExit', 'varenmark', 'Road to Varenmark', 'The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here.', 'public', -6, 3, false, true, 'region:varenmark', 'region:varenmark', false, NULL, NULL, NULL, 500),
                    ('zone:grevenmire:exit:zone:ashlen-wood', 'zone:grevenmire', 'ZoneExit', 'ashlen-wood', 'Road to The Ashlen Wood', 'Old-growth forest south of Crestfall. The light is wrong here. Animals behave strangely and old clearings refuse to grow back.', 'exit_to_app', -6, -3, false, true, 'zone:ashlen-wood', 'zone:ashlen-wood:location:old-clearing', false, NULL, NULL, NULL, 510),
                    ('zone:grevenmire:exit:zone:crestfall', 'zone:grevenmire', 'ZoneExit', 'crestfall', 'Road to Crestfall', 'A prosperous crossroads market town where three old drove roads meet. Warm lanterns, merchant stalls, and the last comfortable beds for many miles.', 'exit_to_app', -2, -7, false, true, 'zone:crestfall', 'zone:crestfall:location:crestfall-square', false, NULL, NULL, NULL, 520),
                    ('zone:grevenmire:exit:zone:drowning-pits', 'zone:grevenmire', 'ZoneExit', 'drowning-pits', 'Road to The Drowning Pits', 'Subterranean chambers beneath Grevenmire, half-flooded and ancient. Whatever built this was not building for humans.', 'exit_to_app', 4, -5, false, true, 'zone:drowning-pits', 'zone:drowning-pits:location:pit-descent', false, NULL, NULL, NULL, 530),
                    ('zone:grevenmire:location:bone-hollow', 'zone:grevenmire', 'Location', 'bone-hollow', 'The Bone Hollow', 'The Bone Hollow in Grevenmire. Hidden until discovered. Unlock: skill_check_passive.', 'place', 4, 0, false, false, NULL, NULL, true, 'skill_check_passive', NULL, 8, 10),
                    ('zone:grevenmire:location:mire-crossing', 'zone:grevenmire', 'Location', 'mire-crossing', 'The Mire Crossing', 'The Mire Crossing in Grevenmire.', 'place', -2, 3, false, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:grevenmire:location:sunken-estate', 'zone:grevenmire', 'Location', 'sunken-estate', 'The Sunken Estate', 'The Sunken Estate in Grevenmire.', 'place', -2, -3, true, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:kaldrek-maw:exit:region:cinderplain', 'zone:kaldrek-maw', 'RegionExit', 'cinderplain', 'Road to Cinderplain', 'A scorched expanse of ash and cooled lava, where fire-touched creatures and those who work the heat stake their claim.', 'public', -6, 3, false, true, 'region:cinderplain', 'region:cinderplain', false, NULL, NULL, NULL, 500),
                    ('zone:kaldrek-maw:exit:zone:smoldering-reach', 'zone:kaldrek-maw', 'ZoneExit', 'smoldering-reach', 'Road to The Smoldering Reach', 'A cracked lava field where vents of superheated gas erupt without warning and heat-adapted predators hunt at dusk.', 'exit_to_app', -6, -3, false, true, 'zone:smoldering-reach', 'zone:smoldering-reach:location:pyreling-den', false, NULL, NULL, NULL, 510),
                    ('zone:kaldrek-maw:location:fire-ancients-chamber', 'zone:kaldrek-maw', 'Location', 'fire-ancients-chamber', 'The Fire-Ancient''s Chamber', 'The Fire-Ancient''s Chamber in the Maw.', 'place', 4, 0, false, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:kaldrek-maw:location:kaldreks-heart', 'zone:kaldrek-maw', 'Location', 'kaldreks-heart', 'The Maw''s Heart', 'The Maw''s Heart in the Maw. Hidden until discovered. Unlock: quest.', 'place', -2, 3, false, false, NULL, NULL, true, 'quest', 'kaldreks-heart', NULL, 20),
                    ('zone:kaldrek-maw:location:maw-descent', 'zone:kaldrek-maw', 'Location', 'maw-descent', 'The Maw Descent', 'The Maw Descent in the Maw.', 'place', -2, -3, true, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:pale-moor:exit:region:greymoor', 'zone:pale-moor', 'RegionExit', 'greymoor', 'Road to Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'public', -6, 3, false, true, 'region:greymoor', 'region:greymoor', false, NULL, NULL, NULL, 500),
                    ('zone:pale-moor:exit:region:saltcliff', 'zone:pale-moor', 'RegionExit', 'saltcliff', 'Road to Saltcliff', 'Sea cliffs battered by storm winds, home to sailors, smugglers, and the drowned remains of whatever stood here before them.', 'public', -6, -3, false, true, 'region:saltcliff', 'region:saltcliff', false, NULL, NULL, NULL, 510),
                    ('zone:pale-moor:exit:zone:aldenmere', 'zone:pale-moor', 'ZoneExit', 'aldenmere', 'Road to Aldenmere', 'A grey-stoned waytown built atop old foundations, known for its mead, its mercenaries, and its many secrets.', 'exit_to_app', -2, -7, false, true, 'zone:aldenmere', 'zone:aldenmere:location:ironhollow-keep', false, NULL, NULL, NULL, 520),
                    ('zone:pale-moor:exit:zone:soddenfen', 'zone:pale-moor', 'ZoneExit', 'soddenfen', 'Road to Soddenfen', 'A waterlogged fenland buzzing with plague insects and half-submerged ruins, avoided by all with good sense.', 'exit_to_app', 4, -5, false, true, 'zone:soddenfen', 'zone:soddenfen:location:fenland-crossing', false, NULL, NULL, NULL, 530),
                    ('zone:pale-moor:location:ashveil-highlands', 'zone:pale-moor', 'Location', 'ashveil-highlands', 'Ashveil Highlands', 'Ashveil Highlands in the Pale Moor.', 'place', 4, 0, false, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:pale-moor:location:moorstone-cairns', 'zone:pale-moor', 'Location', 'moorstone-cairns', 'The Moorstone Cairns', 'The Moorstone Cairns in the Pale Moor.', 'place', -2, 3, true, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:pale-moor:location:shifting-waymark', 'zone:pale-moor', 'Location', 'shifting-waymark', 'The Shifting Waymark', 'The Shifting Waymark in the Pale Moor. Hidden until discovered. Unlock: skill_check_passive.', 'place', -2, -3, false, false, NULL, NULL, true, 'skill_check_passive', NULL, 10, 30),
                    ('zone:playground:exit:region:varenmark', 'zone:playground', 'RegionExit', 'varenmark', 'Road to Varenmark', 'The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here.', 'public', 2, -17, false, true, 'region:varenmark', 'region:varenmark', false, NULL, NULL, NULL, 500),
                    ('zone:playground:location:playground-clearing', 'zone:playground', 'Location', 'playground-clearing', 'Dev Clearing', 'Dev Clearing in Dev Playground.', 'place', 13, 0, false, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:playground:location:playground-dungeon-gate', 'zone:playground', 'Location', 'playground-dungeon-gate', 'Dev Dungeon Gate', 'Dev Dungeon Gate in Dev Playground.', 'place', 12, 6, false, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:playground:location:playground-forge', 'zone:playground', 'Location', 'playground-forge', 'Dev Forge', 'Dev Forge in Dev Playground.', 'place', 7, 11, false, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:playground:location:playground-grove', 'zone:playground', 'Location', 'playground-grove', 'Dev Grove', 'Dev Grove in Dev Playground.', 'place', 2, 13, false, false, NULL, NULL, false, NULL, NULL, NULL, 40),
                    ('zone:playground:location:playground-hidden-achievement', 'zone:playground', 'Location', 'playground-hidden-achievement', 'Hidden: Achievement', 'Hidden: Achievement in Dev Playground. Hidden until discovered. Unlock: achievement.', 'place', -5, 12, false, false, NULL, NULL, true, 'achievement', 'dev-achieve', NULL, 50),
                    ('zone:playground:location:playground-hidden-active', 'zone:playground', 'Location', 'playground-hidden-active', 'Hidden: Active Skill Check', 'Hidden: Active Skill Check in Dev Playground. Hidden until discovered. Unlock: skill_check_active.', 'place', -10, 9, false, false, NULL, NULL, true, 'skill_check_active', 'perception', 8, 60),
                    ('zone:playground:location:playground-hidden-item', 'zone:playground', 'Location', 'playground-hidden-item', 'Hidden: Item Check', 'Hidden: Item Check in Dev Playground. Hidden until discovered. Unlock: item.', 'place', -13, 3, false, false, NULL, NULL, true, 'item', 'skeleton-key', NULL, 70),
                    ('zone:playground:location:playground-hidden-quest', 'zone:playground', 'Location', 'playground-hidden-quest', 'Hidden: Quest Gate', 'Hidden: Quest Gate in Dev Playground. Hidden until discovered. Unlock: quest.', 'place', -13, -3, false, false, NULL, NULL, true, 'quest', 'dev-quest', NULL, 80),
                    ('zone:playground:location:playground-hidden-skill', 'zone:playground', 'Location', 'playground-hidden-skill', 'Hidden: Passive Skill Check', 'Hidden: Passive Skill Check in Dev Playground. Hidden until discovered. Unlock: skill_check_passive.', 'place', -10, -9, false, false, NULL, NULL, true, 'skill_check_passive', NULL, 5, 90),
                    ('zone:playground:location:playground-npc-hall', 'zone:playground', 'Location', 'playground-npc-hall', 'Dev NPC Hall', 'Dev NPC Hall in Dev Playground.', 'place', -5, -12, false, false, NULL, NULL, false, NULL, NULL, NULL, 100),
                    ('zone:playground:location:playground-shop', 'zone:playground', 'Location', 'playground-shop', 'Dev Shop', 'Dev Shop in Dev Playground.', 'place', 2, -13, false, false, NULL, NULL, false, NULL, NULL, NULL, 110),
                    ('zone:playground:location:playground-square', 'zone:playground', 'Location', 'playground-square', 'Dev Square', 'Dev Square in Dev Playground.', 'place', 7, -11, true, false, NULL, NULL, false, NULL, NULL, NULL, 120),
                    ('zone:playground:location:playground-tavern', 'zone:playground', 'Location', 'playground-tavern', 'Dev Tavern', 'Dev Tavern in Dev Playground.', 'place', 12, -6, false, false, NULL, NULL, false, NULL, NULL, NULL, 130),
                    ('zone:saltcliff-heights:exit:region:saltcliff', 'zone:saltcliff-heights', 'RegionExit', 'saltcliff', 'Road to Saltcliff', 'Sea cliffs battered by storm winds, home to sailors, smugglers, and the drowned remains of whatever stood here before them.', 'public', -6, 3, false, true, 'region:saltcliff', 'region:saltcliff', false, NULL, NULL, NULL, 500),
                    ('zone:saltcliff-heights:exit:zone:tolvaren', 'zone:saltcliff-heights', 'ZoneExit', 'tolvaren', 'Road to Tolvaren', 'A salt-caked port city clinging to the cliff face, its harbour full of storm-worn ships and bold-faced traders.', 'exit_to_app', -6, -3, false, true, 'zone:tolvaren', 'zone:tolvaren:location:tolvaren-harbour', false, NULL, NULL, NULL, 510),
                    ('zone:saltcliff-heights:location:clifftop-ruins', 'zone:saltcliff-heights', 'Location', 'clifftop-ruins', 'The Clifftop Ruins', 'The Clifftop Ruins in the Saltcliff Heights.', 'place', 4, 0, true, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:saltcliff-heights:location:gull-rider-camp', 'zone:saltcliff-heights', 'Location', 'gull-rider-camp', 'Gull-Rider Camp', 'Gull-Rider Camp in the Saltcliff Heights.', 'place', -2, 3, false, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:saltcliff-heights:location:storm-watch-peak', 'zone:saltcliff-heights', 'Location', 'storm-watch-peak', 'Storm-Watch Peak', 'Storm-Watch Peak in the Saltcliff Heights. Hidden until discovered. Unlock: achievement.', 'place', -2, -3, false, false, NULL, NULL, true, 'achievement', 'storm-watch-peak', NULL, 30),
                    ('zone:skarhold:exit:region:cinderplain', 'zone:skarhold', 'RegionExit', 'cinderplain', 'Road to Cinderplain', 'A scorched expanse of ash and cooled lava, where fire-touched creatures and those who work the heat stake their claim.', 'public', -6, 3, false, true, 'region:cinderplain', 'region:cinderplain', false, NULL, NULL, NULL, 500),
                    ('zone:skarhold:exit:zone:ashfields', 'zone:skarhold', 'ZoneExit', 'ashfields', 'Road to The Ashfields', 'Grey ash plains stretching to the horizon, dotted with fused obsidian trees and the scorched skulls of fallen armies.', 'exit_to_app', -6, -3, false, true, 'zone:ashfields', 'zone:ashfields:location:obsidian-grove', false, NULL, NULL, NULL, 510),
                    ('zone:skarhold:location:ashbrand-lodge', 'zone:skarhold', 'Location', 'ashbrand-lodge', 'The Ashbrand Lodge', 'The Ashbrand Lodge in Skarhold.', 'place', 4, 0, false, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:skarhold:location:caldera-market', 'zone:skarhold', 'Location', 'caldera-market', 'Caldera Market', 'Caldera Market in Skarhold.', 'place', -2, 3, false, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:skarhold:location:forge-quarter', 'zone:skarhold', 'Location', 'forge-quarter', 'The Forge Quarter', 'The Forge Quarter in Skarhold.', 'place', -2, -3, true, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:smoldering-reach:exit:region:cinderplain', 'zone:smoldering-reach', 'RegionExit', 'cinderplain', 'Road to Cinderplain', 'A scorched expanse of ash and cooled lava, where fire-touched creatures and those who work the heat stake their claim.', 'public', -6, 3, false, true, 'region:cinderplain', 'region:cinderplain', false, NULL, NULL, NULL, 500),
                    ('zone:smoldering-reach:exit:zone:kaldrek-maw', 'zone:smoldering-reach', 'ZoneExit', 'kaldrek-maw', 'Road to The Maw', 'A vast volcanic vent complex, lair of a fire-bound ancient and the final test of the worthy.', 'exit_to_app', -6, -3, false, true, 'zone:kaldrek-maw', 'zone:kaldrek-maw:location:maw-descent', false, NULL, NULL, NULL, 510),
                    ('zone:smoldering-reach:location:lava-bridge', 'zone:smoldering-reach', 'Location', 'lava-bridge', 'The Lava Bridge', 'The Lava Bridge in the Smoldering Reach. Hidden until discovered. Unlock: skill_check_active.', 'place', 4, 0, false, false, NULL, NULL, true, 'skill_check_active', NULL, 18, 10),
                    ('zone:smoldering-reach:location:pyreling-den', 'zone:smoldering-reach', 'Location', 'pyreling-den', 'The Pyreling Den', 'The Pyreling Den in the Smoldering Reach.', 'place', -2, 3, true, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:smoldering-reach:location:vent-fields', 'zone:smoldering-reach', 'Location', 'vent-fields', 'The Vent Fields', 'The Vent Fields in the Smoldering Reach.', 'place', -2, -3, false, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:soddenfen:exit:region:greymoor', 'zone:soddenfen', 'RegionExit', 'greymoor', 'Road to Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'public', -3, 5, false, true, 'region:greymoor', 'region:greymoor', false, NULL, NULL, NULL, 500),
                    ('zone:soddenfen:exit:zone:pale-moor', 'zone:soddenfen', 'ZoneExit', 'pale-moor', 'Road to The Pale Moor', 'Endless fog-blanketed moors where waymarks shift overnight and travellers learn quickly to trust local guides.', 'exit_to_app', -6, 0, false, true, 'zone:pale-moor', 'zone:pale-moor:location:moorstone-cairns', false, NULL, NULL, NULL, 510),
                    ('zone:soddenfen:location:fenland-crossing', 'zone:soddenfen', 'Location', 'fenland-crossing', 'Fenland Crossing', 'Fenland Crossing in Soddenfen.', 'place', 4, 0, true, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:soddenfen:location:submerged-ruins', 'zone:soddenfen', 'Location', 'submerged-ruins', 'The Submerged Ruins', 'The Submerged Ruins in Soddenfen. Hidden until discovered. Unlock: skill_check_active.', 'place', -4, 0, false, false, NULL, NULL, true, 'skill_check_active', NULL, 12, 20),
                    ('zone:sunken-name:exit:region:greymoor', 'zone:sunken-name', 'RegionExit', 'greymoor', 'Road to Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'public', -6, -3, false, true, 'region:greymoor', 'region:greymoor', false, NULL, NULL, NULL, 510),
                    ('zone:sunken-name:exit:region:saltcliff', 'zone:sunken-name', 'RegionExit', 'saltcliff', 'Road to Saltcliff', 'Sea cliffs battered by storm winds, home to sailors, smugglers, and the drowned remains of whatever stood here before them.', 'public', -6, 3, false, true, 'region:saltcliff', 'region:saltcliff', false, NULL, NULL, NULL, 500),
                    ('zone:sunken-name:location:drowned-threshold', 'zone:sunken-name', 'Location', 'drowned-threshold', 'The Drowned Threshold', 'The Drowned Threshold in the Sunken Name.', 'place', 4, 0, true, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:sunken-name:location:flooded-throne-room', 'zone:sunken-name', 'Location', 'flooded-throne-room', 'The Flooded Throne Room', 'The Flooded Throne Room in the Sunken Name.', 'place', -2, 3, false, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:sunken-name:location:tidelocked-vault', 'zone:sunken-name', 'Location', 'tidelocked-vault', 'The Tidelocked Vault', 'The Tidelocked Vault in the Sunken Name. Hidden until discovered. Unlock: quest.', 'place', -2, -3, false, false, NULL, NULL, true, 'quest', 'tidelocked-vault', NULL, 30),
                    ('zone:the-droveway:exit:region:greymoor', 'zone:the-droveway', 'RegionExit', 'greymoor', 'Road to Greymoor', 'Fog-wreathed highlands where ancient burial mounds dot the heather and wandering spirits trouble the living.', 'public', 4, -5, false, true, 'region:greymoor', 'region:greymoor', false, NULL, NULL, NULL, 530),
                    ('zone:the-droveway:exit:region:varenmark', 'zone:the-droveway', 'RegionExit', 'varenmark', 'Road to Varenmark', 'The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here.', 'public', -6, 3, false, true, 'region:varenmark', 'region:varenmark', false, NULL, NULL, NULL, 500),
                    ('zone:the-droveway:exit:zone:ashlen-wood', 'zone:the-droveway', 'ZoneExit', 'ashlen-wood', 'Road to The Ashlen Wood', 'Old-growth forest south of Crestfall. The light is wrong here. Animals behave strangely and old clearings refuse to grow back.', 'exit_to_app', -2, -7, false, true, 'zone:ashlen-wood', 'zone:ashlen-wood:location:old-clearing', false, NULL, NULL, NULL, 520),
                    ('zone:the-droveway:exit:zone:crestfall', 'zone:the-droveway', 'ZoneExit', 'crestfall', 'Road to Crestfall', 'A prosperous crossroads market town where three old drove roads meet. Warm lanterns, merchant stalls, and the last comfortable beds for many miles.', 'exit_to_app', 7, 0, false, true, 'zone:crestfall', 'zone:crestfall:location:crestfall-square', false, NULL, NULL, NULL, 540),
                    ('zone:the-droveway:exit:zone:the-halrow', 'zone:the-droveway', 'ZoneExit', 'the-halrow', 'Road to The Halrow', 'A buried estate at the end of the Droveway, walls still standing but roof long collapsed. Something has lived in the cellars for a very long time.', 'exit_to_app', -6, -3, false, true, 'zone:the-halrow', 'zone:the-halrow:location:halrow-threshold', false, NULL, NULL, NULL, 510),
                    ('zone:the-droveway:location:drove-road', 'zone:the-droveway', 'Location', 'drove-road', 'The Drove Road', 'The Drove Road in the Droveway.', 'place', 4, 0, false, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:the-droveway:location:sunken-fields', 'zone:the-droveway', 'Location', 'sunken-fields', 'The Sunken Fields', 'The Sunken Fields in the Droveway. Hidden until discovered. Unlock: skill_check_passive.', 'place', -2, 3, false, false, NULL, NULL, true, 'skill_check_passive', NULL, 5, 20),
                    ('zone:the-droveway:location:weathered-waypost', 'zone:the-droveway', 'Location', 'weathered-waypost', 'The Weathered Waypost', 'The Weathered Waypost in the Droveway.', 'place', -2, -3, true, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:the-halrow:exit:region:varenmark', 'zone:the-halrow', 'RegionExit', 'varenmark', 'Road to Varenmark', 'The oldest settled march in the lowlands. Farmsteads, drove roads and market crossings gave way to wilder land. Whatever was here before the settlers is still here.', 'public', -6, 3, false, true, 'region:varenmark', 'region:varenmark', false, NULL, NULL, NULL, 500),
                    ('zone:the-halrow:location:collapsed-vault', 'zone:the-halrow', 'Location', 'collapsed-vault', 'The Collapsed Vault', 'The Collapsed Vault in the Halrow. Hidden until discovered. Unlock: quest.', 'place', 4, 0, false, false, NULL, NULL, true, 'quest', 'collapsed-vault', NULL, 10),
                    ('zone:the-halrow:location:halrow-threshold', 'zone:the-halrow', 'Location', 'halrow-threshold', 'The Halrow Threshold', 'The Halrow Threshold in the Halrow.', 'place', -2, 3, true, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:the-halrow:location:rootbound-cellars', 'zone:the-halrow', 'Location', 'rootbound-cellars', 'The Rootbound Cellars', 'The Rootbound Cellars in the Halrow.', 'place', -2, -3, false, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:tidewrack-flats:exit:region:saltcliff', 'zone:tidewrack-flats', 'RegionExit', 'saltcliff', 'Road to Saltcliff', 'Sea cliffs battered by storm winds, home to sailors, smugglers, and the drowned remains of whatever stood here before them.', 'public', -6, 3, false, true, 'region:saltcliff', 'region:saltcliff', false, NULL, NULL, NULL, 500),
                    ('zone:tidewrack-flats:exit:zone:tolvaren', 'zone:tidewrack-flats', 'ZoneExit', 'tolvaren', 'Road to Tolvaren', 'A salt-caked port city clinging to the cliff face, its harbour full of storm-worn ships and bold-faced traders.', 'exit_to_app', -6, -3, false, true, 'zone:tolvaren', 'zone:tolvaren:location:tolvaren-harbour', false, NULL, NULL, NULL, 510),
                    ('zone:tidewrack-flats:location:bone-strand', 'zone:tidewrack-flats', 'Location', 'bone-strand', 'The Bone Strand', 'The Bone Strand in the Tidewrack Flats.', 'place', 4, 0, true, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:tidewrack-flats:location:tidal-grotto', 'zone:tidewrack-flats', 'Location', 'tidal-grotto', 'The Tidal Grotto', 'The Tidal Grotto in the Tidewrack Flats. Hidden until discovered. Unlock: skill_check_active.', 'place', -2, 3, false, false, NULL, NULL, true, 'skill_check_active', NULL, 14, 20),
                    ('zone:tidewrack-flats:location:wrack-shore', 'zone:tidewrack-flats', 'Location', 'wrack-shore', 'Wrack Shore', 'Wrack Shore in the Tidewrack Flats.', 'place', -2, -3, false, false, NULL, NULL, false, NULL, NULL, NULL, 30),
                    ('zone:tolvaren:exit:region:saltcliff', 'zone:tolvaren', 'RegionExit', 'saltcliff', 'Road to Saltcliff', 'Sea cliffs battered by storm winds, home to sailors, smugglers, and the drowned remains of whatever stood here before them.', 'public', -6, 3, false, true, 'region:saltcliff', 'region:saltcliff', false, NULL, NULL, NULL, 500),
                    ('zone:tolvaren:exit:zone:saltcliff-heights', 'zone:tolvaren', 'ZoneExit', 'saltcliff-heights', 'Road to The Saltcliff Heights', 'Wind-blasted clifftops above a sea that never settles, dotted with lighthouse ruins and contested by rival gull-rider clans.', 'exit_to_app', -6, -3, false, true, 'zone:saltcliff-heights', 'zone:saltcliff-heights:location:clifftop-ruins', false, NULL, NULL, NULL, 510),
                    ('zone:tolvaren:exit:zone:sunken-name', 'zone:tolvaren', 'ZoneExit', 'sunken-name', 'Road to The Sunken Name', 'The drowned heart of a city no surviving record names, now a flooded ruin accessible only to the brave and the waterproofed.', 'exit_to_app', -2, -7, false, true, 'zone:sunken-name', 'zone:sunken-name:location:drowned-threshold', false, NULL, NULL, NULL, 520),
                    ('zone:tolvaren:exit:zone:tidewrack-flats', 'zone:tolvaren', 'ZoneExit', 'tidewrack-flats', 'Road to The Tidewrack Flats', 'Tide-scoured mudflats littered with shipwreck timber and kelp-draped bones, hunted by scavengers and wading predators.', 'exit_to_app', 4, -5, false, true, 'zone:tidewrack-flats', 'zone:tidewrack-flats:location:bone-strand', false, NULL, NULL, NULL, 530),
                    ('zone:tolvaren:location:cliff-road-market', 'zone:tolvaren', 'Location', 'cliff-road-market', 'Cliff Road Market', 'Cliff Road Market in Tolvaren.', 'place', 4, 0, false, false, NULL, NULL, false, NULL, NULL, NULL, 10),
                    ('zone:tolvaren:location:saltcrow-inn', 'zone:tolvaren', 'Location', 'saltcrow-inn', 'The Saltcrow Inn', 'The Saltcrow Inn in Tolvaren.', 'place', -2, 3, false, false, NULL, NULL, false, NULL, NULL, NULL, 20),
                    ('zone:tolvaren:location:tolvaren-harbour', 'zone:tolvaren', 'Location', 'tolvaren-harbour', 'Tolvaren Harbour', 'Tolvaren Harbour in Tolvaren.', 'place', -2, -3, true, false, NULL, NULL, false, NULL, NULL, NULL, 30);

                CREATE TEMP TABLE _redrive_edges (
                    "Id" uuid PRIMARY KEY,
                    "MapId" text NOT NULL,
                    "FromNodeId" text NOT NULL,
                    "ToNodeId" text NOT NULL,
                    "Direction" text NOT NULL,
                    "EdgeType" text NOT NULL,
                    "Label" text,
                    "IsTraversable" boolean NOT NULL,
                    "IsHidden" boolean NOT NULL
                ) ON COMMIT DROP;

                INSERT INTO _redrive_edges (
                    "Id", "MapId", "FromNodeId", "ToNodeId", "Direction", "EdgeType", "Label",
                    "IsTraversable", "IsHidden") VALUES
                    ('64272206-8b23-4d19-a6e3-c1a41aac5b43', 'region:cinderplain', 'region:cinderplain', 'region:cinderplain:zone:ashfields', 'East', 'Walk', NULL, true, false),
                    ('333d0cc5-019c-4109-b496-a24b76d7657f', 'region:cinderplain', 'region:cinderplain', 'region:cinderplain:exit:greymoor', 'South', 'ExitToRegion', NULL, true, false),
                    ('a37bf5a9-a708-4df5-8728-d582100d1564', 'region:cinderplain', 'region:cinderplain:exit:greymoor', 'region:cinderplain', 'East', 'ExitToRegion', NULL, true, false),
                    ('6a69d334-441a-402e-99f3-f6a12a97fe78', 'region:cinderplain', 'region:cinderplain:zone:ashfields', 'region:cinderplain', 'East', 'Walk', NULL, true, false),
                    ('4719efa2-b379-47a6-a099-bdabc95da2f4', 'region:cinderplain', 'region:cinderplain:zone:ashfields', 'region:cinderplain:zone:kaldrek-maw', 'South', 'Walk', NULL, true, false),
                    ('ec5642db-4276-4057-a0cc-e2275b8d6f69', 'region:cinderplain', 'region:cinderplain:zone:kaldrek-maw', 'region:cinderplain:zone:ashfields', 'East', 'Walk', NULL, true, false),
                    ('3fc9074b-9805-4e8d-983f-e8a5e928f73c', 'region:cinderplain', 'region:cinderplain:zone:kaldrek-maw', 'region:cinderplain:zone:skarhold', 'South', 'Walk', NULL, true, false),
                    ('bbc295bb-5556-4e7f-8f02-5f46adc1285a', 'region:cinderplain', 'region:cinderplain:zone:skarhold', 'region:cinderplain:zone:kaldrek-maw', 'East', 'Walk', NULL, true, false),
                    ('c73ffb2d-328a-439d-bc84-9e555f08d4ca', 'region:cinderplain', 'region:cinderplain:zone:skarhold', 'region:cinderplain:zone:smoldering-reach', 'South', 'Walk', NULL, true, false),
                    ('015cf49c-4f3d-4c30-896e-a26e2a38b98b', 'region:cinderplain', 'region:cinderplain:zone:smoldering-reach', 'region:cinderplain:zone:skarhold', 'East', 'Walk', NULL, true, false),
                    ('66f78dd7-2827-42e3-a247-e739a1feebde', 'region:greymoor', 'region:greymoor', 'region:greymoor:zone:aldenmere', 'East', 'Walk', NULL, true, false),
                    ('6c3d8ca1-e7d0-42e6-bd3b-615834541a88', 'region:greymoor', 'region:greymoor', 'region:greymoor:exit:varenmark', 'North', 'ExitToRegion', NULL, true, false),
                    ('44a61a9c-3556-4b7f-9696-6495593fa38c', 'region:greymoor', 'region:greymoor', 'region:greymoor:exit:cinderplain', 'South', 'ExitToRegion', NULL, true, false),
                    ('0532f7b2-01f7-4a63-a429-a9696e0b262f', 'region:greymoor', 'region:greymoor', 'region:greymoor:exit:saltcliff', 'West', 'ExitToRegion', NULL, true, false),
                    ('1bdcb021-0623-4802-845b-6edd66c5799b', 'region:greymoor', 'region:greymoor:exit:cinderplain', 'region:greymoor', 'East', 'ExitToRegion', NULL, true, false),
                    ('119c3061-b535-4eb9-bac0-d23591da29c0', 'region:greymoor', 'region:greymoor:exit:saltcliff', 'region:greymoor', 'East', 'ExitToRegion', NULL, true, false),
                    ('3aeb5582-73ec-48c1-a1fc-eddd68c5c074', 'region:greymoor', 'region:greymoor:exit:varenmark', 'region:greymoor', 'East', 'ExitToRegion', NULL, true, false),
                    ('08d585d3-a0b7-4a09-a460-abb43505616e', 'region:greymoor', 'region:greymoor:zone:aldenmere', 'region:greymoor', 'East', 'Walk', NULL, true, false),
                    ('cf28b616-667b-4a2e-a3c4-8c6c033a5a9a', 'region:greymoor', 'region:greymoor:zone:aldenmere', 'region:greymoor:zone:barrow-deeps', 'South', 'Walk', NULL, true, false),
                    ('f830407b-2b68-4c08-8331-bf3889edf3aa', 'region:greymoor', 'region:greymoor:zone:barrow-deeps', 'region:greymoor:zone:aldenmere', 'East', 'Walk', NULL, true, false),
                    ('d26fffc0-0554-4f60-88ba-3548a97461d3', 'region:greymoor', 'region:greymoor:zone:barrow-deeps', 'region:greymoor:zone:pale-moor', 'South', 'Walk', NULL, true, false),
                    ('43d12cf0-eb9e-4b51-b926-efacba0b108c', 'region:greymoor', 'region:greymoor:zone:pale-moor', 'region:greymoor:zone:barrow-deeps', 'East', 'Walk', NULL, true, false),
                    ('bfb10c00-da73-4933-9131-a89e44c3e188', 'region:greymoor', 'region:greymoor:zone:pale-moor', 'region:greymoor:zone:soddenfen', 'South', 'Walk', NULL, true, false),
                    ('d5e6f7bf-025d-4cf7-b856-b4f3d66d0155', 'region:greymoor', 'region:greymoor:zone:soddenfen', 'region:greymoor:zone:pale-moor', 'East', 'Walk', NULL, true, false),
                    ('4cef508b-22be-4666-9133-9a8e8a3aec01', 'region:saltcliff', 'region:saltcliff', 'region:saltcliff:zone:saltcliff-heights', 'East', 'Walk', NULL, true, false),
                    ('78270c80-1a09-4887-b7b8-e69721ab6b39', 'region:saltcliff', 'region:saltcliff', 'region:saltcliff:exit:greymoor', 'South', 'ExitToRegion', NULL, true, false),
                    ('8ba93d08-5846-4cb7-b8a0-233d146e2118', 'region:saltcliff', 'region:saltcliff:exit:greymoor', 'region:saltcliff', 'East', 'ExitToRegion', NULL, true, false),
                    ('c31359a3-ee20-475b-b676-cd5062fc492a', 'region:saltcliff', 'region:saltcliff:zone:saltcliff-heights', 'region:saltcliff', 'East', 'Walk', NULL, true, false),
                    ('dfcc0c3c-344a-43f2-a837-ed8f1c0ca8cd', 'region:saltcliff', 'region:saltcliff:zone:saltcliff-heights', 'region:saltcliff:zone:sunken-name', 'South', 'Walk', NULL, true, false),
                    ('84fcca35-d7e7-4a0a-a3a3-fe9cab7edccc', 'region:saltcliff', 'region:saltcliff:zone:sunken-name', 'region:saltcliff:zone:saltcliff-heights', 'East', 'Walk', NULL, true, false),
                    ('160eaad2-6dba-41fb-8e7b-445fd529004f', 'region:saltcliff', 'region:saltcliff:zone:sunken-name', 'region:saltcliff:zone:tidewrack-flats', 'South', 'Walk', NULL, true, false),
                    ('87cdb61e-5c83-4e1f-9b2a-11f741e2065b', 'region:saltcliff', 'region:saltcliff:zone:tidewrack-flats', 'region:saltcliff:zone:sunken-name', 'East', 'Walk', NULL, true, false),
                    ('6f45b398-12c7-4193-95f9-0a2b167f6524', 'region:saltcliff', 'region:saltcliff:zone:tidewrack-flats', 'region:saltcliff:zone:tolvaren', 'South', 'Walk', NULL, true, false),
                    ('14a5a06c-3845-4d32-8a4b-fd59b3c55178', 'region:saltcliff', 'region:saltcliff:zone:tolvaren', 'region:saltcliff:zone:tidewrack-flats', 'East', 'Walk', NULL, true, false),
                    ('15ab574f-6349-40e9-a7d6-bfb5efef3214', 'region:varenmark', 'region:varenmark', 'region:varenmark:zone:ashlen-wood', 'East', 'Walk', NULL, true, false),
                    ('c6568b4b-960d-4563-bcd5-ca37973f958e', 'region:varenmark', 'region:varenmark', 'region:varenmark:exit:greymoor', 'South', 'ExitToRegion', NULL, true, false),
                    ('d5278abb-85ed-417f-9729-ab905ac805e5', 'region:varenmark', 'region:varenmark:exit:greymoor', 'region:varenmark', 'East', 'ExitToRegion', NULL, true, false),
                    ('d43392ca-2221-4672-bd2b-74c2b4a5aa84', 'region:varenmark', 'region:varenmark:zone:ashlen-wood', 'region:varenmark', 'East', 'Walk', NULL, true, false),
                    ('688df7d6-0d1b-4673-a1fb-dd09b62661b3', 'region:varenmark', 'region:varenmark:zone:ashlen-wood', 'region:varenmark:zone:crestfall', 'South', 'Walk', NULL, true, false),
                    ('071ebeba-7a35-4ad4-8eca-29b99aa1ee5d', 'region:varenmark', 'region:varenmark:zone:crestfall', 'region:varenmark:zone:ashlen-wood', 'East', 'Walk', NULL, true, false),
                    ('6879a990-f903-4eaf-b5f7-ec0d661beab0', 'region:varenmark', 'region:varenmark:zone:crestfall', 'region:varenmark:zone:drowning-pits', 'South', 'Walk', NULL, true, false),
                    ('4a842bb6-be2d-44ed-8c92-2ed273303bf0', 'region:varenmark', 'region:varenmark:zone:drowning-pits', 'region:varenmark:zone:crestfall', 'East', 'Walk', NULL, true, false),
                    ('e0d5d2db-2c0d-461f-8cc4-e85b17a148cb', 'region:varenmark', 'region:varenmark:zone:drowning-pits', 'region:varenmark:zone:grevenmire', 'South', 'Walk', NULL, true, false),
                    ('c81613ae-eff5-4d29-b949-b0fd365469ae', 'region:varenmark', 'region:varenmark:zone:grevenmire', 'region:varenmark:zone:drowning-pits', 'East', 'Walk', NULL, true, false),
                    ('9d6405f6-8f83-4301-bcfb-882d3f25e91d', 'region:varenmark', 'region:varenmark:zone:grevenmire', 'region:varenmark:zone:the-droveway', 'South', 'Walk', NULL, true, false),
                    ('451857fd-0694-42ad-bee3-d6209d3b504d', 'region:varenmark', 'region:varenmark:zone:the-droveway', 'region:varenmark:zone:grevenmire', 'East', 'Walk', NULL, true, false),
                    ('eda6e888-b5b6-4209-80cd-1fc8a06f6014', 'region:varenmark', 'region:varenmark:zone:the-droveway', 'region:varenmark:zone:the-halrow', 'South', 'Walk', NULL, true, false),
                    ('637cc7c2-107c-406c-bf4c-13dc49c60f00', 'region:varenmark', 'region:varenmark:zone:the-halrow', 'region:varenmark:zone:the-droveway', 'East', 'Walk', NULL, true, false),
                    ('008d2c2b-0de2-45c3-8d8c-fba2213d5ca0', 'zone:aldenmere', 'zone:aldenmere:location:aldenmere-marketplace', 'zone:aldenmere:exit:zone:barrow-deeps', 'East', 'ExitToZone', NULL, true, false),
                    ('349e3279-b5d4-4bdb-9ceb-2bdb9b00cd8f', 'zone:aldenmere', 'zone:aldenmere:location:aldenmere-marketplace', 'zone:aldenmere:location:ironhollow-keep', 'North', 'Walk', NULL, true, false),
                    ('8d18a58b-1c0b-4741-a4ab-603457a3bd46', 'zone:aldenmere', 'zone:aldenmere:location:aldenmere-marketplace', 'zone:aldenmere:exit:zone:pale-moor', 'South', 'ExitToZone', NULL, true, false),
                    ('27e7037d-ac64-4836-9d6a-ade201f20fc2', 'zone:aldenmere', 'zone:aldenmere:location:aldenmere-marketplace', 'zone:aldenmere:location:grey-cup', 'West', 'Walk', NULL, true, false),
                    ('f6e89cb4-dd84-40bb-88a5-92c5954c8942', 'zone:aldenmere', 'zone:aldenmere:location:grey-cup', 'zone:aldenmere:location:aldenmere-marketplace', 'East', 'Walk', NULL, true, false),
                    ('f82ea2dd-d88a-4d62-a91b-0da6039089e8', 'zone:aldenmere', 'zone:aldenmere:location:ironhollow-keep', 'zone:aldenmere:exit:region:varenmark', 'East', 'ExitToRegion', NULL, true, false),
                    ('48e4558a-a22d-4863-9b9f-1ff7a066a30d', 'zone:aldenmere', 'zone:aldenmere:location:ironhollow-keep', 'zone:aldenmere:location:aldenmere-marketplace', 'South', 'Walk', NULL, true, false),
                    ('f4757c3d-2fe5-4d33-902f-cc90ff2fc734', 'zone:aldenmere', 'zone:aldenmere:location:ironhollow-keep', 'zone:aldenmere:exit:region:greymoor', 'West', 'ExitToRegion', NULL, true, false),
                    ('53df6af9-4a25-49bf-ae9d-c628e274e2f1', 'zone:ashfields', 'zone:ashfields:location:ash-shrine', 'zone:ashfields:location:obsidian-grove', 'East', 'Walk', NULL, true, false),
                    ('4b9e3f20-1845-4ad8-bb12-aef65c301284', 'zone:ashfields', 'zone:ashfields:location:obsidian-grove', 'zone:ashfields:location:ash-shrine', 'East', 'Walk', NULL, true, false),
                    ('96f0db9f-e43d-467d-8960-a08efa5f6d20', 'zone:ashfields', 'zone:ashfields:location:obsidian-grove', 'zone:ashfields:location:scorched-battlefield', 'South', 'Walk', NULL, true, false),
                    ('23d5ccd8-710d-437b-8361-7c921e0908da', 'zone:ashfields', 'zone:ashfields:location:obsidian-grove', 'zone:ashfields:exit:region:cinderplain', 'West', 'ExitToRegion', NULL, true, false),
                    ('464f96ab-6f49-4baa-9d80-ec4db5e8a388', 'zone:ashfields', 'zone:ashfields:location:scorched-battlefield', 'zone:ashfields:exit:region:greymoor', 'East', 'ExitToRegion', NULL, true, false),
                    ('8d7627da-6a4e-42c7-b18f-9ca398ab9f74', 'zone:ashfields', 'zone:ashfields:location:scorched-battlefield', 'zone:ashfields:location:obsidian-grove', 'North', 'Walk', NULL, true, false),
                    ('95c61bf6-6af1-4a4d-9706-e599098ab023', 'zone:ashfields', 'zone:ashfields:location:scorched-battlefield', 'zone:ashfields:exit:zone:skarhold', 'South', 'ExitToZone', NULL, true, false),
                    ('82906191-c14a-4500-8dc7-85ff6862c224', 'zone:ashfields', 'zone:ashfields:location:scorched-battlefield', 'zone:ashfields:exit:zone:smoldering-reach', 'West', 'ExitToZone', NULL, true, false),
                    ('3c7ea8d1-241a-4358-8052-2a741c673fb1', 'zone:ashlen-wood', 'zone:ashlen-wood:location:old-clearing', 'zone:ashlen-wood:exit:zone:grevenmire', 'East', 'ExitToZone', NULL, true, false),
                    ('f1122299-a352-43c2-9bb9-dfe0c0da34c6', 'zone:ashlen-wood', 'zone:ashlen-wood:location:old-clearing', 'zone:ashlen-wood:location:wood-road', 'South', 'Walk', NULL, true, false),
                    ('58853013-ded8-4e51-96df-2eb59699ead0', 'zone:ashlen-wood', 'zone:ashlen-wood:location:old-clearing', 'zone:ashlen-wood:exit:region:varenmark', 'West', 'ExitToRegion', NULL, true, false),
                    ('97d22d4c-368e-49bf-904c-8abea7e8c9f5', 'zone:ashlen-wood', 'zone:ashlen-wood:location:strangled-oak', 'zone:ashlen-wood:exit:zone:the-droveway', 'East', 'ExitToZone', NULL, true, false),
                    ('a203e923-2cb1-49fd-b4fa-2be03abab402', 'zone:ashlen-wood', 'zone:ashlen-wood:location:strangled-oak', 'zone:ashlen-wood:location:wood-road', 'South', 'Walk', NULL, true, false),
                    ('b060bf58-d145-496a-8957-72545bfa5534', 'zone:ashlen-wood', 'zone:ashlen-wood:location:wood-road', 'zone:ashlen-wood:exit:zone:crestfall', 'East', 'ExitToZone', NULL, true, false),
                    ('74fb7ef0-9adb-4249-83df-96edcf4f7a5a', 'zone:ashlen-wood', 'zone:ashlen-wood:location:wood-road', 'zone:ashlen-wood:location:old-clearing', 'South', 'Walk', NULL, true, false),
                    ('95399cc7-e5ce-4797-aed1-f2fca3f8b893', 'zone:ashlen-wood', 'zone:ashlen-wood:location:wood-road', 'zone:ashlen-wood:location:strangled-oak', 'West', 'Walk', NULL, true, false),
                    ('cc896d31-9ba5-4b6e-b074-e2b8c249d446', 'zone:barrow-deeps', 'zone:barrow-deeps:location:ancestor-vault', 'zone:barrow-deeps:exit:region:cinderplain', 'East', 'ExitToRegion', NULL, true, false),
                    ('47ede219-5817-40b2-88e8-9f48a7989d6d', 'zone:barrow-deeps', 'zone:barrow-deeps:location:ancestor-vault', 'zone:barrow-deeps:location:deeps-entrance', 'South', 'Walk', NULL, true, false),
                    ('d8886292-c844-44f5-ab5d-24f39908cf59', 'zone:barrow-deeps', 'zone:barrow-deeps:location:ancestor-vault', 'zone:barrow-deeps:location:relic-chamber', 'West', 'Walk', NULL, true, false),
                    ('58be4890-6aab-4fce-87cc-91fc0125d2e7', 'zone:barrow-deeps', 'zone:barrow-deeps:location:deeps-entrance', 'zone:barrow-deeps:location:ancestor-vault', 'East', 'Walk', NULL, true, false),
                    ('4fe2c829-cb5f-4ce7-815b-7bd62678dce3', 'zone:barrow-deeps', 'zone:barrow-deeps:location:deeps-entrance', 'zone:barrow-deeps:exit:region:greymoor', 'South', 'ExitToRegion', NULL, true, false),
                    ('e6530c78-7943-4821-bc71-b40b80e2814a', 'zone:barrow-deeps', 'zone:barrow-deeps:location:relic-chamber', 'zone:barrow-deeps:location:ancestor-vault', 'East', 'Walk', NULL, true, false),
                    ('2b60fc3d-5e5e-41a1-a6e2-080a80331ee5', 'zone:crestfall', 'zone:crestfall:location:aurelian-market', 'zone:crestfall:exit:zone:ashlen-wood', 'East', 'ExitToZone', NULL, true, false),
                    ('aa012f47-d98a-48cb-addd-b6896d706291', 'zone:crestfall', 'zone:crestfall:location:aurelian-market', 'zone:crestfall:location:crestfall-square', 'South', 'Walk', NULL, true, false),
                    ('f9b15e4a-d53c-4ab2-b2b3-8a9ff3eca4e4', 'zone:crestfall', 'zone:crestfall:location:aurelian-market', 'zone:crestfall:location:hearthbound-inn', 'West', 'Walk', NULL, true, false),
                    ('923e355d-b3b6-48da-aa8f-3afc0609fdf5', 'zone:crestfall', 'zone:crestfall:location:crestfall-square', 'zone:crestfall:exit:region:varenmark', 'East', 'ExitToRegion', NULL, true, false),
                    ('3b3f5c0e-26eb-4b22-8b65-6bebd95e74e5', 'zone:crestfall', 'zone:crestfall:location:crestfall-square', 'zone:crestfall:location:low-quarter', 'North', 'Walk', NULL, true, false),
                    ('6411055a-b025-474f-b7b6-79b64af2d3fa', 'zone:crestfall', 'zone:crestfall:location:crestfall-square', 'zone:crestfall:location:aurelian-market', 'South', 'Walk', NULL, true, false),
                    ('e52b4289-db59-4a43-9359-742479fa2724', 'zone:crestfall', 'zone:crestfall:location:crestfall-square', 'zone:crestfall:location:hearthbound-inn', 'West', 'Walk', NULL, true, false),
                    ('0cbadedc-2b8c-42a5-a5dc-cadb74146b38', 'zone:crestfall', 'zone:crestfall:location:first-light-camp', 'zone:crestfall:location:crestfall-square', 'East', 'Walk', NULL, true, false),
                    ('18e137c5-7c9a-4b1f-92f1-b1c8b86a233d', 'zone:crestfall', 'zone:crestfall:location:hearthbound-inn', 'zone:crestfall:location:aurelian-market', 'East', 'Walk', NULL, true, false),
                    ('38d01f82-1b16-44f9-a349-fff0068f4236', 'zone:crestfall', 'zone:crestfall:location:hearthbound-inn', 'zone:crestfall:location:crestfall-square', 'South', 'Walk', NULL, true, false),
                    ('9c4cd634-1f3a-4b38-bcf7-5a54ffa009d5', 'zone:crestfall', 'zone:crestfall:location:low-quarter', 'zone:crestfall:exit:zone:the-droveway', 'East', 'ExitToZone', NULL, true, false),
                    ('394d99f0-fe4d-4a59-82e4-a7ddc8877981', 'zone:crestfall', 'zone:crestfall:location:low-quarter', 'zone:crestfall:location:crestfall-square', 'South', 'Walk', NULL, true, false),
                    ('941e16e1-85c2-4420-bb1b-8653e034ccaf', 'zone:drowning-pits', 'zone:drowning-pits:location:deepest-chamber', 'zone:drowning-pits:location:flooded-workings', 'East', 'Walk', NULL, true, false),
                    ('80c489ad-d350-4d5c-bcfd-3c1ff8134a4e', 'zone:drowning-pits', 'zone:drowning-pits:location:flooded-workings', 'zone:drowning-pits:location:deepest-chamber', 'East', 'Walk', NULL, true, false),
                    ('3e9eb905-aa94-426a-98ae-1a472b7f49ea', 'zone:drowning-pits', 'zone:drowning-pits:location:flooded-workings', 'zone:drowning-pits:location:pit-descent', 'South', 'Walk', NULL, true, false),
                    ('620cc1b9-f373-4214-8b81-f9b8fbf9dd80', 'zone:drowning-pits', 'zone:drowning-pits:location:pit-descent', 'zone:drowning-pits:location:flooded-workings', 'East', 'Walk', NULL, true, false),
                    ('2bb89f20-b877-479e-8476-97bc29555287', 'zone:drowning-pits', 'zone:drowning-pits:location:pit-descent', 'zone:drowning-pits:exit:region:varenmark', 'South', 'ExitToRegion', NULL, true, false),
                    ('0e488a9f-46c4-4047-8a18-06ae710a05aa', 'zone:grevenmire', 'zone:grevenmire:location:bone-hollow', 'zone:grevenmire:location:mire-crossing', 'East', 'Walk', NULL, true, false),
                    ('146daf05-f75e-4c11-8937-30280f123d5e', 'zone:grevenmire', 'zone:grevenmire:location:mire-crossing', 'zone:grevenmire:exit:zone:ashlen-wood', 'East', 'ExitToZone', NULL, true, false),
                    ('1339a252-76c2-4141-a015-645af5eb2678', 'zone:grevenmire', 'zone:grevenmire:location:mire-crossing', 'zone:grevenmire:location:sunken-estate', 'North', 'Walk', NULL, true, false),
                    ('ccc89ba9-cf89-4830-821b-b717ae476f3d', 'zone:grevenmire', 'zone:grevenmire:location:mire-crossing', 'zone:grevenmire:exit:zone:crestfall', 'South', 'ExitToZone', NULL, true, false),
                    ('7e924050-050f-469b-8516-6d77d11bda20', 'zone:grevenmire', 'zone:grevenmire:location:mire-crossing', 'zone:grevenmire:location:bone-hollow', 'West', 'Walk', NULL, true, false),
                    ('5154d3c2-6686-419c-910c-af6bee094466', 'zone:grevenmire', 'zone:grevenmire:location:sunken-estate', 'zone:grevenmire:exit:zone:drowning-pits', 'East', 'ExitToZone', NULL, true, false),
                    ('ae70527f-12cc-4b02-80aa-e2e8907026bd', 'zone:grevenmire', 'zone:grevenmire:location:sunken-estate', 'zone:grevenmire:location:mire-crossing', 'South', 'Walk', NULL, true, false),
                    ('802d61f9-201b-49e9-81da-22679de40228', 'zone:grevenmire', 'zone:grevenmire:location:sunken-estate', 'zone:grevenmire:exit:region:varenmark', 'West', 'ExitToRegion', NULL, true, false),
                    ('d180df9c-ab29-41e4-ad55-7aead4cb2e9a', 'zone:kaldrek-maw', 'zone:kaldrek-maw:location:fire-ancients-chamber', 'zone:kaldrek-maw:location:kaldreks-heart', 'East', 'Walk', NULL, true, false),
                    ('d7653a0b-a9e3-4cd7-a866-5a1a006d506c', 'zone:kaldrek-maw', 'zone:kaldrek-maw:location:fire-ancients-chamber', 'zone:kaldrek-maw:location:maw-descent', 'South', 'Walk', NULL, true, false),
                    ('5e0f18be-5688-455a-adbc-a199c1bec4ce', 'zone:kaldrek-maw', 'zone:kaldrek-maw:location:kaldreks-heart', 'zone:kaldrek-maw:location:fire-ancients-chamber', 'East', 'Walk', NULL, true, false),
                    ('fc6fd4fb-243f-4295-a046-eaf24aeaf31a', 'zone:kaldrek-maw', 'zone:kaldrek-maw:location:maw-descent', 'zone:kaldrek-maw:exit:zone:smoldering-reach', 'East', 'ExitToZone', NULL, true, false),
                    ('6c8f40f5-57cf-4407-90c1-234bd38b5910', 'zone:kaldrek-maw', 'zone:kaldrek-maw:location:maw-descent', 'zone:kaldrek-maw:location:fire-ancients-chamber', 'South', 'Walk', NULL, true, false),
                    ('a5b64b1e-da3d-4239-9a0e-02d49cb16f12', 'zone:kaldrek-maw', 'zone:kaldrek-maw:location:maw-descent', 'zone:kaldrek-maw:exit:region:cinderplain', 'West', 'ExitToRegion', NULL, true, false),
                    ('2ebcb3be-4821-4b3e-8ef5-821e408d41d5', 'zone:pale-moor', 'zone:pale-moor:location:ashveil-highlands', 'zone:pale-moor:exit:region:greymoor', 'East', 'ExitToRegion', NULL, true, false),
                    ('26cad23c-c3cc-4da0-a366-faef5228a0d1', 'zone:pale-moor', 'zone:pale-moor:location:ashveil-highlands', 'zone:pale-moor:exit:region:saltcliff', 'South', 'ExitToRegion', NULL, true, false),
                    ('ce22834c-1bbe-4a3e-844a-ea1fc1003722', 'zone:pale-moor', 'zone:pale-moor:location:ashveil-highlands', 'zone:pale-moor:location:moorstone-cairns', 'West', 'Walk', NULL, true, false),
                    ('d4367994-804b-4aef-9181-39c4982dbbb6', 'zone:pale-moor', 'zone:pale-moor:location:moorstone-cairns', 'zone:pale-moor:exit:zone:aldenmere', 'East', 'ExitToZone', NULL, true, false),
                    ('f3360b33-d140-4b09-81eb-9c48b5b6e1fe', 'zone:pale-moor', 'zone:pale-moor:location:moorstone-cairns', 'zone:pale-moor:location:shifting-waymark', 'North', 'Walk', NULL, true, false),
                    ('121304f4-30a5-412d-9740-420d3cf81411', 'zone:pale-moor', 'zone:pale-moor:location:moorstone-cairns', 'zone:pale-moor:exit:zone:soddenfen', 'South', 'ExitToZone', NULL, true, false),
                    ('fa155710-78e0-4f48-9343-84a3e26c2330', 'zone:pale-moor', 'zone:pale-moor:location:moorstone-cairns', 'zone:pale-moor:location:ashveil-highlands', 'West', 'Walk', NULL, true, false),
                    ('f6c23c3a-cf36-4bce-af0d-a652c67111a1', 'zone:pale-moor', 'zone:pale-moor:location:shifting-waymark', 'zone:pale-moor:location:moorstone-cairns', 'East', 'Walk', NULL, true, false),
                    ('cf173b97-951b-4e34-b2f3-c9a173610b69', 'zone:playground', 'zone:playground:location:playground-clearing', 'zone:playground:location:playground-dungeon-gate', 'East', 'Walk', NULL, true, false),
                    ('d0f5a92a-8fa5-4cd2-80b0-ff86ea843601', 'zone:playground', 'zone:playground:location:playground-clearing', 'zone:playground:location:playground-square', 'North', 'Walk', NULL, true, false),
                    ('a9dc42b5-1eb4-492d-ae2b-1dc7fb767885', 'zone:playground', 'zone:playground:location:playground-clearing', 'zone:playground:location:playground-forge', 'South', 'Walk', NULL, true, false),
                    ('af869f38-22a8-465f-8db2-39babf80d630', 'zone:playground', 'zone:playground:location:playground-clearing', 'zone:playground:location:playground-grove', 'West', 'Walk', NULL, true, false),
                    ('a21f6db6-1153-4c70-a647-29bff9741917', 'zone:playground', 'zone:playground:location:playground-dungeon-gate', 'zone:playground:location:playground-clearing', 'East', 'Walk', NULL, true, false),
                    ('42195d78-4d73-4485-8e07-0fd03caad309', 'zone:playground', 'zone:playground:location:playground-dungeon-gate', 'zone:playground:location:playground-hidden-quest', 'North', 'Walk', NULL, true, false),
                    ('dc674649-f861-42b4-94a9-14e88b68f26a', 'zone:playground', 'zone:playground:location:playground-dungeon-gate', 'zone:playground:location:playground-hidden-active', 'South', 'Walk', NULL, true, false),
                    ('f5c56b46-ff6c-4227-bf84-94b28b155d87', 'zone:playground', 'zone:playground:location:playground-dungeon-gate', 'zone:playground:location:playground-hidden-item', 'West', 'Walk', NULL, true, false),
                    ('1665b2dc-bb96-475f-9d57-ed5ede62117a', 'zone:playground', 'zone:playground:location:playground-forge', 'zone:playground:location:playground-clearing', 'East', 'Walk', NULL, true, false),
                    ('300dc65f-a7c8-4e53-85a0-ca9f2448b9ea', 'zone:playground', 'zone:playground:location:playground-forge', 'zone:playground:location:playground-hidden-skill', 'South', 'Walk', NULL, true, false),
                    ('96253371-92cd-45e0-ad92-e9d4b13f8520', 'zone:playground', 'zone:playground:location:playground-forge', 'zone:playground:location:playground-shop', 'West', 'Walk', NULL, true, false),
                    ('37729fb8-1d05-4fdf-842c-5bae2549ac55', 'zone:playground', 'zone:playground:location:playground-grove', 'zone:playground:location:playground-clearing', 'East', 'Walk', NULL, true, false),
                    ('1435d4cf-0de8-48c5-8f15-7b2cfa3704fd', 'zone:playground', 'zone:playground:location:playground-grove', 'zone:playground:location:playground-hidden-achievement', 'South', 'Walk', NULL, true, false),
                    ('7781b35a-37a6-4eee-a122-8bfb79a1ef12', 'zone:playground', 'zone:playground:location:playground-hidden-achievement', 'zone:playground:location:playground-grove', 'East', 'Walk', NULL, true, false),
                    ('2fea2740-40eb-4e7d-bc4e-fc3f3ce60a5c', 'zone:playground', 'zone:playground:location:playground-hidden-active', 'zone:playground:location:playground-dungeon-gate', 'East', 'Walk', NULL, true, false),
                    ('21d5a2fc-c956-4995-a527-10455cd12982', 'zone:playground', 'zone:playground:location:playground-hidden-item', 'zone:playground:location:playground-dungeon-gate', 'East', 'Walk', NULL, true, false),
                    ('f6d60228-c71b-46b0-be59-371118425fae', 'zone:playground', 'zone:playground:location:playground-hidden-quest', 'zone:playground:location:playground-dungeon-gate', 'East', 'Walk', NULL, true, false),
                    ('12f59fa0-8dc7-4ae0-b6da-dad2d3821504', 'zone:playground', 'zone:playground:location:playground-hidden-skill', 'zone:playground:location:playground-forge', 'East', 'Walk', NULL, true, false),
                    ('6ed13688-af44-4238-892b-c7b8bed1de6f', 'zone:playground', 'zone:playground:location:playground-npc-hall', 'zone:playground:location:playground-square', 'East', 'Walk', NULL, true, false),
                    ('06875f11-e5fb-477b-a356-4c49ecf848e2', 'zone:playground', 'zone:playground:location:playground-npc-hall', 'zone:playground:location:playground-tavern', 'South', 'Walk', NULL, true, false),
                    ('877c1257-bce0-4ba4-b8c8-245a003df11d', 'zone:playground', 'zone:playground:location:playground-shop', 'zone:playground:location:playground-forge', 'East', 'Walk', NULL, true, false),
                    ('cd499cee-bcdc-46f8-a0d6-ff8d5f0879b6', 'zone:playground', 'zone:playground:location:playground-square', 'zone:playground:location:playground-clearing', 'East', 'Walk', NULL, true, false),
                    ('ee5909a4-b7d2-40e3-91c4-0e8f41c5a351', 'zone:playground', 'zone:playground:location:playground-square', 'zone:playground:location:playground-npc-hall', 'South', 'Walk', NULL, true, false),
                    ('b1bc2f80-41e7-468c-a3af-1055eb10070c', 'zone:playground', 'zone:playground:location:playground-square', 'zone:playground:exit:region:varenmark', 'West', 'ExitToRegion', NULL, true, false),
                    ('5281e453-e098-485b-bd5b-674b8e0d8a72', 'zone:playground', 'zone:playground:location:playground-tavern', 'zone:playground:location:playground-npc-hall', 'East', 'Walk', NULL, true, false),
                    ('acf7474d-a456-4cde-b234-724035cff628', 'zone:saltcliff-heights', 'zone:saltcliff-heights:location:clifftop-ruins', 'zone:saltcliff-heights:exit:zone:tolvaren', 'East', 'ExitToZone', NULL, true, false),
                    ('6b47e4b5-c731-4e5f-9b05-ac4db55a7519', 'zone:saltcliff-heights', 'zone:saltcliff-heights:location:clifftop-ruins', 'zone:saltcliff-heights:exit:region:saltcliff', 'North', 'ExitToRegion', NULL, true, false),
                    ('4db8baaa-f233-40f5-a94c-0449d372fa51', 'zone:saltcliff-heights', 'zone:saltcliff-heights:location:clifftop-ruins', 'zone:saltcliff-heights:location:gull-rider-camp', 'South', 'Walk', NULL, true, false),
                    ('0d182ca1-abe0-4a20-a649-5cea7b1458e8', 'zone:saltcliff-heights', 'zone:saltcliff-heights:location:clifftop-ruins', 'zone:saltcliff-heights:location:storm-watch-peak', 'West', 'Walk', NULL, true, false),
                    ('35d97ef9-09f1-4e28-8ea6-eebf8d9bab26', 'zone:saltcliff-heights', 'zone:saltcliff-heights:location:gull-rider-camp', 'zone:saltcliff-heights:location:clifftop-ruins', 'East', 'Walk', NULL, true, false),
                    ('ac85362d-ff58-4615-b1ef-ff7a373c1307', 'zone:saltcliff-heights', 'zone:saltcliff-heights:location:storm-watch-peak', 'zone:saltcliff-heights:location:clifftop-ruins', 'East', 'Walk', NULL, true, false),
                    ('32b6f712-af68-475f-aaf3-04e17d5461a7', 'zone:skarhold', 'zone:skarhold:location:ashbrand-lodge', 'zone:skarhold:location:caldera-market', 'East', 'Walk', NULL, true, false),
                    ('2b6a1666-0eef-40f7-b95a-e317006d2e57', 'zone:skarhold', 'zone:skarhold:location:caldera-market', 'zone:skarhold:exit:zone:ashfields', 'East', 'ExitToZone', NULL, true, false),
                    ('9e7bcdf8-1d1e-4bc5-b078-4c98c1a1ac66', 'zone:skarhold', 'zone:skarhold:location:caldera-market', 'zone:skarhold:location:ashbrand-lodge', 'South', 'Walk', NULL, true, false),
                    ('6bfe40cb-c05e-445b-9c9f-f004bc8692e2', 'zone:skarhold', 'zone:skarhold:location:caldera-market', 'zone:skarhold:location:forge-quarter', 'West', 'Walk', NULL, true, false),
                    ('584f7052-72c0-47c7-83d4-b08109d8ebf1', 'zone:skarhold', 'zone:skarhold:location:forge-quarter', 'zone:skarhold:location:caldera-market', 'East', 'Walk', NULL, true, false),
                    ('94925126-3e68-482e-824c-394ab4dfc8ad', 'zone:skarhold', 'zone:skarhold:location:forge-quarter', 'zone:skarhold:exit:region:cinderplain', 'South', 'ExitToRegion', NULL, true, false),
                    ('572cb8dc-9492-421a-bb9f-c335bdd73b8b', 'zone:smoldering-reach', 'zone:smoldering-reach:location:lava-bridge', 'zone:smoldering-reach:location:pyreling-den', 'East', 'Walk', NULL, true, false),
                    ('1c540c2d-3825-4db0-b682-a2a3f431d333', 'zone:smoldering-reach', 'zone:smoldering-reach:location:pyreling-den', 'zone:smoldering-reach:location:lava-bridge', 'East', 'Walk', NULL, true, false),
                    ('beb9400b-90c7-40b3-9e48-0289f3af7953', 'zone:smoldering-reach', 'zone:smoldering-reach:location:pyreling-den', 'zone:smoldering-reach:location:vent-fields', 'South', 'Walk', NULL, true, false),
                    ('1022774e-6db1-40d0-9775-c11fd8f906dd', 'zone:smoldering-reach', 'zone:smoldering-reach:location:pyreling-den', 'zone:smoldering-reach:exit:region:cinderplain', 'West', 'ExitToRegion', NULL, true, false),
                    ('ee2f4bf7-b998-4e21-ba25-24d2c425f615', 'zone:smoldering-reach', 'zone:smoldering-reach:location:vent-fields', 'zone:smoldering-reach:exit:zone:kaldrek-maw', 'East', 'ExitToZone', NULL, true, false),
                    ('8f39cc28-6964-459c-b603-c68cdfbccda1', 'zone:smoldering-reach', 'zone:smoldering-reach:location:vent-fields', 'zone:smoldering-reach:location:pyreling-den', 'South', 'Walk', NULL, true, false),
                    ('61ae7314-25e5-4a23-a250-f65915dccae2', 'zone:soddenfen', 'zone:soddenfen:location:fenland-crossing', 'zone:soddenfen:exit:zone:pale-moor', 'East', 'ExitToZone', NULL, true, false),
                    ('30341253-0be6-4ad1-a6ba-d3b459c14f7d', 'zone:soddenfen', 'zone:soddenfen:location:fenland-crossing', 'zone:soddenfen:location:submerged-ruins', 'South', 'Walk', NULL, true, false),
                    ('25367bda-27e7-41f9-9f26-d0bf269d5842', 'zone:soddenfen', 'zone:soddenfen:location:fenland-crossing', 'zone:soddenfen:exit:region:greymoor', 'West', 'ExitToRegion', NULL, true, false),
                    ('bb2b91c5-7848-44ea-bc14-718da9563927', 'zone:soddenfen', 'zone:soddenfen:location:submerged-ruins', 'zone:soddenfen:location:fenland-crossing', 'East', 'Walk', NULL, true, false),
                    ('0f735361-020a-484d-8895-b03c831729b5', 'zone:sunken-name', 'zone:sunken-name:location:drowned-threshold', 'zone:sunken-name:exit:region:greymoor', 'East', 'ExitToRegion', NULL, true, false),
                    ('ec005e43-edb6-413b-954c-5b783af26f93', 'zone:sunken-name', 'zone:sunken-name:location:drowned-threshold', 'zone:sunken-name:location:flooded-throne-room', 'South', 'Walk', NULL, true, false),
                    ('f3ef5789-d2d9-4ded-8d01-511e2772fe0d', 'zone:sunken-name', 'zone:sunken-name:location:drowned-threshold', 'zone:sunken-name:exit:region:saltcliff', 'West', 'ExitToRegion', NULL, true, false),
                    ('cb475340-b130-4058-8091-b8bcd392daae', 'zone:sunken-name', 'zone:sunken-name:location:flooded-throne-room', 'zone:sunken-name:location:drowned-threshold', 'East', 'Walk', NULL, true, false),
                    ('8b067c3e-daef-4a90-b7c8-a23b51005dd3', 'zone:sunken-name', 'zone:sunken-name:location:flooded-throne-room', 'zone:sunken-name:location:tidelocked-vault', 'South', 'Walk', NULL, true, false),
                    ('90f47050-a5b6-47df-9c78-de286d950b9f', 'zone:sunken-name', 'zone:sunken-name:location:tidelocked-vault', 'zone:sunken-name:location:flooded-throne-room', 'East', 'Walk', NULL, true, false),
                    ('eec20f69-cc8c-4214-800a-9bbd6dbad504', 'zone:the-droveway', 'zone:the-droveway:location:drove-road', 'zone:the-droveway:exit:zone:the-halrow', 'East', 'ExitToZone', NULL, true, false),
                    ('87150372-608d-4a48-a9cb-bd556c691d46', 'zone:the-droveway', 'zone:the-droveway:location:drove-road', 'zone:the-droveway:location:sunken-fields', 'South', 'Walk', NULL, true, false),
                    ('67effdcd-d3c3-4da2-9166-334ab6750103', 'zone:the-droveway', 'zone:the-droveway:location:drove-road', 'zone:the-droveway:location:weathered-waypost', 'West', 'Walk', NULL, true, false),
                    ('fdb61afe-04e9-48fd-b4e2-5fcd609463e2', 'zone:the-droveway', 'zone:the-droveway:location:sunken-fields', 'zone:the-droveway:exit:zone:ashlen-wood', 'East', 'ExitToZone', NULL, true, false),
                    ('fbe1596d-e594-44f5-95c4-53eb3854662c', 'zone:the-droveway', 'zone:the-droveway:location:sunken-fields', 'zone:the-droveway:location:drove-road', 'South', 'Walk', NULL, true, false),
                    ('05f4c997-e8e3-4295-9c04-86b073615f88', 'zone:the-droveway', 'zone:the-droveway:location:weathered-waypost', 'zone:the-droveway:exit:region:greymoor', 'East', 'ExitToRegion', NULL, true, false),
                    ('aa80d0c5-937b-4a86-9962-48122e3a24e9', 'zone:the-droveway', 'zone:the-droveway:location:weathered-waypost', 'zone:the-droveway:exit:region:varenmark', 'North', 'ExitToRegion', NULL, true, false),
                    ('64e826a3-de87-4727-aa65-91b90a6fd8d5', 'zone:the-droveway', 'zone:the-droveway:location:weathered-waypost', 'zone:the-droveway:exit:zone:crestfall', 'South', 'ExitToZone', NULL, true, false),
                    ('dc031928-d84f-4901-8f43-4f0731e6f24e', 'zone:the-droveway', 'zone:the-droveway:location:weathered-waypost', 'zone:the-droveway:location:drove-road', 'West', 'Walk', NULL, true, false),
                    ('5baaf9c5-6a25-45a5-9c61-467e3124de5f', 'zone:the-halrow', 'zone:the-halrow:location:collapsed-vault', 'zone:the-halrow:location:rootbound-cellars', 'East', 'Walk', NULL, true, false),
                    ('894d965c-cc4e-429e-83c8-2df0030297af', 'zone:the-halrow', 'zone:the-halrow:location:halrow-threshold', 'zone:the-halrow:location:rootbound-cellars', 'East', 'Walk', NULL, true, false),
                    ('e41b95bd-5bdb-44d8-a3b4-4448798dc2f6', 'zone:the-halrow', 'zone:the-halrow:location:halrow-threshold', 'zone:the-halrow:exit:region:varenmark', 'South', 'ExitToRegion', NULL, true, false),
                    ('f9446c56-55ed-471d-97fc-3db27469abbf', 'zone:the-halrow', 'zone:the-halrow:location:rootbound-cellars', 'zone:the-halrow:location:collapsed-vault', 'East', 'Walk', NULL, true, false),
                    ('f07f9108-752b-481a-8ac9-21a0d294f3bc', 'zone:the-halrow', 'zone:the-halrow:location:rootbound-cellars', 'zone:the-halrow:location:halrow-threshold', 'South', 'Walk', NULL, true, false),
                    ('143f0a10-3bb0-4790-8a6e-f2c19316d400', 'zone:tidewrack-flats', 'zone:tidewrack-flats:location:bone-strand', 'zone:tidewrack-flats:exit:zone:tolvaren', 'East', 'ExitToZone', NULL, true, false),
                    ('31383d03-19aa-4bc9-8b55-9597572fdc2e', 'zone:tidewrack-flats', 'zone:tidewrack-flats:location:bone-strand', 'zone:tidewrack-flats:exit:region:saltcliff', 'North', 'ExitToRegion', NULL, true, false),
                    ('2e026795-7f97-42c0-9411-108df67a46c0', 'zone:tidewrack-flats', 'zone:tidewrack-flats:location:bone-strand', 'zone:tidewrack-flats:location:tidal-grotto', 'South', 'Walk', NULL, true, false),
                    ('f339a145-7b18-4011-afd5-1ca27593cf07', 'zone:tidewrack-flats', 'zone:tidewrack-flats:location:bone-strand', 'zone:tidewrack-flats:location:wrack-shore', 'West', 'Walk', NULL, true, false),
                    ('bf276ce7-d821-4590-95ca-b3bb57c1397b', 'zone:tidewrack-flats', 'zone:tidewrack-flats:location:tidal-grotto', 'zone:tidewrack-flats:location:bone-strand', 'East', 'Walk', NULL, true, false),
                    ('0250b7f9-bdf0-4197-a2a2-392a25833f97', 'zone:tidewrack-flats', 'zone:tidewrack-flats:location:wrack-shore', 'zone:tidewrack-flats:location:bone-strand', 'East', 'Walk', NULL, true, false),
                    ('71dcf30d-b84e-48b5-b7e2-4379a7dffb84', 'zone:tolvaren', 'zone:tolvaren:location:cliff-road-market', 'zone:tolvaren:exit:region:saltcliff', 'East', 'ExitToRegion', NULL, true, false),
                    ('74107c30-1ce1-4b64-922d-a1d1a29e20d1', 'zone:tolvaren', 'zone:tolvaren:location:cliff-road-market', 'zone:tolvaren:exit:zone:saltcliff-heights', 'South', 'ExitToZone', NULL, true, false),
                    ('a501eae6-8ca1-4a61-a659-a826e7741959', 'zone:tolvaren', 'zone:tolvaren:location:cliff-road-market', 'zone:tolvaren:location:tolvaren-harbour', 'West', 'Walk', NULL, true, false),
                    ('f2805fac-a840-4bb5-809b-081cc906d478', 'zone:tolvaren', 'zone:tolvaren:location:saltcrow-inn', 'zone:tolvaren:location:tolvaren-harbour', 'East', 'Walk', NULL, true, false),
                    ('9302ef63-b19a-401b-bf29-b31b46c0a166', 'zone:tolvaren', 'zone:tolvaren:location:tolvaren-harbour', 'zone:tolvaren:exit:zone:sunken-name', 'East', 'ExitToZone', NULL, true, false),
                    ('4c1cb779-1ab9-41fb-838f-521161bb5c81', 'zone:tolvaren', 'zone:tolvaren:location:tolvaren-harbour', 'zone:tolvaren:location:saltcrow-inn', 'North', 'Walk', NULL, true, false),
                    ('4c9947e6-f573-4517-88e4-d81663fc9594', 'zone:tolvaren', 'zone:tolvaren:location:tolvaren-harbour', 'zone:tolvaren:exit:zone:tidewrack-flats', 'South', 'ExitToZone', NULL, true, false),
                    ('726dc71d-6b84-4c77-a275-1f946f517cd4', 'zone:tolvaren', 'zone:tolvaren:location:tolvaren-harbour', 'zone:tolvaren:location:cliff-road-market', 'West', 'Walk', NULL, true, false);

                -- Internal consistency: a typo in the literals below must fail loudly rather than drop a row of the
                -- derived graph. None of these can fire on the graph the merged seeder produces.
                SELECT string_agg(s."Id", ', ' ORDER BY s."Id") INTO v_conflicts
                FROM _redrive_nodes s
                WHERE NOT EXISTS (SELECT 1 FROM _redrive_maps m WHERE m."MapId" = s."MapId")
                   OR (s."Id" <> s."MapId" AND NOT starts_with(s."Id", s."MapId" || ':'));
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: internal spec error, node(s) % name a map the migration does not declare or an id outside it.', v_conflicts;
                END IF;

                SELECT string_agg(s."Id"::text, ', ' ORDER BY s."Id"::text) INTO v_conflicts
                FROM _redrive_edges s
                WHERE NOT EXISTS (SELECT 1 FROM _redrive_maps m WHERE m."MapId" = s."MapId")
                   OR s."Direction" NOT IN ('East', 'South', 'West', 'North');
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: internal spec error, edge(s) % name an undeclared map or a non-cardinal direction.', v_conflicts;
                END IF;

                SELECT string_agg(format('%s/%s -> %s', s."MapId", s."FromNodeId", s."ToNodeId"), ', ' ORDER BY s."MapId", s."FromNodeId") INTO v_conflicts
                FROM _redrive_edges s
                WHERE NOT EXISTS (SELECT 1 FROM _redrive_nodes n WHERE n."Id" = s."FromNodeId" AND n."MapId" = s."MapId")
                   OR NOT EXISTS (SELECT 1 FROM _redrive_nodes n WHERE n."Id" = s."ToNodeId" AND n."MapId" = s."MapId");
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: internal spec error, edge(s) % name an endpoint that is not on their own map.', v_conflicts;
                END IF;

                SELECT string_agg(format('%s entry %s', m."MapId", m."EntryNodeId"), ', ' ORDER BY m."MapId") INTO v_conflicts
                FROM _redrive_maps m
                WHERE NOT EXISTS (
                          SELECT 1 FROM _redrive_nodes n
                          WHERE n."Id" = m."EntryNodeId" AND n."MapId" = m."MapId" AND n."IsEntryPoint");
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: internal spec error, map(s) % name an entry node that is not a flagged node of their own map.', v_conflicts;
                END IF;

                -- A named map that exists, is live and seed-owned but carries another type or owner is not something
                -- this migration may silently skip: it is a different map wearing the same id.
                SELECT string_agg(format('%s (MapType=%s, OwnerId=%s)', m."MapId", target."MapType", target."OwnerId"), ', ' ORDER BY m."MapId") INTO v_conflicts
                FROM _redrive_maps m
                JOIN "Maps" target ON target."Id" = m."MapId"
                WHERE target."IsActive"
                  AND target."CreatedByAccountId" IS NULL
                  AND (target."MapType" <> m."MapType" OR target."OwnerId" <> m."OwnerId");
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: named map(s) exist with a different identity: %. Refusing to patch a map that is not the seeded one.', v_conflicts;
                END IF;

                -- Only live, seed-owned maps are patched. An absent, inactive or Foundry-authored map is reported
                -- and left exactly as it is: a draft belongs to its author, and a deleted map is a decision.
                CREATE TEMP TABLE _redrive_eligible ON COMMIT DROP AS
                SELECT m."MapId"
                FROM _redrive_maps m
                JOIN "Maps" target ON target."Id" = m."MapId"
                WHERE target."IsActive"
                  AND target."CreatedByAccountId" IS NULL
                  AND target."MapType" = m."MapType"
                  AND target."OwnerId" = m."OwnerId";

                SELECT string_agg(e."MapId", ', ' ORDER BY e."MapId") INTO v_eligible FROM _redrive_eligible e;

                SELECT string_agg(format('%s [%s]', skipped."MapId", skipped."Reason"), ', ' ORDER BY skipped."MapId") INTO v_excluded
                FROM (
                    SELECT m."MapId",
                           CASE
                               WHEN target."Id" IS NULL THEN 'absent'
                               WHEN NOT target."IsActive" THEN 'inactive'
                               ELSE 'authored'
                           END AS "Reason"
                    FROM _redrive_maps m
                    LEFT JOIN "Maps" target ON target."Id" = m."MapId"
                    WHERE target."Id" IS NULL
                       OR NOT target."IsActive"
                       OR target."CreatedByAccountId" IS NOT NULL
                ) skipped;

                SELECT count(*) INTO v_expected_nodes FROM _redrive_nodes s JOIN _redrive_eligible e ON e."MapId" = s."MapId";
                SELECT count(*) INTO v_expected_edges FROM _redrive_edges s JOIN _redrive_eligible e ON e."MapId" = s."MapId";

                RAISE NOTICE 'RedriveMapGraphFromZoneLocations preflight: % eligible map(s) [%]; % node(s) and % edge(s) are the derived graph; % excluded map(s) [%].',
                    (SELECT count(*) FROM _redrive_eligible), COALESCE(v_eligible, 'none'),
                    v_expected_nodes, v_expected_edges,
                    (SELECT count(*) FROM _redrive_maps m
                      WHERE NOT EXISTS (SELECT 1 FROM _redrive_eligible e WHERE e."MapId" = m."MapId")),
                    COALESCE(v_excluded, 'none');

                -- A door must lead to a map that exists. The derived graph targets four region boards and nineteen
                -- zone boards, all of which are named above; a live database missing one cannot be patched into it.
                SELECT string_agg(DISTINCT s."TargetMapId", ', ' ORDER BY s."TargetMapId") INTO v_conflicts
                FROM _redrive_nodes s
                JOIN _redrive_eligible e ON e."MapId" = s."MapId"
                WHERE s."TargetMapId" IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM "Maps" target WHERE target."Id" = s."TargetMapId");
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: a door targets a map that does not exist: %. Refusing to add a door that leads nowhere.', v_conflicts;
                END IF;

                -- The door's landing node must exist after the patch. It either already exists on its target map, or
                -- the target map is eligible and the node is part of the frozen graph this migration inserts.
                SELECT string_agg(format('%s targets %s/%s', s."Id", s."TargetMapId", s."TargetNodeId"), ', ' ORDER BY s."Id") INTO v_conflicts
                FROM _redrive_nodes s
                JOIN _redrive_eligible e ON e."MapId" = s."MapId"
                WHERE s."TargetNodeId" IS NOT NULL
                  AND NOT EXISTS (
                          SELECT 1 FROM "MapNodes" n
                          WHERE n."Id" = s."TargetNodeId" AND n."MapId" = s."TargetMapId")
                  AND NOT EXISTS (
                          SELECT 1 FROM _redrive_nodes tn
                          JOIN _redrive_eligible te ON te."MapId" = tn."MapId"
                          WHERE tn."Id" = s."TargetNodeId" AND tn."MapId" = s."TargetMapId");
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: a door lands on a node this patch cannot create: %. Refusing to add a unusable door.', v_conflicts;
                END IF;

                -- The nodes this patch deletes. A door on a map this patch does not patch must not point at one:
                -- deleting its target would strand a board the migration has no authority over.
                CREATE TEMP TABLE _redrive_doomed ON COMMIT DROP AS
                SELECT n."Id"
                FROM "MapNodes" n
                JOIN _redrive_eligible e ON e."MapId" = n."MapId"
                WHERE NOT EXISTS (SELECT 1 FROM _redrive_nodes s WHERE s."Id" = n."Id");

                SELECT string_agg(format('%s on %s targets %s', d."Id", d."MapId", d."TargetNodeId"), ', ' ORDER BY d."Id") INTO v_conflicts
                FROM "MapNodes" d
                WHERE d."TargetNodeId" IS NOT NULL
                  AND EXISTS (SELECT 1 FROM _redrive_doomed x WHERE x."Id" = d."TargetNodeId")
                  AND NOT EXISTS (SELECT 1 FROM _redrive_doomed x WHERE x."Id" = d."Id")
                  AND NOT EXISTS (
                          SELECT 1 FROM _redrive_nodes s
                          JOIN _redrive_eligible e ON e."MapId" = s."MapId"
                          WHERE s."Id" = d."Id");
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: a door outside the patched maps targets a node this migration deletes: %. Refusing to strand it.', v_conflicts;
                END IF;

                -- An existing node id is the same node only when it is the same kind of thing. Text, icon, layout and
                -- sort order are the author's and are never rewritten; the branch the derivation owns (targets, entry
                -- and exit flags) is converged below. An id worn by a different node aborts: this migration is not
                -- allowed to guess which node the world means.
                SELECT string_agg(
                           format('%s (existing: map=%s type=%s ref=%s hidden=%s unlockType=%s unlockKey=%s threshold=%s)',
                                  s."Id", n."MapId", n."NodeType", COALESCE(n."RefId", '<null>'), n."IsHidden",
                                  COALESCE(n."UnlockType", '<null>'), COALESCE(n."UnlockKey", '<null>'),
                                  COALESCE(n."DiscoverThreshold"::text, '<null>')),
                           ', ' ORDER BY s."Id") INTO v_conflicts
                FROM _redrive_nodes s
                JOIN _redrive_eligible e ON e."MapId" = s."MapId"
                JOIN "MapNodes" n ON n."Id" = s."Id"
                WHERE n."MapId" IS DISTINCT FROM s."MapId"
                   OR n."NodeType" IS DISTINCT FROM s."NodeType"
                   OR n."RefId" IS DISTINCT FROM s."RefId"
                   OR n."IsHidden" IS DISTINCT FROM s."IsHidden"
                   OR n."UnlockType" IS DISTINCT FROM s."UnlockType"
                   OR n."UnlockKey" IS DISTINCT FROM s."UnlockKey"
                   OR n."DiscoverThreshold" IS DISTINCT FROM s."DiscoverThreshold";
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: existing node(s) carry a different identity under a derived id: %. Refusing to overwrite a node that is not the seeded one.', v_conflicts;
                END IF;

                -- A frozen uuid may already exist, but only as the very edge this migration describes.
                SELECT string_agg(format('%s (existing %s/%s/%s -> %s)', s."Id"::text, x."MapId", x."FromNodeId", x."Direction", x."ToNodeId"), ', ' ORDER BY s."Id"::text) INTO v_conflicts
                FROM _redrive_edges s
                JOIN _redrive_eligible e ON e."MapId" = s."MapId"
                JOIN "MapEdges" x ON x."Id" = s."Id"
                WHERE x."MapId" IS DISTINCT FROM s."MapId"
                   OR x."FromNodeId" IS DISTINCT FROM s."FromNodeId"
                   OR x."Direction" IS DISTINCT FROM s."Direction"
                   OR x."ToNodeId" IS DISTINCT FROM s."ToNodeId"
                   OR x."EdgeType" IS DISTINCT FROM s."EdgeType"
                   OR x."IsTraversable" IS DISTINCT FROM s."IsTraversable"
                   OR x."IsHidden" IS DISTINCT FROM s."IsHidden";
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: a frozen edge uuid already exists as a different edge: %. Refusing to reuse another edge identity.', v_conflicts;
                END IF;

                -- Pre-state, per eligible map: the derivation only bumps a map whose topology actually changes, so a
                -- replay (or a database that was already derived) writes no version.
                DROP VIEW IF EXISTS pg_temp._redrive_state;
                CREATE TEMP VIEW _redrive_state AS
                SELECT n."MapId", 'n|' || n."Id" || '|' || n."NodeType" || '|' || COALESCE(n."RefId", '-') || '|' || n."IsEntryPoint" || '|' || n."IsExitPoint" || '|' || COALESCE(n."TargetMapId", '-') || '|' || COALESCE(n."TargetNodeId", '-') || '|' || n."IsHidden" || '|' || COALESCE(n."UnlockType", '-') || '|' || COALESCE(n."UnlockKey", '-') || '|' || COALESCE(n."DiscoverThreshold"::text, '-') AS line
                FROM "MapNodes" n
                UNION ALL
                SELECT x."MapId", 'e|' || x."FromNodeId" || '|' || x."Direction" || '|' || x."ToNodeId" || '|' || x."EdgeType" || '|' || x."IsTraversable" || '|' || x."IsHidden"
                FROM "MapEdges" x;

                CREATE TEMP TABLE _redrive_before ON COMMIT DROP AS
                SELECT e."MapId", md5(COALESCE(string_agg(s.line, E'\n' ORDER BY s.line), '')) AS fingerprint
                FROM _redrive_eligible e
                LEFT JOIN _redrive_state s ON s."MapId" = e."MapId"
                GROUP BY e."MapId";

                -- Edges first: an edge whose slot the derivation does not claim is a row no content row justifies.
                -- A slot the derivation does claim is left alone only when it already connects the same nodes the
                -- same way (its own uuid and label are kept); otherwise the stale edge is removed and the derived one
                -- is inserted at the declared direction. The direction is never chosen here.
                DELETE FROM "MapEdges" x
                USING _redrive_eligible e
                WHERE x."MapId" = e."MapId"
                  AND NOT EXISTS (
                          SELECT 1 FROM _redrive_edges s
                          WHERE s."MapId" = x."MapId"
                            AND s."FromNodeId" = x."FromNodeId"
                            AND s."Direction" = x."Direction"
                            AND s."ToNodeId" = x."ToNodeId"
                            AND s."EdgeType" = x."EdgeType"
                            AND s."IsTraversable" = x."IsTraversable"
                            AND s."IsHidden" = x."IsHidden");
                GET DIAGNOSTICS v_deleted_edges = ROW_COUNT;

                DELETE FROM "MapNodes" n
                USING _redrive_eligible e
                WHERE n."MapId" = e."MapId"
                  AND NOT EXISTS (SELECT 1 FROM _redrive_nodes s WHERE s."Id" = n."Id");
                GET DIAGNOSTICS v_deleted_nodes = ROW_COUNT;

                INSERT INTO "MapNodes" (
                    "Id", "MapId", "NodeType", "RefId", "DisplayName", "Description", "IconKey", "LayoutX",
                    "LayoutY", "IsEntryPoint", "IsExitPoint", "TargetMapId", "TargetNodeId", "IsHidden",
                    "UnlockType", "UnlockKey", "DiscoverThreshold", "SortOrder")
                SELECT s."Id", s."MapId", s."NodeType", s."RefId", s."DisplayName", s."Description", s."IconKey",
                       s."LayoutX", s."LayoutY", s."IsEntryPoint", s."IsExitPoint", s."TargetMapId",
                       s."TargetNodeId", s."IsHidden", s."UnlockType", s."UnlockKey", s."DiscoverThreshold",
                       s."SortOrder"
                FROM _redrive_nodes s
                JOIN _redrive_eligible e ON e."MapId" = s."MapId"
                WHERE NOT EXISTS (SELECT 1 FROM "MapNodes" n WHERE n."Id" = s."Id");
                GET DIAGNOSTICS v_inserted_nodes = ROW_COUNT;

                INSERT INTO "MapEdges" (
                    "Id", "MapId", "FromNodeId", "ToNodeId", "Direction", "EdgeType", "Label",
                    "IsTraversable", "IsHidden")
                SELECT s."Id", s."MapId", s."FromNodeId", s."ToNodeId", s."Direction", s."EdgeType", s."Label",
                       s."IsTraversable", s."IsHidden"
                FROM _redrive_edges s
                JOIN _redrive_eligible e ON e."MapId" = s."MapId"
                WHERE NOT EXISTS (
                          SELECT 1 FROM "MapEdges" x
                          WHERE x."MapId" = s."MapId" AND x."FromNodeId" = s."FromNodeId" AND x."Direction" = s."Direction");
                GET DIAGNOSTICS v_inserted_edges = ROW_COUNT;

                -- The branch the derivation owns. An equivalent node keeps its text, icon, layout and sort order, and
                -- its uuid (for an edge); only the topology the world derives is converged.
                UPDATE "MapNodes" n
                   SET "TargetMapId" = s."TargetMapId",
                       "TargetNodeId" = s."TargetNodeId",
                       "IsEntryPoint" = s."IsEntryPoint",
                       "IsExitPoint" = s."IsExitPoint"
                  FROM _redrive_nodes s
                  JOIN _redrive_eligible e ON e."MapId" = s."MapId"
                 WHERE n."Id" = s."Id"
                   AND (n."TargetMapId" IS DISTINCT FROM s."TargetMapId"
                     OR n."TargetNodeId" IS DISTINCT FROM s."TargetNodeId"
                     OR n."IsEntryPoint" IS DISTINCT FROM s."IsEntryPoint"
                     OR n."IsExitPoint" IS DISTINCT FROM s."IsExitPoint");
                GET DIAGNOSTICS v_updated_nodes = ROW_COUNT;

                CREATE TEMP TABLE _redrive_changed ON COMMIT DROP AS
                SELECT b."MapId"
                FROM _redrive_before b
                WHERE b.fingerprint <> (
                          SELECT md5(COALESCE(string_agg(s.line, E'\n' ORDER BY s.line), ''))
                          FROM _redrive_state s
                          WHERE s."MapId" = b."MapId")
                UNION
                SELECT m."MapId"
                FROM _redrive_maps m
                JOIN _redrive_eligible e ON e."MapId" = m."MapId"
                JOIN "Maps" target ON target."Id" = m."MapId"
                WHERE target."EntryNodeId" IS DISTINCT FROM m."EntryNodeId";

                UPDATE "Maps" target
                   SET "EntryNodeId" = m."EntryNodeId",
                       "Version" = target."Version" + 1,
                       "UpdatedAt" = now()
                  FROM _redrive_maps m
                  JOIN _redrive_changed c ON c."MapId" = m."MapId"
                 WHERE target."Id" = m."MapId";
                GET DIAGNOSTICS v_bumped_maps = ROW_COUNT;

                -- Post-conditions: the patched maps must now be the derived graph, exactly. A partial write is
                -- refused rather than recorded.
                SELECT string_agg(format('%s (%s extra node(s), %s missing node(s))', r."MapId", r.extra, r.missing), ', ' ORDER BY r."MapId") INTO v_conflicts
                FROM (
                    SELECT e."MapId",
                           (SELECT count(*) FROM "MapNodes" n
                             WHERE n."MapId" = e."MapId"
                               AND NOT EXISTS (SELECT 1 FROM _redrive_nodes s WHERE s."Id" = n."Id")) AS extra,
                           (SELECT count(*) FROM _redrive_nodes s
                             WHERE s."MapId" = e."MapId"
                               AND NOT EXISTS (SELECT 1 FROM "MapNodes" n WHERE n."Id" = s."Id")) AS missing
                    FROM _redrive_eligible e
                ) r
                WHERE r.extra > 0 OR r.missing > 0;
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: node set is not the derived graph after the patch: %. Refusing to record a half-applied patch.', v_conflicts;
                END IF;

                SELECT string_agg(format('%s (%s extra slot(s), %s missing slot(s), %s mismatched)', r."MapId", r.extra, r.missing, r.mismatched), ', ' ORDER BY r."MapId") INTO v_conflicts
                FROM (
                    SELECT e."MapId",
                           (SELECT count(*) FROM "MapEdges" x
                             WHERE x."MapId" = e."MapId"
                               AND NOT EXISTS (
                                       SELECT 1 FROM _redrive_edges s
                                       WHERE s."MapId" = x."MapId" AND s."FromNodeId" = x."FromNodeId" AND s."Direction" = x."Direction")) AS extra,
                           (SELECT count(*) FROM _redrive_edges s
                             WHERE s."MapId" = e."MapId"
                               AND NOT EXISTS (
                                       SELECT 1 FROM "MapEdges" x
                                       WHERE x."MapId" = s."MapId" AND x."FromNodeId" = s."FromNodeId" AND x."Direction" = s."Direction")) AS missing,
                           (SELECT count(*) FROM _redrive_edges s
                             JOIN "MapEdges" x ON x."MapId" = s."MapId" AND x."FromNodeId" = s."FromNodeId" AND x."Direction" = s."Direction"
                             WHERE s."MapId" = e."MapId"
                               AND (x."ToNodeId" IS DISTINCT FROM s."ToNodeId"
                                 OR x."EdgeType" IS DISTINCT FROM s."EdgeType"
                                 OR x."IsTraversable" IS DISTINCT FROM s."IsTraversable"
                                 OR x."IsHidden" IS DISTINCT FROM s."IsHidden")) AS mismatched
                    FROM _redrive_eligible e
                ) r
                WHERE r.extra > 0 OR r.missing > 0 OR r.mismatched > 0;
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: edge topology is not the derived graph after the patch: %. Refusing to record a half-applied patch.', v_conflicts;
                END IF;

                SELECT string_agg(format('%s (%s, expected %s)', target."Id", COALESCE(target."EntryNodeId", '<null>'), m."EntryNodeId"), ', ' ORDER BY target."Id") INTO v_conflicts
                FROM _redrive_maps m
                JOIN _redrive_eligible e ON e."MapId" = m."MapId"
                JOIN "Maps" target ON target."Id" = m."MapId"
                WHERE target."EntryNodeId" IS DISTINCT FROM m."EntryNodeId";
                IF v_conflicts IS NOT NULL THEN
                    RAISE EXCEPTION 'RedriveMapGraphFromZoneLocations: a patched map still names the wrong entry node: %. Refusing to record a half-applied patch.', v_conflicts;
                END IF;

                RAISE NOTICE 'RedriveMapGraphFromZoneLocations: inserted % node(s) and % edge(s); removed % node(s) and % edge(s); re-targeted % door/entry node(s); bumped % map version(s). %/% node(s) and %/% edge slot(s) are the derived graph.',
                    v_inserted_nodes, v_inserted_edges, v_deleted_nodes, v_deleted_edges, v_updated_nodes, v_bumped_maps,
                    v_expected_nodes, v_expected_nodes, v_expected_edges, v_expected_edges;
            END
            $redrive$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PatchSql);
        }

        /// <inheritdoc />
        /// <remarks>
        /// Intentionally empty. This migration both inserts and removes rows; the removed authored rows cannot be
        /// told apart from rows a person has since authored in Foundry, so rolling back is a backup restore or a
        /// reviewed compensating migration (see the class remarks).
        /// </remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
