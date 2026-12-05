#!/usr/bin/env bash
# Tests for ops/deploy-prod.sh's failure paths, in a sandbox: a throwaway git remote and checkout, and
# stand-ins for docker, curl, date and sleep that record what the deploy did. No Docker, no network, no
# root — and nothing real is ever called: the copy under test points at the sandbox.
#
# The property every case checks: wherever a deploy stops, the checkout, the containers ("running")
# and the deploy record agree on one commit — the release if it is healthy, the previous one if not.
#
#     bash ops/tests/deploy-prod.test.sh
set -uo pipefail

here=$(cd "$(dirname "$0")/.." && pwd)
pass=0
fail=0
t_ok() { pass=$((pass + 1)); }
t_no() { fail=$((fail + 1)); printf 'FAIL: %s\n' "$*"; }
expect_eq() { if [[ "$1" == "$2" ]]; then t_ok; else t_no "$3 — expected [$2], got [$1]"; fi; }

export GIT_AUTHOR_NAME=test GIT_AUTHOR_EMAIL=test@example.invalid
export GIT_COMMITTER_NAME=test GIT_COMMITTER_EMAIL=test@example.invalid
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
real_date=$(command -v date)
real_flock=$(command -v flock || true)
real_df=$(command -v df)
sandboxes=()
trap 'rm -rf "${sandboxes[@]}"' EXIT

# A sandbox with main at C1, deployed and running.
new_sandbox() {
  T=$(mktemp -d)
  sandboxes+=("$T")
  mkdir -p "$T/bin" "$T/flags" "$T/state"
  : >"$T/events"

  # docker logs answers with what the container runs (the commit, or caddy's Caddyfile), notes whether the watchdog
  # marker was fresh, and then ages it 30 minutes — so a deploy that does not touch it again shows. The database's
  # compose config hash is h1 both running and in the release, and the image it runs (sha256:a) is still what its tag
  # names, unless $T/db-hash-running, $T/db-hash-new or $T/db-image-now say otherwise.
  cat >"$T/bin/docker" <<EOF
#!/usr/bin/env bash
T="$T"
echo "docker \$*" >>"\$T/events"
case "\$1" in
  run)
    for a in "\$@"; do case "\$a" in *:/etc/caddy/Caddyfile:ro) f=\${a%%:/etc/caddy/Caddyfile:ro} ;; esac; done
    grep -q INVALID "\$f" && exit 1
    exit 0 ;;
  logs)
    if [[ -n "\$(find "\$T/app/backups/.deploying" -mmin -1 2>/dev/null)" ]]; then echo fresh >>"\$T/marker"; else echo stale >>"\$T/marker"; fi
    touch -d '30 minutes ago' "\$T/app/backups/.deploying" 2>/dev/null
    [[ -e "\$T/flags/LOGS_FAIL" ]] && { echo "Error: no logs" >&2; exit 1; }
    case "\${*: -1}" in
      attendanceqr-caddy-1) echo "2026-12-05T08:00:00Z caddy serving \$(cat "\$T/caddy-running")" ;;
      attendanceqr-db-1) echo "2026-12-05T08:00:00Z postgres ready" ;;
      *) echo "2026-12-05T08:00:00Z \${*: -1} running \$(cat "\$T/running")" ;;
    esac
    exit 0 ;;
  inspect)
    echo "\$(cat "\$T/db-hash-running" 2>/dev/null || echo h1) postgres:16-alpine sha256:a"
    exit 0 ;;
  image)
    cat "\$T/db-image-now" 2>/dev/null || echo sha256:a
    exit 0 ;;
  compose)
    shift; [[ "\$1" == -f ]] && shift 2
    case "\$1" in
      config)
        echo "db \$(cat "\$T/db-hash-new" 2>/dev/null || echo h1)"
        exit 0 ;;
      build)
        [[ -e BUILD_FAILS ]] && exit 1
        echo "built \$(git rev-parse HEAD)" >>"\$T/events"; exit 0 ;;
      up)
        if [[ " \$* " == *" caddy "* ]]; then cp Caddyfile "\$T/caddy-running"; echo "caddy recreated" >>"\$T/events"; exit 0; fi
        git rev-parse HEAD >"\$T/running"
        echo "started \$(git rev-parse HEAD)" >>"\$T/events"
        if [[ -e "\$T/flags/KILL_ON_UP" ]]; then rm -f "\$T/flags/KILL_ON_UP"; kill -TERM "\$PPID"; exit 1; fi
        [[ -e UP_FAILS ]] && exit 1
        exit 0 ;;
    esac ;;
