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
# What it keeps — its state, its log — is root's alone.
umask 077

APP_DIR=/opt/attendanceqr
LOG="$APP_DIR/backups/watchdog.log"
STATE_DIR="$APP_DIR/backups/watchdog-state"
# The public URL rather than the container: the backend port is not published to the host, and
# checking end-to-end also covers Caddy and the certificate, which are just as capable of taking the
# service down as the API itself.
#
# Asked of THIS machine's Caddy, though (--resolve keeps the name, the SNI and the certificate check). Through DNS
# and the public network a refused or cut connection could be anything between here and the internet; pinned, it can
# only be the Caddy that runs here, and the verdicts below rely on that (review 05.12.2026, F3). HEALTH_PIN= (empty)
# goes through DNS again.
HEALTH_URL=${HEALTH_URL:-https://api.qrlog.az/health}
HEALTH_PIN=${HEALTH_PIN-api.qrlog.az:443:127.0.0.1}
# While something stays broken, remind this often. Every run (every minute) would be 1 440 messages a
# day and would teach everyone to mute the channel, which costs more than it buys.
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
  send_ok "$*" || true
}

# What must reach someone EVERY time rather than once per REPEAT_HOURS: each automatic restart, helped or not. The
# key's stamp is set all the same, so the healthy run after it sends the ✅ line.
announce() {
  local key=$1; shift
  fail "$*"
  send_alert "$*" || true
  touch "$STATE_DIR/$key" || true
}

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

# One run at a time. A run that restarts the backend takes minutes — the probes, the restart, the wait for it to
# answer — and cron starts one every minute, so without this a second run would judge, and restart, a backend the
# first one is still bringing up. The lock goes with the process: a killed run leaves nothing to clean up. flock is
# util-linux (deploy-prod.sh relies on it too). Where it is missing the run goes ahead unlocked and says so — a
# watchdog that switches itself off over a missing tool is the worse failure, and the restart cooldown below still
# stops a second restart.
#
# And never stuck for good (review 05.12.2026, F2). A run that hung in a docker call kept the lock, and every run
# after it logged "skipping" and exited 0: monitoring off, and nobody told. The docker calls have time limits now
# (dk below); as the backstop, a run that finds the lock held for LOCK_STALE_MIN minutes tells a human. When the
# holder started is kept in a file of its own — `exec 9>` truncates the lock file on every attempt.
LOCK_STALE_MIN=10
LOCK_SINCE="$STATE_DIR/lock.since"
if command -v flock >/dev/null 2>&1; then
  exec 9>"$STATE_DIR/.lock"
  if ! flock -n 9; then
    echo "$(date -Is) the previous run is still going — skipping this one"
    since=$(read_epoch "$LOCK_SINCE")
    t=$(now)
    if [ -n "$since" ] && [ "$since" -le "$t" ] && [ $((t - since)) -ge $((LOCK_STALE_MIN * 60)) ]; then
      problem watchdog-stuck "watchdog: one run has held its lock for $(( (t - since) / 60 )) min — something it waits on hangs (docker?), and no check runs until it ends — needs a human"
    fi
    exit 0
  fi
else
  echo "$(date -Is) no flock here — this run is not kept from overlapping another"
fi
now >"$LOCK_SINCE" || true
resolved watchdog-stuck "watchdog: runs complete again"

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

# ─── docker, with a time limit on every call ────────────────────────────────────────────────────────────────────
# A docker that stops answering — a wedged daemon, a container stuck stopping — used to hang a run for good, and with
# it the lock (F2). Now each call is given up after its limit: an inspect or a start 30 s, a restart 120 s (the
# backend's STOP_GRACE to stop, then its start), logs and exec 60 s. Once one call has run out of time the rest of
# the run leaves docker alone — the next call would only wait as long again — and a human is told. fd 9 (the run
# lock) is closed for the child, so a docker that outlives its run cannot keep the lock either.
DOCKER_QUICK=30
DOCKER_RESTART=120
DOCKER_SLOW=60
DOCKER_HUNG=""
DK_OUT=""
limited() {
  local limit=$1
  shift
  if command -v timeout >/dev/null 2>&1; then
    timeout -k 5 "$limit" "$@" 9>&-
  else
    "$@" 9>&-
  fi
}
# timeout says 124 when it gave up (137 when the command also needed a KILL).
note_timeout() {
  if [ "$1" -eq 124 ] || [ "$1" -eq 137 ]; then
    DOCKER_HUNG="docker $3 gave no answer in $2 s"
    problem docker-hung "docker is not answering ($DOCKER_HUNG) — the container checks and any restart are skipped until it does — needs a human"
  fi
  return 0
}
# docker <args> within <limit> seconds. What it printed is left in DK_OUT (its errors are dropped); the status is
# docker's, or 125 when docker was not asked because it already hung this run.
dk() {
  local limit=$1 rc=0
  shift
  DK_OUT=""
  if [ -n "$DOCKER_HUNG" ]; then return 125; fi
  DK_OUT=$(limited "$limit" docker "$@" 2>/dev/null) || rc=$?
  note_timeout "$rc" "$limit" "$1"
  return "$rc"
}

# ─── the containers — checked FIRST ─────────────────────────────────────────────────────────────────────────────
DB=attendanceqr-db-1
BACKEND=attendanceqr-backend-1
CADDY=attendanceqr-caddy-1
CONTAINERS="$DB $BACKEND attendanceqr-frontend-1 $CADDY"
STARTUP_GRACE=180   # seconds — the ~3 minutes deploy-prod.sh gives a starting backend

