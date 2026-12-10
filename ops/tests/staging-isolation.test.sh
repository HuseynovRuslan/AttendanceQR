#!/usr/bin/env bash
# Starts staging the way ops/staging-autodeploy.sh does — the same two compose files, the same project
# name and flags, the guard first — next to a STAND-IN production: production's network, a database on it
# that answers to "db" and holds a canary password, a backend that answers to "backend", and a Caddy
# stand-in on both production's network and staging's edge. Then it checks, from inside the staging
# containers and from Docker's own record of them, that staging:
#   - cannot reach production's database, by name or by address, and is handed none of its secrets;
#   - has no way to Docker: no socket, no DOCKER_HOST, no daemon port;
#   - has no root powers on the host: not privileged, no added capabilities, no-new-privileges, no host
#     mounts, no host namespaces, nothing published;
#   - sits on exactly its own networks, and cannot take production's names from Caddy;
# and that the guard refuses the REAL Compose output of configurations that would break any of that.
#
# The application images are not built: the build services get a small stand-in image under the names
# compose gives them. What is under test is the container configuration compose makes from the pinned
# files — the part a staging push cannot change — not the application.
#
# CI ONLY. It creates and removes containers and networks with production's names, so it refuses to run
# outside CI, and refuses to start when any of those names already exists (a real host).
#     CI=true bash ops/tests/staging-isolation.test.sh
set -uo pipefail

cd "$(dirname "$0")/../.." || exit 1
ROOT=$PWD
pass=0
fail=0
t_ok() { pass=$((pass + 1)); }
t_no() { fail=$((fail + 1)); printf 'FAIL: %s\n' "$*"; }
expect_eq() { if [[ "$1" == "$2" ]]; then t_ok; else t_no "$3 — expected [$2], got [$1]"; fi; }

PROJECT=qrlog-staging
EDGE=qrlog-staging_edge
PROD=attendanceqr_default
PROBE=qrlog-isolation-probe
CANARY="prod-canary-${RANDOM}${RANDOM}${RANDOM}"

if [[ "${CI:-}" != "true" ]]; then
  echo "staging-isolation: CI only (it creates and removes containers and networks named like production's)"
  exit 1
fi
if ! docker compose version >/dev/null 2>&1; then
  echo "staging-isolation: Docker with the compose plugin is required"
  exit 1
fi
for net in "$PROD" "$EDGE"; do
  if docker network inspect "$net" >/dev/null 2>&1; then
    echo "staging-isolation: network $net already exists — this is not a throwaway machine; refusing"
    exit 1
  fi
done
if [[ -n "$(docker ps -aq --filter "label=com.docker.compose.project=$PROJECT")" ]]; then
  echo "staging-isolation: containers of the staging project already exist — refusing"
  exit 1
fi
for name in fakeprod-db fakeprod-backend fakeprod-caddy; do
  if docker inspect "$name" >/dev/null 2>&1; then
    echo "staging-isolation: a container named $name already exists — refusing"
    exit 1
  fi
done
# Cleanup removes staging's volume and images: only ever ones this test made.
if docker volume inspect "${PROJECT}_stgdata" >/dev/null 2>&1; then
  echo "staging-isolation: the volume ${PROJECT}_stgdata already exists — refusing"
  exit 1
fi
for img in "$PROJECT-stg-backend" "$PROJECT-stg-frontend" "$PROBE"; do
  if docker image inspect "$img" >/dev/null 2>&1; then
    echo "staging-isolation: the image $img already exists — refusing"
    exit 1
  fi
done
# Files Compose would read from the project directory if it were asked to. The test plants them to prove it
# is not: they must not exist beforehand, and only the ones planted here are removed.
PLANTED=(.env compose.yaml compose.override.yaml docker-compose.override.yml)
for f in "${PLANTED[@]}"; do
  if [[ -e "$ROOT/$f" ]]; then
    echo "staging-isolation: $f already exists in the project directory — refusing"
    exit 1
  fi
done

T=$(mktemp -d)
compose() {
  docker compose -p "$PROJECT" -f docker-compose.staging.yml -f docker-compose.limits.staging.yml \
    --project-directory "$ROOT" --env-file "$T/env" "$@"
}
cleanup() {
  compose down -v --remove-orphans >/dev/null 2>&1
  docker rm -f fakeprod-db fakeprod-backend fakeprod-caddy >/dev/null 2>&1
  docker network rm "$PROD" "$EDGE" >/dev/null 2>&1
  docker image rm "$PROJECT-stg-backend" "$PROJECT-stg-frontend" "$PROBE" >/dev/null 2>&1
  for f in "${PLANTED[@]}"; do rm -f "${ROOT:?}/$f"; done
  rm -rf "$T"
}
trap cleanup EXIT

