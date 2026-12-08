#!/usr/bin/env bash
# Tests for ops/staging-autodeploy.sh, in a sandbox: a throwaway git remote with a `staging` branch, a
# stand-in production checkout holding the pinned compose files, the guard and staging's env file, the
# staging clone, and stand-ins for docker, date and alert.sh that record what the deploy did. No Docker,
# no network, no root (ops/tests/staging-isolation.test.sh is the one that starts real containers).
#
# The property every case checks: what runs on the production host, and what it is handed, is decided by
# the production checkout — its compose files, its guard and its staging env file — never by the branch. A
# branch that brings its own compose file, a symlink or an env file is refused, loudly, once; a
# configuration the guard refuses never starts; nothing is built during the scan peaks; and the network
# boundary is re-checked on every run.
#
#     bash ops/tests/staging-autodeploy.test.sh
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
sandboxes=()
trap 'rm -rf "${sandboxes[@]}"' EXIT

COMPOSE_V1='services: { stg-backend: { build: { context: . } } }'
LIMITS_V1='services: { stg-backend: { mem_limit: 1024m, cpus: "2.0" } }'

# What `docker compose config` renders for the sandbox: a configuration the guard accepts, or (bad_render)
# one it must refuse.
good_render() {
  cat >"$T/rendered.json" <<EOF
{"name": "qrlog-staging",
 "services": {"stg-backend": {"build": {"context": "$T/stg", "dockerfile": "src/AttendanceQR.Api/Dockerfile"},
   "container_name": "qrlog-stg-backend", "environment": {"Jwt__SigningKey": "STAGING_JWT_KEY"},
   "networks": {"default": {"aliases": ["backend"]}, "edge": null},
   "security_opt": ["no-new-privileges:true"], "mem_limit": "1073741824", "cpus": 2}},
 "networks": {"default": {"name": "qrlog-staging_default"}, "edge": {"name": "qrlog-staging_edge", "external": true}},
 "volumes": {}}
EOF
}
bad_render() { good_render; sed -i 's/"cpus": 2}/"cpus": 2, "privileged": true}/' "$T/rendered.json"; }

# A sandbox where staging is at S1, deployed, and the production checkout pins the same compose files,
# carries the guard, and holds staging's env file next to production's own .env.
new_sandbox() {
  T=$(mktemp -d)
  sandboxes+=("$T")
  mkdir -p "$T/bin" "$T/app/ops" "$T/app/backups"
  : >"$T/events"
  : >"$T/alerts"
  export FAKE_TIME="12 00 +0400"

  # Records every command. Networks answer from files; `compose config` prints the sandbox's rendered
  # configuration; `compose up` reads the env file it is given, so what a container would have been
  # handed is in the events too.
  cat >"$T/bin/docker" <<EOF
#!/usr/bin/env bash
echo "docker \$* (in \$PWD)" >>"$T/events"
if [ "\$1" = ps ]; then
  [ -e "$T/inspect-fails" ] && exit 1
  cat "$T/staging-containers"; exit 0
fi
if [ "\$1" = network ]; then
  case "\$2" in
    inspect)
      if [ "\$3" = "-f" ]; then
        [ -e "$T/inspect-fails" ] && exit 1
        cat "$T/members-\$5" 2>/dev/null; exit 0
      fi
      [ -e "$T/exists-\$3" ] ;;
    create) touch "$T/exists-\$3" ;;
    *) exit 0 ;;
  esac
  exit \$?
