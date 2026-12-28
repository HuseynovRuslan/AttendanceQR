#!/usr/bin/env bash
# Tests for ops/watchdog.sh — above all, when it restarts the backend — in a sandbox: stand-ins for curl (the
# health probe, and the alert webhook that the real alert.sh posts to), docker, timeout, df, date and sleep,
# recording what the watchdog did. The clock is fake: sleeping advances it, and so does a probe that would really
# wait (a timeout 10 s, a 502 Caddy's 8 s retry), so a run that takes minutes on the server takes moments here. No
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
real_sleep=$(command -v sleep)
real_timeout=$(command -v timeout)
HOOK=https://alerts.invalid/hook
# Midnight of 2026-12-04 in Asia/Baku (UTC+4, no daylight saving since 2016).
DAY=$("$real_date" -u -d 2026-12-03T20:00:00Z +%s)
sandboxes=()
trap 'rm -rf "${sandboxes[@]}"' EXIT

# A sandbox at noon: every container running since November (the database healthy), the disk at 42%, last night's
# dump in place, an API that answers, a database with nothing to report — and today's face-match line already sent,
# so that only the cases about it see it.
new_sandbox() {
  T=$(mktemp -d)
  sandboxes+=("$T")
  mkdir -p "$T/bin" "$T/flags" "$T/app/backups/watchdog-state" "$T/ops"
  : >"$T/events"
  : >"$T/alerts"
  : >"$T/health"
  : >"$T/limits"
  : >"$T/docker-limits"
  : >"$T/sql"
  at 12:00
  touch "$T/app/backups/attendanceqr_20261204_031500.sql.gz"
  echo "$DAY" >"$T/app/backups/watchdog-state/face-match.daily"

  # The health probe answers from $T/health, one outcome per call (the last one repeats; none = ok), as curl's
  # "%{http_code} %{time_appconnect}" — the handshake took 0.01 s, except where it never finished (refused, cut,
  # tlsstall) — and like curl exits 22 on a status >= 400 when asked to (-f). A POST to the alert webhook — its URL
  # given as config on stdin (-K -), as alert.sh does — lands in $T/alerts, and its arguments in $T/alert-args. A
  # probe is logged with the --resolve pin it was given.
  cat >"$T/bin/curl" <<EOF
#!/usr/bin/env bash
T="$T"
url="" data="" prev="" failing="" pin=""
for a in "\$@"; do
  [[ "\$prev" == -d ]] && data=\$a
  [[ "\$prev" == --resolve ]] && pin=\$a
  [[ "\$prev" == -K && "\$a" == - ]] && url=\$(sed -n 's/^url = "\(.*\)"\$/\1/p')
  case "\$a" in
    http://* | https://*) url=\$a ;;
    --fail | -f* | -[!-]*f*) failing=1 ;;
  esac
  prev=\$a
done
if [[ "\$url" == "$HOOK" ]]; then
  printf '%s\n' "\$data" >>"\$T/alerts"
  printf '%s\n' "\$*" >>"\$T/alert-args"
  exit 0
fi
echo "probe \$pin" >>"\$T/events"
outcome=ok
mapfile -t queue <"\$T/health"
if (( \${#queue[@]} > 0 )); then outcome=\${queue[0]}; fi
if (( \${#queue[@]} > 1 )); then printf '%s\n' "\${queue[@]:1}" >"\$T/health"; fi
advance() { local now; read -r now <"\$T/clock"; echo \$((now + \$1)) >"\$T/clock"; }
case "\$outcome" in
  ok) printf '200 0.010000' ;;
  slow) advance 10; printf '000 0.010000'; exit 28 ;;
  tlsstall) advance 10; printf '000 0.000000'; exit 28 ;;
  refused) printf '000 0.000000'; exit 7 ;;
  empty) printf '000 0.010000'; exit 52 ;;
  reset) printf '000 0.010000'; exit 56 ;;
  tls) printf '000 0.000000'; exit 60 ;;
  dns) printf '000 0.000000'; exit 6 ;;
  deploy) touch "\$T/app/backups/.deploying"; advance 8; outcome=502; printf '502 0.010000' ;;
  502 | 504) advance 8; printf '%s 0.010000' "\$outcome" ;;
  *) printf '%s 0.010000' "\$outcome" ;;
esac
[[ -n "\$failing" && "\$outcome" == [45]?? ]] && exit 22
exit 0
EOF
  # A container runs, started 2026-11-01 — the database healthy, the rest without a health check — unless
  # $T/status-<name>, $T/started-<name> or $T/health-<name> say otherwise; a restart or a start makes "now" its start
  # time (a started database is "starting"). Logs come from $T/logs; the database answers from $T/db-checks and
  # $T/db-daily. HANG_<command> makes that docker command hang; each call notes the limit it ran under.
  cat >"$T/bin/docker" <<EOF
#!/usr/bin/env bash
T="$T"
echo "docker \$*" >>"\$T/events"
echo "\${WD_LIMIT:-none} \$1" >>"\$T/docker-limits"
stamp() { local now; read -r now <"\$T/clock"; "$real_date" -u -d "@\$now" '+%Y-%m-%dT%H:%M:%S.%NZ' >"\$T/started-\$1"; }
answer() { local v=\$2; [[ -f "\$1" ]] && read -r v <"\$1"; echo "\$v"; }
[[ -e "\$T/flags/HANG_\$1" ]] && "$real_sleep" 30
case "\$1" in
  inspect)
    name=\${*: -1}
    health=none
    [[ "\$name" == attendanceqr-db-1 ]] && health=healthy
    echo "\$(answer "\$T/status-\$name" running) \$(answer "\$T/started-\$name" 2026-11-01T00:00:00.000000000Z) \$(answer "\$T/health-\$name" \$health)" ;;
  restart)
    [[ -e "\$T/flags/RESTART_FAILS" ]] && exit 1
    stamp "\${*: -1}" ;;
  start)
    echo running >"\$T/status-\$2"
    stamp "\$2"
    if [[ "\$2" == attendanceqr-db-1 ]]; then echo starting >"\$T/health-\$2"; fi ;;
  logs) [[ -f "\$T/logs" ]] && cat "\$T/logs" ;;
  exec)
    sql=\${*: -1}
    printf '%s\n' "\$sql" >>"\$T/sql"
    printf '%s\n' "\${*:1:\$#-1}" >>"\$T/exec-args"
    [[ -e "\$T/flags/DB_DOWN" ]] && { echo 'psql: error: connection to server failed' >&2; exit 2; }
    case "\$sql" in
      *PendingSummaryRebuilds*) answer "\$T/db-checks" "0|0|0" ;;
      *to_timestamp*) answer "\$T/db-daily" 0 ;;
      *) exit 3 ;;
    esac ;;
esac
exit 0
EOF
  # timeout: notes the limit each command was given, and runs it — under a 2 s limit while a hang is staged, so the
  # test does not sit out the real 30–120 s.
  cat >"$T/bin/timeout" <<EOF
#!/usr/bin/env bash
while [[ "\$1" == -* ]]; do shift 2; done
limit=\$1
shift
echo "\$limit \$*" >>"$T/limits"
export WD_LIMIT=\$limit
if compgen -G "$T/flags/HANG_*" >/dev/null; then exec "$real_timeout" -k 1 2 "\$@"; fi
exec "\$@"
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