# One container, one docker call → C_STATUS (running, restarting, exited, … or "missing"; empty when docker did not
# answer), C_UP (seconds since it started; empty when not known) and C_HEALTH (healthy, unhealthy, starting; "none"
# for a container without a health check).
inspect_container() {
  local started="" epoch="" t
  C_STATUS="" C_UP="" C_HEALTH=none
  if ! dk "$DOCKER_QUICK" inspect -f '{{.State.Status}} {{.State.StartedAt}} {{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' "$1"; then
    if [ -z "$DOCKER_HUNG" ]; then C_STATUS=missing; fi
    return 0
  fi
  read -r C_STATUS started C_HEALTH <<<"$DK_OUT" || true
  C_HEALTH=${C_HEALTH:-none}
  # GNU date reads Docker's RFC 3339 time. A container that never ran says 0001-01-01 (before the epoch), and an
  # empty time would read as today's midnight, hence the guards.
  t=$(now)
  if [ -n "$started" ]; then epoch=$(date -d "$started" +%s 2>/dev/null) || epoch=""; fi
  if [[ "$epoch" =~ ^[0-9]+$ ]] && [ "$epoch" -le "$t" ]; then C_UP=$((t - epoch)); fi
  return 0
}

# What the container check found, for the API verdict: "started" when this run started it.
DB_STATUS="" DB_HEALTH="" BACKEND_STATUS="" CADDY_STATUS=""

# Any container that is not running — before the API is judged (F3). A stopped database makes /health answer 503,
# and the old order restarted the backend over it first and started the database a run later.
check_containers() {
  local name status
  for name in $CONTAINERS; do
    inspect_container "$name"
    status=$C_STATUS
    case "$C_STATUS" in
      "")
        return 0 ;; # docker is not answering: said once (docker-hung), and nothing more to learn this run
      running)
        if [ "$C_HEALTH" = unhealthy ]; then
          problem "container-health-$name" "$name is running but failing its health check — needs a human"
        else
          resolved "container-health-$name" "$name passes its health check again"
        fi
        # "Running again" only once it has stayed up: a crash-looping container is running between its crashes too.
        if [ -z "$C_UP" ] || [ "$C_UP" -ge "$STARTUP_GRACE" ]; then
          resolved "container-$name" "$name is running again"
        fi ;;
      restarting)
        # Docker is waiting to start it again after it exited: a crash loop (F1). `docker start` is a no-op that
        # exits 0 here, and "started again" read as healed when nothing had changed. Nothing the watchdog can do
        # about it — said at once.
        problem "container-$name" "$name keeps crashing: it exits and Docker starts it again (crash loop) — docker logs $name — needs a human" ;;
      *)
        if dk "$DOCKER_QUICK" start "$name"; then
          status=started
          problem "container-$name" "$name was $C_STATUS — started again"
        elif [ -z "$DOCKER_HUNG" ]; then
          problem "container-$name" "$name is $C_STATUS and WILL NOT START — needs a human"
        fi ;;
    esac
    case "$name" in
      "$DB") DB_STATUS=$status DB_HEALTH=$C_HEALTH ;;
      "$BACKEND") BACKEND_STATUS=$status ;;
      "$CADDY") CADDY_STATUS=$status ;;
    esac
  done
}

# The database container, as the check above left it, gives /health no reason to fail.
db_fine() {
  [ "$DB_STATUS" = running ] && { [ "$DB_HEALTH" = healthy ] || [ "$DB_HEALTH" = none ]; }
}

# ─── the API, as a user meets it — and when to restart the backend over it ──────────────────────────────────────
#
# A restart is not free. It wipes what the backend holds in memory (login lockouts, the face-match queue, the
# summary-rebuild queue) and takes the API away for its startup, ~20 s with the R2 check — longer than Caddy's 8 s
# retry, so in a scan peak a restart is itself an outage. It used to follow ONE failed probe, which made a backend
# that was merely busy at 08:00 the one most likely to be restarted at 08:00. Then three probes ten seconds apart
# decided, by the kind of the last one (review 05.12.2026, F3/F4). Now each kind of failure keeps its own streak
# across runs, and nothing is done about a failure before it has lasted DECIDE_AFTER seconds (ops/README.md):
#
#   down   — a 5xx from the backend's side: Caddy's 502 (the backend takes no connections) or the backend's own 5xx;
#            /health's 503 only while the database container is healthy. Nothing else for a minute: restarted, at
#            any hour — it answers nobody; nothing more to lose.
#   slow   — no answer within PROBE_TIMEOUT: the backend took the request and said nothing. Restarted after a minute
#            outside the scan peaks (07:00–09:30, 17:00–19:00 Asia/Baku). Inside them it is left to work until it
#            has answered nothing for PEAK_OUTAGE_MIN minutes (owner's decision, 05.12.2026) — busy clears by then,
#            and past it nobody is clocking in anyway — and a human hears after the first minute. Slow and down mixed
#            are one outage ("unanswered"): a hung backend at peak traffic fills its queue and Caddy's connects fail.
#   db     — /health's 503 while the database container is down, starting or unhealthy: the database is the problem.
#            The container check (run first) starts it or calls a human; the backend is left alone.
#   edge   — curl 7/52/56, or a timeout before the TLS handshake was done: this machine's Caddy refused, cut or stalled
#            the connection; the backend was never reached. The container check starts a stopped Caddy; one that
#            runs and still refuses is reported. No restart.
#   other  — TLS, a 4xx, anything else: reported after a minute, never restarted. A restart cannot fix any of them.
#
# Never restarted: within COOLDOWN_MIN minutes of the watchdog's own last restart (failing again that soon is not
# something a restart fixes — a human is asked instead), a backend that started less than STARTUP_GRACE seconds ago
# (Docker's own restart after a crash, a hand-run `compose up`: starting, not stuck — if the API stays down while it
# keeps starting over, that is reported as a crash loop), and during a deploy. A restart is `docker restart`:
# SIGTERM, then STOP_GRACE seconds to finish what it is doing — never a kill or a removal, nothing near a volume.
# Every restart is reported, whether it helped or not.
PROBES=3            # probes a run makes; one answer in time ends it
PROBE_GAP=5         # seconds between them
PROBE_TIMEOUT=10    # above Caddy's 8 s lb_try_duration, so a dead backend reads as a 502, not as "slow"
DECIDE_AFTER=60     # seconds a failure must have lasted before anything is done about it
PEAK_OUTAGE_MIN=4
COOLDOWN_MIN=15
STOP_GRACE=35       # docker restart -t — the backend's stop_grace_period in docker-compose.prod.yml
STREAK_GAP_MIN=5    # runs come every minute; sightings further apart are not one streak — runs were skipped (a
                    # deploy), and nobody saw what happened in between