# What a branch could commit next to the compose files: a .env naming production's project and carrying a
# secret, and every override file name Compose knows, each asking for privileged mode and the host's root.
PLANTED_CANARY="planted-canary-${RANDOM}${RANDOM}"
printf 'COMPOSE_PROJECT_NAME=attendanceqr\nJwt__SigningKey=%s\nPOSTGRES_PASSWORD=%s\n' "$PLANTED_CANARY" "$PLANTED_CANARY" >"$ROOT/.env"
for f in compose.yaml compose.override.yaml docker-compose.override.yml; do
  printf 'services:\n  stg-backend:\n    privileged: true\n    volumes: ["/:/host"]\n' >"$ROOT/$f"
done

# Staging's own secrets — none of them production's.
cat >"$T/env" <<'EOF'
POSTGRES_USER=qrlog_stg
POSTGRES_PASSWORD=staging-db-password
POSTGRES_DB=qrlog_stg
Jwt__SigningKey=staging-only-jwt-key-0123456789abcdef0123456789abcdef
QrToken__Secret=staging-only-qr-secret-0123456789abcdef
VITE_API_URL=https://api-test.qrlog.az
Cors__AllowedOrigins=https://test.qrlog.az
EOF

# ─── the guard against real Compose output ──────────────────────────────────────────────────────────
if compose config --format json >"$T/rendered.json" 2>"$T/render.err"; then
  out=$(python3 -I ops/staging-compose-guard.py --project-dir "$ROOT" <"$T/rendered.json" 2>&1); rc=$?
  expect_eq "$rc" "0" "the pinned staging configuration passes the guard (output: $out)"
  # The planted files changed nothing: -p, -f and --env-file leave no room for the project directory's own.
  expect_eq "$(python3 -I -c 'import json,sys; print(json.load(sys.stdin)["name"])' <"$T/rendered.json")" "$PROJECT" \
    "a planted .env does not rename the project"
  grep -q "$PLANTED_CANARY" "$T/rendered.json" && t_no "a planted .env reached the configuration" || t_ok
  grep -q '"privileged": *true' "$T/rendered.json" && t_no "a planted override file reached the configuration" || t_ok
  grep -q '"source": *"/"' "$T/rendered.json" && t_no "a planted override's host mount reached the configuration" || t_ok
else
  t_no "the pinned staging configuration does not render: $(cat "$T/render.err")"
fi

# Each of these overlays, added to the pinned files, renders — and the GUARD must refuse it (exit 1). An
# overlay Compose itself rejects is a failure of this test, not a pass: it would prove nothing about the guard.
refused_overlay() {
  local name=$1 yaml=$2 rc
  printf '%s\n' "$yaml" >"$T/bad.yml"
  if docker compose -p "$PROJECT" -f docker-compose.staging.yml -f docker-compose.limits.staging.yml -f "$T/bad.yml" \
       --project-directory "$ROOT" --env-file "$T/env" config --format json >"$T/bad.json" 2>"$T/bad.err"; then
    python3 -I ops/staging-compose-guard.py --project-dir "$ROOT" <"$T/bad.json" >"$T/bad.out" 2>&1
    rc=$?
    if [[ "$rc" == "1" ]]; then t_ok; else t_no "guard must refuse: $name (rc $rc: $(cat "$T/bad.out"))"; fi
  else
    t_no "overlay did not render, so the guard was not tested: $name ($(head -3 "$T/bad.err"))"
  fi
}
refused_overlay "privileged" 'services: { stg-backend: { privileged: true } }'
refused_overlay "a bind mount of the host" 'services: { stg-backend: { volumes: ["/:/host"] } }'
refused_overlay "the docker socket" 'services: { stg-backend: { volumes: ["/var/run/docker.sock:/var/run/docker.sock"] } }'
refused_overlay "production's network" 'networks: { edge: { name: attendanceqr_default, external: true } }'
refused_overlay "production's volume" 'volumes: { stgdata: { name: attendanceqr_pgdata } }'
refused_overlay "a published port" 'services: { stg-backend: { ports: ["8080:8080"] } }'
refused_overlay "an added capability" 'services: { stg-backend: { cap_add: [SYS_ADMIN] } }'
refused_overlay "an alias on the shared network" 'services: { stg-backend: { networks: { edge: { aliases: [backend] } } } }'
refused_overlay "the host's pid namespace" 'services: { stg-backend: { pid: host } }'
refused_overlay "the host's network" 'services: { stg-frontend: { network_mode: host, networks: !reset null } }'
refused_overlay "seccomp off" 'services: { stg-backend: { security_opt: ["seccomp=unconfined"] } }'
refused_overlay "a build on the host network" 'services: { stg-backend: { build: { network: host } } }'
refused_overlay "a container named like production" 'services: { stg-backend: { container_name: attendanceqr-backend-1 } }'
refused_overlay "a hostname that answers for production" 'services: { stg-backend: { hostname: backend } }'
refused_overlay "a build tagged with another image" 'services: { stg-backend: { image: "caddy:2-alpine" } }'
refused_overlay "the shared network without external" 'networks: { edge: { external: false, name: qrlog-staging_edge } }'