esac
exit 0
EOF
  cat >"$T/bin/curl" <<EOF
#!/usr/bin/env bash
T="$T"
[[ -e "\$T/flags/ALL_UNHEALTHY" ]] && exit 22
git -C "\$T/app" cat-file -e "\$(cat "\$T/running"):UNHEALTHY" 2>/dev/null && exit 22
grep -q EDGE_BROKEN "\$T/caddy-running" 2>/dev/null && exit 22
exit 0
EOF
  # Baku time from \$T/clock, one line per reading (the last one repeats); noon by default.
  cat >"$T/bin/date" <<EOF
#!/usr/bin/env bash
T="$T"
reading="12 00 +0400"
if [[ -s "\$T/clock" ]]; then
  reading=\$(head -n 1 "\$T/clock")
  if (( \$(wc -l <"\$T/clock") > 1 )); then tail -n +2 "\$T/clock" >"\$T/clock.next"; mv "\$T/clock.next" "\$T/clock"; fi
fi
case "\${1-}" in
  "+%H %M %z") echo "\$reading" ;;
  "+%H:%M") set -- \$reading; echo "\$1:\$2" ;;
  *) exec "$real_date" "\$@" ;;
esac
EOF
  printf '#!/usr/bin/env bash\nexit 0\n' >"$T/bin/sleep"
  [[ -n "$real_flock" ]] || printf '#!/usr/bin/env bash\nexit 0\n' >"$T/bin/flock"
  # df says what it really sees, unless $T/free-kb says how little is free.
  cat >"$T/bin/df" <<EOF
#!/usr/bin/env bash
if [[ -f "$T/free-kb" ]]; then
  printf 'Filesystem 1024-blocks Used Available Capacity Mounted on\nfs 100000000 99000000 %s 99%% /\n' "\$(cat "$T/free-kb")"
  exit 0
fi
exec "$real_df" "\$@"
EOF
  chmod +x "$T/bin/"*

  sed -e "s#^APP_DIR=/opt/attendanceqr\$#APP_DIR=$T/app#" \
      -e "s#^RECORD_DIR=/var/lib/qrlog-deploy\$#RECORD_DIR=$T/state#" \
      -e "s#^LOG_ARCHIVE=/var/log/qrlog/containers\$#LOG_ARCHIVE=$T/logs#" \
      "$here/deploy-prod.sh" >"$T/deploy-prod.sh"
  grep -qx "APP_DIR=$T/app" "$T/deploy-prod.sh" && grep -qx "RECORD_DIR=$T/state" "$T/deploy-prod.sh" \
    && grep -qx "LOG_ARCHIVE=$T/logs" "$T/deploy-prod.sh" \
    || { t_no "the sandbox could not point deploy-prod.sh at itself"; return 1; }

  git init -q --bare -b main "$T/remote.git"
  git init -q -b main "$T/work"
  git -C "$T/work" remote add origin "$T/remote.git"
  mkdir -p "$T/work/ops"
  cat >"$T/work/ops/backup.sh" <<EOF
#!/usr/bin/env bash
echo "backup at \$(git rev-parse HEAD)" >>"$T/events"
[[ -e "$T/flags/BACKUP_FAILS" ]] && exit 1
exit 0
EOF
  echo "services: {}" >"$T/work/docker-compose.prod.yml"
  echo "ok v1" >"$T/work/Caddyfile"
  echo v1 >"$T/work/app.txt"
  git -C "$T/work" add --chmod=+x ops/backup.sh
  git -C "$T/work" add docker-compose.prod.yml Caddyfile app.txt
  C1=$(commit_push "v1")
  git clone -q "$T/remote.git" "$T/app"
  echo "$C1" >"$T/state/deployed-commit"
  echo "$C1" >"$T/running"
  cp "$T/app/Caddyfile" "$T/caddy-running"
}

