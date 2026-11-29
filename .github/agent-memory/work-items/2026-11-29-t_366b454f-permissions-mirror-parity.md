---
kind: work-item
date: 2026-11-29
area: web
card: t_366b454f
title: "The web permission mirror carries all sixteen server permissions, and a parity suite holds it"
---

### Session — the permission mirror catches up with the server (card t_366b454f)

`web/client/src/lib/server/access.ts` mirrors `Veldrath.Server/Features/Auth/Permissions.cs` by hand, and it had
drifted to 11 of the server's 16 constants. The account page (`/admin/users/[id]`) builds its grant dropdown from
`Object.values(Permissions)`, so since PR #337 made that dropdown reachable by an `admin.roles`-only operator it
could not offer `players.suspend`, `world.teleport`, `world.give`, `world.events` or `admin.debug` — the API accepts
those grants, the console could not express them — and `hasPermission()` could never gate on them.

- The five constants are added under the server's own names (`SuspendPlayers`, `TeleportPlayers`, `GiveItems`,
  `RunEvents`, `DebugAccess`), and the object now follows the C# file's order so a reader can compare the two side by
  side. The doc comment says why the order matters and names the guard.
- Nothing is excluded from the dropdown on purpose, and the parity suite records that decision where an exemption
  would go (`EXCLUDED`, empty). `admin.debug` is the one that looks excludable — it unlocks `/api/dev/**` — but the
  server allows an `admin.roles` holder to grant it to *another* account (`Permissions.AuthorityWidening` only
  refuses a self-directed grant), and the dev endpoints already refuse to serve outside Development/Test, so hiding
  it would refuse a grant the API accepts rather than protect anything.
- `web/client/src/lib/parity/permissions-mirror.test.ts` (new) parses the C# file for `public const string X = "…"`
  and compares it with the shipped `Permissions` object in both directions: a missing constant, a renamed value and a
  web-only constant each fail with the offending names. It also asserts the account page still builds the dropdown
  from `allPermissions: Object.values(Permissions)`, so a second hand-written subset cannot reintroduce the drift.

Red first, then green: the suite was written and run before the fix, and failed with exactly the five missing
entries (`SuspendPlayers = "players.suspend"`, `TeleportPlayers = "world.teleport"`, `GiveItems = "world.give"`,
`RunEvents = "world.events"`, `DebugAccess = "admin.debug"`). After adding them: parity folder 10 files / 63 tests
pass, `npm run typecheck` 0 errors 0 warnings, `npm run lint` clean (Prettier + ESLint), full web unit suite 109
files / 1638 tests pass. No server change was needed.

**Found while comparing the two catalogues, not fixed here (out of this card's scope):** the *role* catalogue in
`web/client/src/routes/(admin)/admin/roles/+page.server.ts` also hand-mirrors `Roles.DefaultPermissionsFor` and has
drifted the same way — `Moderator` lists `players.ban` the server does not grant, `GameMaster` omits
`world.teleport` / `world.give` / `world.events` / `players.suspend` (its own description promises teleport, give
items and run events), and `Developer` omits `admin.debug`. Fixed by a follow-up card; the same source-parsing
approach would hold it.
