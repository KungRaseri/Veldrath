---
kind: work-item
date: 2026-11-29
area: infra
card: t_8a4039be
pr: 370
title: "Plain HTTP on the Veldrath hosts redirects to HTTPS: an HTTP-only Traefik twin on the hub"
---

### Session t_8a4039be (2026-11-29) — port `80` answered 503 for `veldrath.com`

`http://veldrath.com/`, `http://api.veldrath.com/` and every other `*.veldrath.com` host answered
`503 Service Unavailable` with no `Location` — Coolify's "Site not available" page — while
`https://veldrath.com/` answered `200`. The card's original mechanism ("the hub forwards plain HTTP to
lab-2, whose routers are `websecure`-only") was wrong; the measured cause is below. **This note
supersedes the port-`80` section (Round 3, lines 63-91) of
[`2026-11-27-t_0a7f407a-prod-publishes-nothing.md`](2026-11-27-t_0a7f407a-prod-publishes-nothing.md)**,
which still says both hosts answer 503 and that making `80` redirect is a
future ops change. That note belongs to another card and must not be edited; the correction lives
here.

**Cause.** On `kung-lab-hub`, `coolify-proxy`'s file provider dynamic config had one `veldrath` router
with `entryPoints: [https, http]` **and** `tls: certResolver: letsencrypt`. Traefik 3.7.16 only serves
a router that carries a TLS section on a TLS entry point, so the plain-HTTP request never matched it
and fell through to Coolify's `catchall-http` router (priority `-1000`), whose `error-pages`
middleware served `/503.html`. Reproduced in a throwaway Traefik 3.7 container: two otherwise
identical routers, the one with `tls: {}` answers 503 on the plain entry point, the one without
answers 200. `kung-lab-2`'s own proxy was not at fault — `curl -I -H 'Host: veldrath.com'
http://192.168.50.100/` answers a redirect on the LAN.

**Fix — host state, not repository state.** In
`kung-lab-hub:/data/coolify/proxy/dynamic/multi-server-routing.yml` (mounted as `/traefik/dynamic/`
in the `coolify-proxy` container) an HTTP-only twin router and its middleware were added; the
existing TLS router and everything below it were left untouched. No Coolify app, published port,
container or image was changed.

```yaml
  middlewares:
    veldrath-redirect-https:
      redirectScheme:
        scheme: https
        permanent: true
  routers:
    veldrath-http:
      rule: 'Host(`veldrath.com`) || Host(`*.veldrath.com`)'
      entryPoints:
        - http
      service: svc-lab-2
      middlewares:
        - veldrath-redirect-https
```

The pre-change file is kept beside it:
`/data/coolify/proxy/dynamic/multi-server-routing.yml.bak-20261129-203104Z`, md5
`b110f4f0198b23069b22a46e4cd1ae13`. Applied by writing a temporary file and atomic-renaming it over
the live one, so Traefik's file provider never watched a half-written config (it reloads on change,
no restart needed).

**Rollback** (file provider reloads, no restart, no app impact):

```bash
ssh root@192.168.50.130
docker exec coolify-proxy cp /traefik/dynamic/multi-server-routing.yml.bak-20261129-203104Z \
  /traefik/dynamic/multi-server-routing.yml
```

**Measured after the change** (`curl -sS -o /dev/null -w '%{http_code} %{redirect_url}\n'`, from the
LAN and pinned to the edge's public address `199.36.89.7`, which is the lab's own WAN IP):

| Request | Result |
|---|---|
| `http://veldrath.com/` | `301 https://veldrath.com/` |
| `http://api.veldrath.com/` | `301 https://api.veldrath.com/` |
| `http://herald.veldrath.com/` | `301 https://herald.veldrath.com/` |
| `HEAD` | `308`, same URL |
| `/foundry/character/42?x=1` | `https://veldrath.com/foundry/character/42?x=1` (path and query kept) |
| `https://veldrath.com/` | `200` (unchanged) |
| hub access log | router `veldrath-http@file`, status `301` |

External confirmation: check-host.net nodes (Indonesia, Iran, Italy for `veldrath.com`; Italy, Poland
for `api.veldrath.com`) report `301 Moved Permanently` from `199.36.89.7`.

**Other domains on the same file, measured 2026-11-29 — still 503 on `80`, deliberately out of this
card** (same TLS-router cause, same twin-router fix applies when their owners want it):
`*.kungraseri.dev` (`sv1`, `sv2`, `sv3`, plus any unconfigured name), `familyforge.quest` (apex,
`www`, unconfigured). Not 503-on-this-edge: `redsyndicate.org` and `www.redsyndicate.org` resolve to
Vercel (`216.198.79.1` / `64.29.17.1`) and answer `308` there; only an unconfigured
`*.redsyndicate.org` name reaches the hub. `kungraseri.dev`'s apex is likewise Vercel.

**Durability.** Nothing in CI reads or guards this file: it is host state on `kung-lab-hub`, so a
Coolify proxy reinstall (or a reinstall that regenerates the dynamic config) drops `veldrath-http`
and the redirect with it. The check is one command —
`curl -sS -o /dev/null -w '%{http_code} %{redirect_url}\n' http://veldrath.com/` → `301
https://veldrath.com/`.

**Repository side.** `docs/deployment.md`'s "Firewall and published ports" section now states the
measured redirect, the host path, the durability caveat, and the corrected other-domains list
(PR #370, repo-only — `docs/deployment.md` is outside the `docfx.json` allowlist, so this is not on
docs.veldrath.com).
