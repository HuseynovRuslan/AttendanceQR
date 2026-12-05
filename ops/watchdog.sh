#!/usr/bin/env bash
# Catches the failure that actually happens: the box is fine, a container is not.
#
# It cannot page anyone when the whole machine is down — nothing running ON the machine can. That job
# belongs to an external checker (see ops/README.md). What this covers is the common case: the API
# stops answering, or Postgres goes unhealthy, while everything else looks normal and nobody notices
# until an employee cannot check in.
#
# Everything it finds is ALSO sent to a human (ops/alert.sh). Until then this wrote to
# backups/watchdog.log and stopped there — a file nobody opens, which made it a detector with no one
# on the other end. Its own note about backups said the failure mode is silence; that applied to the
# watchdog itself more than to anything it watched.
set -euo pipefail

APP_DIR=/opt/attendanceqr
LOG="$APP_DIR/backups/watchdog.log"
STATE_DIR="$APP_DIR/backups/watchdog-state"
# The public URL rather than the container: the backend port is not published to the host, and
# checking end-to-end also covers Caddy and the certificate, which are just as capable of taking the
# service down as the API itself.
HEALTH_URL=${HEALTH_URL:-https://api.qrlog.az/health}
# While something stays broken, remind this often. Every run (5 min) would be 288 messages a day and
# would teach everyone to mute the channel, which costs more than it buys.
REPEAT_HOURS=${ALERT_REPEAT_HOURS:-6}

exec >>"$LOG" 2>&1
mkdir -p "$STATE_DIR"

# A deploy is in progress — stand down. /health is legitimately down for a few seconds while
# containers swap, and longer if a migration is applying, so "not answering" here means nothing.
# Acting on it restarts a backend that is mid-migration, which is how a half-applied schema happens.
#
# Stale-safe: the lock is ignored after 20 minutes, so a deploy killed before its trap ran cannot
# switch the watchdog off for good. That is the failure this guard must not introduce — a monitor
# that can be silenced permanently by an unrelated crash is worse than one that restarts too eagerly.
DEPLOY_LOCK="$APP_DIR/backups/.deploying"
deploying() { [ -f "$DEPLOY_LOCK" ] && [ -n "$(find "$DEPLOY_LOCK" -mmin -20 2>/dev/null)" ]; }
if deploying; then
  echo "$(date -Is) deploy in progress — skipping this run"
  exit 0
fi

# One run at a time. A run that restarts the backend takes minutes — the probes, the restart, the wait for it to
# answer — and cron starts one every 1–5 minutes, so without this a second run would judge, and restart, a backend
# the first one is still bringing up. The lock goes with the process: a killed run leaves nothing to clean up.
# flock is util-linux (deploy-prod.sh relies on it too). Where it is missing the run goes ahead unlocked and says
# so — a watchdog that switches itself off over a missing tool is the worse failure, and the restart cooldown
# below still stops a second restart.
if command -v flock >/dev/null 2>&1; then
  exec 9>"$STATE_DIR/.lock"
  if ! flock -n 9; then
    echo "$(date -Is) the previous run is still going — skipping this one"
    exit 0
  fi
else
  echo "$(date -Is) no flock here — this run is not kept from overlapping another"
fi

# shellcheck source=/dev/null
. "$(dirname "$0")/alert.sh"

fail() { echo "$(date -Is) $*"; }

# A problem, tagged with a stable key so the same fault is recognisable across runs.
#
# Alerts on the first sighting, then at most every REPEAT_HOURS while it persists. `|| true`
# throughout: this script runs under `set -e`, and a failed send must never abort the checks that
# come after it — a broken alert channel is not a reason to stop watching the disk.
problem() {
  local key=$1; shift
  fail "$*"
  local stamp="$STATE_DIR/$key"
  if [ -f "$stamp" ] && [ -n "$(find "$stamp" -mmin "-$((REPEAT_HOURS * 60))" 2>/dev/null)" ]; then
    return 0 # already reported recently — stay quiet
  fi
  send_alert "$*" || true
  touch "$stamp" || true
}

# The counterpart: a key that was failing and now is not. Worth a message of its own — "it is back"
# is the half that lets someone stop worrying, and without it the only signal is an absence.
resolved() {
  local key=$1; shift
  local stamp="$STATE_DIR/$key"
  [ -f "$stamp" ] || return 0
  rm -f "$stamp" || true
  fail "$*"
  send_alert "✅ $*" || true
}

# The API, as a user meets it — and when to restart the backend over it.
#
# A restart is not free. It wipes what the backend holds in memory (login lockouts, the face-match queue, the
# summary-rebuild queue) and takes the API away for its startup, ~20 s with the R2 check — longer than Caddy's
# 8 s retry, so in a scan peak a restart is itself an outage. It used to follow ONE failed probe, which made a
# backend that was merely busy at 08:00 the one most likely to be restarted at 08:00. Now (ops/README.md):
#
#   down  — the container is not running (the container check below starts it), or PROBES probes in a row get a
#           5xx or a refused/reset connection: restarted, at any hour. It answers nobody; nothing more to lose.
#   slow  — PROBES probes in a row get no answer within PROBE_TIMEOUT while the container runs: restarted outside
#           the scan peaks (07:00–09:30, 17:00–19:00 Asia/Baku). Inside them a human is told and the backend is
#           left to work until it has failed for PEAK_OUTAGE_MIN minutes — by then it is an outage, not a busy spell.
#   other — DNS, TLS, an unexpected status: reported, never restarted. A restart cannot fix any of them.
#
# Never restarted: within COOLDOWN_MIN minutes of the watchdog's own last restart (failing again that soon is not
# something a restart fixes — a human is asked instead), a backend that started less than STARTUP_GRACE seconds
# ago (Docker's own restart after a crash, a hand-run `compose up`: starting, not stuck), and during a deploy.
BACKEND=attendanceqr-backend-1
PROBES=3            # failed probes in a row before the API counts as failing; one answer in time clears it
PROBE_GAP=5         # seconds between them
PROBE_TIMEOUT=10    # above Caddy's 8 s lb_try_duration, so a dead backend reads as a 502, not as "slow"
PEAK_OUTAGE_MIN=10
COOLDOWN_MIN=15
STARTUP_GRACE=180   # seconds — the ~3 minutes deploy-prod.sh gives a starting backend
STREAK_GAP_MIN=15   # two failing runs further apart than this are not one outage: nobody saw the gap
RESTARTED_AT="$STATE_DIR/api.restarted-at"     # epoch of the last automatic restart
FAILING_SINCE="$STATE_DIR/api.failing-since"   # "<first> <last>" epochs of the failing streak
PROBE_CLASS=""
PROBE_DETAIL=""
FAILING_MIN=0

now() { date +%s; }
# Minutes from epoch $1 to epoch $2, to the nearest one: runs land on cron minutes, give or take a second.
minutes_between() { echo $(( ($2 - $1 + 30) / 60 )); }
# A stored epoch, or nothing.
read_epoch() {
  local v=""
  [ -f "$1" ] && v=$(cat "$1" 2>/dev/null)
  [[ "$v" =~ ^[0-9]+$ ]] && echo "$v"
  return 0
}

# The Asia/Baku minute of the day from ONE date call, or nothing when this machine cannot tell Baku time — without
# tzdata, TZ=Asia/Baku silently answers in UTC, four hours off. The same rule as deploy-prod.sh.
baku_minute() {
  local h m zone
  read -r h m zone <<<"$(TZ=Asia/Baku date '+%H %M %z')"
  [ "$zone" = "+0400" ] || return 0
  echo $((10#$h * 60 + 10#$m))
}
# 07:00–09:30 and 17:00–19:00 — or an unknown time, which counts as a peak: the careful answer for a backend that
# is only slow is to leave it alone.
in_peak() {
  local m
  m=$(baku_minute)
  if [ -z "$m" ]; then
    fail "this server cannot tell Baku time — counting it as a scan peak"
    return 0
  fi
  { [ "$m" -ge 420 ] && [ "$m" -lt 570 ]; } || { [ "$m" -ge 1020 ] && [ "$m" -lt 1140 ]; }
}

# One request → PROBE_CLASS and PROBE_DETAIL (for the log):
#   ok    2xx
#   slow  curl timed out (28): the request got in and nothing came back in time
#   down  a 5xx — Caddy's 502 once its retry gives up, /health's own 503 when it cannot reach the database — or a
#         connection refused (7) or cut (52, 56)
#   other anything else: could not resolve the name, TLS, a 4xx
probe() {
  local code rc=0
  code=$(curl -sS -o /dev/null -w '%{http_code}' --max-time "$PROBE_TIMEOUT" "$HEALTH_URL" 2>/dev/null) || rc=$?
  PROBE_DETAIL="curl exit $rc, HTTP ${code:-000}"
  case "$rc:$code" in
    0:2??) PROBE_CLASS=ok ;;
    28:*) PROBE_CLASS=slow ;;
    0:5?? | 7:* | 52:* | 56:*) PROBE_CLASS=down ;;
    *) PROBE_CLASS=other ;;
  esac
}

