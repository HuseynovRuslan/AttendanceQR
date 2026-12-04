#!/usr/bin/env bash
# Tests for ops/watchdog.sh — above all, when it restarts the backend — in a sandbox: stand-ins for curl (the
# health probe, and the alert webhook that the real alert.sh posts to), docker, df, date and sleep, recording
# what the watchdog did. The clock is fake: sleeping advances it, and so does a probe that would really wait (a
# timeout 10 s, a 5xx Caddy's 8 s retry), so a run that takes minutes on the server takes moments here. No
# Docker, no network, no root, and nothing real is ever called: the copy under test points at the sandbox.
#
#     bash ops/tests/watchdog.test.sh
set -uo pipefail

here=$(cd "$(dirname "$0")/.." && pwd)
pass=0
fail=0
t_ok() { pass=$((pass + 1)); }
t_no() { fail=$((fail + 1)); printf 'FAIL: %s\n' "$*"; }
expect_eq() { if [[ "$1" == "$2" ]]; then t_ok; else t_no "$3 — expected [$2], got [$1]"; fi; }

real_date=$(command -v date)
real_flock=$(command -v flock || true)
HOOK=https://alerts.invalid/hook
# Midnight of 2026-12-04 in Asia/Baku (UTC+4, no daylight saving since 2016).
DAY=$("$real_date" -u -d 2026-12-03T20:00:00Z +%s)
sandboxes=()
trap 'rm -rf "${sandboxes[@]}"' EXIT

# A sandbox at noon: every container running since November, the disk at 42%, last night's dump in place, and an
# API that answers.
new_sandbox() {
  T=$(mktemp -d)
  sandboxes+=("$T")
  mkdir -p "$T/bin" "$T/flags" "$T/app/backups" "$T/ops"
  : >"$T/events"
  : >"$T/alerts"
  : >"$T/health"
  at 12:00
  touch "$T/app/backups/attendanceqr_20261204_031500.sql.gz"

  # The health probe answers from $T/health, one outcome per call (the last one repeats; none = ok), and like
  # curl exits 22 on a status >= 400 when asked to (-f). A POST to the alert webhook lands in $T/alerts.
  cat >"$T/bin/curl" <<EOF
#!/usr/bin/env bash
T="$T"
url="" data="" prev="" failing=""
for a in "\$@"; do
  [[ "\$prev" == -d ]] && data=\$a
  case "\$a" in
    http://* | https://*) url=\$a ;;
    --fail | -f* | -[!-]*f*) failing=1 ;;
  esac
  prev=\$a
done
if [[ "\$url" == "$HOOK" ]]; then
  printf '%s\n' "\$data" >>"\$T/alerts"
  exit 0
fi
echo probe >>"\$T/events"
outcome=ok
mapfile -t queue <"\$T/health"
if (( \${#queue[@]} > 0 )); then outcome=\${queue[0]}; fi
if (( \${#queue[@]} > 1 )); then printf '%s\n' "\${queue[@]:1}" >"\$T/health"; fi
advance() { local now; read -r now <"\$T/clock"; echo \$((now + \$1)) >"\$T/clock"; }
case "\$outcome" in
  ok) printf 200 ;;
  slow) advance 10; printf 000; exit 28 ;;
  refused) printf 000; exit 7 ;;
  dns) printf 000; exit 6 ;;
  deploy) touch "\$T/app/backups/.deploying"; advance 8; outcome=502; printf 502 ;;
  5??) advance 8; printf '%s' "\$outcome" ;;
  *) printf '%s' "\$outcome" ;;
esac
[[ -n "\$failing" && "\$outcome" == [45]?? ]] && exit 22
exit 0
EOF
  # A container runs, started 2026-11-01, unless $T/status-<name> or $T/started-<name> say otherwise; a restart
  # or a start makes "now" its start time. Logs come from $T/logs.
  cat >"$T/bin/docker" <<EOF
#!/usr/bin/env bash
T="$T"
echo "docker \$*" >>"\$T/events"
stamp() { local now; read -r now <"\$T/clock"; "$real_date" -u -d "@\$now" '+%Y-%m-%dT%H:%M:%S.%NZ' >"\$T/started-\$1"; }
answer() { local v=\$2; [[ -f "\$1" ]] && read -r v <"\$1"; echo "\$v"; }
case "\$1" in
  inspect)
    case "\$3" in
      *StartedAt*) answer "\$T/started-\$4" 2026-11-01T00:00:00.000000000Z ;;
      *) answer "\$T/status-\$4" running ;;
    esac ;;
  restart) stamp "\$2" ;;
  start) echo running >"\$T/status-\$2"; stamp "\$2" ;;
  logs) [[ -f "\$T/logs" ]] && cat "\$T/logs" ;;