RESTARTED_AT="$STATE_DIR/api.restarted-at"   # epoch of the last automatic restart that went through
PROBE_CLASS=""
PROBE_DETAIL=""
# The single streak of every kind together, before 05.12.2026.
rm -f "$STATE_DIR/api.failing-since" || true

# One request → PROBE_CLASS (ok, slow, down, db, edge, other; see above) and PROBE_DETAIL (for the log).
#
# A timeout is the backend's only once the TLS handshake with Caddy was done (review of Faza 1.1, S3): this Caddy is
# shared and gets certificates on demand for some fifteen sites, so it can stall a handshake itself, and curl's
# time_appconnect stays 0 until a handshake completes. 28 without one is Caddy's: edge.
probe() {
  local out code="" tls="" rc=0 pin=()
  if [ -n "$HEALTH_PIN" ]; then pin=(--resolve "$HEALTH_PIN"); fi
  out=$(curl -sS -o /dev/null -w '%{http_code} %{time_appconnect}' --max-time "$PROBE_TIMEOUT" "${pin[@]}" "$HEALTH_URL" 2>/dev/null 9>&-) || rc=$?
  read -r code tls <<<"$out" || true
  PROBE_DETAIL="curl exit $rc, HTTP ${code:-000}"
  case "$rc:$code" in
    0:2??) PROBE_CLASS=ok ;;
    28:*)
      if [[ "$HEALTH_URL" == https://* && "${tls:-0}" =~ ^0*(\.0*)?$ ]]; then
        PROBE_CLASS=edge
        PROBE_DETAIL="$PROBE_DETAIL, no TLS handshake within ${PROBE_TIMEOUT}s"
      else
        PROBE_CLASS=slow
      fi ;;
    0:503) PROBE_CLASS=db ;;
    0:5??) PROBE_CLASS=down ;;
    7:* | 52:* | 56:*) PROBE_CLASS=edge ;;
    *) PROBE_CLASS=other ;;
  esac
}

# The streaks (F4), one file per kind: api.streak.<kind> holds "<first> <last>", the epochs of the first and the
# latest probe of an unbroken run of that kind. Any other outcome ends it — "unanswered" ends only on something that
# is neither slow nor down — and an answer in time ends them all. One shared streak let different failures add up:
# «slow, slow, 502» at 08:15 read as "down" and restarted the backend inside the peak, and ten minutes of a broken
# certificate followed by one slow answer read as a ten-minute outage.
STREAKS="slow down unanswered db edge other"
# Since when every probe has answered in time (api.healthy-since): the first answer after a failure starts it, any
# failure ends it.
HEALTHY_SINCE="$STATE_DIR/api.healthy-since"
note_probe() {
  local class=$1 t=$2 s f first last
  for s in $STREAKS; do
    f="$STATE_DIR/api.streak.$s"
    if [ "$s" = "$class" ] || { [ "$s" = unanswered ] && { [ "$class" = slow ] || [ "$class" = down ]; }; }; then
      first="" last=""
      if [ -f "$f" ]; then read -r first last <"$f" || true; fi
      if ! [[ "$first" =~ ^[0-9]+$ && "$last" =~ ^[0-9]+$ ]] || [ "$first" -gt "$t" ] ||
        [ $((t - last)) -gt $((STREAK_GAP_MIN * 60)) ]; then
        first=$t
      fi
      printf '%s %s\n' "$first" "$t" >"$f" || true
    else
      rm -f "$f" || true
    fi
  done
  if [ "$class" = ok ]; then
    [ -f "$HEALTHY_SINCE" ] || echo "$t" >"$HEALTHY_SINCE" || true
  else
    rm -f "$HEALTHY_SINCE" || true
  fi
}
# How long the streak of <kind> has lasted, in seconds; 0 when there is none.
streak() {
  local first="" last="" f="$STATE_DIR/api.streak.$1"
  if [ -f "$f" ]; then read -r first last <"$f" || true; fi
  if [[ "$first" =~ ^[0-9]+$ && "$last" =~ ^[0-9]+$ ]] && [ "$last" -ge "$first" ]; then
    echo $((last - first))
  else
    echo 0
  fi
}