change() { printf '%s\n' "$2" >"$T/work/$1"; git -C "$T/work" add "$1"; }
commit_push() { git -C "$T/work" commit -q -m "$1" && git -C "$T/work" push -q origin main && git -C "$T/work" rev-parse HEAD; }

run_deploy() {
  (cd "$T" && env PATH="$T/bin:$PATH" "$@" bash "$T/deploy-prod.sh" >"$T/out" 2>&1)
  echo $?
}

head_of() { git -C "$T/app" rev-parse HEAD; }
record() { cat "$T/state/deployed-commit" 2>/dev/null; }
running() { cat "$T/running"; }
events_has() { grep -q -- "$1" "$T/events"; }
out_has() { grep -q -- "$1" "$T/out"; }
# Everything lands on one commit.
expect_on() {
  expect_eq "$(head_of)" "$1" "$2: checkout"
  expect_eq "$(running)" "$1" "$2: running containers"
  expect_eq "$(record)" "$1" "$2: deploy record"
}

# ─── a healthy release ──────────────────────────────────────────────────────────────────────────────
new_sandbox
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "a healthy release succeeds"
expect_on "$C2" "a healthy release"
out_has "DONE — deployed" && t_ok || t_no "a healthy release says DONE"
# The safety dump is taken while the checkout is still on the running commit.
events_has "backup at $C1" && t_ok || t_no "the backup runs before the checkout moves"
[[ $(grep -n "backup at" "$T/events" | cut -d: -f1) -lt $(grep -n "^built" "$T/events" | head -1 | cut -d: -f1) ]] \
  && t_ok || t_no "the backup runs before the build"
[[ ! -e "$T/app/backups/.deploying" ]] && t_ok || t_no "the watchdog marker is removed"

# ─── refusals before anything moves ─────────────────────────────────────────────────────────────────
new_sandbox
touch "$T/flags/BACKUP_FAILS"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a failed backup stops the deploy"
expect_on "$C1" "a failed backup"
events_has "compose" && t_no "a failed backup must not build or start anything" || t_ok

new_sandbox
change app.txt v2; C2=$(commit_push "v2")
change app.txt v3; commit_push "v3" >/dev/null
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a release refuses when main moved after approval"
expect_on "$C1" "main moved"
events_has "backup at" && t_no "main moved: nothing may run, not even the backup" || t_ok
out_has "main changed after release approval" && t_ok || t_no "main moved: says why"

new_sandbox
echo "08 00 +0400" >"$T/clock"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a release refuses in the morning peak"
expect_on "$C1" "the morning peak"
[[ -s "$T/events" ]] && t_no "the morning peak: nothing may run" || t_ok

new_sandbox
echo "17 59 +0400" >"$T/clock"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy)" "1" "a manual deploy refuses in the evening peak"
expect_eq "$(run_deploy FORCE=1)" "0" "a manual deploy may still be forced by a person at the server"
expect_on "$C2" "a forced manual deploy"

new_sandbox
echo "12 00 +0000" >"$T/clock"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a server that cannot tell Baku time refuses"
expect_on "$C1" "no Baku time"

new_sandbox
change Caddyfile "INVALID"; change app.txt v2; C2=$(commit_push "v2 with a broken Caddyfile")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "an invalid Caddyfile stops the deploy"
expect_on "$C1" "an invalid Caddyfile"
events_has "backup at" && t_no "an invalid Caddyfile: refused before the backup" || t_ok

