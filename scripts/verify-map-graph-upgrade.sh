#!/usr/bin/env bash
# Prove the RedriveMapGraphFromZoneLocations upgrade on disposable PostgreSQL 17.
#
# Why this script exists
# ----------------------
# The migration is data-only, and the test factories use EnsureCreated(), so no unit test can prove it: the only
# honest proof is an old server seeding an old database, the new server starting on that same database, and the
# resulting rows being read back and compared with the graph a fresh database gets. This script does exactly that:
#
#   authored     a database seeded by the server from before the derivation (#358): 23 maps, 149 nodes, 335
#                edges, one ':entry' arrival node per map. Production and every long-lived install are in this shape.
#   fresh        an empty database; the seeder creates the derived graph (23/147/198) and the migration returns
#   upgrade      the authored database with unrelated authoring on it: the patch must converge on the derived graph,
#                leave the authoring alone, bump each changed map exactly once, survive a restart unchanged, and
#                replay its own body as a no-op
#   equivalent   a derived edge slot already filled by an edge with the derived topology but another uuid and a
#                label: the patch must keep it and not insert the frozen uuid
#   draft        a Foundry-authored map (a creator on the map row) next to the seed-owned ones: never touched
#   pre-270      a database seeded before the doors backfill (#270): both migrations run in order, and the result is
#                the same derived graph — the chain converges, not just the last step
#   conflicts    an incompatible node identity, a frozen uuid already worn by another edge, and a named map with
#                another owner: the server must refuse to start, name the exact conflict, and leave no partial rows
#                and no migration-history row
#
# Isolation, because this must never be why somebody loses a world:
#   * its own container (unique name, no volume, removed when stopped) on a localhost-only ephemeral port;
#   * its own databases, cloned from the old server's seed;
#   * only API processes this script started, stopped by pid and by the port they took;
#   * old revisions run from throwaway git worktrees, removed on exit.
#
# Usage:
#   bash scripts/verify-map-graph-upgrade.sh            # run everything, clean up
#   bash scripts/verify-map-graph-upgrade.sh --keep     # leave the temp dir, databases and worktrees for poking
#
# Requirements: docker (postgres:17-alpine), dotnet SDK 10 (local tool manifest), curl, python3, git.
# Do not run this against a database you care about: every database it touches is created by it.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export PATH="${HOME}/.dotnet:${PATH}"

KEEP=0
if [ "${1:-}" = "--keep" ]; then KEEP=1; fi

DOTNET="${DOTNET:-dotnet}"
DOCKER="${DOCKER:-docker}"
PG_IMAGE="${PG_IMAGE:-postgres:17-alpine}"
DB_USER="veldrath"
DB_PASSWORD="veldrath_dev"
MIGRATION_NAME="RedriveMapGraphFromZoneLocations"
# The development tip just before the derivation (#358). A server built from it seeds the authored graph that every
# already-seeded install carries; it is what this migration exists for.
OLD_GRAPH_SHA="${OLD_GRAPH_SHA:-fdf527db168233156251e9cf8879d1ad33254ef7}"
# The state before the doors backfill (#270), so the two migrations can be proven to chain.
OLD_DOORS_SHA="${OLD_DOORS_SHA:-38fe4b0f^1}"

pass() { printf '  ok   %s\n' "$*"; }
fail() { printf '  FAIL %s\n' "$*" >&2; exit 1; }
log() { printf '[verify-map-graph] %s\n' "$*"; }

SUFFIX="$$-$(python3 -c 'import secrets; print(secrets.token_hex(3))')"
WORK="$(mktemp -d "${TMPDIR:-/tmp}/mapgraph-redrive.XXXXXX")"
CONTAINER="mapgraph-redrive-${SUFFIX}"
PGPORT="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')"

declare -a API_PIDS=()
declare -a API_PORTS=()
declare -a WORKTREES=()
declare -a RESULTS=()
API_LAST_PID=""
API_LAST_PORT=""

cleanup() {
  local rc=$?
  local i
  for i in "${!API_PIDS[@]}"; do
    stop_api "${API_PIDS[$i]}" "${API_PORTS[$i]}" >/dev/null 2>&1 || true
  done
  local wt
  for wt in "${WORKTREES[@]:-}"; do
    [ -n "$wt" ] || continue
    git -C "$ROOT" worktree remove --force "$wt" >/dev/null 2>&1 || true
  done
  if [ "$KEEP" -eq 1 ]; then
    log "keeping work dir $WORK, container $CONTAINER (postgres 127.0.0.1:$PGPORT) and its databases"
    log "stop it with: $DOCKER stop $CONTAINER"
  else
    # `docker stop` is the obvious cleanup, but this also works where the caller may not use it: the postgres
    # postmaster is pid 1 inside the container, so a TERM to it shuts the container down and --rm removes it.
    "$DOCKER" exec "$CONTAINER" sh -c 'kill -TERM 1' >/dev/null 2>&1 \
      || "$DOCKER" stop "$CONTAINER" >/dev/null 2>&1 || true
    for i in $(seq 1 20); do
      "$DOCKER" ps --format '{{.Names}}' | grep -qx "$CONTAINER" || break
      sleep 1
    done
    rm -rf "$WORK"
  fi
  exit "$rc"
}
trap cleanup EXIT INT TERM