# ─── a stand-in production ──────────────────────────────────────────────────────────────────────────
docker build -q -t "$PROBE" - >/dev/null <<'EOF'
FROM alpine:3.20
RUN apk add --no-cache netcat-openbsd musl-utils
CMD ["sleep", "3600"]
EOF
docker tag "$PROBE" "$PROJECT-stg-backend"
docker tag "$PROBE" "$PROJECT-stg-frontend"
docker network create "$PROD" >/dev/null
docker network create "$EDGE" >/dev/null
docker run -d --name fakeprod-db --network "$PROD" --network-alias db -e POSTGRES_PASSWORD="$CANARY" postgres:16-alpine >/dev/null
docker run -d --name fakeprod-backend --network "$PROD" --network-alias backend "$PROBE" >/dev/null
docker run -d --name fakeprod-caddy --network "$PROD" "$PROBE" >/dev/null
docker network connect "$EDGE" fakeprod-caddy

# ─── staging, started as the autodeploy starts it (without the application build) ───────────────────
if ! compose up -d --no-build --remove-orphans >"$T/up.log" 2>&1; then
  t_no "staging did not start: $(tail -20 "$T/up.log")"
  printf 'staging-isolation: %d passed, %d failed\n' "$pass" "$fail"
  exit 1
fi
DB=$(compose ps -q stg-db)
BACKEND=qrlog-stg-backend
FRONTEND=qrlog-stg-frontend
for _ in $(seq 1 30); do
  [[ "$(docker inspect -f '{{.State.Health.Status}}' "$DB" 2>/dev/null)" == "healthy" ]] && break
  sleep 2
done
for _ in $(seq 1 30); do
  docker exec fakeprod-db pg_isready -q 2>/dev/null && break
  sleep 1
done

networks_of() { docker inspect -f '{{range $k, $v := .NetworkSettings.Networks}}{{$k}} {{end}}' "$1" | xargs -n1 | sort | xargs; }
ip_on() { docker inspect -f "{{(index .NetworkSettings.Networks \"$2\").IPAddress}}" "$1"; }
can_reach() { docker exec "$1" nc -z -w 3 "$2" "$3" >/dev/null 2>&1; }

# The probes must be able to see a reachable port, or every "cannot reach" below would prove nothing.
can_reach "$BACKEND" stg-db 5432 && t_ok || t_no "sanity: staging's backend reaches staging's own database"
can_reach fakeprod-caddy fakeprod-db 5432 && t_ok || t_no "sanity: the stand-in Caddy reaches the stand-in production database"

# ─── no production data ─────────────────────────────────────────────────────────────────────────────
# The network probes run in the two containers that carry the branch's code (the stand-in image has nc);
# staging's database holds no branch code, and is checked by its network membership below.
PROD_DB_IP=$(ip_on fakeprod-db "$PROD")
for c in "$BACKEND" "$FRONTEND"; do
  can_reach "$c" db 5432 && t_no "$c reaches production's database by the name db" || t_ok
  can_reach "$c" fakeprod-db 5432 && t_no "$c reaches production's database by container name" || t_ok
  can_reach "$c" "$PROD_DB_IP" 5432 && t_no "$c reaches production's database by address" || t_ok
done
expect_eq "$(networks_of "$BACKEND")" "${PROJECT}_default $EDGE" "staging's backend: only staging's two networks"
expect_eq "$(networks_of "$FRONTEND")" "${PROJECT}_default $EDGE" "staging's frontend: only staging's two networks"
expect_eq "$(networks_of "$DB")" "${PROJECT}_default" "staging's database: only staging's own network"
on_prod=$(docker network inspect -f '{{range .Containers}}{{.Name}} {{end}}' "$PROD")
[[ "$on_prod" == *qrlog-stg-* || "$on_prod" == *"$PROJECT"-* ]] && t_no "a staging container on production's network: $on_prod" || t_ok
for c in "$BACKEND" "$FRONTEND" "$DB"; do
  env_of=$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$c")
  [[ "$env_of" == *"$CANARY"* ]] && t_no "$c was handed a production secret" || t_ok
done
docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$BACKEND" | grep -q '^Jwt__SigningKey=staging-only-' \
  && t_ok || t_no "sanity: staging's backend has staging's own key"
expect_eq "$(docker inspect -f '{{range .Mounts}}{{.Type}}:{{.Name}} {{end}}' "$DB" | xargs)" "volume:${PROJECT}_stgdata" \
  "staging's database keeps its data in staging's own volume only"