# Up to PROBES probes, PROBE_GAP seconds apart; the first answer in time ends it. The last failure is the verdict.
api_answers() {
  local i
  for ((i = 1; i <= PROBES; i++)); do
    probe
    [ "$PROBE_CLASS" = ok ] && return 0
    fail "API probe $i/$PROBES: $PROBE_CLASS ($PROBE_DETAIL)"
    if [ "$i" -lt "$PROBES" ]; then sleep "$PROBE_GAP"; fi
  done
  return 1
}

# After a restart: the backend needs its startup, and until it listens every probe sits out Caddy's 8 s retry.
api_recovers() {
  local i
  for ((i = 1; i <= 6; i++)); do
    sleep 10
    probe
    [ "$PROBE_CLASS" = ok ] && return 0
  done
  return 1
}

# The failing streak across runs → FAILING_MIN. A sighting more than STREAK_GAP_MIN after the previous one starts
# a new streak: the watchdog stood down for a deploy, or did not run, and nobody saw what happened in between.
note_failing() {
  local t=$1 first="" last=""
  if [ -f "$FAILING_SINCE" ]; then read -r first last <"$FAILING_SINCE" || true; fi
  if ! [[ "$first" =~ ^[0-9]+$ && "$last" =~ ^[0-9]+$ ]] || [ "$first" -gt "$t" ] ||
    [ "$(minutes_between "$last" "$t")" -gt "$STREAK_GAP_MIN" ]; then
    first=$t
  fi
  printf '%s %s\n' "$first" "$t" >"$FAILING_SINCE" || true
  FAILING_MIN=$(minutes_between "$first" "$t")
}