# --- infrastructure ---------------------------------------------------------------------------------------------

free_port() {
  python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()'
}

start_postgres() {
  log "postgres 17 on 127.0.0.1:$PGPORT (container $CONTAINER, no volume)"
  "$DOCKER" run -d --rm --name "$CONTAINER" -p "127.0.0.1:${PGPORT}:5432" \
    -e "POSTGRES_DB=veldrath" -e "POSTGRES_USER=$DB_USER" -e "POSTGRES_PASSWORD=$DB_PASSWORD" \
    "$PG_IMAGE" >/dev/null
  local i
  for i in $(seq 1 60); do
    if "$DOCKER" exec "$CONTAINER" pg_isready -U "$DB_USER" -d veldrath >/dev/null 2>&1; then
      return 0
    fi
    sleep 1
  done
  fail "postgres did not become ready"
}

db_sql() {
  local db=$1
  "$DOCKER" exec -i -e PGTZ=UTC "$CONTAINER" psql -U "$DB_USER" -d "$db" -v ON_ERROR_STOP=1 -tA
}

db_query() {
  local db=$1 query=$2
  "$DOCKER" exec -i -e PGTZ=UTC "$CONTAINER" psql -U "$DB_USER" -d "$db" -v ON_ERROR_STOP=1 -tA -c "$query"
}

create_db() {
  db_query postgres "CREATE DATABASE \"$1\";" >/dev/null
}

clone_db() {
  local target=$1 template=$2 try
  for try in $(seq 1 30); do
    if db_query postgres "CREATE DATABASE \"$target\" TEMPLATE \"$template\";" >/dev/null 2>&1; then
      return 0
    fi
    sleep 1
  done
  fail "could not clone $template into $target (a connection to the template may still be open)"
}

add_worktree() {
  local sha=$1 name=$2 path="$WORK/$2"
  git -C "$ROOT" worktree add --detach "$path" "$sha" >/dev/null 2>&1 || fail "could not create a worktree at $sha"
  WORKTREES+=("$path")
  WT_LAST="$path"
}

build_server() {
  local dir=$1 label=$2
  if ! ( cd "$dir" && "$DOTNET" build Veldrath.Server/Veldrath.Server.csproj --nologo -v q > "$WORK/build-$label.log" 2>&1 ); then
    tail -n 30 "$WORK/build-$label.log" >&2
    fail "build failed for $label"
  fi
  pass "built $label"
}

start_api() {
  local dir=$1 db=$2 port=$3 logfile=$4
  (
    cd "$dir/Veldrath.Server" || exit 1
    exec env \
      ASPNETCORE_ENVIRONMENT=Development \
      ASPNETCORE_URLS="http://127.0.0.1:$port" \
      ConnectionStrings__DefaultConnection="Host=127.0.0.1;Port=$PGPORT;Database=$db;Username=$DB_USER;Password=${DB_PASSWORD}" \
      Jwt__Key="dev-secret-key-change-in-production-must-be-32-chars" \
      Jwt__Issuer="Veldrath.Server" \
      Jwt__Audience="Veldrath.Client" \
      InternalBridge__Token="change-me_shared_internal_bridge_token" \
      Email__SmtpHost="" \
      Auth__AccessCacheSeconds=0 \
      RateLimit__AdminActionsPerMinute=600 \
      RateLimit__FoundryWritesPerMinute=600 \
      Chests__SweepIntervalSeconds=5 \
      Chests__ReopenAfterMinutes=1 \
      "$DOTNET" run --project . --no-build --no-launch-profile
  ) >"$logfile" 2>&1 &
  local pid=$!
  API_PIDS+=("$pid")
  API_PORTS+=("$port")
}

stop_api() {
  local pid=$1 port=$2 child i
  kill "$pid" 2>/dev/null || true
  for i in $(seq 1 20); do
    kill -0 "$pid" 2>/dev/null || break
    sleep 1
  done
  child="$(ss -ltnp 2>/dev/null | sed -n "s/.*:${port} .*pid=\([0-9]*\).*/\1/p" | head -n 1)"
  if [ -n "${child:-}" ]; then
    kill "$child" 2>/dev/null || true
    for i in $(seq 1 20); do
      kill -0 "$child" 2>/dev/null || break
      sleep 1
    done
  fi
}

wait_listening() {
  local pid=$1 port=$2 timeout=${3:-180} i
  for i in $(seq 1 "$timeout"); do
    if curl -s -o /dev/null "http://127.0.0.1:${port}/health" 2>/dev/null; then
      return 0
    fi
    if ! kill -0 "$pid" 2>/dev/null; then
      return 1
    fi
    sleep 1
  done
  return 1
}

wait_exit_without_listening() {
  local pid=$1 port=$2 timeout=${3:-180} i
  for i in $(seq 1 "$timeout"); do
    if curl -s -o /dev/null "http://127.0.0.1:${port}/health" 2>/dev/null; then
      return 1
    fi
    if ! kill -0 "$pid" 2>/dev/null; then
      return 0
    fi
    sleep 1
  done
  return 2
}

wait_seeded() {
  local db=$1 pid=$2 timeout=${3:-240} i count
  for i in $(seq 1 "$timeout"); do
    count="$(db_query "$db" 'SELECT count(*) FROM "Maps";' 2>/dev/null || echo 0)"
    if [ "${count:-0}" -gt 0 ]; then
      return 0
    fi
    if ! kill -0 "$pid" 2>/dev/null; then
      return 1
    fi
    sleep 1
  done
  return 1
}