# The API's all-clear only after HEALTHY_MIN minutes of answers (review of Faza 1.1, S2). A backend silent two runs out
# of three used to send an alarm and a ✅ every few minutes at the peak — some forty messages an hour. Until then the
# alarm's stamp stays, so a relapse inside those minutes is the same alarm, not a new one.
HEALTHY_MIN=3
api_healthy() {
  local since
  since=$(read_epoch "$HEALTHY_SINCE")
  if [ -z "$since" ] || [ $(($(now) - since)) -lt $((HEALTHY_MIN * 60)) ]; then return 0; fi
  resolved api-down "API is answering again"
  resolved api-restarted "API healthy"
  resolved api-slow "API answers in time again"
  resolved api-unreachable "API is reachable again"
  resolved api-edge "Caddy takes connections again"
  resolved api-restart-failed "API is answering again after the failed restart"
}

# After a restart: the backend needs its startup, and until it listens every probe sits out Caddy's 8 s retry.
api_recovers() {
  local i
  for ((i = 1; i <= 6; i++)); do
    sleep 10
    probe
    if [ "$PROBE_CLASS" = ok ]; then
      note_probe ok "$(now)"
      return 0
    fi
  done
  return 1
}

# The cooldown starts only once a restart went through (F5): a restart that failed restarted nothing, so there is
# nothing to wait for — the next run tries again — and "STILL DOWN after a restart" would be untrue.
restart_backend() {
  local reason=$1
  fail "API $reason — restarting $BACKEND (docker restart: SIGTERM, ${STOP_GRACE}s to stop)"
  if ! dk "$DOCKER_RESTART" restart -t "$STOP_GRACE" "$BACKEND"; then
    problem api-restart-failed "API $reason — the backend restart command FAILED (${DOCKER_HUNG:-docker restart refused}) — needs a human"
    return 0
  fi
  now >"$RESTARTED_AT" || true
  if api_recovers; then
    # Still worth telling someone: the API went down and something had to restart it. A self-healing
    # event that nobody hears about is how a daily crash goes unnoticed for a month.
    announce api-restarted "API was $reason — backend restarted and recovered"
  else
    announce api-down "API was $reason — backend restarted, and it is STILL DOWN — needs a human"
  fi
}

# Every probe of this run failed: decide whether a restart can help, and whether now is the time for it.
api_failing() {
  local class=$PROBE_CLASS s down_s unanswered_s reason restarted since
  case "$class" in
    other)
      s=$(streak other)
      if [ "$s" -ge "$DECIDE_AFTER" ]; then
        problem api-unreachable "API probe failing for ${s}s ($PROBE_DETAIL) — TLS or an unexpected answer, which a backend restart cannot fix — needs a human"
      else
        fail "API: $PROBE_DETAIL — not the backend's to fix; reported if it lasts ${DECIDE_AFTER}s"
      fi
      return 0 ;;
    edge)
      s=$(streak edge)
      if [ -n "$CADDY_STATUS" ] && [ "$CADDY_STATUS" != running ]; then
        fail "API: Caddy refused the connection; its container was $CADDY_STATUS, which the container check above has in hand — no backend restart"
      elif [ "$s" -ge "$DECIDE_AFTER" ]; then
        problem api-edge "Caddy on this server has refused, cut or stalled connections to :443 for ${s}s ($PROBE_DETAIL) though its container runs — not the backend: no restart — needs a human"
      else
        fail "API: Caddy refused, cut or stalled the connection ($PROBE_DETAIL) — the backend was not reached; reported if it lasts ${DECIDE_AFTER}s"
      fi
      return 0 ;;
    db)
      fail "API answers 503 (no database) and the database container is ${DB_STATUS:-not known}${DB_HEALTH:+, health $DB_HEALTH} — the database is the problem, and the container check above handles it: no backend restart"
      return 0 ;;
  esac

  # slow or down: the backend took the request and said nothing, or did not take it at all.
  down_s=$(streak down)
  unanswered_s=$(streak unanswered)

  inspect_container "$BACKEND"
  if [ -n "$C_UP" ] && [ "$C_UP" -lt "$STARTUP_GRACE" ]; then
    if [ "$unanswered_s" -lt "$STARTUP_GRACE" ]; then
      fail "API not answering ($class), but $BACKEND started ${C_UP}s ago — still starting; leaving it"
    else
      # Down for longer than a start takes, yet always "just started": it is crash-looping, and restarting it on
      # top of Docker's own restarts changes nothing.
      problem api-down "API not answering for $(( (unanswered_s + 30) / 60 )) min and $BACKEND keeps starting over (last ${C_UP}s ago) — crash loop? docker logs $BACKEND — needs a human"
    fi
    return 0
  fi

  if [ "$down_s" -ge "$DECIDE_AFTER" ]; then
    reason="answering 5xx for ${down_s}s ($PROBE_DETAIL)"
  elif [ "$unanswered_s" -lt "$DECIDE_AFTER" ]; then
    fail "API failing for ${unanswered_s}s ($class) — decided once it has lasted ${DECIDE_AFTER}s"
    return 0
  elif in_peak; then
    if [ "$unanswered_s" -lt $((PEAK_OUTAGE_MIN * 60)) ]; then
      problem api-slow "API not answering for ${unanswered_s}s in the scan peak, backend running — left alone, busy is not broken; restarted if it lasts ${PEAK_OUTAGE_MIN} min"
      return 0
    fi
    reason="not answering for $(( (unanswered_s + 30) / 60 )) min in the scan peak"
  else
    reason="not answering for ${unanswered_s}s ($class)"
  fi

  restarted=$(read_epoch "$RESTARTED_AT")
  if [ -n "$restarted" ] && [ "$restarted" -le "$(now)" ]; then
    since=$(minutes_between "$restarted" "$(now)")
    if [ "$since" -lt "$COOLDOWN_MIN" ]; then
      problem api-down "API failing again ($class) ${since} min after an automatic restart — no second restart within ${COOLDOWN_MIN} min — needs a human"
      return 0
    fi
  fi

  # The probes take most of a minute; a deploy that began meanwhile must not have its backend restarted under it.
  if deploying; then
    fail "a deploy began during this run — leaving the backend to it"
    return 0
  fi

  restart_backend "$reason"
}