# Seconds since the backend container started, or nothing when Docker does not say. (GNU date reads Docker's
# RFC 3339 time; an empty one would read as today's midnight, hence the guard.)
up_seconds() {
  local started epoch
  started=$(docker inspect -f '{{.State.StartedAt}}' "$BACKEND" 2>/dev/null) || return 0
  [ -n "$started" ] || return 0
  epoch=$(date -d "$started" +%s 2>/dev/null) || return 0
  [[ "$epoch" =~ ^[0-9]+$ ]] && [ "$epoch" -le "$1" ] && echo $(($1 - epoch))
  return 0
}

# Every probe of this run failed: decide whether a restart can help, and whether now is the time for it.
api_failing() {
  local t class=$PROBE_CLASS restarted since up
  t=$(now)
  note_failing "$t"

  if [ "$class" = other ]; then
    problem api-unreachable "API probe failing ($PROBE_DETAIL) — DNS, TLS or routing, which a backend restart cannot fix — needs a human"
    return 0
  fi

  restarted=$(read_epoch "$RESTARTED_AT")
  if [ -n "$restarted" ] && [ "$restarted" -le "$t" ]; then
    since=$(minutes_between "$restarted" "$t")
    if [ "$since" -lt "$COOLDOWN_MIN" ]; then
      problem api-down "API failing again ($class) ${since} min after an automatic restart — no second restart within ${COOLDOWN_MIN} min — needs a human"
      return 0
    fi
  fi

  up=$(up_seconds "$t")
  if [ -n "$up" ] && [ "$up" -lt "$STARTUP_GRACE" ]; then
    if [ $((FAILING_MIN * 60)) -lt "$STARTUP_GRACE" ]; then
      fail "API not answering ($class), but $BACKEND started ${up}s ago — still starting; leaving it"
    else
      # Down for longer than a start takes, yet always "just started": it is crash-looping, and restarting it on
      # top of Docker's own restarts changes nothing.
      problem api-down "API not answering for ${FAILING_MIN} min and $BACKEND keeps starting over (last ${up}s ago) — crash loop? docker logs $BACKEND — needs a human"
    fi
    return 0
  fi

  if [ "$class" = slow ] && in_peak && [ "$FAILING_MIN" -lt "$PEAK_OUTAGE_MIN" ]; then
    problem api-slow "API slow: no answer within ${PROBE_TIMEOUT}s on $PROBES probes in a row, backend running — left alone during the scan peak; restarted if it lasts ${PEAK_OUTAGE_MIN} min"
    return 0
  fi

  # The probes take most of a minute; a deploy that began meanwhile must not have its backend restarted under it.
  if deploying; then
    fail "a deploy began during this run — leaving the backend to it"
    return 0
  fi

  fail "API not answering ($class: $PROBE_DETAIL; failing for ${FAILING_MIN} min) — restarting backend"
  echo "$t" >"$RESTARTED_AT" || true
  docker restart "$BACKEND" >/dev/null 2>&1 || fail "restart failed"
  if api_recovers; then
    rm -f "$FAILING_SINCE" || true
    # Still worth telling someone: the API went down and something had to restart it. A self-healing
    # event that nobody hears about is how a daily crash goes unnoticed for a month.
    problem api-restarted "API was not answering ($class) — backend restarted and recovered"
  else
    problem api-down "API STILL DOWN after a restart — needs a human"
  fi
}