fi
if [ "\$1" = compose ]; then
  for a in "\$@"; do
    if [ "\$a" = config ]; then
      [ -e "$T/render-fails" ] && exit 1
      cat "$T/rendered.json"; exit 0
    fi
  done
  while [ \$# -gt 0 ]; do
    if [ "\$1" = "--env-file" ]; then echo "  env: \$(cat "\$2" 2>&1)" >>"$T/events"; fi
    shift
  done
fi
exit 0
EOF
  cat >"$T/bin/date" <<EOF
#!/usr/bin/env bash
if [ "\$*" = "+%H %M %z" ]; then echo "\$FAKE_TIME"; else exec /usr/bin/date "\$@"; fi
EOF
  cat >"$T/app/ops/alert.sh" <<EOF
#!/usr/bin/env bash
echo "\$*" >>"$T/alerts"
EOF
  chmod +x "$T/bin/docker" "$T/bin/date" "$T/app/ops/alert.sh"
  cp "$here/staging-compose-guard.py" "$T/app/ops/staging-compose-guard.py"
  touch "$T/exists-qrlog-staging_edge"
  # What `docker ps --filter label=com.docker.compose.project=qrlog-staging` answers: staging's containers.
  printf '%s\n' qrlog-stg-backend qrlog-stg-frontend qrlog-staging-stg-db-1 >"$T/staging-containers"
  good_render

  sed -e "s#^APP_DIR=/opt/attendanceqr\$#APP_DIR=$T/app#" \
      -e "s#^DIR=/opt/qrlog-staging\$#DIR=$T/stg#" \
      "$here/staging-autodeploy.sh" >"$T/staging-autodeploy.sh"
  grep -qx "APP_DIR=$T/app" "$T/staging-autodeploy.sh" && grep -qx "DIR=$T/stg" "$T/staging-autodeploy.sh" \
    || { t_no "the sandbox could not point staging-autodeploy.sh at itself"; return 1; }

  git init -q --bare -b staging "$T/remote.git"
  git init -q -b staging "$T/work"
  git -C "$T/work" remote add origin "$T/remote.git"
  echo "$COMPOSE_V1" >"$T/work/docker-compose.staging.yml"
  echo "$LIMITS_V1" >"$T/work/docker-compose.limits.staging.yml"
  echo v1 >"$T/work/app.txt"
  git -C "$T/work" add docker-compose.staging.yml docker-compose.limits.staging.yml app.txt
  S1=$(commit_push "v1")
  git clone -q -b staging "$T/remote.git" "$T/stg"
  echo "$COMPOSE_V1" >"$T/app/docker-compose.staging.yml"
  echo "$LIMITS_V1" >"$T/app/docker-compose.limits.staging.yml"
  echo "Jwt__SigningKey=STAGING_JWT_KEY" >"$T/app/.env.staging"
  echo "Jwt__SigningKey=PROD_JWT_KEY" >"$T/app/.env"
}

change() { printf '%s\n' "$2" >"$T/work/$1"; git -C "$T/work" add "$1"; }
commit_push() { git -C "$T/work" commit -q -m "$1" && git -C "$T/work" push -q origin staging && git -C "$T/work" rev-parse HEAD; }

run_deploy() {
  (cd "$T" && env PATH="$T/bin:$PATH" bash "$T/staging-autodeploy.sh" >"$T/out" 2>&1)
  echo $?
}

head_of() { git -C "$T/stg" rev-parse HEAD; }
log_has() { grep -q -- "$1" "$T/app/backups/staging-deploy.log"; }
log_count() { grep -c -- "$1" "$T/app/backups/staging-deploy.log" 2>/dev/null || true; }
alerts() { wc -l <"$T/alerts" | tr -d ' '; }
started() { grep -c 'docker compose .* up ' "$T/events" || true; }
composed() { grep -c 'docker compose ' "$T/events" || true; }

# ─── nothing new ────────────────────────────────────────────────────────────────────────────────────
new_sandbox
expect_eq "$(run_deploy)" "0" "nothing new: quiet success"
expect_eq "$(composed)" "0" "nothing new: compose never runs"
grep -q "docker network connect qrlog-staging_edge attendanceqr-caddy-1" "$T/events" && t_ok \
  || t_no "every run attaches Caddy to staging's edge network: $(cat "$T/events")"
grep -q "docker network create" "$T/events" && t_no "an existing edge network is not created again" || t_ok
expect_eq "$(alerts)" "0" "nothing new: no alert"

# The edge network is created when it is missing.
new_sandbox
rm "$T/exists-qrlog-staging_edge"
run_deploy >/dev/null
grep -q "docker network create qrlog-staging_edge" "$T/events" && t_ok || t_no "a missing edge network is created"

# ─── a code change deploys, with the PINNED compose files ───────────────────────────────────────────
new_sandbox
change app.txt v2; S2=$(commit_push "v2")
echo leftover >"$T/stg/leftover.txt"
expect_eq "$(run_deploy)" "0" "a code change deploys"
expect_eq "$(head_of)" "$S2" "a code change: the clone moves to the new commit"
expect_eq "$(started)" "1" "a code change: compose up runs once"
up=$(grep 'docker compose .* up ' "$T/events")
[[ "$up" == *"-f $T/app/docker-compose.staging.yml -f $T/app/docker-compose.limits.staging.yml "* ]] && t_ok \
  || t_no "the deploy uses the production checkout's compose files, not the branch's: $up"
