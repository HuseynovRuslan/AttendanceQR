#!/usr/bin/env bash
# Publishes the `staging` branch to test.qrlog.az, by itself, every couple of minutes.
#
# It exists so that nobody needs a server password to try their work: they push to a branch, the server
# does the rest, and can only ever build that branch.
#
# THE BRANCH SUPPLIES CODE, AND NOTHING ELSE. This runs as root, from cron, on the PRODUCTION host, and
# the clone at /opt/qrlog-staging holds whatever was last pushed to `staging`. Everything that decides
# what a staging container may do, or what it is handed, is read from the production checkout
# (/opt/attendanceqr), which only moves through a reviewed, gated production release of main
# (ops/prod-release.sh):
#   - the compose files, docker-compose.staging.yml and docker-compose.limits.staging.yml: networks,
#     mounts, privileges, ceilings. A branch whose own copy differs is REFUSED rather than deployed with
#     the pinned one — whoever pushed expects their change to be live;
#   - the env file, /opt/attendanceqr/.env.staging (root, 600): staging's own secrets. Never in the clone,
#     where `git reset --hard` would let a branch put a file — or a link to production's .env — at its
#     path;
#   - this script and ops/staging-compose-guard.py. The cron line runs the production checkout's copy,
#     /opt/attendanceqr/ops/staging-autodeploy.sh, never the clone's: that one is the branch's to write.
# Before anything starts, the configuration Compose renders is checked by ops/staging-compose-guard.py
# (no host access, no production network or volume, nothing published, ceilings and no-new-privileges),
# and a branch that tracks a symlink or an .env.staging is refused. A refusal is logged and alerted once
# per commit and reason, and leaves the clone on what is running.
#
# Staging has its own network, qrlog-staging_edge, shared only with Caddy, which is attached to it on
# every run (recreating the Caddy container drops the attachment). Staging never joins production's
# network: from there production's database would be one password away from the branch's code. Every
# run also checks that this still holds, and alerts when it does not.
#
# Nothing is built during the scan peaks (07:30–09:30 and 17:00–19:00 Asia/Baku): a staging build takes
# CPU and memory from production on this host. A push made then deploys right after the peak.
set -euo pipefail

APP_DIR=/opt/attendanceqr
DIR=/opt/qrlog-staging
LOG=$APP_DIR/backups/staging-deploy.log
BRANCH=staging
PROJECT=qrlog-staging
EDGE_NET=qrlog-staging_edge
PROD_NET=attendanceqr_default
CADDY=attendanceqr-caddy-1
PINNED_COMPOSE=$APP_DIR/docker-compose.staging.yml
PINNED_LIMITS=$APP_DIR/docker-compose.limits.staging.yml
GUARD=$APP_DIR/ops/staging-compose-guard.py
STAGING_ENV=$APP_DIR/.env.staging
# What was last refused (and why), deferred, or found wrong with the networks — so each is logged and
# alerted once, not every two minutes until somebody acts.
REFUSED_MARK=$APP_DIR/backups/.staging-refused
DEFERRED_MARK=$APP_DIR/backups/.staging-deferred
ISOLATION_MARK=$APP_DIR/backups/.staging-isolation

exec >>"$LOG" 2>&1

# One run at a time. A build outlasts the two-minute cron interval, and a second run fetching between the
# first one's checks and its reset could move the clone to a commit nobody checked. Locked on the clone
# directory itself: the lock goes with the process, and there is no lock file to go stale.
exec 9<"$DIR"
flock -n 9 || exit 0

alert() {
  if [ -x "$APP_DIR/ops/alert.sh" ]; then "$APP_DIR/ops/alert.sh" "$1" 9<&- || true; fi
}

# git in the clone the branch writes, with nothing in it able to run code: no hooks, no fsmonitor, no
# automatic gc, links checked out as plain files. fd 9 closed, so nothing git leaves running holds the lock.
g() {
  git -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.symlinks=false -c gc.auto=0 \
    -c maintenance.auto=false "$@" 9<&-
}

compose() {
  docker compose -p "$PROJECT" -f "$PINNED_COMPOSE" -f "$PINNED_LIMITS" --project-directory "$DIR" \
    --env-file "$STAGING_ENV" "$@" 9<&-
}