# Up to PROBES probes, PROBE_GAP seconds apart; the first answer in time ends it.
api_check() {
  local i
  for ((i = 1; i <= PROBES; i++)); do
    probe
    if [ "$PROBE_CLASS" = db ] && db_fine; then
      # /health cannot reach a database whose container is healthy: the backend's own failure.
      PROBE_CLASS=down
      PROBE_DETAIL="$PROBE_DETAIL, database container healthy"
    fi
    note_probe "$PROBE_CLASS" "$(now)"
    if [ "$PROBE_CLASS" = ok ]; then
      api_healthy
      return 0
    fi
    fail "API probe $i/$PROBES: $PROBE_CLASS ($PROBE_DETAIL)"
    if [ "$i" -lt "$PROBES" ]; then sleep "$PROBE_GAP"; fi
  done
  api_failing
}

check_containers
case "$BACKEND_STATUS" in
  running | "") api_check ;;
  *) fail "API: not probed — $BACKEND is $BACKEND_STATUS, which the container check above has in hand" ;;
esac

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

# Silent degradation of an optional pipeline. Photos never stop a check-in (by design), which is exactly why nobody
# would notice them quietly burn their retry budget. A burst of failures in the last 15 minutes is a human's problem,
# not a log line's. Face matching is watched from the database below: the backend's circuit breaker (Faza 1.1) writes
# only a handful of log lines per AWS outage, and the count of them that used to be here never reached its threshold
# again (review of Faza 1.1, N3).
#
# Requests the API failed on itself — an unhandled exception, answered 500 { error: "ServerError" } (ServerErrors).
# /health can be green through all of them: it runs one query, and a bug in the scan path is not in it. A scan that
# 500s is a person who could not record that they came to work, so a handful in 15 minutes is worth a message.
#
# Scans the API could not answer plainly (for example while the database's disk stalls), from the
# SCAN … lines ScanUnitOfWork writes — their wording is the contract between the two: scans not confirmed by the
# database (a COMMIT that failed, or a transaction that died before it — each one a person whose scan someone has to
# look up by its scanId in ProcessedScans), COMMITs slower than a second (the database is slow to write), and scans
# answered «busy» (503, which the phone keeps and sends again). One scan can leave more than one line — a TX LOST and
# then the NOT SENT of the same scan, or the same tap sent again — so each scan is counted once: by the phone's id
# for the tap, else by its request's trace id, else as a line of its own. A scan with lines of more than one kind is
# counted under the least certain of them, and a line with reopened=True is counted as uncertain: EF Core had gone on
# outside the scan's transaction, where a save commits on its own — which ScanConnectionGuard refuses a scan, so such a
# line also means the guard was not in place. Since Mərhələ 3 (28.12.2026) a scan whose database connection went with
# nothing of it written is answered «busy» too (SCAN BUSY reason=connection-lost). Where its transaction had begun, the
# same attempt has already left its TX LOST or NOT SENT line, and the scan is counted there alone, as before; only one
# with no such line — its connection gone before its transaction began — is counted busy, under a count of its own. A
# scan answered busy more than once is counted once: under its first reason that is not a lost connection, if it has
# one. SCAN CANCELLED — the phone hung up — is no answer of ours and is not counted. Only the counts reach a message,
# never an id. A
# marker counts only where a message starts — at the head of its line (the console's layout: a header line, then the
# message indented) or straight after the category's «] » (its single-line layout) — so a message that merely quotes
# somebody's text (a branch's name, say) cannot raise one. Each pattern keeps its ^ at its very front, the one place
# every awk (gawk, mawk, busybox) reads it as an anchor, rather than inside a group.
#
# All from ONE `docker logs`, counted as it streams by — 15 minutes of a busy backend never lands anywhere. No
# answer from docker, no counts: nothing is raised or cleared on a log that could not be read.
log_counts() {
  local rc=0
  DK_OUT=""
  if [ -n "$DOCKER_HUNG" ]; then return 125; fi
  DK_OUT=$(limited "$DOCKER_SLOW" docker logs --since 15m "$BACKEND" 2>&1 | awk '
    function field(name,    i, v) {
      i = index($0, " " name "=")
      if (i == 0) return ""
      v = substr($0, i + length(name) + 2)
      i = index(v, " ")
      return i > 0 ? substr(v, 1, i - 1) : v
    }
    function tap(v) {
      return length(v) == 36 && v ~ /^[0-9a-f]+-[0-9a-f]+-[0-9a-f]+-[0-9a-f]+-[0-9a-f]+$/ \
        && substr(v, 9, 1) == "-" && substr(v, 14, 1) == "-" && substr(v, 19, 1) == "-" && substr(v, 24, 1) == "-" \
        && v != "00000000-0000-0000-0000-000000000000"
    }
    function request(    t) {
      t = field("traceId")
      return t != "" && t != "none" ? "t:" t : "n:" NR
    }
    function key(    s) {
      s = field("scanId")
      return tap(s) ? "s:" s : request()
    }
    function unconfirmed(level,    id) {
      id = key()
      if (!(id in worst) || worst[id] < level) worst[id] = level
    }
    /FAILED PERMANENTLY/ { photo++ }
    /An unhandled exception has occurred while executing the request/ { server++ }
    /PHOTO STORAGE DISABLED/ { storage++ }
    /^[ \t]*SCAN COMMIT UNCERTAIN |] SCAN COMMIT UNCERTAIN / { unconfirmed(3) }
    /^[ \t]*SCAN COMMIT NOT SENT |] SCAN COMMIT NOT SENT / { unconfirmed(field("reopened") == "True" ? 3 : 2) }
    /^[ \t]*SCAN TX LOST |] SCAN TX LOST / { unconfirmed(field("reopened") == "True" ? 3 : 1) }
    /^[ \t]*SCAN SLOW COMMIT |] SCAN SLOW COMMIT / { k = request(); if (!(k in slow)) { slow[k] = 1; slows++ } }
    /^[ \t]*SCAN BUSY reason=|] SCAN BUSY reason=/ {
      k = key(); r = field("reason")
      if (r == "connection-lost") lost[k] = 1
      else if (!(k in busy)) busy[k] = r
    }
    END {
      for (k in worst) kind[worst[k]]++
      for (k in busy) { busys++; why[busy[k]]++ }
      for (k in lost) if (!(k in worst) && !(k in busy)) { busys++; why["connection-lost"]++ }
      print photo + 0, server + 0, storage + 0, kind[3] + 0, kind[2] + 0, kind[1] + 0, slows + 0, busys + 0,
        why["advisory-lock"] + 0, why["lock-timeout"] + 0, why["pool"] + 0, why["connection-lost"] + 0
    }') || rc=$?
  note_timeout "$rc" "$DOCKER_SLOW" logs
  return "$rc"
}
# The log-based face count's alarm, if one was ever raised, can no longer be cleared by anything.
rm -f "$STATE_DIR/face-match" || true
if log_counts; then
  read -r PHOTO_FAILS SERVER_ERRORS STORAGE_OFF COMMIT_UNCERTAIN COMMIT_NOT_SENT TX_LOST SLOW_COMMITS \
    SCANS_BUSY BUSY_ADVISORY BUSY_LOCK BUSY_POOL BUSY_LOST <<<"$DK_OUT" || true
  # The backend repeats this line every 10 minutes for as long as photo storage is switched off (PhotoStorageStatusReporter).
  if [ "${STORAGE_OFF:-0}" -ge 1 ]; then
    problem photo-storage-off "photo storage is SWITCHED OFF (Storage:Minio settings incomplete or invalid) — selfies are not stored, check-ins still are — docker logs $BACKEND | grep 'PHOTO STORAGE DISABLED' — needs a human"
  else
    resolved photo-storage-off "photo storage configured again"
  fi
  if [ "${PHOTO_FAILS:-0}" -ge 1 ]; then
    problem photo-perm "${PHOTO_FAILS} selfie(s) PERMANENTLY failed to upload in 15m — R2 down >5h or misconfigured"
  else
    resolved photo-perm "photo uploads healthy again"
  fi
  if [ "${SERVER_ERRORS:-0}" -ge 5 ]; then
    problem server-errors "API: ${SERVER_ERRORS} unhandled exceptions (HTTP 500) in 15m — docker logs attendanceqr-backend-1"
  else
    resolved server-errors "API errors back to normal"
  fi
  # A NOT SENT or TX LOST line with reopened=False says what one ATTEMPT did — it wrote nothing — not what became of the
  # scan: the phone keeps the tap and sends it again with the same id, and that replay may have recorded it since (it
  # leaves no line). One with reopened=True is counted with the uncertain ones (see log_counts).
  # Each alarm below is cleared at zero, not just below its threshold: a rate hovering at the threshold would otherwise
  # send an alarm and its all-clear every few minutes — an all-clear ends the alarm, and REPEAT_HOURS with it. The
  # message's count is the first run's; the grep (-B1: the line above each, with the app's UTC time) shows them all.
  SCANS_UNCONFIRMED=$(( ${COMMIT_UNCERTAIN:-0} + ${COMMIT_NOT_SENT:-0} + ${TX_LOST:-0} ))
  if [ "$SCANS_UNCONFIRMED" -ge 1 ]; then
    problem scan-commit "Skan: son 15 dəqiqədə ${SCANS_UNCONFIRMED} skan baza tərəfindən təsdiqlənmədi (nəticəsi bilinməyən, yazılmış ola bilər: ${COMMIT_UNCERTAIN:-0}; COMMIT-i göndərilməyən, bu cəhd heç nə yazmayıb: ${COMMIT_NOT_SENT:-0}; tranzaksiyası COMMIT-dən əvvəl itən, bu cəhd heç nə yazmayıb: ${TX_LOST:-0}) — bazanın diski ləngiyir? Telefon skanı eyni scanId ilə təkrar göndərir: hər birini scanId ilə ProcessedScans-da yoxla — docker logs $BACKEND | grep -B1 -E 'SCAN (COMMIT|TX)'"
  else
    resolved scan-commit "Skan: son 15 dəqiqədə baza tərəfindən təsdiqlənməyən skan yoxdur"
  fi
  if [ "${SLOW_COMMITS:-0}" -ge 3 ]; then
    problem scan-slow-commit "Skan: son 15 dəqiqədə ${SLOW_COMMITS} skanın COMMIT-i 1 saniyədən çox çəkdi — baza yavaş yazır (disk?) — docker logs $BACKEND | grep -B1 'SCAN SLOW COMMIT'"
  elif [ "${SLOW_COMMITS:-0}" -eq 0 ]; then
    resolved scan-slow-commit "Skan: son 15 dəqiqədə 1 saniyədən çox çəkən COMMIT yoxdur"
  fi
  if [ "${SCANS_BUSY:-0}" -ge 5 ]; then
    problem scan-busy "Skan: son 15 dəqiqədə ${SCANS_BUSY} skana «məşğul» (503) cavabı verildi (eyni işçinin başqa skanını 8 s gözləyən: ${BUSY_ADVISORY:-0}; baza kilidini gözləyən: ${BUSY_LOCK:-0}; boş bağlantı tapmayan: ${BUSY_POOL:-0}; yazmağa başlamadan bazaya bağlantısı kəsilən: ${BUSY_LOST:-0}) — telefonlar onları saxlayıb yenidən göndərir — docker logs $BACKEND | grep -B1 'SCAN BUSY'"
  elif [ "${SCANS_BUSY:-0}" -eq 0 ]; then
    resolved scan-busy "Skan: son 15 dəqiqədə «məşğul» (503) cavabı verilməyib"
  fi