[[ "$up" == *"--project-directory $T/stg "* ]] && t_ok \
  || t_no "the project directory is the staging clone, so build contexts are the branch's code"
[[ "$up" == *"-p qrlog-staging "* ]] && t_ok || t_no "the project name is pinned"
[[ "$up" == *"--env-file $T/app/.env.staging "* ]] && t_ok \
  || t_no "the env file comes from the production checkout: $up"
[[ "$up" == *"--remove-orphans"* ]] && t_ok || t_no "orphans of the staging project are removed"
grep -q "docker compose .* config --format json" "$T/events" && t_ok || t_no "the configuration is rendered and checked first"
grep -q "env: Jwt__SigningKey=STAGING_JWT_KEY" "$T/events" && t_ok || t_no "staging is handed staging's secrets"
[[ -e "$T/stg/leftover.txt" ]] && t_no "only what is committed is built: an untracked file is removed" || t_ok
expect_eq "$(alerts)" "0" "a code change: no alert"
expect_eq "$(git -C "$T/stg" config core.symlinks)" "false" "the clone checks symlinks out as plain files"
grep -q "PROD_JWT_KEY" "$T/events" "$T/out" "$T/app/backups/staging-deploy.log" \
  && t_no "production's secrets must not appear anywhere the deploy wrote" || t_ok

# ─── a branch that brings its own compose file is refused, once ─────────────────────────────────────
new_sandbox
change docker-compose.staging.yml "# a staging-only tweak
$COMPOSE_V1"
change app.txt v2; S2=$(commit_push "v2 with its own compose")
expect_eq "$(run_deploy)" "1" "a changed compose file is refused"
expect_eq "$(head_of)" "$S1" "refused: the clone stays on what is running"
expect_eq "$(composed)" "0" "refused: nothing may render, build or start"
expect_eq "$(alerts)" "1" "refused: one alert"
grep -q "REFUSED" "$T/alerts" && grep -q "docker-compose.staging.yml" "$T/alerts" && t_ok \
  || t_no "refused: the alert says what and why: $(cat "$T/alerts")"
log_has "REFUSED $S2" && t_ok || t_no "refused: the log names the commit"
expect_eq "$(run_deploy)" "1" "refused again two minutes later"
expect_eq "$(alerts)" "1" "refused again: no second alert for the same commit"
expect_eq "$(log_count "REFUSED")" "1" "refused again: logged once"
# The same change, shipped through the production checkout: now it deploys.
git -C "$T/stg" show "$S2:docker-compose.staging.yml" >"$T/app/docker-compose.staging.yml"
expect_eq "$(run_deploy)" "0" "once production carries the same compose file, staging deploys"
expect_eq "$(head_of)" "$S2" "after the production release: the clone moves"
[[ -e "$T/app/backups/.staging-refused" ]] && t_no "after the production release: the refusal is cleared" || t_ok

# The limits file is pinned the same way.
new_sandbox
change docker-compose.limits.staging.yml 'services: { stg-backend: { mem_limit: 64g } }'; commit_push "bigger" >/dev/null
expect_eq "$(run_deploy)" "1" "a changed limits file is refused"
grep -q "docker-compose.limits.staging.yml" "$T/alerts" && t_ok || t_no "the alert names the limits file"

# A newer refused commit after an older one alerts again.
new_sandbox
change docker-compose.staging.yml 'services: { a: { network_mode: host } }'; commit_push "a" >/dev/null
run_deploy >/dev/null
change docker-compose.staging.yml 'services: { b: { pid: host } }'; commit_push "b" >/dev/null
run_deploy >/dev/null
expect_eq "$(alerts)" "2" "a new refused commit alerts again"

# ─── a missing pinned copy, or a branch without the file, refuses too ───────────────────────────────
new_sandbox
rm "$T/app/docker-compose.staging.yml"
change app.txt v2; commit_push "v2" >/dev/null
expect_eq "$(run_deploy)" "1" "no pinned compose file: refused"
expect_eq "$(composed)" "0" "no pinned compose file: nothing may run"

new_sandbox
git -C "$T/work" rm -q docker-compose.staging.yml; commit_push "drop the compose file" >/dev/null
expect_eq "$(run_deploy)" "1" "a branch without the compose file: refused"
expect_eq "$(head_of)" "$S1" "a branch without the compose file: the clone stays"