# Set the clock to a Baku time of 2026-12-04, HH:MM — or, with at_day, of the day N days later.
at() { at_day 0 "$1"; }
at_day() {
  local h=${2%%:*} m=${2##*:}
  echo $((DAY + $1 * 86400 + 10#$h * 3600 + 10#$m * 60)) >"$T/clock"
}
clock() { cat "$T/clock"; }
health() { printf '%s\n' "$@" >"$T/health"; }
# The backend container (re)started $1 seconds ago.
started_ago() {
  "$real_date" -u -d "@$(($(clock) - $1))" '+%Y-%m-%dT%H:%M:%S.%NZ' >"$T/started-${2:-attendanceqr-backend-1}"
}
state() { printf '%s\n' "$2" >"$T/$1"; }
flock_is() { printf '#!/usr/bin/env bash\nexit %s\n' "$1" >"$T/bin/flock"; chmod +x "$T/bin/flock"; }

# One run, as cron would start it. Whatever it found, it must end cleanly and leave no shell error in its log.
run_watchdog() {
  (cd "$T" && env -u ALERT_TELEGRAM_TOKEN -u ALERT_TELEGRAM_CHAT -u HEALTH_URL -u HEALTH_PIN -u ALERT_REPEAT_HOURS \
    PATH="$T/bin:$PATH" ALERT_HOST=test ALERT_WEBHOOK_URL="$HOOK" bash "$T/ops/watchdog.sh")
  expect_eq "$?" "0" "a watchdog run exits 0"
  local err
  err=$(grep -E '(watchdog|alert)\.sh: line [0-9]+' "$T/app/backups/watchdog.log" 2>/dev/null | head -n 1)
  [[ -z "$err" ]] && t_ok || t_no "a shell error in the watchdog's log: $err"
}

restarts() { grep -c '^docker restart' "$T/events"; }
probes() { grep -c '^probe' "$T/events"; }
alerted() { grep -qF -- "$1" "$T/alerts"; }
# An all-clear: green, never under the alarm's red.
cleared() { grep -qF -- "✅ QRLog [test] $1" "$T/alerts"; }
alerts_with() { grep -cF -- "$1" "$T/alerts"; }
logged() { grep -qF -- "$1" "$T/app/backups/watchdog.log"; }
state_has() { [[ -e "$T/app/backups/watchdog-state/$1" ]]; }
did() { grep -qF -- "$1" "$T/events"; }
# The line number of the first event matching $1 (0 when none) — for "this before that".
first_at() { local n; n=$(grep -nF -- "$1" "$T/events" | head -n 1 | cut -d: -f1); echo "${n:-0}"; }

# ─── a healthy API ───────────────────────────────────────────────────────────────────────────────────
new_sandbox
run_watchdog
expect_eq "$(probes)" "1" "a healthy API takes one probe"
expect_eq "$(restarts)" "0" "a healthy API is not restarted"
[[ -s "$T/alerts" ]] && t_no "a healthy run sends nothing" || t_ok
did "probe api.qrlog.az:443:127.0.0.1" && t_ok || t_no "the probe asks this machine's Caddy (--resolve), not DNS"

# ─── the alert channel ───────────────────────────────────────────────────────────────────────────────
# The webhook URL is a secret too: it reaches curl as config on stdin, never among its arguments (ps, /proc). An
# alarm is red; its all-clear is green, without the red.
new_sandbox
echo 91 >"$T/disk"
run_watchdog
echo 42 >"$T/disk"
at 12:01
run_watchdog
[[ -s "$T/alert-args" ]] && t_ok || t_no "the alarm and the all-clear went through the webhook"
grep -qF "$HOOK" "$T/alert-args" && t_no "the webhook URL never appears in curl's arguments" || t_ok
alerted "🔴 QRLog [test] disk at 91%" && t_ok || t_no "an alarm is sent red"
cleared "disk back below 85% (now 42%)" && t_ok || t_no "an all-clear is sent green"
grep -q "🔴.*✅" "$T/alerts" && t_no "an all-clear never carries the alarm's red" || t_ok

# ─── one failure, or three in ten seconds, is not a verdict ──────────────────────────────────────────
new_sandbox
health slow ok
run_watchdog
expect_eq "$(restarts)" "0" "one timeout, then an answer: no restart"
expect_eq "$(probes)" "2" "one timeout, then an answer: it looked again before deciding"
[[ -s "$T/alerts" ]] && t_no "one failed probe sends nothing" || t_ok

new_sandbox
health 502
run_watchdog
expect_eq "$(restarts)" "0" "three 502s in 26 seconds are not a minute: no restart"
logged "decided once it has lasted 60s" && t_ok || t_no "a failure shorter than a minute is logged as undecided"
[[ -s "$T/alerts" ]] && t_no "a failure shorter than a minute sends nothing" || t_ok

# ─── down: a minute of 5xx → restarted, at any hour ─────────────────────────────────────────────────
new_sandbox
health 502
run_watchdog
at 12:01; health 502 502 502 ok
run_watchdog
expect_eq "$(restarts)" "1" "a minute of 502s restarts the backend"
expect_eq "$(probes)" "7" "three probes a run, then one after the restart"
did "docker restart -t 35 attendanceqr-backend-1" && t_ok || t_no "the restart is docker restart with a 35 s stop grace"
alerted "backend restarted and recovered" && t_ok || t_no "a restart that worked is reported"
state_has api.restarted-at && t_ok || t_no "the restart is remembered for the cooldown"
state_has api.streak.down && t_no "a recovered API ends the failing streaks" || t_ok
at 12:05; health ok
run_watchdog
cleared "API healthy" && t_ok || t_no "the next healthy run sends the all-clear"

new_sandbox
at 08:15; health 502
run_watchdog
at 08:16; health 502 502 502 ok
run_watchdog
expect_eq "$(restarts)" "1" "a down backend is restarted in the morning peak too"

new_sandbox
health 503
run_watchdog
at 12:01; health 503 503 503 ok
run_watchdog
expect_eq "$(restarts)" "1" "/health's 503 while the database is healthy is the backend's own failure: restarted"

new_sandbox
health 502
run_watchdog
at 12:01
run_watchdog
expect_eq "$(restarts)" "1" "a restart that does not help is not repeated in the same run"
alerted "backend restarted, and it is STILL DOWN — needs a human" && t_ok || t_no "a restart that did not help asks for a human"

# ─── the cooldown starts only once a restart went through (F5) ──────────────────────────────────────
new_sandbox
touch "$T/flags/RESTART_FAILS"
health 502
run_watchdog
at 12:01
run_watchdog
expect_eq "$(restarts)" "1" "a restart is attempted"
alerted "the backend restart command FAILED" && t_ok || t_no "a failed restart command is reported as such"
alerted "STILL DOWN" && t_no "a restart that never happened is not reported as 'still down'" || t_ok
state_has api.restarted-at && t_no "a failed restart does not start the cooldown" || t_ok
rm -f "$T/flags/RESTART_FAILS"
at 12:02; health 502 502 502 ok
run_watchdog
expect_eq "$(restarts)" "2" "the next run tries again — no cooldown after a restart that failed"
state_has api.restarted-at && t_ok || t_no "the restart that went through starts the cooldown"
alerted "backend restarted and recovered" && t_ok || t_no "the restart that went through is reported"

# ─── the cooldown: no second restart within 15 minutes ───────────────────────────────────────────────
new_sandbox
health 502
run_watchdog
at 12:01; health 502 502 502 ok
run_watchdog
at 12:05; health 502
run_watchdog
at 12:06
run_watchdog
expect_eq "$(restarts)" "1" "down again 5 minutes after a restart: no second restart"
alerted "5 min after an automatic restart — no second restart within 15 min — needs a human" && t_ok \
  || t_no "down again inside the cooldown asks for a human"
at 12:17
run_watchdog
at 12:18; health 502 502 502 ok
run_watchdog
expect_eq "$(restarts)" "2" "once the cooldown is over a restart is allowed again"
expect_eq "$(alerts_with "backend restarted and recovered")" "2" "every restart is reported, not once per six hours"

# ─── one streak per kind of failure (F4) ─────────────────────────────────────────────────────────────
new_sandbox
at 08:15; health slow slow 502
run_watchdog
expect_eq "$(restarts)" "0" "slow, slow, 502 at 08:15 is not a minute of 'down': no restart"
expect_eq "$(awk '{ print $2 - $1 }' "$T/app/backups/watchdog-state/api.streak.down" 2>/dev/null)" "0" \
  "the 502 starts a down streak of its own"
state_has api.streak.slow && t_no "a 502 ends the slow streak" || t_ok
state_has api.streak.unanswered && t_ok || t_no "slow and 502 together are one unanswered streak"

new_sandbox
at 08:00; health tls
run_watchdog
at 08:04
run_watchdog
at 08:08
run_watchdog
alerted "which a backend restart cannot fix — needs a human" && t_ok || t_no "eight minutes of a TLS failure are reported"
at 08:12; health slow
run_watchdog
expect_eq "$(restarts)" "0" "a first slow answer after minutes of TLS failures is not a minutes-long outage"
alerted "in the scan peak" && t_no "a first slow answer is not yet worth a message" || t_ok

# A hung backend at peak traffic answers slow and 502 by turns: one outage, restarted after the peak's 4 minutes.
new_sandbox
at 08:15; health slow 502 slow
run_watchdog
for clock in 08:16 08:17 08:18; do
  at "$clock"; health 502 slow 502
  run_watchdog
done
expect_eq "$(restarts)" "0" "slow and 502 by turns for 3.5 minutes in the peak: not yet"
at 08:19; health slow 502 slow ok
run_watchdog
expect_eq "$(restarts)" "1" "slow and 502 by turns for 4.5 minutes in the peak: restarted"

# ─── the scan peaks: an unanswering backend is restarted after 4 minutes (owner, 05.12.2026) ─────────
new_sandbox
for clock in 08:15 08:16 08:17 08:18; do
  at "$clock"; health slow
  run_watchdog
done
expect_eq "$(restarts)" "0" "no answer for 3.5 minutes in the morning peak: left alone"
expect_eq "$(alerts_with "left alone, busy is not broken")" "1" "a human hears once, after the first minute"
at 08:19; health slow slow slow ok
run_watchdog
expect_eq "$(restarts)" "1" "no answer for 4.5 minutes in the morning peak: restarted"
alerted "in the scan peak — backend restarted and recovered" && t_ok || t_no "the peak restart is reported"

new_sandbox
health slow
run_watchdog
expect_eq "$(restarts)" "0" "outside the peaks, 30 seconds of no answer is not yet a minute"
at 12:01; health slow slow slow ok
run_watchdog
expect_eq "$(restarts)" "1" "outside the peaks a backend that does not answer for a minute is restarted"
alerted "API was not answering for 90s (slow) — backend restarted and recovered" && t_ok || t_no "the slow restart is reported"

# A backend silent two runs out of three at the peak: one alarm, and no all-clear until it has answered for 3 minutes
# (S2) — not an alarm and a ✅ every few minutes.
new_sandbox
for clock in 08:15 08:16; do
  at "$clock"; health slow
  run_watchdog
done
at 08:17; health ok
run_watchdog
at 08:18; health slow
run_watchdog
at 08:19
run_watchdog
expect_eq "$(alerts_with "left alone, busy is not broken")" "1" "a relapse within 3 minutes is the same alarm, not a new one"
alerted "API answers in time again" && t_no "one answer in time is no all-clear yet" || t_ok
for clock in 08:20 08:21 08:22; do
  at "$clock"; health ok
  run_watchdog
done
alerted "API answers in time again" && t_no "2 healthy minutes are not yet 3" || t_ok
at 08:23
run_watchdog
expect_eq "$(alerts_with "API answers in time again")" "1" "3 healthy minutes give the all-clear, once"

# The peaks to the minute — 07:00–09:30 and 17:00–19:00 Asia/Baku, start inclusive, end exclusive — judged when the
# second of two failing runs decides.
for pair in 06:58/06:59 09:29/09:30 16:58/16:59 18:59/19:00; do
  new_sandbox; at "${pair%/*}"; health slow
  run_watchdog
  at "${pair#*/}"; health slow slow slow ok
  run_watchdog
  expect_eq "$(restarts)" "1" "${pair#*/} is outside the peaks: a backend silent for a minute is restarted"
done
for pair in 06:59/07:00 09:28/09:29 16:59/17:00 18:58/18:59; do
  new_sandbox; at "${pair%/*}"; health slow
  run_watchdog
  at "${pair#*/}"; health slow slow slow ok
  run_watchdog
  expect_eq "$(restarts)" "0" "${pair#*/} is inside a peak: a backend silent for a minute is left alone"
done

# 15:00 in Baku is 11:00 UTC — no peak either way, so only "unknown counts as a peak" keeps the backend.
new_sandbox
touch "$T/flags/NO_TZDATA"
at 15:00; health slow
run_watchdog
at 15:01; health slow slow slow ok
run_watchdog
expect_eq "$(restarts)" "0" "a server that cannot tell Baku time treats the hour as a peak"
logged "cannot tell Baku time" && t_ok || t_no "not knowing Baku time is logged"

# Two sightings 6 minutes apart are not 6 minutes of outage: runs come every minute, and nobody saw the gap.
new_sandbox
health slow
run_watchdog
at 12:06
run_watchdog
expect_eq "$(restarts)" "0" "two failing runs 6 minutes apart start a new streak"

# ─── the database first: a 503 it explains never restarts the backend (F3) ──────────────────────────
new_sandbox
state status-attendanceqr-db-1 exited
health 503
run_watchdog
[[ $(first_at "docker start attendanceqr-db-1") -gt 0 && $(first_at "docker start attendanceqr-db-1") -lt $(first_at "probe") ]] \
  && t_ok || t_no "a stopped database is started before the API is judged"
alerted "attendanceqr-db-1 was exited — started again" && t_ok || t_no "starting the database is reported"
for clock in 12:01 12:02 12:03; do
  at "$clock"
  run_watchdog
done
expect_eq "$(restarts)" "0" "503 while the database starts: the backend is not restarted"
logged "the database is the problem" && t_ok || t_no "a 503 the database explains is logged as the database's"

new_sandbox
state health-attendanceqr-db-1 unhealthy
health 503
for clock in 12:00 12:01 12:02; do
  at "$clock"
  run_watchdog
done
expect_eq "$(restarts)" "0" "503 with an unhealthy database: the backend is not restarted"
alerted "attendanceqr-db-1 is running but failing its health check — needs a human" && t_ok \
  || t_no "an unhealthy database is reported"

# ─── Caddy refusing or cutting the connection is not the backend's fault (F3) ───────────────────────
for outcome in refused empty reset; do
  new_sandbox
  health "$outcome"
  run_watchdog
  at 12:01
  run_watchdog
  expect_eq "$(restarts)" "0" "curl $outcome (Caddy's own 443) for a minute: no backend restart"
  alerted "Caddy on this server has refused, cut or stalled connections" && t_ok || t_no "curl $outcome for a minute is reported"
done

# A timeout before the TLS handshake finished is Caddy's as well — it can stall a handshake while it gets certificates
# for the other sites it serves (S3). Off-peak, the same minute of timeouts after the handshake restarts the backend.
new_sandbox
health tlsstall
run_watchdog
at 12:01
run_watchdog
at 12:02
run_watchdog
expect_eq "$(restarts)" "0" "two minutes of timeouts before the TLS handshake: no backend restart"
alerted "no TLS handshake within 10s" && t_ok || t_no "a stalled handshake is reported as Caddy's"

new_sandbox
state status-attendanceqr-caddy-1 exited
health refused
run_watchdog
[[ $(first_at "docker start attendanceqr-caddy-1") -gt 0 && $(first_at "docker start attendanceqr-caddy-1") -lt $(first_at "probe") ]] \
  && t_ok || t_no "a stopped Caddy is started before the API is judged"
alerted "attendanceqr-caddy-1 was exited — started again" && t_ok || t_no "starting Caddy is reported"
expect_eq "$(restarts)" "0" "a stopped Caddy: the backend is not restarted"

# ─── a crash loop is said at once, and never "started again" (F1) ────────────────────────────────────
new_sandbox
state status-attendanceqr-backend-1 restarting
run_watchdog
alerted "attendanceqr-backend-1 keeps crashing" && t_ok || t_no "a restarting backend is reported as a crash loop on the first run"
did "docker start attendanceqr-backend-1" && t_no "a restarting container is not 'started'" || t_ok
alerted "started again" && t_no "a crash loop is never reported as started again" || t_ok
expect_eq "$(restarts)" "0" "a crash-looping backend is not restarted on top"
expect_eq "$(probes)" "0" "a crash-looping backend is not probed"
# Running between two crashes is not "running again"; staying up is.
state status-attendanceqr-backend-1 running
at 12:01; started_ago 30
run_watchdog
alerted "attendanceqr-backend-1 is running again" && t_no "30 s between two crashes is not 'running again'" || t_ok
at 12:10; started_ago 400
run_watchdog
cleared "attendanceqr-backend-1 is running again" && t_ok || t_no "a container that stayed up is 'running again'"

new_sandbox
state status-attendanceqr-db-1 restarting
health 503
run_watchdog
alerted "attendanceqr-db-1 keeps crashing" && t_ok || t_no "a restarting database is reported as a crash loop"
did "docker start attendanceqr-db-1" && t_no "a restarting database is not 'started'" || t_ok
expect_eq "$(restarts)" "0" "a crash-looping database does not get the backend restarted"

# ─── a backend container that is not running: started at once ────────────────────────────────────────
new_sandbox
state status-attendanceqr-backend-1 exited
run_watchdog
expect_eq "$(probes)" "0" "a stopped backend is not probed first"
expect_eq "$(restarts)" "0" "a stopped backend is started, not restarted"
did "docker start attendanceqr-backend-1" && t_ok || t_no "a stopped backend is started in the same run"
alerted "attendanceqr-backend-1 was exited — started again" && t_ok || t_no "starting a stopped backend is reported"
# A minute later it is still starting: left alone, and nobody is paged about the API over a start.
at 12:01; health 502
run_watchdog
expect_eq "$(restarts)" "0" "a backend that started a minute ago is starting, not stuck"
logged "still starting; leaving it" && t_ok || t_no "a starting backend is logged as such"
grep -q "API" "$T/alerts" && t_no "a start in progress sends nothing about the API" || t_ok
# Down for three minutes and started 30 s ago again: a crash loop — still no restart on top, but a human hears.
at 12:04; health 502; started_ago 30
run_watchdog
expect_eq "$(restarts)" "0" "a crash-looping backend is not restarted on top of Docker's restarts"
alerted "keeps starting over" && t_ok || t_no "a crash loop is reported"

# ─── nothing a restart can fix ───────────────────────────────────────────────────────────────────────
new_sandbox
health 404
run_watchdog
at 12:01
run_watchdog
expect_eq "$(restarts)" "0" "an unexpected status is reported, not restarted"
alerted "which a backend restart cannot fix — needs a human" && t_ok || t_no "a minute of an unexpected status is reported"

# ─── a deploy in progress: stand down ────────────────────────────────────────────────────────────────
new_sandbox
health 502
touch "$T/app/backups/.deploying"
run_watchdog
[[ -s "$T/events" ]] && t_no "a deploy in progress: nothing is probed or touched" || t_ok
logged "deploy in progress — skipping this run" && t_ok || t_no "a deploy in progress is logged"
# A marker left behind by a killed deploy stops counting after 20 minutes.
touch -d '30 minutes ago' "$T/app/backups/.deploying"
run_watchdog
at 12:01; health 502 502 502 ok
run_watchdog
expect_eq "$(restarts)" "1" "a stale deploy marker does not mute the watchdog"

new_sandbox
health 502
run_watchdog
at 12:01; health 502 502 deploy ok
run_watchdog
expect_eq "$(restarts)" "0" "a deploy that begins while the watchdog probes is not restarted under"
logged "a deploy began during this run" && t_ok || t_no "a deploy that began mid-run is logged"

# ─── one run at a time, and never stuck for good (F2) ────────────────────────────────────────────────
new_sandbox
flock_is 1
health 502
run_watchdog
expect_eq "$(probes)" "0" "a run that cannot take the lock does nothing"
logged "the previous run is still going — skipping this one" && t_ok || t_no "a skipped run says why"
[[ -s "$T/alerts" ]] && t_no "a lock held for less than 10 minutes is no alarm" || t_ok

new_sandbox
flock_is 1
echo "$(( $(clock) - 660 ))" >"$T/app/backups/watchdog-state/lock.since"
run_watchdog
alerted "watchdog: one run has held its lock for 11 min" && t_ok || t_no "a lock held for 11 minutes is reported"
at 12:01
run_watchdog
expect_eq "$(alerts_with "has held its lock")" "1" "a stuck run is reported once, not every minute"
flock_is 0
at 12:02
run_watchdog
cleared "watchdog: runs complete again" && t_ok || t_no "a run that gets the lock again gives the all-clear"
expect_eq "$(probes)" "1" "the first run with the lock checks the API again"
read -r since <"$T/app/backups/watchdog-state/lock.since"
expect_eq "$since" "$(clock)" "a run that takes the lock writes down when it started"

if [[ -n "$real_flock" ]]; then
  new_sandbox
  "$real_flock" -o "$T/app/backups/watchdog-state/.lock" "$real_sleep" 5 &
  holder=$!
  "$real_sleep" 0.5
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

# ─── every docker call has a time limit (F2) ─────────────────────────────────────────────────────────
new_sandbox
state status-attendanceqr-frontend-1 exited
health 502
run_watchdog
at 12:01; health 502 502 502 ok
run_watchdog
for want in "30 docker inspect" "30 docker start" "120 docker restart" "60 docker logs" "60 docker exec"; do
  grep -q "^$want" "$T/limits" && t_ok || t_no "every docker call runs under a limit: $want"
done
grep -q '^none' "$T/docker-limits" && t_no "a docker call ran without a time limit" || t_ok

# A hung docker: given up after its limit, said to a human, and left alone for the rest of the run.
new_sandbox
touch "$T/flags/HANG_inspect"
started=$SECONDS
run_watchdog
[[ $((SECONDS - started)) -lt 25 ]] && t_ok || t_no "a hung docker call is given up, not waited out"
alerted "docker is not answering (docker inspect gave no answer in 30 s)" && t_ok || t_no "a hung docker is reported"
expect_eq "$(grep -c '^docker' "$T/events")" "1" "after one call ran out of time, the run leaves docker alone"
expect_eq "$(probes)" "1" "the API is still probed while docker hangs"
rm -f "$T/flags/HANG_inspect"
at 12:01
run_watchdog
cleared "docker answers again" && t_ok || t_no "a docker that answers again gives the all-clear"

new_sandbox
health 502
run_watchdog
touch "$T/flags/HANG_restart"
at 12:01
run_watchdog
alerted "the backend restart command FAILED (docker restart gave no answer in 120 s)" && t_ok \
  || t_no "a restart that hangs is reported as a failed restart"
state_has api.restarted-at && t_no "a restart that hung does not start the cooldown" || t_ok

# ─── face matching, from its own verdicts ────────────────────────────────────────────────────────────
new_sandbox
state db-checks "12|7|0"
run_watchdog
alerted "Üz tanıma işləmir: son 1 saatda 12 yoxlamanın 7-si xəta verib (AWS açarı/kredit?)" && t_ok \
  || t_no "half the face checks failing in the last hour is reported"
grep -qF '"CheckInPhotoTakenAtUtc" >= now() - make_interval(mins => 60)' "$T/sql" && t_ok \
  || t_no "the hour is read off the photo's upload time"
grep -qF '"FaceMatchStatus" IN (1, 2, 3, 4, 6)' "$T/sql" && t_ok || t_no "only attempted comparisons count"
grep -qE '[0-9a-f]{8}-[0-9a-f]{4}-' "$T/alerts" && t_no "no id ever goes into a message" || t_ok
at 12:02
run_watchdog
expect_eq "$(grep -c '^docker exec' "$T/events")" "1" "the database is asked at most every 5 minutes"
at 12:05; state db-checks "12|5|0"
run_watchdog
expect_eq "$(grep -c '^docker exec' "$T/events")" "2" "after 5 minutes the database is asked again"
cleared "Üz tanıma" && t_no "41% errors is not yet healthy again" || t_ok
expect_eq "$(alerts_with "Üz tanıma işləmir")" "1" "a face-match outage is not re-sent every check"
at 12:10; state db-checks "12|2|0"
run_watchdog
cleared "Üz tanıma yenidən işləyir: son 1 saatda 12 yoxlama, 2 xəta" && t_ok \
  || t_no "below a fifth of errors, face matching is healthy again"

new_sandbox
state db-checks "4|4|0"
run_watchdog
alerted "Üz tanıma" && t_no "four failed checks are too few to judge" || t_ok

new_sandbox
state db-checks "10|5|0"
run_watchdog
alerted "10 yoxlamanın 5-i xəta verib" && t_ok || t_no "exactly half failing is an outage"
at 12:05; state db-checks "10|2|0"
run_watchdog
cleared "Üz tanıma" && t_no "exactly a fifth is not below a fifth" || t_ok
at 12:10; state db-checks "10|1|0"
run_watchdog
cleared "Üz tanıma" && t_ok || t_no "a tenth failing is healthy again"

# The Azerbaijani ending follows the number's last word.
for pair in "6|3:3-ü" "6|6:6-sı" "10|10:10-u" "80|40:40-ı" "100|100:100-ü" "20|20:20-si"; do
  new_sandbox
  state db-checks "${pair%%:*}|0"
  run_watchdog
  alerted "yoxlamanın ${pair#*:} xəta verib" && t_ok || t_no "the count reads «${pair#*:}»"
done

new_sandbox
touch "$T/flags/DB_DOWN"
run_watchdog
logged "database checks: the query (exit 2: psql: error: connection to server failed)" && t_ok \
  || t_no "a query that fails is logged with psql's reason"
[[ -s "$T/alerts" ]] && t_no "one failed check is not an all-clear or an alarm" || t_ok

# Every query runs under the server's own limits, so psql ends inside the container by itself (S1).
grep -qF -- "-e PGOPTIONS=-c statement_timeout=20s -c lock_timeout=5s" "$T/exec-args" && t_ok \
  || t_no "the query has a server-side statement and lock timeout"
grep -qF -- "-e PGCONNECT_TIMEOUT=10" "$T/exec-args" && t_ok || t_no "psql gives up connecting by itself"

# A query that runs out of time is the database checks' trouble, never "docker is not answering" — which the next
# run would clear again: an alarm and an all-clear every five minutes (S1).
new_sandbox
touch "$T/flags/HANG_exec"
run_watchdog
logged "database checks: the query (no answer in 60 s)" && t_ok || t_no "a query past its time is logged as such"
alerted "docker is not answering" && t_no "a slow query is not a hung docker" || t_ok
rm -f "$T/flags/HANG_exec"
at 12:01
run_watchdog
alerted "docker answers again" && t_no "nothing flaps after a slow query" || t_ok

# A check that keeps failing is an alarm after an hour, and the first one that works clears it (S4).
new_sandbox
touch "$T/flags/DB_DOWN"
for clock in 12:00 12:30 12:55; do
  at "$clock"
  run_watchdog
done
alerted "database checks" && t_no "55 minutes of failing checks: not yet an alarm" || t_ok
at 13:00
run_watchdog
alerted "database checks (face matching, given-up summary rebuilds) have failed for 60 min" && t_ok \
  || t_no "an hour of failing checks is an alarm"
at 13:05
run_watchdog
expect_eq "$(alerts_with "have failed for")" "1" "a failing check is not re-sent every five minutes"
rm -f "$T/flags/DB_DOWN"
at 13:10
run_watchdog
cleared "database checks answer again" && t_ok || t_no "the first check that works clears the alarm"

# ─── summary rebuilds the backend gave up on ─────────────────────────────────────────────────────────
new_sandbox
state db-checks "0|0|3"
run_watchdog
alerted "3 keçmiş günün xülasəsi yenidən hesablana bilmir — admin paneldə «Günləri yenidən hesabla» lazımdır" && t_ok \
  || t_no "summary rebuilds given up are reported"
grep -qF '"PendingSummaryRebuilds" WHERE "Attempts" >= 50' "$T/sql" && t_ok || t_no "given up means fifty attempts"
at 12:05
run_watchdog
expect_eq "$(alerts_with "keçmiş günün xülasəsi")" "1" "given-up rebuilds are not re-sent every check"
at 12:10; state db-checks "0|0|0"
run_watchdog
cleared "Yenidən hesablana bilməyən keçmiş gün qalmayıb" && t_ok || t_no "no given-up rebuild left is an all-clear"

# ─── once a day, yesterday's AWS bill ───────────────────────────────────────────────────────────────
new_sandbox
echo $((DAY - 86400)) >"$T/app/backups/watchdog-state/face-match.daily"
state db-daily 120
at 09:59
run_watchdog
grep -q to_timestamp "$T/sql" && t_no "before 10:00 there is no daily line" || t_ok
at 10:00
run_watchdog
alerted "AWS üz tanıma" && t_no "the daily line waits for the next database check, five minutes after the last" || t_ok
at 10:04
run_watchdog
alerted "ℹ️ QRLog [test] AWS üz tanıma: dünən 120 müqayisə ≈ \$0.12" && t_ok \
  || t_no "the first database check after 10:00 sends the daily line"
grep -qF "to_timestamp($((DAY - 86400))) AND \"CheckInPhotoTakenAtUtc\" < to_timestamp($DAY)" "$T/sql" && t_ok \
  || t_no "the daily line counts yesterday, Baku midnight to midnight"
at 10:09
run_watchdog
expect_eq "$(alerts_with "AWS üz tanıma")" "1" "the daily line is sent once a day"
at_day 1 10:00; state db-daily 7
run_watchdog
alerted "AWS üz tanıma: dünən 7 müqayisə ≈ \$0.01" && t_ok || t_no "the next day sends its own line"

new_sandbox
echo $((DAY - 86400)) >"$T/app/backups/watchdog-state/face-match.daily"
touch "$T/flags/DB_DOWN"
at 10:00
run_watchdog
alerted "AWS üz tanıma" && t_no "no answer, no daily line" || t_ok
rm -f "$T/flags/DB_DOWN"
at 10:05
run_watchdog
alerted "AWS üz tanıma: dünən 0 müqayisə ≈ \$0.00" && t_ok || t_no "the daily line waits for an answer, not for tomorrow"

# ─── the rest of the watchdog still runs, and still reports ──────────────────────────────────────────
new_sandbox
health 502
run_watchdog
at 12:01; health 502 502 502 ok
rm -f "$T/app/backups/"attendanceqr_*.sql.gz
echo 91 >"$T/disk"
state status-attendanceqr-frontend-1 exited
for _ in 1 2 3 4 5; do echo "An unhandled exception has occurred while executing the request." >>"$T/logs"; done
for _ in 1 2 3 4 5 6 7 8 9 10; do echo "Face match: CompareFaces failed" >>"$T/logs"; done
echo "photo 42 FAILED PERMANENTLY" >>"$T/logs"
echo "      SCAN COMMIT UNCERTAIN commitMs=30002 txMs=30090 scanId=6f1d2c3b-8a4e-4f5d-9c6b-7e8f9a0b1c2d offline=False traceId=00-c1-00" >>"$T/logs"
run_watchdog
expect_eq "$(restarts)" "1" "with everything else wrong too, the API is still handled"
alerted "attendanceqr-frontend-1 was exited — started again" && t_ok || t_no "a stopped frontend is started and reported"
alerted "disk at 91%" && t_ok || t_no "a full disk is reported"
alerted "NO BACKUP in the last 48h" && t_ok || t_no "a missing backup is reported"
alerted "5 unhandled exceptions (HTTP 500) in 15m" && t_ok || t_no "a burst of 500s is reported"
alerted "son 15 dəqiqədə 1 skan baza tərəfindən təsdiqlənmədi" && t_ok || t_no "an unconfirmed scan is reported alongside the rest"
alerted "Rekognition" && t_no "face matching is judged from the database now, not from the log" || t_ok
alerted "1 selfie(s) PERMANENTLY failed to upload" && t_ok || t_no "a photo that failed for good is reported"
expect_eq "$(grep -c '^docker logs' "$T/events")" "2" "one docker logs a run reads both counts"
alerted "photo storage is SWITCHED OFF" && t_no "a photo that failed is not a store switched off" || t_ok

# ─── photo storage switched off: the backend repeats its marker every 10 minutes ──────────────────────
new_sandbox
echo "fail: PHOTO STORAGE DISABLED: Storage:Minio:Endpoint is empty — selfies are NOT stored; check-ins are still recorded" >>"$T/logs"
run_watchdog
alerted "photo storage is SWITCHED OFF" && t_ok || t_no "a switched-off photo store is reported"
alerted "Storage:Minio:Endpoint is empty" && t_no "the alert names the fault, not the log line verbatim" || t_ok
expect_eq "$(restarts)" "0" "a switched-off photo store is not a reason to restart the API"
at 12:05
run_watchdog
expect_eq "$(alerts_with "photo storage is SWITCHED OFF")" "1" "the same fault is not reported on every run"
: >"$T/logs"
at 12:20
run_watchdog
cleared "photo storage configured again" && t_ok || t_no "the store coming back is reported"

# ─── scans the database did not confirm (26.12.2026) ─────────────────────────────────────────────────
# The SCAN … lines are ScanUnitOfWork's, as the backend's console writes them. A selfie queue that broke the scan's
# connection leaves a TX LOST and then the NOT SENT of the same scan: one scan, counted once, under the less certain
# of the two. Counts reach the message; the scan's id and the request's trace id never do.
new_sandbox
cat >>"$T/logs" <<'EOF'
2026-12-04T04:00:01.120Z fail: AttendanceQR.Api.Controllers.AttendanceController[0]
      SCAN COMMIT UNCERTAIN commitMs=30004 txMs=30120 scanId=0b7c1f9e-4a52-4d3b-9b1e-2f6a8c0d4e11 offline=False traceId=00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-00
      Npgsql.NpgsqlException (0x80004005): Exception while reading from stream
2026-12-04T04:00:01.125Z fail: Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware[1]
      An unhandled exception has occurred while executing the request.
2026-12-04T04:00:31.200Z fail: AttendanceQR.Api.Controllers.AttendanceController[0]
      SCAN TX LOST step=photo-queue stepMs=30011 txMs=30040 reopened=False scanId=5d2e8a61-0c3f-4b7e-a1d9-7e4b2c6f8a03 offline=True traceId=00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-00
2026-12-04T04:00:31.210Z fail: AttendanceQR.Api.Controllers.AttendanceController[0]
      SCAN COMMIT NOT SENT commitMs=0 txMs=30052 reopened=False scanId=5d2e8a61-0c3f-4b7e-a1d9-7e4b2c6f8a03 offline=True traceId=00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-00
      System.ObjectDisposedException: Cannot access a disposed object.
2026-12-04T04:00:31.215Z fail: Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware[1]
      An unhandled exception has occurred while executing the request.
EOF
run_watchdog
alerted "🔴 QRLog [test] Skan: son 15 dəqiqədə 2 skan baza tərəfindən təsdiqlənmədi (nəticəsi bilinməyən, yazılmış ola bilər: 1; COMMIT-i göndərilməyən, bu cəhd heç nə yazmayıb: 1; tranzaksiyası COMMIT-dən əvvəl itən, bu cəhd heç nə yazmayıb: 0)" \
  && t_ok || t_no "two unconfirmed scans are reported once each, the photo's TX LOST not counted again"
alerted "grep -B1 -E 'SCAN (COMMIT|TX)'" && t_ok || t_no "the message says where to look, with the line that carries the time"
grep -qE '[0-9a-f]{8}-[0-9a-f]{4}-' "$T/alerts" && t_no "no scan id goes into a message" || t_ok
grep -qF '0af7651916cd43dd' "$T/alerts" && t_no "no trace id goes into a message" || t_ok
expect_eq "$(restarts)" "0" "an unconfirmed scan is not a reason to restart the API"
alerted "unhandled exceptions" && t_no "two 500s are not yet a burst of them" || t_ok
at 12:05
run_watchdog
expect_eq "$(alerts_with "skan baza tərəfindən təsdiqlənmədi")" "1" "the same scans are not reported on every run"
: >"$T/logs"
at 12:20
run_watchdog
cleared "Skan: son 15 dəqiqədə baza tərəfindən təsdiqlənməyən skan yoxdur" && t_ok || t_no "no unconfirmed scan left in the window is reported"
expect_eq "$(alerts_with "skan baza tərəfindən təsdiqlənmədi")" "1" "the all-clear is not one more alarm"

# A transaction that died before its COMMIT, with no COMMIT after it — a past day's replay stops at its stale-day
# savepoint — is unconfirmed too. Lines without a usable scan id are counted by their request: two lines of one
# request are one scan, an all-zero id is no id.
new_sandbox
cat >>"$T/logs" <<'EOF'
      SCAN TX LOST step=photo-queue stepMs=30011 txMs=30040 reopened=False scanId=9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d offline=True traceId=00-t1-00
      SCAN TX LOST step=photo-queue stepMs=30008 txMs=30100 reopened=False scanId=none offline=False traceId=00-t2-00
      SCAN COMMIT NOT SENT commitMs=0 txMs=30110 reopened=False scanId=none offline=False traceId=00-t2-00
      SCAN COMMIT UNCERTAIN commitMs=30001 txMs=30010 scanId=00000000-0000-0000-0000-000000000000 offline=False traceId=00-t3-00
EOF
run_watchdog
alerted "Skan: son 15 dəqiqədə 3 skan baza tərəfindən təsdiqlənmədi (nəticəsi bilinməyən, yazılmış ola bilər: 1; COMMIT-i göndərilməyən, bu cəhd heç nə yazmayıb: 1; tranzaksiyası COMMIT-dən əvvəl itən, bu cəhd heç nə yazmayıb: 1)" \
  && t_ok || t_no "a lost transaction on its own is unconfirmed; lines are counted per scan, else per request"

# reopened=True: EF Core went on outside the scan's transaction, where a save commits on its own — so the scan may have
# been written after all, whatever its line is called. A lost transaction noticed at the photo and then again, reopened,
# before the scan ended is one scan, uncertain; a NOT SENT that says reopened=True is uncertain too.
new_sandbox
cat >>"$T/logs" <<'EOF2'
      SCAN TX LOST step=photo-queue stepMs=30011 txMs=30040 reopened=False scanId=7e6d5c4b-3a29-4817-9f6e-5d4c3b2a1908 offline=False traceId=00-r1-00
      SCAN TX LOST step=before-commit txMs=30090 reopened=True scanId=7e6d5c4b-3a29-4817-9f6e-5d4c3b2a1908 offline=False traceId=00-r1-00
      SCAN COMMIT NOT SENT commitMs=0 txMs=30110 reopened=True scanId=none offline=False traceId=00-r2-00
      SCAN TX LOST step=before-commit txMs=30020 reopened=False scanId=none offline=True traceId=00-r3-00
EOF2
run_watchdog
alerted "Skan: son 15 dəqiqədə 3 skan baza tərəfindən təsdiqlənmədi (nəticəsi bilinməyən, yazılmış ola bilər: 2; COMMIT-i göndərilməyən, bu cəhd heç nə yazmayıb: 0; tranzaksiyası COMMIT-dən əvvəl itən, bu cəhd heç nə yazmayıb: 1)" \
  && t_ok || t_no "a scan whose transaction EF Core gave up (reopened=True) is counted as possibly written"

# ─── slow COMMITs: three in 15 minutes ───────────────────────────────────────────────────────────────
new_sandbox
echo "      SCAN SLOW COMMIT commitMs=1450 txMs=1490 scanId=none offline=False traceId=00-s1-00" >>"$T/logs"
echo "      SCAN SLOW COMMIT commitMs=1300 txMs=1350 scanId=2c3d4e5f-6a7b-4c8d-9e0f-1a2b3c4d5e6f offline=True traceId=00-s2-00" >>"$T/logs"
echo "      SCAN SLOW COMMIT commitMs=1300 txMs=1350 scanId=2c3d4e5f-6a7b-4c8d-9e0f-1a2b3c4d5e6f offline=True traceId=00-s2-00" >>"$T/logs"
run_watchdog
alerted "COMMIT-i 1 saniyədən çox çəkdi" && t_no "two slow commits (one of them logged twice) are not yet a message" || t_ok
at 12:01
echo "      SCAN SLOW COMMIT commitMs=2100 txMs=2150 scanId=none offline=False traceId=00-s3-00" >>"$T/logs"
run_watchdog
alerted "🔴 QRLog [test] Skan: son 15 dəqiqədə 3 skanın COMMIT-i 1 saniyədən çox çəkdi — baza yavaş yazır (disk?)" && t_ok \
  || t_no "a third slow commit in 15 minutes is reported"
alerted "təsdiqlənmədi" && t_no "a slow commit is not an unconfirmed scan" || t_ok
# One of the three ages out of the window: still slow, not over. Cleared at zero, or a rate hovering at the threshold
# would send an alarm and an all-clear every few minutes.
grep -v 'traceId=00-s1-00' "$T/logs" >"$T/logs.next"; mv "$T/logs.next" "$T/logs"
at 12:05
run_watchdog
cleared "Skan: son 15 dəqiqədə 1 saniyədən çox çəkən COMMIT yoxdur" && t_no "two slow commits left do not end the alarm" || t_ok
expect_eq "$(alerts_with "COMMIT-i 1 saniyədən çox çəkdi")" "1" "nor do they raise it again"
: >"$T/logs"
at 12:20
run_watchdog
cleared "Skan: son 15 dəqiqədə 1 saniyədən çox çəkən COMMIT yoxdur" && t_ok || t_no "no slow commit left in the window is reported"

# ─── scans answered «busy»: five in 15 minutes ───────────────────────────────────────────────────────
# The same tap answered busy twice — live, then from the phone's queue — is one scan.
new_sandbox
cat >>"$T/logs" <<'EOF'
      SCAN BUSY reason=advisory-lock elapsedMs=8004 scanId=3e4f5a6b-7c8d-4e9f-8a0b-1c2d3e4f5a6b offline=False traceId=00-b1-00
      SCAN BUSY reason=advisory-lock elapsedMs=8003 scanId=3e4f5a6b-7c8d-4e9f-8a0b-1c2d3e4f5a6b offline=True traceId=00-b2-00
      SCAN BUSY reason=advisory-lock elapsedMs=8010 scanId=4f5a6b7c-8d9e-4f0a-9b1c-2d3e4f5a6b7c offline=False traceId=00-b3-00
      SCAN BUSY reason=lock-timeout elapsedMs=8120 scanId=5a6b7c8d-9e0f-4a1b-8c2d-3e4f5a6b7c8d offline=True traceId=00-b4-00
      Npgsql.PostgresException (0x80004005): 55P03: canceling statement due to lock timeout
      SCAN BUSY reason=pool elapsedMs=15 scanId=none offline=False traceId=00-b5-00
EOF
run_watchdog
alerted "«məşğul» (503)" && t_no "four busy scans are not yet a message" || t_ok
at 12:01
echo "      SCAN BUSY reason=advisory-lock elapsedMs=8002 scanId=6b7c8d9e-0f1a-4b2c-9d3e-4f5a6b7c8d9e offline=False traceId=00-b6-00" >>"$T/logs"
run_watchdog
alerted "🔴 QRLog [test] Skan: son 15 dəqiqədə 5 skana «məşğul» (503) cavabı verildi (eyni işçinin başqa skanını 8 s gözləyən: 3; baza kilidini gözləyən: 1; boş bağlantı tapmayan: 1; yazmağa başlamadan bazaya bağlantısı kəsilən: 0)" \
  && t_ok || t_no "a fifth busy scan in 15 minutes is reported, by reason"
grep -qE '[0-9a-f]{8}-[0-9a-f]{4}-' "$T/alerts" && t_no "no scan id goes into a busy message" || t_ok
expect_eq "$(restarts)" "0" "busy scans are not a reason to restart the API"
at 12:05
run_watchdog
expect_eq "$(alerts_with "«məşğul» (503)")" "1" "busy scans are not reported on every run"
grep -v 'traceId=00-b6-00' "$T/logs" >"$T/logs.next"; mv "$T/logs.next" "$T/logs"
at 12:10
run_watchdog
cleared "Skan: son 15 dəqiqədə «məşğul» (503) cavabı verilməyib" && t_no "four busy scans left do not end the alarm" || t_ok
expect_eq "$(alerts_with "«məşğul» (503)")" "1" "nor do they raise it again"
: >"$T/logs"
at 12:20
run_watchdog
cleared "Skan: son 15 dəqiqədə «məşğul» (503) cavabı verilməyib" && t_ok || t_no "no busy answer left in the window is reported"

# A scan whose database connection went with nothing of it written is answered «busy» too (Mərhələ 3). Where its
# transaction had begun it has already left a TX LOST or NOT SENT line, and it is counted there alone — the same
# attempt, never twice. One whose connection went before its transaction began has no other line: it is counted busy,
# under a count of its own. A phone that hung up (SCAN CANCELLED) is no answer of ours, and is not counted at all.
new_sandbox
cat >>"$T/logs" <<'EOF'
2026-12-28T04:00:00.100Z warn: AttendanceQR.Api.Controllers.AttendanceController[0]
      SCAN TX LOST step=before-commit txMs=40 reopened=False scanId=8c9d0e1f-2a3b-4c4d-9e5f-6a7b8c9d0e1f offline=False traceId=00-c1-00
2026-12-28T04:00:00.105Z warn: AttendanceQR.Api.Controllers.AttendanceController[0]
      SCAN BUSY reason=connection-lost step=before-commit elapsedMs=45 scanId=8c9d0e1f-2a3b-4c4d-9e5f-6a7b8c9d0e1f offline=False traceId=00-c1-00
      AttendanceQR.Api.ScanTransactionLostException: The scan's transaction ended with its connection; nothing of it is written on another one.
      SCAN TX LOST step=photo-queue stepMs=30011 txMs=30040 reopened=False scanId=9d0e1f2a-3b4c-4d5e-8f6a-7b8c9d0e1f2a offline=True traceId=00-c2-00
      SCAN COMMIT NOT SENT commitMs=0 txMs=30052 reopened=False scanId=9d0e1f2a-3b4c-4d5e-8f6a-7b8c9d0e1f2a offline=True traceId=00-c2-00
      SCAN BUSY reason=connection-lost step=commit elapsedMs=30060 scanId=9d0e1f2a-3b4c-4d5e-8f6a-7b8c9d0e1f2a offline=True traceId=00-c2-00
      SCAN BUSY reason=connection-lost step=begin elapsedMs=12 scanId=0e1f2a3b-4c5d-4e6f-9a7b-8c9d0e1f2a3b offline=False traceId=00-c3-00
      Npgsql.NpgsqlException (0x80004005): Failed to connect to 127.0.0.1:5432
      SCAN BUSY reason=connection-lost step=begin elapsedMs=10 scanId=none offline=False traceId=00-c4-00
      SCAN CANCELLED step=begin elapsedMs=8 scanId=1f2a3b4c-5d6e-4f7a-8b8c-9d0e1f2a3b4c offline=False traceId=00-c5-00
      SCAN CANCELLED step=before-commit elapsedMs=90 scanId=2a3b4c5d-6e7f-4a8b-9c9d-0e1f2a3b4c5d offline=True traceId=00-c6-00
EOF
run_watchdog
alerted "🔴 QRLog [test] Skan: son 15 dəqiqədə 2 skan baza tərəfindən təsdiqlənmədi (nəticəsi bilinməyən, yazılmış ola bilər: 0; COMMIT-i göndərilməyən, bu cəhd heç nə yazmayıb: 1; tranzaksiyası COMMIT-dən əvvəl itən, bu cəhd heç nə yazmayıb: 1)" \
  && t_ok || t_no "a scan answered busy for its lost connection still raises the unconfirmed-scan alarm, counted once"
alerted "«məşğul» (503)" && t_no "two scans whose connection went before their transaction began are not yet a busy burst" || t_ok
alerted "unhandled exceptions" && t_no "a scan answered busy is no unhandled exception" || t_ok
# Five scans answered busy in all: the tap whose connection went at its begin sent again from the queue (one scan), a tap
# answered busy for the person's lock and then for its lost connection (one scan, under the lock), one more lost
# connection, one pool — and the two counted under the unconfirmed alarm above not counted again here.
at 12:01
cat >>"$T/logs" <<'EOF'
      SCAN BUSY reason=connection-lost step=begin elapsedMs=11 scanId=0e1f2a3b-4c5d-4e6f-9a7b-8c9d0e1f2a3b offline=True traceId=00-c7-00
      SCAN BUSY reason=advisory-lock elapsedMs=8004 scanId=3b4c5d6e-7f8a-4b9c-8d0e-1f2a3b4c5d6e offline=False traceId=00-c8-00
      SCAN BUSY reason=connection-lost step=begin elapsedMs=9 scanId=3b4c5d6e-7f8a-4b9c-8d0e-1f2a3b4c5d6e offline=True traceId=00-c9-00
      SCAN BUSY reason=connection-lost step=begin elapsedMs=14 scanId=4c5d6e7f-8a9b-4c0d-9e1f-2a3b4c5d6e7f offline=False traceId=00-c10-00
      SCAN BUSY reason=pool elapsedMs=15 scanId=5d6e7f8a-9b0c-4d1e-8f2a-3b4c5d6e7f8a offline=False traceId=00-c11-00
EOF
run_watchdog
alerted "🔴 QRLog [test] Skan: son 15 dəqiqədə 5 skana «məşğul» (503) cavabı verildi (eyni işçinin başqa skanını 8 s gözləyən: 1; baza kilidini gözləyən: 0; boş bağlantı tapmayan: 1; yazmağa başlamadan bazaya bağlantısı kəsilən: 3)" \
  && t_ok || t_no "lost connections are counted busy apart, each scan once, and only where no other line counts them"
grep -qE '[0-9a-f]{8}-[0-9a-f]{4}-' "$T/alerts" && t_no "no scan id goes into a lost-connection message" || t_ok
expect_eq "$(alerts_with "skan baza tərəfindən təsdiqlənmədi")" "1" "the unconfirmed scans are not reported again with the busy ones"

# ─── a marker counts only where a message starts ─────────────────────────────────────────────────────
# A message that merely quotes somebody's text — an admin's name for a branch — raises nothing. The console's
# single-line layout, the message straight after the category, is read too.
new_sandbox
cat >>"$T/logs" <<'EOF'
2026-12-26T08:00:00.100Z warn: AttendanceQR.Api.Controllers.AdminLocationsController[0]
      Location 5f0e8a61-0c3f-4b7e-a1d9-7e4b2c6f8a03 (x SCAN COMMIT UNCERTAIN y): RequireGeofence True -> False
2026-12-26T08:00:00.200Z warn: AttendanceQR.Api.Controllers.AdminLocationsController[0]
      Location 5f0e8a61-0c3f-4b7e-a1d9-7e4b2c6f8a03 (SCAN BUSY reason=pool SCAN SLOW COMMIT x): RequireGeofence False -> True
EOF
run_watchdog
alerted "Skan:" && t_no "a branch named after a marker raises no alarm" || t_ok
echo "2026-12-26T08:00:01.000Z fail: AttendanceQR.Api.Controllers.AttendanceController[0] SCAN COMMIT UNCERTAIN commitMs=30001 txMs=30050 scanId=none offline=False traceId=00-l1-00" >>"$T/logs"
at 12:01
run_watchdog
alerted "Skan: son 15 dəqiqədə 1 skan baza tərəfindən təsdiqlənmədi (nəticəsi bilinməyən, yazılmış ola bilər: 1;" && t_ok \
  || t_no "a marker in the console's single-line layout is read"

# ─── a log that could not be read clears nothing ────────────────────────────────────────────────────
new_sandbox
echo "      SCAN COMMIT UNCERTAIN commitMs=30004 txMs=30120 scanId=7c8d9e0f-1a2b-4c3d-8e4f-5a6b7c8d9e0f offline=False traceId=00-u1-00" >>"$T/logs"
run_watchdog
alerted "son 15 dəqiqədə 1 skan baza tərəfindən təsdiqlənmədi" && t_ok || t_no "an unconfirmed scan is reported"
: >"$T/logs"
touch "$T/flags/HANG_logs"
at 12:01
run_watchdog
alerted "docker is not answering (docker logs gave no answer in 60 s)" && t_ok || t_no "a docker logs that hangs is reported"
cleared "Skan: son 15 dəqiqədə baza tərəfindən təsdiqlənməyən skan yoxdur" && t_no "a log that could not be read clears nothing" || t_ok
state_has scan-commit && t_ok || t_no "the unconfirmed scan's alarm stays raised while the log cannot be read"
rm -f "$T/flags/HANG_logs"
at 12:02
run_watchdog
cleared "Skan: son 15 dəqiqədə baza tərəfindən təsdiqlənməyən skan yoxdur" && t_ok || t_no "read again, the log clears it"

printf 'watchdog: %d passed, %d failed\n' "$pass" "$fail"
# Zero checks run is a broken suite, not a passing one.
(( pass > 0 && fail == 0 ))
