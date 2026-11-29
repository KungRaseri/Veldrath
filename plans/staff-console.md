# Staff console

🔧 **Live** — opened 2026-11-28; phases H1–H4 outlined, no cards yet.

This plan records the decisions for the Veldrath staff console. H1 ships without waiting for the derived graph work.

## Decisions

- Re-host staff tools in a new SvelteKit route group at `web/client/src/routes/(staff)/staff/`. Do not put `/staff` inside `(admin)` or `(foundry)`.
- Give Curators auditing content and Game Masters answering player questions the same pages. Show panels by permission, not by role name. Separate pages would read the same data and drift apart.
- Make `/staff` a work queue, not a directory of tools. The queue is for pending reviews, open reports, failing health checks, unreachable-content warnings, and deploys in flight. v1 includes only rows backed by data available today.
- Define navigation in one manifest. Each entry represents an object type and lists the permissions its panels need. Add tools as panels on existing pages, not as new top-level sections.
- Keep the console read-only. Link to Foundry for map and content edits.
- Use the same read endpoints in three places: `/staff` for work across objects, the game shell for the current character, and Foundry for the map being edited.
- Limit the community author view to a signed-in author's own maps and where they sit in the world. The view is read-only.
- Keep `/admin` Admin-only. Do not widen the `(admin)` layout gate.
- Give Game Masters `content.view` so they can read the world. The role defaults are easy to change later, so the grant needs no further design.

## Routes and access

Gate the `(staff)` layout with `hasAnyPermission`, following the `(admin)` layout's pattern of listing the accepted capabilities. Use `[ManageUsers, ManageRoles, ManageContent, ViewContent, ViewPlayers, DebugAccess]` as the proposed list. Check each panel's permissions separately.

| Route | Purpose and access |
| --- | --- |
| `/staff` | Work queue. Show each row type only to callers who can read its source. |
| `/staff/world` | Read-only region → zone → zone location → map tree. Requires `content.view`. |
| `/staff/world/[mapId]` | Nodes, edges, validation issues, and reverse references for one map. Requires `content.view`. |
| `/staff/characters` | Character section. |
| `/staff/characters/[id]` | Current node and unlocks for one character. Include reachability when the C3 path planner is available. |
| `/staff/accounts` | Read from the existing admin user endpoints. Requires `admin.users` or `admin.roles`. |
| `/staff/content` | Content catalogue entry point. |
| `/staff/servers` | Status and instances. Requires an `admin.*` permission. |
| `/staff/audit` | Content audit. Requires `content.view`. Link to it from the queue. |

v1 adds routes without moving or deleting existing pages. Move a page only when the same change removes the page at its old route and adds a redirect there. Keep `/admin/*`, `/foundry/*`, `/mod/*`, and `/editorial/*` working.

### v1 queue

| Row | Source |
| --- | --- |
| Submissions awaiting review | `/foundry/submissions` |
| Unresolved reports | Moderation report endpoints |
| Content-audit errors | Existing content audit |

Leave out queue rows that need data the plan does not have yet.

## Existing constraints

Veldrath has a .NET server in `Veldrath.Server`, with feature slices under `Veldrath.Server/Features/`. The SvelteKit client is in `web/client`. Content data is in `RealmEngine.Data`.

Each existing route group draws its own side navigation. `web/client/src/lib/navigation.ts` only exports a helper that appends `redirectTo`. There is no shared navigation model, navigation component, or staff component.

| Layout | Current gate |
| --- | --- |
| `(admin)/+layout.server.ts` | `requireUser`, then `Permissions.ManageUsers` or `Permissions.ManageRoles`. Its comment says each page gates its own API with the permission that API requires. |
| `(mod)/+layout.server.ts` | `Permissions.ViewPlayers` (`players.view`). |
| `(editorial)/+layout.server.ts` | `Permissions.ManageContent` (`content.manage`). |
| `(foundry)/+layout.server.ts` | Signed-in account. The shell gets `canManageContent` from `content.manage`, `canReview` from `content.review`, and `canAudit` from `content.view`. |

Foundry separates portal access from audit access. `(foundry)/world-health/+page.server.ts` requires `Permissions.ViewContent`.

### Map reads and ownership