# Caddy reaches staging over staging's own network, nothing else. Put the attachment back on every run.
docker network inspect "$EDGE_NET" >/dev/null 2>&1 || docker network create "$EDGE_NET" >/dev/null 2>&1 || true
docker network connect "$EDGE_NET" "$CADDY" >/dev/null 2>&1 || true

# The boundary, as it stands right now: only Caddy and staging's own containers on staging's edge, and no
# staging container on production's network. Checked every run, alerted when it changes.
check_isolation() {
  local edge prod found="" name
  edge=$(docker network inspect -f '{{range .Containers}}{{.Name}} {{end}}' "$EDGE_NET" 2>/dev/null || true)
  prod=$(docker network inspect -f '{{range .Containers}}{{.Name}} {{end}}' "$PROD_NET" 2>/dev/null || true)
  for name in $edge; do
    case "$name" in
      "$CADDY"|qrlog-stg-*|"$PROJECT"-*) ;;
      *) found="$found $name@$EDGE_NET" ;;
    esac
  done
  for name in $prod; do
    case "$name" in
      qrlog-stg-*|"$PROJECT"-*) found="$found $name@$PROD_NET" ;;
    esac
  done
  if [ -n "$found" ]; then
    if [ "$(cat "$ISOLATION_MARK" 2>/dev/null || true)" != "$found" ]; then
      echo "--- $(date -Is) ISOLATION: unexpected network membership:$found"
      alert "staging isolation broken — unexpected network membership:$found"
      echo "$found" >"$ISOLATION_MARK"
    fi
  elif [ -e "$ISOLATION_MARK" ]; then
    echo "--- $(date -Is) isolation restored"
    rm -f "$ISOLATION_MARK"
  fi
}
check_isolation

cd "$DIR"
g config core.symlinks false
g fetch -q origin "$BRANCH"

LOCAL=$(g rev-parse HEAD)
REMOTE=$(g rev-parse "origin/$BRANCH")
[ "$LOCAL" = "$REMOTE" ] && exit 0   # nothing new; stay quiet

# Every check runs against REMOTE before the working tree moves, so a refused push leaves the clone on
# what is actually running; the reset below moves to that same REMOTE, never to a re-read branch tip.
refuse() {
  local why=$1 detail=$2 evidence=${3:-}
  if [ "$(cat "$REFUSED_MARK" 2>/dev/null || true)" != "$REMOTE $why" ]; then
    echo "--- $(date -Is) REFUSED $REMOTE — $detail"
    g log -1 --pretty='  %an: %s' "$REMOTE"
    if [ -n "$evidence" ]; then printf '%s\n' "$evidence" | sed 's/^/  /'; fi
    echo "  staging stays on $LOCAL"
    alert "staging deploy REFUSED: ${REMOTE:0:8} — $detail"
    echo "$REMOTE $why" >"$REFUSED_MARK"
  fi
  exit 1
}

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
# staging's own values; an include pulls in a file the guard never sees as such. Neither belongs here.
# (No `grep -q` here: under pipefail an early exit would make the first grep's SIGPIPE read as "no match".)
if grep -hv '^[[:space:]]*#' "$PINNED_COMPOSE" "$PINNED_LIMITS" | grep -E '(env_file|include)[[:space:]]*:' >/dev/null; then
  refuse pinned-keys "the pinned compose files use env_file or include — not allowed for staging"
fi
RENDERED=$(mktemp)
trap 'rm -f "$RENDERED"' EXIT
if ! compose config --format json >"$RENDERED"; then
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
g log -1 --pretty='  %an: %s'

# The pinned files, with the clone as the project directory: build contexts (`.`, `./frontend`) resolve to
# the branch's code, never to production's checkout. The project name and the env file are pinned too —
# COMPOSE_PROJECT_NAME in an env file outranks the file's own `name:`, and with --env-file given compose
# reads no `.env` from the project directory; with -f given it reads no override file either.
if compose up -d --build --remove-orphans 2>&1 | tail -3; then
  echo "  deployed"
else
  # Left as-is on purpose. Staging is where things are allowed to be broken, and rolling back
  # automatically would hide the very failure the person is trying to see.
  echo "  BUILD FAILED — staging is left on the broken commit so it can be looked at"
fi
check_isolation