# Caddy resolves production's names to production, never to staging: `backend` on the shared side would
# have taken production's API traffic.
prod_backend_ip=$(ip_on fakeprod-backend "$PROD")
stg_backend_edge_ip=$(ip_on "$BACKEND" "$EDGE")
resolved=$(docker exec fakeprod-caddy getent hosts backend | awk '{print $1}' | sort -u | xargs)
expect_eq "$resolved" "$prod_backend_ip" "from Caddy, backend is production's backend only"
docker exec fakeprod-caddy getent hosts stg-backend | grep -q "$stg_backend_edge_ip" && t_ok \
  || t_no "sanity: Caddy reaches staging's backend as stg-backend"
# Caddy asks production's network first, so the check above would pass even with a `backend` on staging's
# edge. Asked from staging's edge ALONE, no production name may answer at all.
edge_probe() { docker run --rm --network "$EDGE" "$PROBE" getent hosts "$1" >/dev/null 2>&1; }
for name in backend frontend db caddy; do
  edge_probe "$name" && t_no "on staging's edge, the name $name answers" || t_ok
done
edge_probe stg-backend && t_ok || t_no "sanity: on staging's edge, stg-backend answers"

# ─── no way to Docker ───────────────────────────────────────────────────────────────────────────────
for c in "$BACKEND" "$FRONTEND" "$DB"; do
  expect_eq "$(docker exec "$c" sh -c 'ls /var/run/docker.sock /run/docker.sock 2>/dev/null | wc -l' | tr -d ' ')" "0" \
    "$c has no Docker socket"
  docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$c" | grep -q '^DOCKER_HOST=' && t_no "$c has DOCKER_HOST" || t_ok
done
for c in "$BACKEND" "$FRONTEND"; do
  gw=$(docker exec "$c" sh -c "ip route | awk '/^default/ {print \$3}'")
  [[ -n "$gw" ]] && t_ok || t_no "sanity: $c has a default route to probe"
  for port in 2375 2376; do
    can_reach "$c" "$gw" "$port" && t_no "$c reaches a Docker daemon port on the host ($gw:$port)" || t_ok
  done
done

# ─── no root powers on the host ─────────────────────────────────────────────────────────────────────
for c in "$BACKEND" "$FRONTEND" "$DB"; do
  expect_eq "$(docker inspect -f '{{.HostConfig.Privileged}}' "$c")" "false" "$c is not privileged"
  expect_eq "$(docker inspect -f '{{len .HostConfig.CapAdd}}' "$c")" "0" "$c has no added capabilities"
  expect_eq "$(docker inspect -f '{{len .HostConfig.Devices}}' "$c")" "0" "$c has no host devices"
  expect_eq "$(docker inspect -f '{{.HostConfig.PidMode}}|{{.HostConfig.UsernsMode}}|{{.HostConfig.UTSMode}}' "$c")" "||" \
    "$c shares no host pid/user/uts namespace"
  [[ "$(docker inspect -f '{{.HostConfig.IpcMode}}' "$c")" == "host" ]] && t_no "$c shares the host's ipc namespace" || t_ok
  [[ "$(docker inspect -f '{{.HostConfig.NetworkMode}}' "$c")" == "host" ]] && t_no "$c is on the host's network" || t_ok
  expect_eq "$(docker inspect -f '{{range .Mounts}}{{if eq .Type "bind"}}{{.Source}} {{end}}{{end}}' "$c")" "" "$c mounts nothing from the host"
  expect_eq "$(docker port "$c" | wc -l | tr -d ' ')" "0" "$c publishes nothing on the host"
done
for c in "$BACKEND" "$FRONTEND" "$DB"; do
  docker inspect -f '{{json .HostConfig.SecurityOpt}}' "$c" | grep -q 'no-new-privileges' && t_ok \
    || t_no "$c runs without no-new-privileges"
  expect_eq "$(docker exec "$c" awk '/^NoNewPrivs:/ {print $2}' /proc/self/status)" "1" "$c: no-new-privileges is in force"
  # CAP_NET_RAW is bit 13 of the effective set: dropped, so no raw packets on the shared bridge.
  cap=$(docker exec "$c" awk '/^CapEff:/ {print $2}' /proc/self/status)
  if [[ "$cap" =~ ^[0-9a-f]+$ ]] && (( (16#$cap & 0x2000) == 0 )); then t_ok; else t_no "$c keeps CAP_NET_RAW (CapEff $cap)"; fi
done
env_of=$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$BACKEND")
[[ "$env_of" == *"$PLANTED_CANARY"* ]] && t_no "a .env planted in the project directory reached staging's backend" || t_ok

printf 'staging-isolation: %d passed, %d failed\n' "$pass" "$fail"
(( pass > 0 && fail == 0 ))