# ─── the guard: a configuration that leaves the boundary never starts ───────────────────────────────
new_sandbox
bad_render
change app.txt v2; S2=$(commit_push "v2")
expect_eq "$(run_deploy)" "1" "a configuration the guard refuses: refused"
expect_eq "$(head_of)" "$S1" "guard refusal: the clone stays"
expect_eq "$(started)" "0" "guard refusal: nothing starts"
grep -q "isolation policy" "$T/alerts" && t_ok || t_no "guard refusal: the alert says why: $(cat "$T/alerts")"
log_has "privileged" && t_ok || t_no "guard refusal: the log names the problem"
grep -q "STAGING_JWT_KEY" "$T/app/backups/staging-deploy.log" "$T/alerts" \
  && t_no "guard refusal: no secret from the rendered configuration in the log or the alert" || t_ok
good_render
expect_eq "$(run_deploy)" "0" "a configuration the guard accepts deploys"

new_sandbox
touch "$T/render-fails"
change app.txt v2; commit_push "v2" >/dev/null
expect_eq "$(run_deploy)" "1" "compose files that do not render: refused"
expect_eq "$(started)" "0" "no render: nothing starts"

# env_file and include are refused in the pinned files themselves (env_file is inlined when rendered).
new_sandbox
pinned="services: { stg-backend: { env_file: [/opt/attendanceqr/.env] } }"
echo "$pinned" >"$T/app/docker-compose.staging.yml"
change docker-compose.staging.yml "$pinned"; commit_push "env_file" >/dev/null
expect_eq "$(run_deploy)" "1" "an env_file in the pinned compose file: refused"
expect_eq "$(started)" "0" "env_file: nothing starts"

# ─── a branch that links .env.staging to production's .env is refused ────────────────────────────────
new_sandbox
ln -s "$T/app/.env" "$T/work/.env.staging"
git -C "$T/work" add .env.staging
change app.txt v2; S2=$(commit_push "v2, and a link")
expect_eq "$(run_deploy)" "1" "a symlinked .env.staging: refused"
expect_eq "$(head_of)" "$S1" "a symlinked .env.staging: the clone stays on what is running"
[[ -L "$T/stg/.env.staging" ]] && t_no "a symlinked .env.staging: the link must never reach the clone" || t_ok
expect_eq "$(composed)" "0" "a symlinked .env.staging: nothing may render, build or start"
grep -q "symlink" "$T/alerts" && t_ok || t_no "a symlinked .env.staging: the alert says why: $(cat "$T/alerts")"
log_has "\.env\.staging" && t_ok || t_no "a symlinked .env.staging: the log names the link"
expect_eq "$(run_deploy)" "1" "a symlinked .env.staging: refused again"
expect_eq "$(alerts)" "1" "a symlinked .env.staging: one alert for the commit"
grep -q "PROD_JWT_KEY" "$T/events" "$T/out" "$T/app/backups/staging-deploy.log" \
  && t_no "production's secrets must not appear anywhere the deploy wrote" || t_ok

# Any symlink, wherever it is: `frontend` -> the production checkout would make it the build context.
new_sandbox
mkdir -p "$T/work/sub"
ln -s "$T/app" "$T/work/sub/frontend"
git -C "$T/work" add sub/frontend; commit_push "a link to the production checkout" >/dev/null
expect_eq "$(run_deploy)" "1" "a symlink anywhere in the tree: refused"
expect_eq "$(composed)" "0" "a symlink anywhere: nothing may run"
log_has "sub/frontend" && t_ok || t_no "a symlink anywhere: the log names it"

# A plain .env.staging committed to the branch is refused too: staging's secrets are not git's to hold.
new_sandbox
change .env.staging "Jwt__SigningKey=FROM_THE_BRANCH"; commit_push "commit an env file" >/dev/null
expect_eq "$(run_deploy)" "1" "a committed .env.staging: refused"
expect_eq "$(composed)" "0" "a committed .env.staging: nothing may run"
grep -q "\.env\.staging" "$T/alerts" && t_ok || t_no "a committed .env.staging: the alert says why"

