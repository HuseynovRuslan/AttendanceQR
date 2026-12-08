#!/usr/bin/env bash
# Publishes the `staging` branch to test.qrlog.az, by itself, every couple of minutes.
#
# It exists so that nobody needs a server password to try their work: they push to a branch, the server
# does the rest, and can only ever build that branch.
#
# THE BRANCH SUPPLIES CODE, AND NOTHING ELSE. This runs as root, from cron, on the PRODUCTION host, and
# the clone at /opt/qrlog-staging holds whatever was last pushed to `staging`. Everything that decides
# what a staging container may do, or what it is handed, is read from the production checkout
# (/opt/attendanceqr), which only moves through a production release of main (ops/prod-release.sh):
#   - the compose files, docker-compose.staging.yml and docker-compose.limits.staging.yml: networks,
#     mounts, privileges, ceilings. A branch whose own copy differs is REFUSED rather than deployed with
#     the pinned one — whoever pushed expects their change to be live;
#   - the env file, /opt/attendanceqr/.env.staging (root, 600): staging's own secrets. Never in the clone,
#     where `git reset --hard` would let a branch put a file — or a link to production's .env — at its
#     path;
#   - this script and ops/staging-compose-guard.py. The cron line runs the production checkout's copy,
#     /opt/attendanceqr/ops/staging-autodeploy.sh, never the clone's: that one is the branch's to write.
# Before anything starts, the configuration Compose renders is checked by ops/staging-compose-guard.py
# (no host access, no production network, volume or name, nothing published, ceilings and
# no-new-privileges), and a branch that tracks a symlink or an .env.staging is refused. A refusal is logged
# and alerted once per commit and reason, and leaves the clone on what is running.
#
# Staging has its own network, qrlog-staging_edge, shared only with Caddy, which is attached to it on
# every run (recreating the Caddy container drops the attachment). Staging never joins production's
# network: from there production's database would be one password away from the branch's code. Every
# run also checks that this still holds — by Compose's project label, not by name — alerts when it does
# not, and deploys nothing until it holds again.
#
# Nothing is built during the scan peaks (07:30–09:30 and 17:00–19:00 Asia/Baku): a staging build takes
# CPU and memory from production on this host. A push made then deploys right after the peak. A build is
# also cut off after 45 minutes, so a branch cannot hold the lock — or the host's CPU — into a peak.
#
# What this does NOT contain: the build itself runs the branch's Dockerfile on this host's daemon, and the
# containers share this host's kernel. See ops/README.md, «Staging — test.qrlog.az», what is not removed.
set -euo pipefail
# 022, said out loud: the files git writes into the clone are the build context, Docker copies their modes
# into the images, and the backend runs as a non-root user — files only root could read would stop it. The
# log, which carries text the branch wrote, is made root-only below instead.
umask 022

APP_DIR=/opt/attendanceqr
DIR=/opt/qrlog-staging
LOG=$APP_DIR/backups/staging-deploy.log
BRANCH=staging
PROJECT=qrlog-staging
EDGE_NET=qrlog-staging_edge
STG_NET=qrlog-staging_default
PROD_NET=attendanceqr_default
CADDY=attendanceqr-caddy-1
PINNED_COMPOSE=$APP_DIR/docker-compose.staging.yml
PINNED_LIMITS=$APP_DIR/docker-compose.limits.staging.yml
GUARD=$APP_DIR/ops/staging-compose-guard.py
STAGING_ENV=$APP_DIR/.env.staging
FETCH_TIMEOUT=300
BUILD_TIMEOUT=2700
# What was last refused (and why), deferred, or found wrong with the networks — so each is logged and
# alerted once, not every two minutes until somebody acts.
REFUSED_MARK=$APP_DIR/backups/.staging-refused
DEFERRED_MARK=$APP_DIR/backups/.staging-deferred
ISOLATION_MARK=$APP_DIR/backups/.staging-isolation

[ -e "$LOG" ] || install -m 600 /dev/null "$LOG"
exec >>"$LOG" 2>&1

# One run at a time. A build outlasts the two-minute cron interval, and a second run fetching between the
# first one's checks and its reset could move the clone to a commit nobody checked. Locked on the clone
# directory itself: the lock goes with the process, and there is no lock file to go stale.
exec 9<"$DIR"
flock -n 9 || exit 0

# Text the branch wrote (commit subjects, paths, build output) reaches a root terminal through this log:
# control characters out, tabs and newlines kept.
clean() { tr -d '\000-\010\013-\037\177'; }

alert() {
  if [ -x "$APP_DIR/ops/alert.sh" ]; then "$APP_DIR/ops/alert.sh" "$1" 9<&- || true; fi
}