else
  fail "the backend's log could not be read — its checks are skipped this run"
fi

# ─── what only the database knows ───────────────────────────────────────────────────────────────────────────────
# Asked through the database container's own psql: its environment names the user and the database, so nothing here
# carries them. Only counts come back, and only counts go into a message — never a name, never an id.
#
# Under the server's own limits (review of Faza 1.1, S1): Postgres cancels the statement after 20 s and gives up on a
# lock after 5 s, and psql gives up connecting after 10 s, so psql ends by itself inside the container — a `docker
# exec` killed from outside leaves its psql running in there, holding a connection. The client's limit sits above all
# three. A query's failure is the database checks' own (db-checks, below), never "docker is not answering": a slow
# query is not a hung docker, and the next run, which skips the query, would call docker answered again — an alarm
# and an all-clear every five minutes. Why it failed goes to the log (DB_TROUBLE), not into a message.
DB_QUERY_LIMIT=60
DB_QUERY_ERR="$STATE_DIR/db-query.err"
DB_TROUBLE=""
db_query() {
  local rc=0
  DK_OUT=""
  DB_TROUBLE=""
  DK_OUT=$(limited "$DB_QUERY_LIMIT" docker exec -e PGCONNECT_TIMEOUT=10 \
    -e PGOPTIONS='-c statement_timeout=20s -c lock_timeout=5s' "$DB" \
    sh -c 'psql -X -q -At -U "$POSTGRES_USER" -d "$POSTGRES_DB" -v ON_ERROR_STOP=1 -c "$1"' _ "$1" 2>"$DB_QUERY_ERR") || rc=$?
  case "$rc" in
    0) ;;
    124 | 137) DB_TROUBLE="no answer in ${DB_QUERY_LIMIT} s" ;;
    *) DB_TROUBLE="exit $rc: $(head -n 1 "$DB_QUERY_ERR" 2>/dev/null | cut -c1-160)" ;;
  esac
  return "$rc"
}