# Starts the API and waits for it to listen. Sets API_LAST_PID / API_LAST_PORT (a subshell cannot update the
# cleanup arrays, so the caller must not capture this function's output).
start_and_wait() {
  local dir=$1 db=$2 logfile=$3 label=$4 port pid
  port="$(free_port)"
  start_api "$dir" "$db" "$port" "$logfile"
  pid="${API_PIDS[${#API_PIDS[@]}-1]}"
  if ! wait_listening "$pid" "$port" 240; then
    tail -n 40 "$logfile" >&2 || true
    fail "$label did not become ready"
  fi
  API_LAST_PID="$pid"
  API_LAST_PORT="$port"
}

# Runs the exact Up body inside a transaction that is rolled back: the preflight report the migration raises, on a
# copy of the database, before the server is allowed to apply it for real.
preflight_db() {
  local db=$1 label=$2 out
  out="$WORK/preflight-$db.log"
  if { echo 'BEGIN;'; cat "$PATCH_SQL"; echo 'ROLLBACK;'; } | db_sql "$db" >"$out" 2>&1; then
    grep -E 'NOTICE:.*RedriveMapGraphFromZoneLocations' "$out" | sed 's/.*NOTICE:  /  notice: /' | sort -u
    pass "$label: preflight on the restored copy reported its plan (rolled back)"
  else
    cat "$out" >&2
    fail "$label: preflight aborted; see the error above"
  fi
}

assert_eq() {
  local label=$1 actual=$2 expected=$3
  if [ "$actual" = "$expected" ]; then
    pass "$label"
  else
    fail "$label: expected [$expected], got [$actual]"
  fi
}

assert_contains() {
  local label=$1 file=$2 needle=$3
  if grep -qF "$needle" "$file"; then
    pass "$label"
  else
    tail -n 30 "$file" >&2 || true
    fail "$label: expected to find [$needle]"
  fi
}

# Counts over every map, and over the seed-owned live maps only (the ones the rewrite owns).
graph_counts() {
  local db=$1
  db_query "$db" 'SELECT format($q$maps=%s nodes=%s edges=%s$q$, (SELECT count(*) FROM "Maps"), (SELECT count(*) FROM "MapNodes"), (SELECT count(*) FROM "MapEdges"));'
}

seed_counts() {
  local db=$1
  db_query "$db" 'SELECT format($q$maps=%s nodes=%s edges=%s$q$,
                    (SELECT count(*) FROM "Maps" WHERE "IsActive" AND "CreatedByAccountId" IS NULL),
                    (SELECT count(*) FROM "MapNodes" n WHERE EXISTS (SELECT 1 FROM "Maps" m WHERE m."Id" = n."MapId" AND m."IsActive" AND m."CreatedByAccountId" IS NULL)),
                    (SELECT count(*) FROM "MapEdges" x WHERE EXISTS (SELECT 1 FROM "Maps" m WHERE m."Id" = x."MapId" AND m."IsActive" AND m."CreatedByAccountId" IS NULL)));'
}

# The thing the migration promises: node ids and their topology, edge slots and their topology, and each map's entry
# node, for every seed-owned live map. Text, layout, edge uuid and label are authoring and are compared separately.
seed_digest() {
  local db=$1
  db_sql "$db" <<'SQL'
WITH seed_maps AS (
    SELECT "Id" FROM "Maps" WHERE "IsActive" AND "CreatedByAccountId" IS NULL
)
SELECT md5(string_agg(line, E'\n' ORDER BY line)) FROM (
    SELECT 'm|' || m."Id" || '|' || m."MapType" || '|' || m."OwnerId" || '|' || m."Name" || '|' || COALESCE(m."EntryNodeId", '-') || '|' || m."IsActive" AS line
    FROM "Maps" m WHERE m."IsActive" AND m."CreatedByAccountId" IS NULL
    UNION ALL
    SELECT 'n|' || n."Id" || '|' || n."MapId" || '|' || n."NodeType" || '|' || COALESCE(n."RefId", '-') || '|' || n."IsEntryPoint" || '|' || n."IsExitPoint" || '|' || COALESCE(n."TargetMapId", '-') || '|' || COALESCE(n."TargetNodeId", '-') || '|' || n."IsHidden" || '|' || COALESCE(n."UnlockType", '-') || '|' || COALESCE(n."UnlockKey", '-') || '|' || COALESCE(n."DiscoverThreshold"::text, '-') AS line
    FROM "MapNodes" n JOIN seed_maps s ON s."Id" = n."MapId"
    UNION ALL
    SELECT 'e|' || x."MapId" || '|' || x."FromNodeId" || '|' || x."Direction" || '|' || x."ToNodeId" || '|' || x."EdgeType" || '|' || x."IsTraversable" || '|' || x."IsHidden" AS line
    FROM "MapEdges" x JOIN seed_maps s ON s."Id" = x."MapId"
) t;
SQL
}