backend_state=$(docker inspect -f '{{.State.Status}}' "$BACKEND" 2>/dev/null || echo missing)
if [ "$backend_state" != running ]; then
  # Down beyond doubt, and nothing left to lose: the container check below starts it, in this same run.
  note_failing "$(now)"
  fail "API: $BACKEND is $backend_state — the container check below starts it"
elif api_answers; then
  rm -f "$FAILING_SINCE" || true
  resolved api-down "API is answering again"
  resolved api-restarted "API healthy"
  resolved api-slow "API answers in time again"
  resolved api-unreachable "API is reachable again"
else
  api_failing
fi

# Any container that stopped and did not come back.
for name in attendanceqr-db-1 attendanceqr-backend-1 attendanceqr-frontend-1 attendanceqr-caddy-1; do
  state=$(docker inspect -f '{{.State.Status}}' "$name" 2>/dev/null || echo missing)
  if [ "$state" != "running" ]; then
    if docker start "$name" >/dev/null 2>&1; then
      problem "container-$name" "$name was $state — started again"
    else
      problem "container-$name" "$name is $state and WILL NOT START — needs a human"
    fi
  else
    resolved "container-$name" "$name is running again"
  fi
done

# Disk. Postgres and Docker both fail in confusing ways once the disk fills, and it fills slowly
# enough that a warning at 85% is days of notice rather than minutes.
USED=$(df --output=pcent / | tail -1 | tr -dc '0-9')
if [ "$USED" -ge 85 ]; then
  problem disk "disk at ${USED}% — clear space before it becomes an outage"
else
  resolved disk "disk back below 85% (now ${USED}%)"
fi

# Backups are only a safeguard while they are still being taken. Silence here is the failure mode:
# the cron breaks, nobody notices for months, and the discovery happens during a restore.
NEWEST=$(find "$APP_DIR/backups" -name 'attendanceqr_*.sql.gz' -mtime -2 2>/dev/null | head -1 || true)
if [ -z "$NEWEST" ]; then
  problem backup "NO BACKUP in the last 48h — the nightly job is not running"
else
  resolved backup "backups are running again"
fi

# Silent degradation of the paid/optional pipelines. Neither stops a check-in (by design), which is
# exactly why nobody would notice: face checks quietly pile up NotChecked, photos quietly burn their
# retry budget. A burst of failures in the last 15 minutes is a human's problem, not a log line's.
#
# The face line it counted, «FaceMatchWorker: processing … failed», is written only when an exception escapes the
# worker — and RekognitionFaceMatchService catches every AWS error itself and logs it as «Face match: CompareFaces
# failed» / «Face match: DetectFaces failed». So a dead key, an exhausted quota or an unpaid bill never reached this
# count (audit 03.12.2026, P1-5). Both are counted now.
FACE_FAILS=$(docker logs --since 15m attendanceqr-backend-1 2>&1 \
  | grep -cE "Face match: (CompareFaces|DetectFaces) failed|FaceMatchWorker: processing .* failed" || true)
if [ "${FACE_FAILS:-0}" -ge 10 ]; then
  problem face-match "Rekognition: ${FACE_FAILS} failed face checks in 15m — keys/quota/billing?"
else
  resolved face-match "face matching healthy again"
fi
PHOTO_FAILS=$(docker logs --since 15m attendanceqr-backend-1 2>&1 | grep -c "FAILED PERMANENTLY" || true)
if [ "${PHOTO_FAILS:-0}" -ge 1 ]; then
  problem photo-perm "${PHOTO_FAILS} selfie(s) PERMANENTLY failed to upload in 15m — R2 down >5h or misconfigured"
else
  resolved photo-perm "photo uploads healthy again"
fi

# Requests the API failed on itself — an unhandled exception, answered 500 { error: "ServerError" } (ServerErrors).
# /health can be green through all of them: it runs one query, and a bug in the scan path is not in it. A scan that
# 500s is a person who could not record that they came to work, so a handful in 15 minutes is worth a message.
SERVER_ERRORS=$(docker logs --since 15m attendanceqr-backend-1 2>&1 \
  | grep -c "An unhandled exception has occurred while executing the request" || true)
if [ "${SERVER_ERRORS:-0}" -ge 5 ]; then
  problem server-errors "API: ${SERVER_ERRORS} unhandled exceptions (HTTP 500) in 15m — docker logs attendanceqr-backend-1"
else
  resolved server-errors "API errors back to normal"
fi
