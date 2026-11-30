---
kind: work-item
date: 2026-11-29
area: infra
card: t_0ad92299
title: "The prod overlay pulled ghcr.io images that no workflow publishes any more"
---

### Session t_0ad92299 (2026-11-29) — `docker-compose.prod.yml` named the retired registry

Follow-up to [`2026-11-27-t_0a7f407a-prod-publishes-nothing.md`](2026-11-27-t_0a7f407a-prod-publishes-nothing.md),
which fixed the overlay's port publications and left the image paths alone. `docker-compose.coolify.yml`
was repointed at the Forgejo registry during the migration; the overlay was not, so its three app
services pulled `ghcr.io/kungraseri/veldrath-{server,web,discord}:latest` and its comment claimed
"CI pushes this on every merge to main". Nothing has pushed to GHCR since the Forgejo migration:
that tag is frozen at whatever the GitHub-era pipeline last wrote.

**Evidence that the Forgejo paths are the published ones** (from the API and the public job logs, not
from the docs alone): every component workflow sets `REGISTRY: git.kungraseri.cloud` plus
`IMAGE_NAME: veldrath-{server,web,discord}`, computes the path as
`${REGISTRY}/${OWNER_LC}/${IMAGE_NAME}` (`Veldrath` → `veldrath`), and its `package` job runs only on
`if: (workflow_dispatch && inputs.publish) || (push && refs/heads/main)`. The last `main` publish
(run 4876/4875/4874, 2026-11-26) logged:

```
pushing manifest for git.kungraseri.cloud/veldrath/veldrath-server:latest@sha256:2d714407…
pushing manifest for git.kungraseri.cloud/veldrath/veldrath-discord:latest@sha256:b5232910…
pushing manifest for git.kungraseri.cloud/veldrath/veldrath-web:latest@sha256:9ac51339…
```

The second tag differs per component — `:0.1.x` for server and discord, `:github.sha` for web — so
`:latest` is the only tag the overlay can name for all three. `:latest` is the **last release**, not
the development head: a push to `development` publishes nothing.

**Fix:** the three image lines now name `git.kungraseri.cloud/veldrath/veldrath-{server,web,discord}:latest`,
and the header states the registry, the main-only publish, and the `docker login
git.kungraseri.cloud` a host needs first (without credentials the pull 401s — an anonymous
`/v2/…/tags/list` is 401 on this registry, so the login is not optional). `docs/deployment.md`'s
"Production-like local" bullet and the "What each production path publishes" table say the same.

**The image lines alone were not enough — the overlay never pulled.** `image:` in an overlay does not
replace the base file's `build:`; both keys survive the merge. Measured: with only the image lines
changed, `docker compose -f docker-compose.yml -f docker-compose.prod.yml config` still rendered three
`build:` blocks, and `up` prefers the build — so a host would have built from its checkout and the
registry change would have been invisible. Each of `server`, `web` and `discord` now carries
`build: !reset null` and `pull_policy: always`; the merge then renders 0 `build:` keys and 3
`pull_policy: always`, and `up` pulls the published tag on every run instead of keeping a stale local
`:latest`. This is the same class of bug as the ports: a key that looks replaced is merged.

**Gates run:** `node scripts/check-prod-ports.mjs` exit 0 (7 services, 0 published);
`docker compose -f docker-compose.yml -f docker-compose.prod.yml config` renders the three Forgejo
images and `grep -c published:` = 0; `node --test scripts/tests/prod-ports.test.mjs` 13/13;
`node scripts/check-markdown-links.mjs` 257 files clean; `scripts/memory/memory-index.mjs --check`
valid; `scripts/ci-merge-gate.sh --lint` OK. `grep -i ghcr docker-compose.prod.yml` is empty.

**Left as follow-ups, deliberately out of this card's scope:**

- `docker-compose.coolify.yml` still *says* GHCR in two header comments ("All application services use
  pre-built GHCR images", "Configure GHCR registry credentials in Coolify") while its `image:` lines are
  already `git.kungraseri.cloud/veldrath/…`. That is the same drift in the sibling file, and it points an
  operator at the wrong registry credentials.
- Nothing asserts the compose image paths or the `!reset` on `build:`. The port version of this bug got
  `scripts/check-prod-ports.mjs`; the registry/build version has no equivalent, so a future edit can
  reintroduce any registry path, or drop `build: !reset null` and silently go back to building, without
  a red job. `scripts/tests/prod-ports.test.mjs` already renders both files, so the assertion is cheap.