# The user-owned Foundry map and everything it owns: a checksum the rewrite must never change.
homestead_digest() {
  local db=$1
  db_sql "$db" <<'SQL'
SELECT md5(string_agg(line, chr(10) ORDER BY line)) FROM (
  SELECT 'map|' || "Id" || '|' || "Name" || '|' || "Version" || '|' || COALESCE("CreatedByAccountId"::text, '-') AS line
  FROM "Maps" WHERE "Id" = 'zone:foundry-homestead'
  UNION ALL
  SELECT 'node|' || "Id" || '|' || "DisplayName" || '|' || "LayoutX" || '|' || "LayoutY" || '|' || "SortOrder" AS line
  FROM "MapNodes" WHERE "MapId" = 'zone:foundry-homestead'
  UNION ALL
  SELECT 'edge|' || "Id"::text || '|' || "MapId" || '|' || "FromNodeId" || '|' || "ToNodeId" || '|' || "Direction" AS line
  FROM "MapEdges" WHERE "MapId" = 'zone:foundry-homestead'
) t;
SQL
}

# Versions and timestamps of the seed-owned live maps: unchanged across a restart, bumped once by the patch.
seed_versions_digest() {
  local db=$1
  db_query "$db" 'SELECT md5(string_agg("Id" || $q$|$q$ || "Version" || $q$|$q$ || "UpdatedAt"::text, $q$,$q$ ORDER BY "Id")) FROM "Maps" WHERE "IsActive" AND "CreatedByAccountId" IS NULL;'
}

history_count() {
  local db=$1
  db_query "$db" "SELECT count(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" LIKE '%${MIGRATION_NAME}';"
}

entry_node_count() {
  local db=$1
  db_query "$db" 'SELECT count(*) FROM "MapNodes" n JOIN "Maps" m ON m."Id" = n."MapId"
                  WHERE n."Id" LIKE $q$%:entry$q$ AND m."IsActive" AND m."CreatedByAccountId" IS NULL;'
}

snapshot_versions() {
  local db=$1
  db_sql "$db" >/dev/null <<'SQL'
SET client_min_messages = warning;
DROP TABLE IF EXISTS _verify_versions;
CREATE TABLE _verify_versions AS SELECT "Id", "Version" FROM "Maps";
SQL
}

assert_single_bump() {
  local db=$1 label=$2 expected=$3 changed bumped
  changed="$(db_query "$db" 'SELECT count(*) FROM "Maps" m JOIN _verify_versions v USING ("Id") WHERE m."Version" <> v."Version";')"
  bumped="$(db_query "$db" 'SELECT count(*) FROM "Maps" m JOIN _verify_versions v USING ("Id") WHERE m."Version" = v."Version" + 1;')"
  assert_eq "$label: $expected changed maps were version-bumped once" "$bumped" "$expected"
  assert_eq "$label: no map was version-bumped twice or by another amount" "$changed" "$expected"
}

# The same upgrade assertions for every database that ends in the derived graph.
assert_derived_graph() {
  local db=$1 label=$2 expected_counts=$3
  assert_eq "$label: seed-owned graph is the derived graph" "$(seed_counts "$db")" "$expected_counts"
  assert_eq "$label: no ':entry' arrival node survives" "$(entry_node_count "$db")" "0"
  assert_eq "$label: the migration is recorded exactly once" "$(history_count "$db")" "1"
  if [ "$(seed_digest "$db")" != "$FRESH_DIGEST" ]; then
    fail "$label: the seed-owned topology differs from a freshly seeded database (run with --keep to inspect)"
  fi
  pass "$label: every node id, edge slot and entry node matches the fresh seed exactly"
}

# --- 0. toolchain and sources ------------------------------------------------------------------------------------

"$DOTNET" tool restore >/dev/null 2>&1 || true

OLD_GRAPH_SHA="$(git -C "$ROOT" rev-parse "$OLD_GRAPH_SHA")"
OLD_DOORS_SHA="$(git -C "$ROOT" rev-parse "$OLD_DOORS_SHA")"
HEAD_SHA="$(git -C "$ROOT" rev-parse HEAD)"
PATCH_FILE="$(ls "$ROOT"/RealmEngine.Data/Migrations/*_"${MIGRATION_NAME}".cs 2>/dev/null | head -n 1)"
[ -n "$PATCH_FILE" ] || fail "migration $MIGRATION_NAME not found"
MIGRATION_PATH="${PATCH_FILE#"$ROOT"/}"

# A server built from a commit that already carries the migration has applied the patch, so its seed is the derived
# graph and every "before" assertion is false. Walk the first-parent chain back to the newest commit without the file;
# while the tip predates the migration the loop exits immediately on the tip.
for seed_var in OLD_GRAPH_SHA OLD_DOORS_SHA; do
  sha="${!seed_var}"
  while git -C "$ROOT" cat-file -e "$sha:$MIGRATION_PATH" 2>/dev/null; do
    sha="$(git -C "$ROOT" rev-parse "$sha^1" 2>/dev/null)" \
      || fail "no commit on ${seed_var}'s first-parent chain predates the migration"
  done
  printf -v "$seed_var" '%s' "$sha"
done

PATCH_SQL="$WORK/patch.sql"
python3 - "$PATCH_FILE" > "$PATCH_SQL" <<'PY'
import sys
text = open(sys.argv[1], encoding='utf-8').read()
marker = 'private const string PatchSql = """\n'
start = text.index(marker) + len(marker)
lines = text[start:].split('\n')
out, indent = [], None
for line in lines:
    if line.strip() == '""";':
        indent = len(line) - len(line.lstrip(' '))
        break
    out.append(line)