# ─── no staging env file in the production checkout: refused, the clone left alone ──────────────────
new_sandbox
rm "$T/app/.env.staging"
change app.txt v2; S2=$(commit_push "v2")
expect_eq "$(run_deploy)" "1" "no staging env file: refused"
expect_eq "$(head_of)" "$S1" "no staging env file: the clone stays"
expect_eq "$(composed)" "0" "no staging env file: nothing may run"
grep -q "$T/app/.env.staging" "$T/alerts" && t_ok || t_no "no staging env file: the alert names the path: $(cat "$T/alerts")"
echo "Jwt__SigningKey=STAGING_JWT_KEY" >"$T/app/.env.staging"
expect_eq "$(run_deploy)" "0" "once the env file is in place, the same commit deploys"
expect_eq "$(head_of)" "$S2" "env file in place: the clone moves"

# ...and a link in its place is no env file at all.
new_sandbox
rm "$T/app/.env.staging"; ln -s "$T/app/.env" "$T/app/.env.staging"
change app.txt v2; commit_push "v2" >/dev/null
expect_eq "$(run_deploy)" "1" "a symlinked staging env file: refused"
expect_eq "$(composed)" "0" "a symlinked staging env file: nothing may run"

# ─── the scan peaks: nothing is built, the push deploys afterwards ──────────────────────────────────
new_sandbox
change app.txt v2; S2=$(commit_push "v2")
FAKE_TIME="08 05 +0400"
expect_eq "$(run_deploy)" "0" "a push during the morning peak: quiet"
expect_eq "$(head_of)" "$S1" "peak: the clone does not move"
expect_eq "$(started)" "0" "peak: nothing is built"
log_has "DEFERRED $S2" && t_ok || t_no "peak: the log says the push waits for the end of the peak"
run_deploy >/dev/null
expect_eq "$(log_count "DEFERRED")" "1" "peak: logged once"
FAKE_TIME="17 30 +0400"
run_deploy >/dev/null
expect_eq "$(started)" "0" "the evening peak waits too"
FAKE_TIME="19 00 +0400"
expect_eq "$(run_deploy)" "0" "after the peak: deploys"
expect_eq "$(head_of)" "$S2" "after the peak: the clone moves"
[[ -e "$T/app/backups/.staging-deferred" ]] && t_no "after the peak: the deferral is cleared" || t_ok

new_sandbox
change app.txt v2; commit_push "v2" >/dev/null
FAKE_TIME="12 00 +0000"
run_deploy >/dev/null
expect_eq "$(started)" "0" "a server that cannot tell Baku's time waits"
FAKE_TIME="09 30 +0400"
expect_eq "$(run_deploy)" "0" "09:30 is past the morning peak"
expect_eq "$(started)" "1" "09:30: deploys"

# ─── the network boundary is re-checked on every run ────────────────────────────────────────────────
# Staging's containers are the ones Compose labels with the project (staging-containers), not a name pattern.
new_sandbox
echo "attendanceqr-caddy-1 qrlog-stg-backend qrlog-stg-frontend " >"$T/members-qrlog-staging_edge"
echo "qrlog-stg-backend qrlog-stg-frontend qrlog-staging-stg-db-1 " >"$T/members-qrlog-staging_default"
echo "attendanceqr-db-1 attendanceqr-backend-1 attendanceqr-caddy-1 " >"$T/members-attendanceqr_default"
run_deploy >/dev/null
expect_eq "$(alerts)" "0" "Caddy and staging's own containers on the edge: fine"
echo "attendanceqr-caddy-1 qrlog-stg-backend attendanceqr-backend-1 " >"$T/members-qrlog-staging_edge"
run_deploy >/dev/null
expect_eq "$(alerts)" "1" "a production container on staging's edge: alerted"
grep -q "attendanceqr-backend-1@qrlog-staging_edge" "$T/alerts" && t_ok || t_no "the alert names it: $(cat "$T/alerts")"
run_deploy >/dev/null
expect_eq "$(alerts)" "1" "the same finding: alerted once"
echo "attendanceqr-caddy-1 qrlog-stg-backend " >"$T/members-qrlog-staging_edge"
echo "attendanceqr-db-1 qrlog-stg-backend " >"$T/members-attendanceqr_default"
run_deploy >/dev/null
expect_eq "$(alerts)" "2" "a staging container on production's network: alerted"
grep -q "qrlog-stg-backend@attendanceqr_default" "$T/alerts" && t_ok || t_no "the alert names it"
echo "attendanceqr-db-1 " >"$T/members-attendanceqr_default"
run_deploy >/dev/null
log_has "isolation restored" && t_ok || t_no "the log says when the boundary holds again"
# A container named like staging but not in staging's project is no part of staging.
echo "attendanceqr-caddy-1 qrlog-stg-impostor " >"$T/members-qrlog-staging_edge"
run_deploy >/dev/null
grep -q "qrlog-stg-impostor@qrlog-staging_edge" "$T/alerts" && t_ok || t_no "a look-alike name is not staging: $(cat "$T/alerts")"
echo "attendanceqr-caddy-1 " >"$T/members-qrlog-staging_edge"
# Something of production's on staging's own network would sit next to the branch's code.
echo "qrlog-stg-backend attendanceqr-db-1 " >"$T/members-qrlog-staging_default"
run_deploy >/dev/null
grep -q "attendanceqr-db-1@qrlog-staging_default" "$T/alerts" && t_ok || t_no "a foreign container on staging's own network: alerted"
echo "qrlog-stg-backend " >"$T/members-qrlog-staging_default"
# Docker not answering is not "fine".
touch "$T/inspect-fails"
run_deploy >/dev/null
grep -q "docker-could-not-be-asked" "$T/alerts" && t_ok || t_no "docker not answering: alerted as broken"
rm "$T/inspect-fails"