# Azerbaijani's possessive ending after a number, read off its last spoken word: «7-si», «6-sı», «3-ü», «10-u».
az_poss() {
  local n=$1
  if [ "$n" -eq 0 ]; then echo ı; return 0; fi # sıfır
  case $((n % 10)) in
    1 | 5 | 8) echo i ;; # bir, beş, səkkiz
    2 | 7) echo si ;;    # iki, yeddi
    3 | 4) echo ü ;;     # üç, dörd
    6) echo sı ;;        # altı
    9) echo u ;;         # doqquz
    *)
      case $((n / 10 % 10)) in
        1 | 3) echo u ;;     # on, otuz
        2 | 5) echo si ;;    # iyirmi, əlli
        4 | 6 | 9) echo ı ;; # qırx, altmış, doxsan
        7 | 8) echo i ;;     # yetmiş, səksən
        *) if [ $((n / 100 % 10)) -ne 0 ]; then echo ü; else echo i; fi ;; # yüz; min
      esac ;;
  esac
}

# Face matching that fails, and nobody hears: production's AWS Rekognition failed silently for 8 days. Its own
# verdicts say so — of the check-ins whose face was actually compared in the last hour (Ok, Mismatch, MultiFace,
# NoFace, Error — not NotChecked, not NoReference), how many came back Error. Raised at half, cleared below a fifth,
# and judged only on FACE_MIN_CHECKS or more: two errors out of three is a blip, not an outage.
#
# The hour is read off "CheckInPhotoTakenAtUtc", not "CheckInAtUtc": PhotoUploadWorker sets it, on the server's clock,
# when the selfie reaches storage — and that is when the match is queued. An offline check-in carries the phone's
# time in CheckInAtUtc, and a selfie that waited out a storage outage is compared hours after the scan; by the scan
# time both would fall outside the hour in which they were actually compared.
#
# The same query asks about the summary rebuilds the backend gave up on (Faza 1): a "PendingSummaryRebuilds" row past
# its fiftieth attempt is a past day whose stored summary is no longer rebuilt, so the tabel and the payroll read
# that day wrong until an admin rebuilds it by hand («Günləri yenidən hesabla»). The backend says so only as an ERROR
# line in its log, and nobody reads that.
#
# At most every DB_CHECK_MIN minutes: the answer cannot change faster than people check in.
#
# A check that keeps failing is an alarm of its own after DB_ALARM_MIN minutes (S4): a migration that renames a column
# would otherwise leave these checks blind with nothing but a log line every five minutes — the very silence they
# exist to end. Cleared by the first check that goes through.
DB_CHECK_MIN=5
DB_CHECKED_AT="$STATE_DIR/db-checks.at"
DB_FAILING_SINCE="$STATE_DIR/db-checks.failing-since"
DB_ALARM_MIN=60
FACE_MIN_CHECKS=5
DB_CHECKS_SQL='SELECT count(*) FILTER (WHERE "FaceMatchStatus" IN (1, 2, 3, 4, 6)),
       count(*) FILTER (WHERE "FaceMatchStatus" = 6),
       (SELECT count(*) FROM "PendingSummaryRebuilds" WHERE "Attempts" >= 50)
  FROM "AttendanceRecords"
 WHERE "CheckInPhotoTakenAtUtc" >= now() - make_interval(mins => 60)'