if indent is None:
    raise SystemExit('PatchSql closing delimiter not found')
body = ['' if not line.strip() else line[indent:] for line in out]
sys.stdout.write('\n'.join(body) + '\n')
PY
[ -s "$PATCH_SQL" ] || fail "could not extract the migration body"

# The first frozen edge uuid, used by the conflict case. It is inserted at a slot the authored graph leaves free, so
# the row is a uuid collision and nothing else.
FROZEN_UUID="$(python3 - "$PATCH_SQL" <<'PY'
import re, sys
text = open(sys.argv[1], encoding='utf-8').read()
block = text.split('INSERT INTO _redrive_edges', 1)[1]
match = re.search(r"\('([0-9a-f-]{36})'", block)
print(match.group(1) if match else '')
PY
)"
[ -n "$FROZEN_UUID" ] || fail "could not find a frozen edge uuid in the migration body"

log "head ${HEAD_SHA:0:8}, migration $MIGRATION_NAME"
log "pre-derivation seed ${OLD_GRAPH_SHA:0:8}; pre-#270 seed ${OLD_DOORS_SHA:0:8}"
log "frozen edge uuid used by the conflict case: $FROZEN_UUID"

start_postgres

add_worktree "$OLD_GRAPH_SHA" old-graph
OLD_GRAPH_WT="$WT_LAST"
add_worktree "$OLD_DOORS_SHA" old-doors
OLD_DOORS_WT="$WT_LAST"
build_server "$OLD_GRAPH_WT" old-graph
build_server "$OLD_DOORS_WT" old-doors
build_server "$ROOT" head

# A long run creates and builds two throwaway worktrees; if one ever disappears under us, recreate it rather than
# starting a server from a half-populated tree.
ensure_server_dir() {
  local dir=$1 sha=$2 label=$3
  if [ ! -d "$dir/Veldrath.Server" ]; then
    log "$label worktree is missing at $dir; recreating it"
    git -C "$ROOT" worktree remove --force "$dir" >/dev/null 2>&1 || true
    git -C "$ROOT" worktree add --detach "$dir" "$sha" >/dev/null 2>&1 || fail "could not recreate $label at $sha"
    build_server "$dir" "$label"
  fi
}

# --- 1. the authored seed every live install carries --------------------------------------------------------------

create_db authored_seed
ensure_server_dir "$OLD_GRAPH_WT" "$OLD_GRAPH_SHA" old-graph
start_and_wait "$OLD_GRAPH_WT" authored_seed "$WORK/old-graph.log" 'pre-derivation server'
OLD_PID="$API_LAST_PID"
OLD_PORT="$API_LAST_PORT"
wait_seeded authored_seed "$OLD_PID" || { tail -n 40 "$WORK/old-graph.log" >&2; fail "pre-derivation server did not seed"; }
stop_api "$OLD_PID" "$OLD_PORT"
AUTHORED_COUNTS="$(graph_counts authored_seed)"
log "authored seed populated: $AUTHORED_COUNTS"
assert_eq "authored: the pre-derivation seed carries the old graph" "$AUTHORED_COUNTS" "maps=23 nodes=149 edges=335"
assert_eq "authored: one ':entry' arrival node per map" "$(entry_node_count authored_seed)" "23"
assert_eq "authored: no derived region entry node exists yet" \
  "$(db_query authored_seed 'SELECT count(*) FROM "MapNodes" n JOIN "Maps" m ON m."Id" = n."MapId" WHERE n."Id" = m."Id";')" "0"
assert_eq "authored: the old graph is not the derived graph" \
  "$(db_query authored_seed 'SELECT count(*) FROM "MapNodes" WHERE "NodeType" = $q$RegionExit$q$;')" "17"

# --- 2. the fresh database: the seeder owns it, the migration returns --------------------------------------------

create_db fresh
start_and_wait "$ROOT" fresh "$WORK/fresh.log" 'head server on an empty database'
assert_eq "fresh: the seeder created the derived graph" "$(graph_counts fresh)" "maps=23 nodes=147 edges=198"
assert_eq "fresh: the migration returned and was recorded" "$(history_count fresh)" "1"
assert_eq "fresh: no ':entry' arrival node" "$(entry_node_count fresh)" "0"
assert_eq "fresh: no map was version-bumped by the migration" \
  "$(db_query fresh 'SELECT count(*) FROM "Maps" WHERE "Version" <> 1;')" "0"
FRESH_DIGEST="$(seed_digest fresh)"
[ -n "$FRESH_DIGEST" ] || fail "fresh: could not digest the seeded graph"
pass "fresh: delivered graph recorded (digest $FRESH_DIGEST)"
stop_api "$API_LAST_PID" "$API_LAST_PORT"
RESULTS+=("fresh database: PASS ($(graph_counts fresh))")

# --- 3. the plain upgrade, with unrelated authoring on the old database -------------------------------------------

