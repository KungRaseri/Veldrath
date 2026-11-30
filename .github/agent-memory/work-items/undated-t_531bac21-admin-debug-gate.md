---
kind: work-item
date: undated
area: auth
card: t_531bac21
title: "Development tooling requires admin.debug, which is now authority-widening"
---

### Session — `admin.debug` becomes the gate for `/api/dev/**` (card t_d30c16e1)

Decision (t_531bac21, option 1): the dev tooling group requires the declared-but-unused `admin.debug`
permission **in addition to** the existing Development/Test environment check. The claim is not reserved,
removed or renamed, and the seeded `Developer` and `Admin` roles keep their default grants, so an explicit
per-account grant works too.

What the code looks like now:

- **`DevEndpoints.MapDevEndpoints`** calls `RequireAuthorization(Permissions.DebugAccess)` on the group. The
  policy already exists — `AuthSetup.AddAuthorizationPolicies` generates one per `Permissions.All` entry — so
  there is no new policy, startup loop, duplicate role check or route change. Each handler keeps its own
  `IsDevEnvironment` guard, its `403` problem body and its semantics: an authorized caller on a deployed
  server still gets `403 "Dev endpoints are not available."`, and an anonymous caller still gets `401`.
- **`Permissions.AuthorityWidening`** now lists `DebugAccess` (the four-entry floor is unchanged). Activating
  the permission administers *other accounts'* character state — it moves and levels any character by id — so
  an `admin.roles`-only actor may grant it to another account through the audited workflow but not to itself.
  `GrantPermissionAsync` reads that set already; no handler edit.
- **Tests** exercise the real bearer/Identity pipeline. `DevEndpointTests` grants the seeded `Developer` role
  only to the callers of the success cases; an ordinary authenticated player gets `403` on all five routes and
  leaves stored zone, location and experience untouched; a claim-only account (no role) gets `200`, proving the
  gate is the permission, not a role name. The production-host test grants the caller the exact claim through
  `UserManager`, asserts the grant landed, and keeps `403` on all five routes — so it proves the *environment*
  refused an otherwise authorized caller. `AdminUserManagementEndpointTests` pins the self-grant `403` (claim
  absent, no `grant_permission` audit), the permitted-and-audited grant to another account, and the
  classification itself.
- **Real-stack consumers** prepare through a separate setup identity: `web/client/tests/support/dev.ts`'s
  `withDevSetupToken(browser, use)` registers a throwaway account in its own browser context, provisions it with
  a game token, grants `Developer` with the existing `grantRoles`, and hands the callback that account's token.
  The gameplay accounts in `a1-drowning-pits`, `a1-grevenmire`, `a1-the-halrow` and `encounters` stay ordinary
  players for the browser, the hub and `/api/characters`.

Rollout caveat: stored grants are kept and nothing is migrated, so any account that already holds
`admin.debug` — including a direct grant made while the permission was inert — keeps dev tooling access on a
Development/Test stack. An operator enabling this on a shared stack should review those grants first.

Test caveat: the real-stack preparation only works where the access-snapshot cache is disabled
(`Auth__AccessCacheSeconds=0`, set by `scripts/e2e-stack.sh` and the authenticated CI job), because
`grantRoles` writes the Identity join table directly instead of going through the admin endpoint that
invalidates the cache.

Not changed, deliberately: `Veldrath.Server/Data/Entities/Zone.cs`'s summary still says `GET /api/dev/zones`
"requires `IsDevelopment()`" — true but now incomplete (the group also requires `admin.debug`). It was outside
this card's scope; a later content/entity pass can correct the sentence.