`web/client/src/lib/server/maps-api.ts` calls `/api/content/maps` and `/api/content/maps/{mapId}`. Its comments say both require `content.view`.

`Veldrath.Server/Features/Content/MapCaller.cs` and `Veldrath.Server/Features/Content/MapEditorService.cs` limit map visibility. A caller without `content.manage` sees active maps and drafts they created. A caller with `content.manage` sees every draft.

`Map` records `CreatedByAccountId` and `SubmittedByAccountId`. No other content entity records an author, and there is no submission-author table. The own-content view can cover maps only.

`MapEditorService.ReconcileEdges` writes the `Map`, `MapNode`, and `MapEdge` rows that make up the authored graph. `TravelToNodeHubCommand` reads outgoing edges from the same repository. `GetMapGraphHubCommand` resolves the current character's map and removes hidden nodes.

The world model is Region → Zone → ZoneLocation → Zone → Region. `ZoneLocationConnection` records links between zone locations. The seeder derives edges from those links as part of the graph work in progress on C1–C3.

### Permission grants

Grants are per-user Identity claims with type `"permission"` and the permission string as the value. There is no grant entity with a `scope` or `author` column.

## Decision: Game Master world access

Game Masters gain `content.view`. Add it to the GameMaster defaults in `Roles.DefaultPermissionsFor`, and ship the change with H2 so the world panels have a reader who needs them.

The defaults are cheap to revisit. If the wider read turns out to be wrong for Game Masters, remove the one line; nothing else depends on it.

The world panels are gated on `content.view`, and a Game Master holds `players.view` only. Without the grant a Game Master cannot call `/api/content/maps` and cannot see the map needed to answer "why can't this player move?". The flags follow the permission, so a Game Master will also see the content audit after the change.

A separate `world.inspect` permission was rejected. It needs a new constant, classification in `NonEscalating` for the self-grant test, default grants for five roles, and every world read endpoint would have to accept it alongside `content.view`.

## Phases

### H1 — Staff layout, navigation, queue, and audit

Add the `(staff)` group, its layout gate, the manifest navigation, and the `/staff` queue. Add `/staff/audit` with a link to today's audit. Use existing endpoints only.

Done when the layout checks staff capabilities, the manifest shows entries by permission, the queue shows the three v1 row types to callers who can read them, and the audit link respects `content.view`. H1 ships independently of C1–C3.

### H2 — World pages

Add the region → zone → zone location → map tree and `/staff/world/[mapId]`. Start when the C1 derived graph is present. Read the derived edges instead of deriving them again.

Done when callers with `content.view` can browse the tree and inspect a map's nodes, edges, validation issues, and reverse references without editing it, and GameMaster defaults include `content.view`.

The second hop waits. H2 does not render a node's `TargetMapId` and `TargetNodeId` as a link to the target map; showing those nodes as cross-links to `/staff/world/[mapId]` is a later phase.

### H3 — Character pages

Add `/staff/characters` and `/staff/characters/[id]` with current node, unlocks, and reachability. Reachability depends on the C3 path planner. Call that planner rather than implementing another one.

Done when the character detail shows current node and unlocks, and the reachability panel uses the C3 planner.

### H4 — Game overlay, Foundry panel, and own-content view

Add a read-only overlay to the game shell used by `web/client/src/routes/play/[id]/+page.svelte`. Show the current node and unlocked exits. Show the teleport link only to callers with `world.teleport`.

Add a read-only panel to the Foundry map page showing reverse references for the map being edited. The game overlay and Foundry panel use the same read endpoints as `/staff`.

Add a read-only view that shows signed-in community authors the maps they created and where those maps sit in the world.

Done when the game overlay and Foundry panel read from the shared endpoints, the teleport link follows `world.teleport`, and the own-content view shows only the signed-in author's maps.

## Unchecked

- Whether `(staff)` or `/staff` collides with anything in the client.
- Whether a SvelteKit server load can call the moderation report endpoints without `players.view` on the account. The exact helper was not read.
- Which severity values the content audit returns. The page filters on `Error` and `Warning`.

## What v1 does not do

- No new write paths or authoring pipeline.
- No reputation system.
- No per-Curator scoping. Grants have no `scope` column.
- No merge of `/admin/*` or `/mod/*` into `/staff`.
- No new permission constant.
- No change to the game shell's rendering.