esac
exit 0
EOF
  # The clock: $T/clock holds the epoch, and Baku time is read from it — or, when this "server" has no tzdata,
  # the UTC time comes back, as TZ=Asia/Baku does then. The log's own timestamps and date parsing are real.
  cat >"$T/bin/date" <<EOF
#!/usr/bin/env bash
T="$T"
read -r now <"\$T/clock"
case "\${1-}" in
  +%s) echo "\$now" ;;
  "+%H %M %z")
    if [[ -e "\$T/flags/NO_TZDATA" ]]; then exec "$real_date" -u -d "@\$now" '+%H %M +0000'; fi
    exec "$real_date" -u -d "@\$((now + 14400))" '+%H %M +0400' ;;
  *) exec "$real_date" "\$@" ;;
esac
EOF
  cat >"$T/bin/sleep" <<EOF
#!/usr/bin/env bash
read -r now <"$T/clock"
echo \$((now + \${1%%.*})) >"$T/clock"
EOF
  cat >"$T/bin/df" <<EOF
#!/usr/bin/env bash
pct=42
[[ -f "$T/disk" ]] && read -r pct <"$T/disk"
printf 'Use%%\n %s%%\n' "\$pct"
EOF
  chmod +x "$T/bin/"*

  sed -e "s#^APP_DIR=/opt/attendanceqr\$#APP_DIR=$T/app#" "$here/watchdog.sh" >"$T/ops/watchdog.sh"
  cp "$here/alert.sh" "$T/ops/alert.sh"
  grep -qx "APP_DIR=$T/app" "$T/ops/watchdog.sh" || { t_no "the sandbox could not point watchdog.sh at itself"; return 1; }
}