# A tag named origin/main (pulled in by a plain `git pull`) must not decide what "main" is.
new_sandbox
change app.txt v2; C2=$(commit_push "v2")
git -C "$T/work" checkout -q -b side "$C1"
change app.txt side; SIDE=$(git -C "$T/work" commit -q -m side && git -C "$T/work" rev-parse HEAD)
git -C "$T/work" tag origin/main "$SIDE"
git -C "$T/work" push -q origin side refs/tags/origin/main
git -C "$T/app" fetch -q --tags origin
expect_eq "$(run_deploy EXPECTED_SHA="$SIDE")" "1" "a tag named origin/main cannot be deployed as main"
expect_on "$C1" "the origin/main tag, approved commit"
expect_eq "$(run_deploy)" "0" "with a tag named origin/main, a manual deploy still takes the branch"
expect_on "$C2" "the origin/main tag, manual deploy"

if [[ -n "$real_flock" ]]; then
  new_sandbox
  change app.txt v2; C2=$(commit_push "v2")
  flock "$T/app" sleep 5 &
  holder=$!
  sleep 0.5 2>/dev/null || command sleep 1
  expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a second deploy refuses while one holds the lock"
  expect_on "$C1" "the lock is held"
  kill "$holder" 2>/dev/null; wait "$holder" 2>/dev/null
fi

# ─── failures after the checkout moved: always back to C1, and agreeing about it ────────────────────
new_sandbox
change app.txt v2; touch "$T/work/BUILD_FAILS"; git -C "$T/work" add BUILD_FAILS; C2=$(commit_push "v2 does not build")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a failed build fails the deploy"
expect_on "$C1" "a failed build"
events_has "started" && t_no "a failed build: nothing may restart" || t_ok

new_sandbox
printf '12 00 +0400\n07 31 +0400\n' >"$T/clock"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a build that runs into the peak does not restart anything"
expect_on "$C1" "the build ran into the peak"
events_has "started" && t_no "the build ran into the peak: nothing may restart" || t_ok

new_sandbox
change app.txt v2; touch "$T/work/UNHEALTHY"; git -C "$T/work" add UNHEALTHY; C2=$(commit_push "v2 is unhealthy")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "an unhealthy release fails the deploy"
expect_on "$C1" "an unhealthy release, rolled back"
out_has "rolled back to" && t_ok || t_no "an unhealthy release says it rolled back"

new_sandbox
change app.txt v2; touch "$T/work/UP_FAILS"; git -C "$T/work" add UP_FAILS; C2=$(commit_push "v2 fails to start")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a failed start (half the containers recreated) fails the deploy"
expect_on "$C1" "a failed start, rolled back"

new_sandbox
touch "$T/flags/KILL_ON_UP"
change app.txt v2; C2=$(commit_push "v2")
# bash re-raises the signal after the exit trap, so the status is the signal's (143), not 1.
[[ "$(run_deploy EXPECTED_SHA="$C2")" != "0" ]] && t_ok || t_no "a deploy killed half-way must not report success"
expect_on "$C1" "a deploy killed half-way, rolled back by the exit trap"
out_has "STOPPED HALF-WAY" && t_ok || t_no "a deploy killed half-way says so"

new_sandbox
touch "$T/flags/ALL_UNHEALTHY"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a deploy whose rollback is also unhealthy fails"
expect_eq "$(head_of)" "$C1" "the rollback is also unhealthy: the checkout is back on C1"
expect_eq "$(record)" "unknown" "the rollback is also unhealthy: the record says nobody knows what serves"
out_has "ROLLBACK IS ALSO UNHEALTHY" && t_ok || t_no "the rollback is also unhealthy: says so"

# ─── the Caddyfile ──────────────────────────────────────────────────────────────────────────────────
new_sandbox
change Caddyfile "ok v2"; C2=$(commit_push "v2 Caddyfile")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "a valid Caddyfile change deploys"
expect_on "$C2" "a Caddyfile change"
expect_eq "$(cat "$T/caddy-running")" "ok v2" "the proxy runs the new Caddyfile"
[[ $(grep -n "^started" "$T/events" | head -1 | cut -d: -f1) -lt $(grep -n "caddy recreated" "$T/events" | cut -d: -f1) ]] \
  && t_ok || t_no "caddy is recreated only after the app is up"