clone_db upgrade authored_seed
# Unrelated authoring a person could have done on this instance: a user-owned map, a renamed seeded node with a
# hand-placed layout, and a reviewed version on a map the migration will patch.
db_sql upgrade >/dev/null <<'SQL'
SET client_min_messages = warning;
INSERT INTO "Maps" ("Id", "MapType", "OwnerId", "Name", "Description", "EntryNodeId", "IsActive", "Version", "UpdatedAt", "CreatedByAccountId")
VALUES ('zone:foundry-homestead', 'Zone', 'foundry-homestead', 'Foundry Homestead', 'A hand-authored map that the rewrite must not touch.', 'zone:foundry-homestead:entry', true, 1, '2026-02-01T00:00:00Z', 'aaaaaaaa-1111-4111-8111-111111111111');
INSERT INTO "MapNodes" ("Id", "MapId", "NodeType", "RefId", "DisplayName", "Description", "IconKey", "LayoutX", "LayoutY", "IsEntryPoint", "IsExitPoint", "TargetMapId", "TargetNodeId", "IsHidden", "UnlockType", "UnlockKey", "DiscoverThreshold", "SortOrder")
VALUES ('zone:foundry-homestead:entry', 'zone:foundry-homestead', 'EntryPoint', NULL, 'Homestead Gate', 'Arrival.', 'login', 4, 4, true, false, NULL, NULL, false, NULL, NULL, NULL, 0),
       ('zone:foundry-homestead:hearth', 'zone:foundry-homestead', 'Location', 'hearth', 'The Hearth', 'A fire that is always lit.', 'place', 12, 4, false, false, NULL, NULL, false, NULL, NULL, NULL, 10);
INSERT INTO "MapEdges" ("Id", "MapId", "FromNodeId", "ToNodeId", "Direction", "EdgeType", "Label", "IsTraversable", "IsHidden")
VALUES ('cccccccc-1111-4111-8111-111111111111', 'zone:foundry-homestead', 'zone:foundry-homestead:entry', 'zone:foundry-homestead:hearth', 'East', 'Walk', NULL, true, false),
       ('cccccccc-2222-4222-8222-222222222222', 'zone:foundry-homestead', 'zone:foundry-homestead:hearth', 'zone:foundry-homestead:entry', 'West', 'Walk', NULL, true, false);
UPDATE "MapNodes" SET "DisplayName" = 'The Hearthbound Inn (renamed)', "LayoutX" = 91, "LayoutY" = 92
 WHERE "Id" = 'zone:crestfall:location:hearthbound-inn';
UPDATE "Maps" SET "Version" = 7, "ApprovedVersion" = 1, "ApprovedAt" = '2026-02-03T04:05:06Z',
       "ApprovedByAccountId" = 'bbbbbbbb-2222-4222-8222-222222222222',
       "LastReviewNotes" = 'approved on the authored graph', "LastReviewedAt" = '2026-02-03T04:05:06Z',
       "SubmittedAt" = '2026-02-02T04:05:06Z', "SubmittedByAccountId" = 'bbbbbbbb-3333-4333-8333-333333333333'
 WHERE "Id" = 'zone:aldenmere';
SQL
UNRELATED_BEFORE="$(homestead_digest upgrade)"
# The renamed seeded node is a separate check so it cannot hide inside the user map's checksum.
RENAMED_BEFORE="$(db_query upgrade 'SELECT "DisplayName" || $q$|$q$ || "LayoutX" || $q$|$q$ || "LayoutY" FROM "MapNodes" WHERE "Id" = $q$zone:crestfall:location:hearthbound-inn$q$;')"
snapshot_versions upgrade
preflight_db upgrade plain
start_and_wait "$ROOT" upgrade "$WORK/upgrade.log" 'head server on the authored database'
assert_derived_graph upgrade plain "maps=23 nodes=147 edges=198"
assert_single_bump upgrade plain 23
assert_eq "plain: user-authored map survives untouched" "$(homestead_digest upgrade)" "$UNRELATED_BEFORE"
assert_eq "plain: a renamed seeded node keeps its text and layout" \
  "$(db_query upgrade 'SELECT "DisplayName" || $q$|$q$ || "LayoutX" || $q$|$q$ || "LayoutY" FROM "MapNodes" WHERE "Id" = $q$zone:crestfall:location:hearthbound-inn$q$;')" "$RENAMED_BEFORE"
assert_eq "plain: the reviewed map was bumped exactly once (7 -> 8)" \
  "$(db_query upgrade 'SELECT "Version" FROM "Maps" WHERE "Id" = $q$zone:aldenmere$q$;')" "8"
assert_eq "plain: activation and review fields preserved on aldenmere" \
  "$(db_query upgrade 'SELECT count(*) FROM "Maps" WHERE "Id" = $q$zone:aldenmere$q$ AND "IsActive" AND "CreatedByAccountId" IS NULL AND "ApprovedVersion" = 1 AND "ApprovedAt" = $q$2026-02-03T04:05:06Z$q$::timestamptz AND "ApprovedByAccountId" = $q$bbbbbbbb-2222-4222-8222-222222222222$q$ AND "LastReviewNotes" = $q$approved on the authored graph$q$ AND "LastReviewedAt" = $q$2026-02-03T04:05:06Z$q$::timestamptz AND "SubmittedAt" = $q$2026-02-02T04:05:06Z$q$::timestamptz AND "SubmittedByAccountId" = $q$bbbbbbbb-3333-4333-8333-333333333333$q$;')" "1"