# While the boundary is broken, nothing is deployed; once it holds, the same push goes out.
new_sandbox
echo "attendanceqr-caddy-1 attendanceqr-backend-1 " >"$T/members-qrlog-staging_edge"
change app.txt v2; S2=$(commit_push "v2")
expect_eq "$(run_deploy)" "1" "a push while the boundary is broken: refused"
expect_eq "$(started)" "0" "broken boundary: nothing is built"
expect_eq "$(head_of)" "$S1" "broken boundary: the clone stays"
grep -q "network boundary" "$T/alerts" && t_ok || t_no "broken boundary: the refusal says why: $(cat "$T/alerts")"
echo "attendanceqr-caddy-1 " >"$T/members-qrlog-staging_edge"
expect_eq "$(run_deploy)" "0" "boundary restored: the push deploys"
expect_eq "$(head_of)" "$S2" "boundary restored: the clone moves"

# ─── what the branch writes reaches the log without control characters; the log is root's alone ─────
new_sandbox
change app.txt v2
git -C "$T/work" commit -q -m "$(printf 'title \033[31mred\033]0;owned\007 end')"
git -C "$T/work" push -q origin staging
run_deploy >/dev/null
expect_eq "$(started)" "1" "a commit with escape sequences in its subject still deploys"
grep -q $'\033' "$T/app/backups/staging-deploy.log" && t_no "no escape character reaches the log" || t_ok
log_has "title" && t_ok || t_no "the subject itself is still logged"
expect_eq "$(stat -c %a "$T/app/backups/staging-deploy.log")" "600" "the log the script creates is root's alone"
# ...while the clone stays readable: Docker copies these modes into the images, and the backend is not root.
expect_eq "$(stat -c %a "$T/stg/app.txt")" "644" "files git writes into the clone stay world-readable (umask 022)"

# env_file in a quoted spelling is refused too.
new_sandbox
pinned='services: { stg-backend: { "env_file": [/opt/attendanceqr/.env] } }'
echo "$pinned" >"$T/app/docker-compose.staging.yml"
change docker-compose.staging.yml "$pinned"; commit_push "quoted env_file" >/dev/null
expect_eq "$(run_deploy)" "1" "a quoted env_file in the pinned compose file: refused"
expect_eq "$(started)" "0" "quoted env_file: nothing starts"

# ─── one run at a time ──────────────────────────────────────────────────────────────────────────────
# A build outlasts the cron interval; a second run must leave the first one's clone and commit alone.
new_sandbox
change app.txt v2; commit_push "v2" >/dev/null
exec 8<"$T/stg"
flock -n 8 || t_no "the test could not take the lock"
expect_eq "$(run_deploy)" "0" "while another run holds the lock: quiet success"
expect_eq "$(head_of)" "$S1" "while another run holds the lock: the clone does not move"
[[ -s "$T/events" ]] && t_no "while another run holds the lock: nothing may run: $(cat "$T/events")" || t_ok
exec 8<&-
expect_eq "$(run_deploy)" "0" "after the lock is released, the next run deploys"

printf 'staging-autodeploy: %d passed, %d failed\n' "$pass" "$fail"
(( pass > 0 && fail == 0 ))