new_sandbox
change Caddyfile "ok EDGE_BROKEN"; C2=$(commit_push "v2 Caddyfile breaks the edge")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a Caddyfile that breaks the edge fails the deploy"
expect_on "$C2" "the edge broke: the code stays"
expect_eq "$(cat "$T/caddy-running")" "ok v1" "the edge broke: the proxy is back on the old Caddyfile"
expect_eq "$(cat "$T/app/Caddyfile")" "ok v1" "the edge broke: the checkout shows the Caddyfile the proxy runs"

# ─── the outgoing containers' logs outlive them ─────────────────────────────────────────────────────
# The archive of container $1 from the containers that ran commit $2 (its first 7 characters).
archive_of() { find "$T/logs" -maxdepth 1 -name "$1-*-${2:0:7}.log.gz" 2>/dev/null | head -n 1; }
archives() { find "$T/logs" -maxdepth 1 -name "$1-*.log.gz" 2>/dev/null | wc -l | tr -d ' '; }
first_line() { grep -n -- "$1" "$T/events" | head -n 1 | cut -d: -f1; }
# Whether this filesystem keeps Unix modes at all (Windows' Git Bash does not; Linux CI does).
modes_work() {
  local f mode
  f=$(mktemp); chmod 600 "$f"; mode=$(stat -c %a "$f"); rm -f "$f"
  [[ "$mode" == 600 ]]
}

new_sandbox
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "a release whose outgoing logs are archived succeeds"
f=$(archive_of attendanceqr-backend-1 "$C1")
[[ -n "$f" ]] && t_ok || t_no "the outgoing backend's log is archived, named after the commit it ran"
expect_eq "$(gzip -dc "$f" 2>/dev/null)" "2026-12-05T08:00:00Z attendanceqr-backend-1 running $C1" \
  "the archive holds the outgoing backend's log"
[[ -n "$(archive_of attendanceqr-frontend-1 "$C1")" ]] && t_ok || t_no "the outgoing frontend's log is archived"
expect_eq "$(archives attendanceqr-caddy-1)" "0" "caddy is not recreated, so its log is left where it is"
expect_eq "$(archives attendanceqr-db-1)" "0" "the database is not recreated, so its log is left where it is"
a=$(first_line "docker logs --timestamps attendanceqr-backend-1"); b=$(first_line "^started")
[[ -n "$a" && -n "$b" && "$a" -lt "$b" ]] && t_ok || t_no "the logs are archived before the containers are recreated"
grep -q "docker logs --timestamps" "$T/events" && t_ok || t_no "the archive keeps Docker's timestamps"
expect_eq "$(grep -c fresh "$T/marker")" "2" "the watchdog's marker is touched again before each log"
grep -q stale "$T/marker" && t_no "no log is read under a marker the watchdog would already ignore" || t_ok
find "$T/logs" -name '*.part' | grep -q . && t_no "no partial archive is left behind" || t_ok
if modes_work; then
  expect_eq "$(stat -c %a "$T/logs")" "700" "the archive directory is root's alone"
  expect_eq "$(stat -c %a "$f")" "600" "an archive is root's alone"
fi

new_sandbox
change app.txt v2; touch "$T/work/UNHEALTHY"; git -C "$T/work" add UNHEALTHY; C2=$(commit_push "v2 is unhealthy")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "an unhealthy release fails the deploy"
expect_on "$C1" "an unhealthy release, its logs archived, rolled back"
expect_eq "$(gzip -dc "$(archive_of attendanceqr-backend-1 "$C2")" 2>/dev/null)" \
  "2026-12-05T08:00:00Z attendanceqr-backend-1 running $C2" "the failed release's log is archived before the rollback replaces it"
grep -qF -- "zcat $T/logs/attendanceqr-backend-1-*-${C2:0:7}.log.gz" "$T/out" && t_ok \
  || t_no "the rollback says where the failed release's log is"

# Archiving is never a reason for a deploy to fail, or for a rollback not to happen.
new_sandbox
touch "$T/flags/LOGS_FAIL"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "a log that cannot be read does not fail the deploy"
expect_on "$C2" "a log that cannot be read"
out_has "the log of attendanceqr-backend-1 could not be archived" && t_ok || t_no "a log that could not be archived is said"
expect_eq "$(find "$T/logs" -mindepth 1 | wc -l | tr -d ' ')" "0" "a log that could not be read leaves nothing behind"