db_checks_failed() {
  local t since
  t=$(now)
  since=$(read_epoch "$DB_FAILING_SINCE")
  if [ -z "$since" ] || [ "$since" -gt "$t" ]; then
    since=$t
    echo "$t" >"$DB_FAILING_SINCE" || true
  fi
  fail "database checks: $1 — failing for $(( (t - since + 30) / 60 )) min, tried again in ${DB_CHECK_MIN} min"
  if [ $((t - since)) -ge $((DB_ALARM_MIN * 60)) ]; then
    problem db-checks "database checks (face matching, given-up summary rebuilds) have failed for $(( (t - since + 30) / 60 )) min — nothing watches them until they work; the reason is in watchdog.log — needs a human"
  fi
}
db_checks_ok() {
  rm -f "$DB_FAILING_SINCE" || true
  resolved db-checks "database checks answer again"
}

db_checks() {
  local t last attempted="" errors="" gaveup=""
  t=$(now)
  last=$(read_epoch "$DB_CHECKED_AT")
  if [ -n "$last" ] && [ "$last" -le "$t" ] && [ $((t - last)) -lt $((DB_CHECK_MIN * 60)) ]; then return 0; fi
  if [ -n "$DOCKER_HUNG" ]; then return 0; fi
  echo "$t" >"$DB_CHECKED_AT" || true
  if ! db_query "$DB_CHECKS_SQL"; then
    db_checks_failed "the query ($DB_TROUBLE)"
    return 0
  fi
  IFS='|' read -r attempted errors gaveup <<<"$DK_OUT" || true
  if ! [[ "$attempted" =~ ^[0-9]+$ && "$errors" =~ ^[0-9]+$ && "$gaveup" =~ ^[0-9]+$ ]]; then
    db_checks_failed "the answer was not three counts"
    return 0
  fi

  if [ "$attempted" -lt "$FACE_MIN_CHECKS" ]; then
    : # too few to judge either way
  elif [ $((errors * 100)) -ge $((attempted * 50)) ]; then
    problem face-match-down "Üz tanıma işləmir: son 1 saatda $attempted yoxlamanın $errors-$(az_poss "$errors") xəta verib (AWS açarı/kredit?)"
  elif [ $((errors * 100)) -lt $((attempted * 20)) ]; then
    resolved face-match-down "Üz tanıma yenidən işləyir: son 1 saatda $attempted yoxlama, $errors xəta"
  fi

  if [ "$gaveup" -gt 0 ]; then
    problem summary-rebuild-gave-up "$gaveup keçmiş günün xülasəsi yenidən hesablana bilmir — admin paneldə «Günləri yenidən hesabla» lazımdır"
  else
    resolved summary-rebuild-gave-up "Yenidən hesablana bilməyən keçmiş gün qalmayıb"
  fi

  if face_daily; then
    db_checks_ok
  else
    db_checks_failed "the daily count ($DB_TROUBLE)"
  fi
}

# Once a day, at the first database check after 10:00 Baku: yesterday's compared faces and what AWS charges for them,
# $0.001 a comparison (one CompareFaces image each) — the bill, seen before it arrives. One line, sent once: the day
# it was sent for is kept as that day's Baku midnight. Not sent until the database answered; the next check asks
# again. Fails (status 1) only when the query did.
FACE_DAILY_AT="$STATE_DIR/face-match.daily"
face_daily() {
  local minute t midnight sql n cents line
  minute=$(baku_minute)
  if [ -z "$minute" ] || [ "$minute" -lt 600 ]; then return 0; fi
  t=$(now)
  midnight=$((t - (t + 14400) % 86400)) # Baku is UTC+4 all year — baku_minute has just checked this machine agrees
  if [ "$(read_epoch "$FACE_DAILY_AT")" = "$midnight" ]; then return 0; fi
  printf -v sql 'SELECT count(*) FROM "AttendanceRecords" WHERE "FaceMatchStatus" IN (1, 2, 3, 4, 6)
   AND "CheckInPhotoTakenAtUtc" >= to_timestamp(%d) AND "CheckInPhotoTakenAtUtc" < to_timestamp(%d)' \
    $((midnight - 86400)) "$midnight"
  if ! db_query "$sql"; then return 1; fi
  n=$DK_OUT
  if ! [[ "$n" =~ ^[0-9]+$ ]]; then
    DB_TROUBLE="the answer was not a count"
    return 1
  fi
  echo "$midnight" >"$FACE_DAILY_AT" || true
  cents=$(( (n + 5) / 10 ))
  line=$(printf 'AWS üz tanıma: dünən %d müqayisə ≈ $%d.%02d' "$n" $((cents / 100)) $((cents % 100)))
  fail "$line"
  send_info "$line" || true
}

db_checks

if [ -z "$DOCKER_HUNG" ]; then
  resolved docker-hung "docker answers again"
fi