# git in the clone the branch writes, with nothing in it able to run code: no system or global config (a
# filter configured there could be triggered by the branch's .gitattributes), no LFS smudge, no hooks, no
# fsmonitor, no automatic gc, links checked out as plain files. fd 9 closed, so nothing git leaves running
# holds the lock.
GIT=(env GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_LFS_SKIP_SMUDGE=1
     git -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.symlinks=false -c gc.auto=0
     -c maintenance.auto=false)
g() { "${GIT[@]}" "$@" 9<&-; }

COMPOSE=(docker compose -p "$PROJECT" -f "$PINNED_COMPOSE" -f "$PINNED_LIMITS" --project-directory "$DIR"
         --env-file "$STAGING_ENV")

# Caddy reaches staging over staging's own network, nothing else. Put the attachment back on every run.
docker network inspect "$EDGE_NET" >/dev/null 2>&1 || docker network create "$EDGE_NET" >/dev/null 2>&1 || true
docker network connect "$EDGE_NET" "$CADDY" >/dev/null 2>&1 || true

# The boundary, as it stands right now. Staging's containers are the ones Compose labels with this project
# (a name can be anything). On staging's edge: only Caddy and staging. On staging's own network: only
# staging. On production's network: no staging container. Docker not answering counts as broken. Alerts
# when the finding changes; returns 1 while broken.
check_isolation() {
  local stg edge own prod found="" name
  if ! stg=$(docker ps -a --filter "label=com.docker.compose.project=$PROJECT" --format '{{.Names}}' 9<&- 2>/dev/null) \
     || ! edge=$(docker network inspect -f '{{range .Containers}}{{.Name}} {{end}}' "$EDGE_NET" 9<&- 2>/dev/null) \
     || ! prod=$(docker network inspect -f '{{range .Containers}}{{.Name}} {{end}}' "$PROD_NET" 9<&- 2>/dev/null); then
    found=" docker-could-not-be-asked"
  else
    # Staging's own network exists only once staging has run; until then nobody can be on it.
    own=$(docker network inspect -f '{{range .Containers}}{{.Name}} {{end}}' "$STG_NET" 9<&- 2>/dev/null || true)
    for name in $edge; do
      [ "$name" = "$CADDY" ] && continue
      grep -qxF -- "$name" <<<"$stg" || found="$found $name@$EDGE_NET"
    done
    for name in $own; do
      grep -qxF -- "$name" <<<"$stg" || found="$found $name@$STG_NET"
    done
    for name in $prod; do
      if grep -qxF -- "$name" <<<"$stg"; then found="$found $name@$PROD_NET"; fi
    done
  fi
  if [ -n "$found" ]; then
    if [ "$(cat "$ISOLATION_MARK" 2>/dev/null || true)" != "$found" ]; then
      echo "--- $(date -Is) ISOLATION: unexpected network membership:$found" | clean
      alert "staging isolation broken — unexpected network membership:$found"
      echo "$found" >"$ISOLATION_MARK"
    fi
    return 1
  fi
  if [ -e "$ISOLATION_MARK" ]; then
    echo "--- $(date -Is) isolation restored"
    rm -f "$ISOLATION_MARK"
  fi
  return 0
}
isolated=1
check_isolation || isolated=0

cd "$DIR"
g config core.symlinks false
timeout "$FETCH_TIMEOUT" "${GIT[@]}" fetch -q origin "$BRANCH" 9<&-

LOCAL=$(g rev-parse HEAD)
REMOTE=$(g rev-parse "origin/$BRANCH")
[ "$LOCAL" = "$REMOTE" ] && exit 0   # nothing new; stay quiet

# Every check runs against REMOTE before the working tree moves, so a refused push leaves the clone on
# what is actually running; the reset below moves to that same REMOTE, never to a re-read branch tip.
refuse() {
  local why=$1 detail=$2 evidence=${3:-}
  if [ "$(cat "$REFUSED_MARK" 2>/dev/null || true)" != "$REMOTE $why" ]; then
    echo "--- $(date -Is) REFUSED $REMOTE — $detail"
    g log -1 --pretty='  %an: %s' "$REMOTE" | clean
    if [ -n "$evidence" ]; then printf '%s\n' "$evidence" | clean | sed 's/^/  /'; fi
    echo "  staging stays on $LOCAL"
    alert "staging deploy REFUSED: ${REMOTE:0:8} — $detail"
    echo "$REMOTE $why" >"$REFUSED_MARK"
  fi
  exit 1
}

if [ "$isolated" = 0 ]; then
  refuse isolation "the network boundary is broken (see the ISOLATION line) — nothing is deployed until it holds again"