new_sandbox
touch "$T/flags/LOGS_FAIL"
change app.txt v2; touch "$T/work/UNHEALTHY"; git -C "$T/work" add UNHEALTHY; C2=$(commit_push "v2 is unhealthy")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "an unhealthy release whose logs cannot be read still fails"
expect_on "$C1" "an unhealthy release whose logs cannot be read, rolled back all the same"

new_sandbox
: >"$T/logs"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "an archive directory that cannot be made does not fail the deploy"
expect_on "$C2" "no archive directory"
out_has "the outgoing logs were NOT archived" && t_ok || t_no "an archive directory that cannot be made is said"

# Caddy: archived before it is recreated — and the recreate is caddy's alone.
new_sandbox
change Caddyfile "ok v2"; C2=$(commit_push "v2 Caddyfile")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "a Caddyfile change deploys with caddy's log archived"
expect_eq "$(gzip -dc "$(archive_of attendanceqr-caddy-1 "$C1")" 2>/dev/null)" "2026-12-05T08:00:00Z caddy serving ok v1" \
  "caddy's log is archived before it is recreated"
events_has "up -d --no-deps --force-recreate caddy" && t_ok || t_no "the caddy recreate does not touch backend and frontend"

new_sandbox
change Caddyfile "ok EDGE_BROKEN"; C2=$(commit_push "v2 Caddyfile breaks the edge")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "1" "a Caddyfile that breaks the edge fails the deploy"
expect_eq "$(gzip -dc "$(archive_of attendanceqr-caddy-1 "$C2")" 2>/dev/null)" "2026-12-05T08:00:00Z caddy serving ok EDGE_BROKEN" \
  "the broken edge's log is archived before the proxy is put back"

# The database: archived only when the release's compose config for it differs from the one it runs with.
new_sandbox
echo h2 >"$T/db-hash-new"
change app.txt v2; C2=$(commit_push "v2 changes the database's compose config")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "a release that changes the database's config deploys"
[[ -n "$(archive_of attendanceqr-db-1 "$C1")" ]] && t_ok || t_no "a database the start will recreate has its log archived first"

# …or when its tag now names a newer image than the one it runs (someone pulled postgres:16-alpine): compose
# recreates it for that too.
new_sandbox
echo sha256:b >"$T/db-image-now"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "a deploy after a newer database image was pulled succeeds"
[[ -n "$(archive_of attendanceqr-db-1 "$C1")" ]] && t_ok || t_no "a database whose image changed has its log archived first"

# Never at the cost of the disk: under 2 GB free where the logs go, they are left, and the deploy goes on.
new_sandbox
echo 1048576 >"$T/free-kb"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "a disk short of space does not fail the deploy"
expect_on "$C2" "a disk short of space"
out_has "the outgoing logs were NOT archived: only 1024 MB free" && t_ok || t_no "the archive steps aside on a full disk, and says so"
expect_eq "$(archives attendanceqr-backend-1)" "0" "nothing is archived on a disk short of space"

# Retention: 30 days, then a size cap; the newest stays.
new_sandbox
mkdir -p "$T/logs"
old="$T/logs/attendanceqr-backend-1-20261020T060000Z-aaaaaaa.log.gz"
part="$T/logs/attendanceqr-frontend-1-20261020T060000Z-aaaaaaa.log.gz.part"
recent="$T/logs/attendanceqr-backend-1-20261201T060000Z-bbbbbbb.log.gz"
echo old | gzip >"$old"; touch -d '40 days ago' "$old"
: >"$part"; touch -d '40 days ago' "$part"
echo recent | gzip >"$recent"; touch -d '4 days ago' "$recent"
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "a deploy that prunes the archive succeeds"
[[ -e "$old" ]] && t_no "an archive older than 30 days is pruned" || t_ok
[[ -e "$part" ]] && t_no "a partial archive older than 30 days is pruned" || t_ok
[[ -e "$recent" ]] && t_ok || t_no "an archive from last week is kept"