# Set the clock to a Baku time of 2026-12-04, HH:MM.
at() {
  local h=${1%%:*} m=${1##*:}
  echo $((DAY + 10#$h * 3600 + 10#$m * 60)) >"$T/clock"
}
health() { printf '%s\n' "$@" >"$T/health"; }
# The backend container (re)started $1 seconds ago.
started_ago() {
  local now
  read -r now <"$T/clock"
  "$real_date" -u -d "@$((now - $1))" '+%Y-%m-%dT%H:%M:%S.%NZ' >"$T/started-attendanceqr-backend-1"
}

# One run, as cron would start it. Whatever it found, it must end cleanly and leave no shell error in its log.
run_watchdog() {
  (cd "$T" && env -u ALERT_TELEGRAM_TOKEN -u ALERT_TELEGRAM_CHAT -u HEALTH_URL -u ALERT_REPEAT_HOURS \
    PATH="$T/bin:$PATH" ALERT_HOST=test ALERT_WEBHOOK_URL="$HOOK" bash "$T/ops/watchdog.sh")
  expect_eq "$?" "0" "a watchdog run exits 0"
  local err
  err=$(grep -E '(watchdog|alert)\.sh: line [0-9]+' "$T/app/backups/watchdog.log" 2>/dev/null | head -n 1)
  [[ -z "$err" ]] && t_ok || t_no "a shell error in the watchdog's log: $err"
}

restarts() { grep -c '^docker restart' "$T/events"; }
probes() { grep -c '^probe' "$T/events"; }
alerted() { grep -q -- "$1" "$T/alerts"; }
logged() { grep -q -- "$1" "$T/app/backups/watchdog.log"; }
state_has() { [[ -e "$T/app/backups/watchdog-state/$1" ]]; }

# ─── a healthy API ───────────────────────────────────────────────────────────────────────────────────
new_sandbox
run_watchdog
expect_eq "$(probes)" "1" "a healthy API takes one probe"
expect_eq "$(restarts)" "0" "a healthy API is not restarted"
[[ -s "$T/alerts" ]] && t_no "a healthy run sends nothing" || t_ok

# ─── one failed probe is not a verdict ───────────────────────────────────────────────────────────────
new_sandbox
health slow ok
run_watchdog
expect_eq "$(restarts)" "0" "one timeout, then an answer: no restart"
expect_eq "$(probes)" "2" "one timeout, then an answer: it looked again before deciding"
[[ -s "$T/alerts" ]] && t_no "one failed probe sends nothing" || t_ok

new_sandbox
health 502 502 ok
run_watchdog
expect_eq "$(restarts)" "0" "two 502s, then an answer: no restart"

# ─── down: three failures in a row → restarted, at any hour ──────────────────────────────────────────
new_sandbox
health 502 502 502 ok
run_watchdog
expect_eq "$(probes)" "4" "three failed probes, then one after the restart"
expect_eq "$(restarts)" "1" "three 502s in a row restart the backend"
alerted "backend restarted and recovered" && t_ok || t_no "a restart that worked is reported"
state_has api.restarted-at && t_ok || t_no "the restart is remembered for the cooldown"
state_has api.failing-since && t_no "a recovered API ends the failing streak" || t_ok
at 12:05; health ok
run_watchdog
alerted "✅ API healthy" && t_ok || t_no "the next healthy run sends the all-clear"

new_sandbox
at 08:15; health 502 502 502 ok
run_watchdog
expect_eq "$(restarts)" "1" "a down backend is restarted in the morning peak too"

new_sandbox
health refused refused refused ok
run_watchdog
expect_eq "$(restarts)" "1" "a refused connection three times in a row is down: restarted"

new_sandbox
health 503 503 503 ok
run_watchdog
expect_eq "$(restarts)" "1" "/health's 503 three times in a row is down: restarted"

new_sandbox
health 502
run_watchdog
expect_eq "$(restarts)" "1" "a restart that does not help is not repeated in the same run"
alerted "API STILL DOWN after a restart — needs a human" && t_ok || t_no "a restart that did not help asks for a human"

# ─── the cooldown: no second restart within 15 minutes ───────────────────────────────────────────────
new_sandbox
health 502 502 502 ok
run_watchdog
at 12:05; health 502 502 502 ok
run_watchdog
expect_eq "$(restarts)" "1" "down again 5 minutes after a restart: no second restart"
alerted "5 min after an automatic restart — no second restart within 15 min — needs a human" && t_ok \
  || t_no "down again inside the cooldown asks for a human"
at 12:16; health 502 502 502 ok
run_watchdog
expect_eq "$(restarts)" "2" "once the cooldown is over a restart is allowed again"

# ─── a backend container that is not running: started at once ────────────────────────────────────────
new_sandbox
echo exited >"$T/status-attendanceqr-backend-1"
run_watchdog
expect_eq "$(probes)" "0" "a stopped backend is not probed first"
expect_eq "$(restarts)" "0" "a stopped backend is started, not restarted"
grep -q '^docker start attendanceqr-backend-1' "$T/events" && t_ok || t_no "a stopped backend is started in the same run"
alerted "attendanceqr-backend-1 was exited — started again" && t_ok || t_no "starting a stopped backend is reported"
# A minute later it is still starting: left alone, and nobody is paged about the API over a start.
at 12:01; health 502
run_watchdog
expect_eq "$(restarts)" "0" "a backend that started a minute ago is starting, not stuck"
logged "still starting; leaving it" && t_ok || t_no "a starting backend is logged as such"
grep -q "API" "$T/alerts" && t_no "a start in progress sends nothing about the API" || t_ok
# Down for five minutes and started 30 s ago again: a crash loop — still no restart on top, but a human hears.
at 12:04; health 502; started_ago 30
run_watchdog
expect_eq "$(restarts)" "0" "a crash-looping backend is not restarted on top of Docker's restarts"
alerted "keeps starting over" && t_ok || t_no "a crash loop is reported"

# ─── slow: left alone in a peak, restarted outside one ───────────────────────────────────────────────
new_sandbox
at 08:15; health slow slow slow ok
run_watchdog
expect_eq "$(restarts)" "0" "a slow backend in the morning peak is not restarted"
alerted "left alone during the scan peak" && t_ok || t_no "a slow backend in the peak is reported"
at 08:20; health slow slow slow ok
run_watchdog
expect_eq "$(restarts)" "0" "slow for 5 minutes in the peak: still not restarted"
at 08:25; health slow slow slow ok
run_watchdog
expect_eq "$(restarts)" "1" "slow for 10 minutes in the peak: an outage, restarted"

new_sandbox
health slow slow slow ok
run_watchdog
expect_eq "$(restarts)" "1" "a slow backend outside the peaks is restarted after three probes"
alerted "API was not answering (slow) — backend restarted and recovered" && t_ok || t_no "the slow restart is reported"

# The peaks to the minute: 07:00–09:30 and 17:00–19:00 Asia/Baku, start inclusive, end exclusive.
for clock in 06:59 09:30 16:59 19:00; do
  new_sandbox; at "$clock"; health slow slow slow ok
  run_watchdog
  expect_eq "$(restarts)" "1" "$clock is outside the peaks: a slow backend is restarted"
done
for clock in 07:00 09:29 17:00 18:59; do
  new_sandbox; at "$clock"; health slow slow slow ok
  run_watchdog
  expect_eq "$(restarts)" "0" "$clock is inside a peak: a slow backend is left alone"
done

# 15:00 in Baku is 11:00 UTC — no peak either way, so only "unknown counts as a peak" keeps the backend.
new_sandbox
touch "$T/flags/NO_TZDATA"
at 15:00; health slow slow slow ok
run_watchdog
expect_eq "$(restarts)" "0" "a server that cannot tell Baku time treats the hour as a peak"
logged "cannot tell Baku time" && t_ok || t_no "not knowing Baku time is logged"

# Two sightings 20 minutes apart are not 20 minutes of outage: nobody saw the time in between.
new_sandbox
at 07:40; health slow
run_watchdog
at 08:00; health slow
run_watchdog
expect_eq "$(restarts)" "0" "two failing runs 20 minutes apart start a new streak"

# ─── nothing a restart can fix ───────────────────────────────────────────────────────────────────────
new_sandbox
health dns
run_watchdog
expect_eq "$(restarts)" "0" "an unresolvable name is not the backend's fault: no restart"
alerted "which a backend restart cannot fix — needs a human" && t_ok || t_no "a probe that cannot reach the API is reported"

new_sandbox
health 404
run_watchdog
expect_eq "$(restarts)" "0" "an unexpected status is reported, not restarted"

# ─── a deploy in progress: stand down ────────────────────────────────────────────────────────────────
new_sandbox
health 502 502 502 ok
touch "$T/app/backups/.deploying"
run_watchdog
[[ -s "$T/events" ]] && t_no "a deploy in progress: nothing is probed or touched" || t_ok
logged "deploy in progress — skipping this run" && t_ok || t_no "a deploy in progress is logged"
# A marker left behind by a killed deploy stops counting after 20 minutes.
touch -d '30 minutes ago' "$T/app/backups/.deploying"
run_watchdog
expect_eq "$(restarts)" "1" "a stale deploy marker does not mute the watchdog"

new_sandbox
health 502 502 deploy ok
run_watchdog
expect_eq "$(restarts)" "0" "a deploy that begins while the watchdog probes is not restarted under"
logged "a deploy began during this run" && t_ok || t_no "a deploy that began mid-run is logged"

# ─── one run at a time ───────────────────────────────────────────────────────────────────────────────
new_sandbox
printf '#!/usr/bin/env bash\nexit 1\n' >"$T/bin/flock"
chmod +x "$T/bin/flock"
health 502 502 502 ok
run_watchdog
expect_eq "$(probes)" "0" "a run that cannot take the lock does nothing"
logged "the previous run is still going — skipping this one" && t_ok || t_no "a skipped run says why"

if [[ -n "$real_flock" ]]; then
  new_sandbox
  mkdir -p "$T/app/backups/watchdog-state"
  "$real_flock" -o "$T/app/backups/watchdog-state/.lock" sleep 5 &
  holder=$!
  sleep 0.5 2>/dev/null || command sleep 1
  health 502 502 502 ok
  run_watchdog
  expect_eq "$(probes)" "0" "a run while another holds the lock does nothing"
  kill "$holder" 2>/dev/null
  wait "$holder" 2>/dev/null
else
  new_sandbox
  run_watchdog
  logged "no flock here" && t_ok || t_no "without flock the run says it is unlocked"
  expect_eq "$(probes)" "1" "without flock the run still checks the API"
fi

# ─── the rest of the watchdog still runs, and still reports ──────────────────────────────────────────
new_sandbox
health 502 502 502 ok
rm -f "$T/app/backups/"attendanceqr_*.sql.gz
echo 91 >"$T/disk"
echo exited >"$T/status-attendanceqr-frontend-1"
for _ in 1 2 3 4 5; do echo "An unhandled exception has occurred while executing the request." >>"$T/logs"; done
run_watchdog
expect_eq "$(restarts)" "1" "with everything else wrong too, the API is still handled"
alerted "attendanceqr-frontend-1 was exited — started again" && t_ok || t_no "a stopped frontend is started and reported"
alerted "disk at 91%" && t_ok || t_no "a full disk is reported"
alerted "NO BACKUP in the last 48h" && t_ok || t_no "a missing backup is reported"
alerted "5 unhandled exceptions (HTTP 500) in 15m" && t_ok || t_no "a burst of 500s is reported"

printf 'watchdog: %d passed, %d failed\n' "$pass" "$fail"
# Zero checks run is a broken suite, not a passing one.
(( pass > 0 && fail == 0 ))