# Restart on the same database: no re-seed, no reset, no duplicates, no second version bump.
RESTART_COUNTS="$(graph_counts upgrade)"
RESTART_VERSIONS="$(seed_versions_digest upgrade)"
stop_api "$API_LAST_PID" "$API_LAST_PORT"
start_and_wait "$ROOT" upgrade "$WORK/upgrade-restart.log" 'head server restart'
assert_eq "restart: no duplicate rows" "$(graph_counts upgrade)" "$RESTART_COUNTS"
assert_eq "restart: no second version bump or timestamp rewrite" "$(seed_versions_digest upgrade)" "$RESTART_VERSIONS"
assert_eq "restart: still one migration-history row" "$(history_count upgrade)" "1"
assert_eq "restart: the graph is still the derived graph" "$(seed_digest upgrade)" "$FRESH_DIGEST"

# Replay the exact Up body: it must be a no-op (this is the migration body, rolled back).
REPLAY_OUT="$WORK/replay.log"
{ echo 'BEGIN;'; cat "$PATCH_SQL"; echo 'ROLLBACK;'; } | db_sql upgrade >"$REPLAY_OUT" 2>&1 || { cat "$REPLAY_OUT" >&2; fail "replaying the Up body failed"; }
assert_contains "replay: the body inserts and removes nothing" "$REPLAY_OUT" "inserted 0 node(s) and 0 edge(s); removed 0 node(s) and 0 edge(s); re-targeted 0 door/entry node(s); bumped 0 map version(s)"
assert_eq "replay: the graph is unchanged afterwards" "$(graph_counts upgrade)" "$RESTART_COUNTS"
RESULTS+=("authored database (${OLD_GRAPH_SHA:0:8}) upgrade: PASS ($RESTART_COUNTS)")

# --- 4. an equivalent derived edge already present with another uuid and a label ----------------------------------

clone_db equivalent authored_seed
# The derived graph walks crestfall's Aurelian Market South to the square; the authored graph leaves that slot free.
db_sql equivalent >/dev/null <<'SQL'
SET client_min_messages = warning;
INSERT INTO "MapEdges" ("Id", "MapId", "FromNodeId", "ToNodeId", "Direction", "EdgeType", "Label", "IsTraversable", "IsHidden")
VALUES ('11111111-1111-4111-8111-111111111111', 'zone:crestfall', 'zone:crestfall:location:aurelian-market', 'zone:crestfall:location:crestfall-square', 'South', 'Walk', 'authored-track', true, false);
SQL
start_and_wait "$ROOT" equivalent "$WORK/equivalent.log" 'head server over an equivalent edge'
assert_derived_graph equivalent equivalent "maps=23 nodes=147 edges=198"
assert_eq "equivalent: the authored uuid and label in that slot were kept" \
  "$(db_query equivalent 'SELECT "Id"::text || $q$|$q$ || COALESCE("Label", $q$-$q$) FROM "MapEdges" WHERE "MapId" = $q$zone:crestfall$q$ AND "FromNodeId" = $q$zone:crestfall:location:aurelian-market$q$ AND "Direction" = $q$South$q$;')" \
  "11111111-1111-4111-8111-111111111111|authored-track"
assert_eq "equivalent: exactly one edge fills the slot" \
  "$(db_query equivalent 'SELECT count(*) FROM "MapEdges" WHERE "MapId" = $q$zone:crestfall$q$ AND "FromNodeId" = $q$zone:crestfall:location:aurelian-market$q$ AND "Direction" = $q$South$q$;')" "1"
RESULTS+=("equivalent slot with an authored uuid: PASS")

# --- 5. a Foundry-authored map next to the seed-owned ones -------------------------------------------------------

clone_db draft authored_seed
db_sql draft >/dev/null <<'SQL'
SET client_min_messages = warning;
INSERT INTO "Maps" ("Id", "MapType", "OwnerId", "Name", "Description", "EntryNodeId", "IsActive", "Version", "UpdatedAt", "CreatedByAccountId")
VALUES ('zone:foundry-homestead', 'Zone', 'foundry-homestead', 'Foundry Homestead', 'A draft nobody links to yet.', 'zone:foundry-homestead:entry', true, 1, '2026-02-01T00:00:00Z', 'aaaaaaaa-1111-4111-8111-111111111111');
INSERT INTO "MapNodes" ("Id", "MapId", "NodeType", "RefId", "DisplayName", "Description", "IconKey", "LayoutX", "LayoutY", "IsEntryPoint", "IsExitPoint", "TargetMapId", "TargetNodeId", "IsHidden", "UnlockType", "UnlockKey", "DiscoverThreshold", "SortOrder")
VALUES ('zone:foundry-homestead:entry', 'zone:foundry-homestead', 'EntryPoint', NULL, 'Homestead Gate', 'Arrival.', 'login', 4, 4, true, false, NULL, NULL, false, NULL, NULL, NULL, 0);
INSERT INTO "MapEdges" ("Id", "MapId", "FromNodeId", "ToNodeId", "Direction", "EdgeType", "Label", "IsTraversable", "IsHidden")
VALUES ('cccccccc-1111-4111-8111-111111111111', 'zone:foundry-homestead', 'zone:foundry-homestead:entry', 'zone:foundry-homestead:entry', 'East', 'Walk', NULL, true, false);
SQL
DRAFT_BEFORE="$(homestead_digest draft)"
start_and_wait "$ROOT" draft "$WORK/draft.log" 'head server next to a Foundry draft'
assert_derived_graph draft draft "maps=23 nodes=147 edges=198"
assert_eq "draft: the Foundry-authored map is untouched" "$(homestead_digest draft)" "$DRAFT_BEFORE"
RESULTS+=("Foundry-authored map left alone: PASS")