new_sandbox
sed -i 's#^LOG_KEEP_MB=1024$#LOG_KEEP_MB=1#' "$T/deploy-prod.sh"
grep -qx 'LOG_KEEP_MB=1' "$T/deploy-prod.sh" || t_no "the sandbox could not lower the archive's size cap"
mkdir -p "$T/logs"
for d in 1 2 3; do
  head -c 409600 /dev/zero >"$T/logs/attendanceqr-backend-1-old$d.log.gz"
  touch -d "$d days ago" "$T/logs/attendanceqr-backend-1-old$d.log.gz"
done
change app.txt v2; C2=$(commit_push "v2")
expect_eq "$(run_deploy EXPECTED_SHA="$C2")" "0" "a deploy over the archive's size cap succeeds"
[[ -e "$T/logs/attendanceqr-backend-1-old1.log.gz" && -e "$T/logs/attendanceqr-backend-1-old2.log.gz" ]] \
  && t_ok || t_no "the newest archives that fit under the cap are kept"
[[ -e "$T/logs/attendanceqr-backend-1-old3.log.gz" ]] && t_no "the oldest archive past the cap is pruned" || t_ok
[[ -n "$(archive_of attendanceqr-backend-1 "$C1")" ]] && t_ok || t_no "this deploy's own archive is kept"

# ops/prune.sh applies the same limits every week, deploy or not — and whatever docker does: here every docker call
# fails, and the archive is pruned all the same.
P=$(mktemp -d)
sandboxes+=("$P")
mkdir -p "$P/bin" "$P/app/backups" "$P/logs"
printf '#!/usr/bin/env bash\necho "Error response from daemon: a prune operation is already running" >&2\nexit 1\n' >"$P/bin/docker"
cat >"$P/bin/df" <<'EOF'
#!/usr/bin/env bash
if [[ "$1" == --output=* ]]; then printf 'Used\n100\n'; else printf 'Filesystem Size Used Avail Use%% Mounted\nfs 10G 5G 5G 50%% /\n'; fi
EOF
chmod +x "$P/bin/"*
sed -e "s#^APP_DIR=/opt/attendanceqr\$#APP_DIR=$P/app#" -e "s#^LOG_ARCHIVE=/var/log/qrlog/containers\$#LOG_ARCHIVE=$P/logs#" \
  "$here/prune.sh" >"$P/prune.sh"
grep -qx "LOG_ARCHIVE=$P/logs" "$P/prune.sh" || t_no "the sandbox could not point prune.sh at itself"
echo old | gzip >"$P/logs/attendanceqr-caddy-1-20261020T060000Z-aaaaaaa.log.gz"
touch -d '31 days ago' "$P/logs/attendanceqr-caddy-1-20261020T060000Z-aaaaaaa.log.gz"
echo new | gzip >"$P/logs/attendanceqr-caddy-1-20261204T060000Z-bbbbbbb.log.gz"
(cd "$P" && env PATH="$P/bin:$PATH" bash "$P/prune.sh")
expect_eq "$?" "0" "prune.sh runs to its end even when docker fails"
grep -q "docker builder prune FAILED" "$P/app/backups/prune.log" && grep -q "docker image prune FAILED" "$P/app/backups/prune.log" \
  && t_ok || t_no "prune.sh says which docker prune failed"
[[ -e "$P/logs/attendanceqr-caddy-1-20261020T060000Z-aaaaaaa.log.gz" ]] && t_no "prune.sh prunes an archive past 30 days" || t_ok
[[ -e "$P/logs/attendanceqr-caddy-1-20261204T060000Z-bbbbbbb.log.gz" ]] && t_ok || t_no "prune.sh keeps a recent archive"
grep -q "container logs kept: 1 archives" "$P/app/backups/prune.log" && t_ok || t_no "prune.sh says what it kept"

printf 'deploy-prod: %d passed, %d failed\n' "$pass" "$fail"
(( pass > 0 && fail == 0 ))