fi
for f in docker-compose.staging.yml docker-compose.limits.staging.yml; do
  # A missing pinned copy, or a branch without the file, refuses too.
  if ! g show "$REMOTE:$f" 2>/dev/null | cmp -s - "$APP_DIR/$f"; then
    refuse "compose:$f" "it changes $f — staging's compose files ship through main and the production release, not the staging branch"
  fi
done
# Plain `<mode> <type> <object>TAB<path>` output: ls-tree's --format needs git 2.36.
SYMLINKS=$(g ls-tree -r "$REMOTE" | awk -F'\t' 'index($1, "120000 ") == 1 { print $2 }')
if [ -n "$SYMLINKS" ]; then
  refuse symlink "it tracks a symlink — a link in the clone can point the build at a host path" "$SYMLINKS"
fi
if g cat-file -e "$REMOTE:.env.staging" 2>/dev/null; then
  refuse env-tracked "it commits .env.staging — staging's secrets live in $STAGING_ENV, never in git"
fi
# Not the commit's fault, but nothing can start without it — and a link here could only ever be a way to
# read somebody else's secrets.
if [ ! -f "$STAGING_ENV" ] || [ -L "$STAGING_ENV" ]; then
  refuse env-missing "$STAGING_ENV is missing or not a plain file — see ops/README.md, «Staging — test.qrlog.az»"
fi
# Compose inlines an env_file into the rendered environment, where the guard can no longer tell it from
# staging's own values; an include pulls in a file the guard never sees as such. Neither belongs here, in
# any spelling (quoted, or as a `? key`). No `grep -q`: under pipefail an early exit would make the first
# grep's SIGPIPE read as "no match".
if grep -hv '^[[:space:]]*#' "$PINNED_COMPOSE" "$PINNED_LIMITS" \
   | grep -E "env_file|^[[:space:]]*(\\?[[:space:]]*)?[\"']?include[\"']?[[:space:]]*:" >/dev/null; then
  refuse pinned-keys "the pinned compose files use env_file or include — not allowed for staging"
fi
RENDERED=$(mktemp)
trap 'rm -f "$RENDERED"' EXIT
if ! "${COMPOSE[@]}" config --format json >"$RENDERED" 9<&-; then
  refuse render "the pinned compose files do not render with $STAGING_ENV"
fi
if ! VIOLATIONS=$(/usr/bin/python3 -I "$GUARD" --project-dir "$DIR" <"$RENDERED" 2>&1); then
  refuse guard "the staging configuration breaks the isolation policy (ops/staging-compose-guard.py)" "$VIOLATIONS"
fi
rm -f "$RENDERED" "$REFUSED_MARK"

# The scan peaks: 07:30–09:30 and 17:00–19:00 Asia/Baku. A server that cannot tell Baku's time waits too.
peak=1
read -r hh mm zone <<<"$(TZ=Asia/Baku date '+%H %M %z')" || true
if [ "${zone:-}" = "+0400" ] && [[ "${hh:-}" =~ ^[0-9]{2}$ && "${mm:-}" =~ ^[0-9]{2}$ ]]; then
  minute=$((10#$hh * 60 + 10#$mm))
  if ! (( (minute >= 450 && minute < 570) || (minute >= 1020 && minute < 1140) )); then peak=0; fi
fi
if [ "$peak" = 1 ]; then
  if [ "$(cat "$DEFERRED_MARK" 2>/dev/null || true)" != "$REMOTE" ]; then
    echo "--- $(date -Is) DEFERRED $REMOTE — scan peak (07:30–09:30 / 17:00–19:00 Asia/Baku); it deploys after the peak"
    echo "$REMOTE" >"$DEFERRED_MARK"
  fi
  exit 0
fi
rm -f "$DEFERRED_MARK"

echo "--- $(date -Is) deploying $REMOTE"
g reset -q --hard "$REMOTE"
# Only what is committed gets built: no file left from an earlier commit, or put there by hand, rides along.
g clean -qfdx
g log -1 --pretty='  %an: %s' | clean

# The pinned files, with the clone as the project directory: build contexts (`.`, `./frontend`) resolve to
# the branch's code, never to production's checkout. The project name and the env file are pinned too —
# COMPOSE_PROJECT_NAME in an env file outranks the file's own `name:`, and with --env-file given compose
# reads no `.env` from the project directory; with -f given it reads no override file either.
if timeout "$BUILD_TIMEOUT" "${COMPOSE[@]}" up -d --build --remove-orphans 9<&- 2>&1 | tail -3 | clean; then
  echo "  deployed"
else
  # Left as-is on purpose. Staging is where things are allowed to be broken, and rolling back
  # automatically would hide the very failure the person is trying to see.
  echo "  BUILD FAILED (or cut off after ${BUILD_TIMEOUT}s) — staging is left on the broken commit so it can be looked at"
fi
check_isolation || true
