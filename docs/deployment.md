# Deployment — Coolify + Traefik

Veldrath deploys as a Docker Compose stack managed by **Coolify**. Coolify's
built-in Traefik handles TLS termination, host routing, and forwarded headers.
There is **no Caddy** in the deployment path.

## Stack

Coolify runs **one Dockerfile-based resource per service**; it builds each image
from this repository. Compose files are for local development only.

| Service | Coolify base / Dockerfile | Internal port | Public host |
|---|---|---|---|
| `server` | `/` / [`Veldrath.Server/Dockerfile`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/Veldrath.Server/Dockerfile) | 8080 | `api.veldrath.com` |
| `web` | `/web` / [`web/client/Dockerfile`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/web/client/Dockerfile) | 8081 | `veldrath.com` |
| `discord` | `/` / [`Veldrath.Discord/Dockerfile`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/Veldrath.Discord/Dockerfile) | 8083 | none |
| `postgres` | Coolify-managed Postgres | 5432 | none |

For the web resource set the Coolify fields to:

- **Base Directory:** `/web`
- **Dockerfile Location:** `/client/Dockerfile`
- **Port:** `8081`
- **Health check:** `http://localhost:8081/`
- **Build args:** `PUBLIC_API_URL=https://api.veldrath.com`,
  `PUBLIC_HUB_URL=https://api.veldrath.com/hubs/game`

SvelteKit resolves public env vars in two places: it inlines them into the browser
bundle at build time, and it validates them from `process.env` when `node build`
starts. [`web/client/Dockerfile`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/web/client/Dockerfile) handles both — the
runtime stage re-declares the build args as `ENV` defaults, so passing only the
build args above is enough to boot. If you also set `PUBLIC_API_URL` /
`PUBLIC_HUB_URL` as runtime environment variables (optional), they must match the
build args value-for-value; a mismatch leaves SSR pointing at a different host
than the browser bundle.

## Required Coolify secrets