# --- 6. the chain: a seed from before the doors backfill (#270) ---------------------------------------------------

create_db pre270_seed
ensure_server_dir "$OLD_DOORS_WT" "$OLD_DOORS_SHA" old-doors
start_and_wait "$OLD_DOORS_WT" pre270_seed "$WORK/old-doors.log" 'pre-#270 server'
OLD270_PID="$API_LAST_PID"
OLD270_PORT="$API_LAST_PORT"
wait_seeded pre270_seed "$OLD270_PID" || { tail -n 40 "$WORK/old-doors.log" >&2; fail "pre-#270 server did not seed"; }
stop_api "$OLD270_PID" "$OLD270_PORT"
log "pre-#270 seed populated: $(graph_counts pre270_seed)"
assert_eq "pre-270: the old seed has neither the later doors nor the derived graph" \
  "$(graph_counts pre270_seed)" "maps=23 nodes=136 edges=306"
assert_eq "pre-270: the door the #270 backfill adds is absent" \
  "$(db_query pre270_seed 'SELECT count(*) FROM "MapNodes" WHERE "Id" = $q$zone:aldenmere:exit:zone:barrow-deeps$q$;')" "0"
start_and_wait "$ROOT" pre270_seed "$WORK/pre270-upgrade.log" 'head server on the pre-#270 database'
assert_derived_graph pre270_seed pre-270-chain "maps=23 nodes=147 edges=198"
assert_eq "pre-270: both content migrations are recorded" \
  "$(db_query pre270_seed "SELECT count(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" LIKE '%BackfillSeededMapDoorsAndArrivalHops' OR \"MigrationId\" LIKE '%${MIGRATION_NAME}';")" "2"
RESULTS+=("pre-#270 database, both migrations chained: PASS ($(graph_counts pre270_seed))")

# --- 7. conflicts must abort atomically --------------------------------------------------------------------------

conflict_case() {
  local db=$1 label=$2 setup_sql=$3 expected_message=$4
  local before versions_before port pid logfile="$WORK/$db.log"
  clone_db "$db" authored_seed
  db_sql "$db" <<< "$setup_sql" >/dev/null
  before="$(seed_digest "$db")"
  versions_before="$(db_query "$db" 'SELECT coalesce(sum("Version"), 0) FROM "Maps";')"
  port="$(free_port)"
  start_api "$ROOT" "$db" "$port" "$logfile"
  pid="${API_PIDS[${#API_PIDS[@]}-1]}"
  if wait_exit_without_listening "$pid" "$port" 240; then
    pass "$label: the server refused to start"
  else
    tail -n 40 "$logfile" >&2 || true
    fail "$label: the server started or never exited"
  fi
  assert_contains "$label: the failure names the exact conflict" "$logfile" "$expected_message"
  assert_eq "$label: no graph row changed" "$(seed_digest "$db")" "$before"
  assert_eq "$label: no map was version-bumped" "$(db_query "$db" 'SELECT coalesce(sum("Version"), 0) FROM "Maps";')" "$versions_before"
  assert_eq "$label: no migration-history row was written" "$(history_count "$db")" "0"
  RESULTS+=("$label: PASS (aborted, no partial writes, no history row)")
}

conflict_case conflict_identity "incompatible node identity" \
"UPDATE \"MapNodes\" SET \"NodeType\" = 'EntryPoint' WHERE \"Id\" = 'zone:crestfall:location:crestfall-square';" \
"existing node(s) carry a different identity under a derived id"

conflict_case conflict_uuid "frozen uuid on another edge" \
"INSERT INTO \"MapEdges\" (\"Id\", \"MapId\", \"FromNodeId\", \"ToNodeId\", \"Direction\", \"EdgeType\", \"Label\", \"IsTraversable\", \"IsHidden\")
 VALUES ('${FROZEN_UUID}', 'zone:crestfall', 'zone:crestfall:location:aurelian-market', 'zone:crestfall:location:hearthbound-inn', 'North', 'Walk', 'someone-elses-walk', true, false);" \
"a frozen edge uuid already exists as a different edge"

conflict_case conflict_owner "named map with another owner" \
"UPDATE \"Maps\" SET \"OwnerId\" = 'impostor' WHERE \"Id\" = 'zone:skarhold';" \
"named map(s) exist with a different identity"

# --- summary -------------------------------------------------------------------------------------------------------

printf '\n[verify-map-graph] all checks passed\n'
for line in "${RESULTS[@]}"; do printf '  PASS %s\n' "$line"; done
printf '\n  authored seed (%s): %s\n' "${OLD_GRAPH_SHA:0:8}" "$AUTHORED_COUNTS"
printf '  head (%s), migration %s: verified on authored, fresh, upgraded, equivalent, draft, pre-#270 and three conflict databases\n' "${HEAD_SHA:0:8}" "$MIGRATION_NAME"