| Variable | Used by | Notes |
|---|---|---|
| `POSTGRES_HOST` / `POSTGRES_PORT` / `POSTGRES_DB` / `POSTGRES_USER` / `POSTGRES_PASSWORD` | server | Builds the .NET connection string. |
| `DATABASE_URL` | web | Better Auth/Drizzle connection. Must be able to create the `auth` schema on first boot. |
| `Web__BaseUrl` | server | Public site origin (`https://veldrath.com`); email links and the default SignalR CORS origin. Must equal the web's `ORIGIN` / `BETTER_AUTH_URL`. |
| `JWT_KEY` | server + web | Shared HMAC signing key, at least 32 chars. Must be **byte-identical** on both resources — the web mints game tokens with it and the server validates them, so any drift surfaces as `401` on `/api/characters` (see [the troubleshooting steps](coolify-deployment.md#troubleshooting-401-from-the-game-api)). |
| `BETTER_AUTH_SECRET` | web | Better Auth session secret, at least 32 chars. |
| `INTERNAL_BRIDGE_TOKEN` | server + web | Shared secret for the internal SvelteKit → server transactional-email relay (the server owns SMTP). |
| `DISCORD_TOKEN` | discord | Bot token. |
| `EMAIL_SMTP_HOST` / `EMAIL_USER` / `EMAIL_PASSWORD` | server | Outbound email. |
| `SEQ_ADMIN_PASSWORD` / `GF_ADMIN_PASSWORD` | seq / grafana | Admin passwords. |

Optional OAuth provider credentials — read by **Better Auth on the web resource only** (the .NET
server registers no social providers):

```ini
OAUTH_DISCORD_CLIENT_ID
OAUTH_DISCORD_CLIENT_SECRET
OAUTH_GOOGLE_CLIENT_ID
OAUTH_GOOGLE_CLIENT_SECRET
OAUTH_MICROSOFT_CLIENT_ID
OAUTH_MICROSOFT_CLIENT_SECRET
OAUTH_MICROSOFT_TENANT_ID
```

Register these redirect URIs with each provider:

- Discord: `https://veldrath.com/api/auth/callback/discord`
- Google: `https://veldrath.com/api/auth/callback/google`
- Microsoft: `https://veldrath.com/api/auth/callback/microsoft`

For local development use `http://localhost:5173/api/auth/callback/{provider}`.
The compose files map the `OAUTH_*` variables into the web container's
`DISCORD_CLIENT_ID`, `GOOGLE_CLIENT_ID`, and `MICROSOFT_CLIENT_ID` variables.

## First boot and migrations

The two applications own different schemas:

- **Veldrath.Server** applies its EF Core migrations to the `public` schema at
  startup.
- **The SvelteKit web app** runs Drizzle auth migrations before adapter-node starts.

The web entrypoint in [`web/client/docker-entrypoint.sh`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/web/client/docker-entrypoint.sh):

1. Waits for the auth database to accept connections.
2. Runs [`web/migrate.mjs`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/web/migrate.mjs), which creates the `auth` schema
   if needed and applies every pending Drizzle migration.
3. Starts the SvelteKit server.

Drizzle and Better Auth tables are schema-qualified (`auth.user`,
`auth.session`, `auth.account`, `auth.verification`). The migration bookkeeping
table is `auth.__drizzle_migrations`. Runtime and `drizzle-kit` use the same
table, so repeated container restarts are idempotent.

For a Coolify-managed Postgres, the `DATABASE_URL` user must have `CREATE` on
the database. The owner user created by Coolify normally has this. If you use a
separate least-privilege role, create it and grant:

```sql
CREATE SCHEMA IF NOT EXISTS auth;
GRANT CONNECT ON DATABASE veldrath TO veldrath_auth;
GRANT CREATE ON DATABASE veldrath TO veldrath_auth;
GRANT USAGE, CREATE ON SCHEMA auth TO veldrath_auth;
ALTER ROLE veldrath_auth SET search_path = auth;
```

The local compose stack automates this with
[`config/postgres/init-auth-schema.sh`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/config/postgres/init-auth-schema.sh),
which Postgres runs on a fresh volume. Existing volumes need the SQL run once.

## Migrating existing accounts

Copy existing ASP.NET Core Identity accounts into Better Auth before cutover:

```bash
MIGRATION_DATABASE_URL="postgres://user:pass@host:5432/veldrath" \
  node web/scripts/migrate-identity-accounts.mjs --dry-run

# Re-run without --dry-run to apply
```

The script:

- Copies `AspNetUsers` → `auth.user` using the same GUID.
- Copies `AspNetUsers.PasswordHash` → `auth.account`
  (`provider_id = 'credential'`, `issuer = 'local:credential'`).
- Copies `AspNetUserLogins` → `auth.account` with
  `issuer = 'local:oauth:{provider}'`.
- Is idempotent and leaves existing Better Auth users untouched.

Existing Identity PBKDF2 password hashes keep working because Better Auth uses the
dual-format verifier in
[`web/client/src/lib/server/auth-password.ts`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/web/client/src/lib/server/auth-password.ts).
A password change writes a Better Auth scrypt hash.

The migration role must be able to read `public."AspNetUsers"` and write `auth.*`;
the restricted `veldrath_auth` role cannot, which is why `MIGRATION_DATABASE_URL`
uses the owner/admin connection. `AspNetUsers` must stay: the server still provisions an
Identity row per Better Auth account to carry RBAC roles and permissions
(`JwtClaimsEnrichment` → `RolePermissionResolver`), even though no client signs in with an
Identity password any more.

## Deploying

1. Create one Coolify **Dockerfile** resource per service (see the table above).
2. Point each resource at this repository and set its base directory, Dockerfile
   location, container port, health check, and environment variables.
3. For the web resource set `PUBLIC_API_URL` and `PUBLIC_HUB_URL` as build args.
   The image already carries them as runtime `ENV` defaults (SvelteKit validates
   public vars at startup), so no runtime duplicates are required — only add them
   at runtime if you must and keep the values identical.
4. Set the required secrets listed above and deploy. Traefik routes:
   - `veldrath.com` → `web:8081`
   - `api.veldrath.com` → `server:8080`
5. Confirm health:
   - `https://veldrath.com/`
   - `https://api.veldrath.com/health`

## Reverse proxy

No Caddy. The SvelteKit container trusts Coolify's Traefik forwarding headers:

```ini
PROTOCOL_HEADER=x-forwarded-proto
HOST_HEADER=x-forwarded-host
ADDRESS_HEADER=x-forwarded-for
XFF_DEPTH=1
```

Set `ORIGIN` and `BETTER_AUTH_URL` to the public HTTPS origin. The .NET server
also trusts forwarded headers through `UseForwardedHeaders`.

## Firewall and published ports

This is the answer to "what may be reachable from the internet". Two layers decide it, and only
the second one is under this repository's control.

**Ports open at the edge.** Only `80/tcp` and `443/tcp` accept connections from the internet, and
only `443` serves Veldrath — plain HTTP answers a redirect to the `https://` URL. `kung-lab-hub`
(`192.168.50.130`) terminates TLS at its own `coolify-proxy` and routes by host name: a router
forwards to a container on that host over its Docker network, or — for the Veldrath hosts — over the
LAN to `https://192.168.50.100:443`, where `kung-lab-2`'s `coolify-proxy` terminates TLS again and
reaches the Veldrath containers (the server and the web app) over *that* host's Docker network by
container name. No
application port is opened to the internet. Measured on 2026-11-27, with the `80/tcp` row re-measured
on 2026-11-29, from [check-host.net](https://check-host.net) nodes, which are outside the LAN:

| Port | From the internet | Why |
|---|---|---|
| `80/tcp` | open | answers `301` to the matching `https://` URL, keeping path and query; a non-`GET` request gets `308` so its method and body survive |
| `443/tcp` | open | Traefik TLS for every Veldrath host |
| `22/tcp` | timed out | SSH is LAN and tailnet only |
| `3306`, `5432`, `6379`, `4222`, `25565`, `7777` | timed out | no production service publishes them |
| `5433`, `8081`, `9000`–`9003` | timed out | the development compose mappings, cleared by the production overlay |
| `8080` | timed out | `coolify-proxy` publishes it on both Coolify hosts, but the edge forwards only `80`/`443`; it belongs to Coolify, not Veldrath |

`http://veldrath.com/`, `http://api.veldrath.com/` and every other `*.veldrath.com` host answers
`301` to its `https://` URL — measured 2026-11-29 with
`curl -sS -o /dev/null -w '%{http_code} %{redirect_url}\n'` from the LAN and against the edge's
public address (`199.36.89.7`), both printing `301 https://veldrath.com/`; `HEAD` gets `308`, and
path and query survive (`/foundry/character/42?x=1` → `https://veldrath.com/foundry/character/42?x=1`).

The redirect is an edge router, not the application, and it is host state, not repository state: it
lives in `/data/coolify/proxy/dynamic/multi-server-routing.yml` on `kung-lab-hub` (`/traefik/dynamic/`
inside the `coolify-proxy` container), and no CI job reads or guards that file, so a Coolify proxy
reinstall would drop the router and the redirect with it. Until 2026-11-29 these hosts answered `503
Service Unavailable` — Coolify's error page, no `Location` header — measured with `curl -I` locally
and from two check-host.net nodes. In that file the `veldrath` router was listed on both entry points
but also declared `tls: certResolver: letsencrypt`, and a Traefik router that declares a TLS section
is only served on a TLS entry point: the plain-HTTP request skipped it and fell through to Coolify's
`catchall-http` router (priority `-1000`), whose `error-pages` middleware served the 503 page. Adding
a middleware to that router would not have fixed it for the same reason. The fix is the shape Forgejo
already used: a separate `veldrath-http` router — `entryPoints: [http]`, no `tls:` block, middleware
`veldrath-redirect-https` (`redirectScheme: {scheme: https, permanent: true}`), same `svc-lab-2`
service. `kung-lab-2`'s own proxy also redirects: `curl -I -H 'Host: veldrath.com'
http://192.168.50.100/` answered `307` when measured on 2026-11-29 — it answered `302` two days
earlier, so read the code as that proxy's current choice rather than a contract — so a request that
reaches it over plain HTTP is answered the same way.

The file's other domains still carry only TLS-bearing routers and still answer `503` on `80`, and the
same two-router fix applies to them when they want it: `*.kungraseri.dev` (`sv1`, `sv2`, `sv3` and an
unconfigured name all `503` from `199.36.89.7`; the apex does not resolve to this edge — it answers
`308` from Vercel) and `familyforge.quest` (apex, `www` and an unconfigured name, all `503`).
`*.redsyndicate.org` is not in that list: its apex and `www` do not resolve to this edge at all —
they point at Vercel (`216.198.79.1` / `64.29.17.1`) and answer `308 https://…` there — and only an
unconfigured name (`zz-probe-9.redsyndicate.org`, `199.36.89.7`) reaches the hub and reuses the 503.

Both hosts run `ufw` with `Default: deny (incoming)`. `kung-lab-hub` allows `80`/`443` from
anywhere, Tailscale's `41641/udp`, and all inbound from `192.168.50.0/24`, `100.64.0.0/10` and
`10.0.0.0/8`, with SSH `22` only from the LAN and the tailnet. `kung-lab-2`, where the Veldrath
resources run, allows SSH from the LAN and the tailnet and nothing else on its INPUT chain. Its
`ufw status` also prints `ALLOW FWD` rules — one `80`/`443` pair per Coolify resource, 12 rules for
six resources on `kung-lab-2` and 32 on the hub today — for the containers of each host's own
`coolify-proxy`. Those are Docker's forwarding path, not an additional reachable port.

`ss -lntp` on `kung-lab-2` shows no listener on any of the retired Veldrath ports (`5433`, `8081`,
`9000`–`9003`) and none on `3306`, `5432`, `6379`, `4222`, `25565` or `7777`. Among the ports in
the table, the only `0.0.0.0` listeners on either host are `22` (sshd) and `80`/`443`/`8080`
(`coolify-proxy`, Coolify's own Traefik); `veldrath-server` is `8080/tcp` container-only. Each
host runs other stacks that publish their own ports — none of those is a Veldrath port, and none
is forwarded at the edge.

**Port publications.** `ufw`'s default-deny does **not** cover a published container port: Docker
installs its own `DOCKER`/`FORWARD` rules that accept the traffic before `ufw`'s INPUT chain sees
it. Measured on `kung-lab-2`: `ufw` reports `default deny incoming`, and `docker-proxy` still
listens on `0.0.0.0:8080` for `coolify-proxy`. The control that actually decides exposure is
therefore the publication itself — a production stack publishes **nothing**, and Traefik reaches
the container by name.

### What each production path publishes

| Path | Publishes | Reached by |
|---|---|---|
| Coolify Dockerfile resource — the real deployment | nothing | Traefik over the Docker network, to the container port (`8080` server, `8081` web) |
| [`docker-compose.coolify.yml`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/docker-compose.coolify.yml) | nothing (`expose` only) | its own Traefik labels |
| [`docker-compose.yml`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/docker-compose.yml) + [`docker-compose.prod.yml`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/docker-compose.prod.yml) | nothing | the reverse proxy on the Docker network; the three app services pull the Forgejo-registry images instead of building |
| [`docker-compose.yml`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/docker-compose.yml) alone (development) | `5433`, `8081`, `9000`, `9001`, `9002`, `9003` | the developer, on their own machine |

Coolify builds each resource from a Dockerfile and never reads a compose file, so the overlay
cannot change what production exposes. It is still held to "nothing", because it is the documented
way to run a production-like stack on a host, and a `docker compose up` there publishes exactly
what the file says.

**`ports: !reset []`, not `ports: []`.** Compose merges `ports` lists across `-f` files. An empty
list in an overlay contributes nothing — it does not clear the base file's mapping — so the old
`docker-compose.prod.yml` rendered `5433`, `8081` and `9000`–`9003` while its comments claimed host
port exposure was removed. `!reset` is the only value that drops an inherited list; every service
that publishes in the base file needs `ports: !reset []` in the overlay.
[`ci-prod-ports.yml`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/.github/workflows/ci-prod-ports.yml)
fails the pull request that misses one.

Verify the merge without deploying:

```bash
docker compose -f docker-compose.yml -f docker-compose.prod.yml config | grep -c published:
# 0

node scripts/check-prod-ports.mjs
# ok: 7 services in docker-compose.yml + docker-compose.prod.yml, plus 1 extra stack(s); 0 host ports published
```

### Allowlist

A port that genuinely must stay published goes in two places: the table below with a one-line
justification, and the `ALLOWLIST` map in
[`scripts/check-prod-ports.mjs`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/scripts/check-prod-ports.mjs).
It is empty today, and it should stay that way: a dashboard or a database belongs on a Traefik
route, not on a host port.

| Published port | Service | Justification |
|---|---|---|
| _(none)_ | | |

### Check after a change

On `kung-lab-2`, where the Veldrath resources run:

```bash
sudo ss -lntp | grep -E '0\.0\.0\.0:(3306|5432|5433|6379|4222|7777|8081|9000|9001|9002|9003|25565)\b'
# no output expected. 8080 is not in the list on purpose: coolify-proxy owns 0.0.0.0:8080 on
# this host. Check the Veldrath container's own mapping directly instead:

docker ps --format '{{.Names}}\t{{.Ports}}' | grep veldrath
# veldrath-server  8080/tcp        — container port only, no 0.0.0.0 mapping
```

On `kung-lab-hub`, the edge host, run the same `ss` command: among the ports in the table, the
only `0.0.0.0` listeners there are `22` (sshd) and `80`/`443`/`8080` (`coolify-proxy`). Both hosts
also carry other stacks on their own ports; the grep is deliberately scoped to the ports Veldrath
ever published, so those never produce a false alarm.

From outside the LAN — a VPS, or a laptop on a phone hotspot, never a shell on the host itself:

```bash
nmap -Pn -p- --max-rate 200 veldrath.com api.veldrath.com
# expected: 80/tcp and 443/tcp open, everything else filtered
```

Then confirm the two open ports behave as documented:

```bash
curl -sS -o /dev/null -w 'https %{http_code}\n' https://veldrath.com/    # 200
curl -sS -o /dev/null -w 'http  %{http_code} %{redirect_url}\n' http://veldrath.com/   # 301 https://veldrath.com/
```

`--max-rate 200` finishes a full-range scan in a few minutes without looking like a flood. A port
that answers from the LAN but not from the internet is still worth removing: the LAN is not a trust
boundary, and every device on it — including a compromised one — can reach the port.

## Local deployment

- Local development: [`docker-compose.yml`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/docker-compose.yml) with
  `docker compose up -d --build` (web on `http://localhost:8081`).
- Hot-reload web development: `docker compose -f docker-compose.dev.yml up web`
  (Vite on `http://localhost:8081`) or `cd web && npm run dev` (port 5173).
- Production-like local: [`docker-compose.prod.yml`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/docker-compose.prod.yml)
  as an overlay, with an external reverse proxy on the Docker network. It does not build: it pulls
  `git.kungraseri.cloud/veldrath/veldrath-{server,web,discord}:latest` from the Forgejo container
  registry, so the host needs `docker login git.kungraseri.cloud` first (the pull is a 401 without
  credentials), `pull_policy: always` makes `up` re-pull rather than reuse a local copy, and `:latest` is
  whatever the last push to `main` published — [`ci-server.yml`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/.github/workflows/ci-server.yml),
  [`ci-web.yml`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/.github/workflows/ci-web.yml)
  and [`ci-discord.yml`](https://git.kungraseri.cloud/Veldrath/Veldrath/src/branch/main/.github/workflows/ci-discord.yml)
  publish only there, never from `development`. Registry and credentials: [`ci-forgejo.md`](ci-forgejo.md), "Container registry".
- Coolify uses Dockerfile resources, not a compose file.

The retired Blazor `Veldrath.Web` and `RealmFoundry` containers and the Caddy
configuration are retired.
