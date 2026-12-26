#!/usr/bin/env bash
# Tests for ops/operator-unlock.sh (B1.1 break-glass), in a sandbox: stand-ins for docker, logger and ops/alert.sh that
# record what the script did. No Docker, no root, no terminal — the copy under test points at the sandbox, and for the
# cases past the root and terminal checks those two checks are switched off in that copy only.
#
#     bash ops/tests/operator-unlock.test.sh
set -uo pipefail

here=$(cd "$(dirname "$0")/.." && pwd)
pass=0
fail=0
t_ok() { pass=$((pass + 1)); }
t_no() { fail=$((fail + 1)); printf 'FAIL: %s\n' "$*"; }
expect_eq() { if [[ "$1" == "$2" ]]; then t_ok; else t_no "$3 — expected [$2], got [$1]"; fi; }
has() { if grep -qF -- "$2" "$1"; then t_ok; else t_no "$3 — [$2] not found in $(basename "$1")"; fi; }
lacks() { if grep -qF -- "$2" "$1"; then t_no "$3 — [$2] found in $(basename "$1")"; else t_ok; fi; }

ID=0b11c0de-1234-4abc-8def-0123456789ab
REASON='Hücum: operator kilidlənib, sahib zəng etdi'
SHOW="docker compose -f docker-compose.prod.yml exec -T backend dotnet AttendanceQR.Api.dll ops operator-show --employee $ID"
UNLOCK="docker compose -f docker-compose.prod.yml exec -T backend dotnet AttendanceQR.Api.dll ops operator-unlock --employee $ID --by deploy --from 203.0.113.5"
REVOKE="docker compose -f docker-compose.prod.yml exec -T backend dotnet AttendanceQR.Api.dll ops operator-revoke-sessions --employee $ID --by deploy --from 203.0.113.5"
real_id=$(command -v id)
sandboxes=()
trap 'rm -rf "${sandboxes[@]}"' EXIT

new_sandbox() {
  T=$(mktemp -d)
  sandboxes+=("$T")
  mkdir -p "$T/bin" "$T/app/ops"
  : >"$T/events"

  # docker: the backend's ops commands. operator-show names the operator (or refuses, with $T/SHOW_FAILS); the two
  # commands keep their stdin, print a line that must never travel further, and exit with $T/rc (0 by default).
  cat >"$T/bin/docker" <<EOF
#!/usr/bin/env bash
printf 'docker %s\n' "\$*" >>"$T/events"
case " \$* " in
  *" ops operator-show "*)
    [[ -e "$T/SHOW_FAILS" ]] && { echo "REFUSED: this id is not an operator" >&2; exit 3; }
    printf 'name=Ruslan Əliyev\r\nrole=Tam səlahiyyət\r\nconfirm=ruslan eliyev\r\n'
    exit 0 ;;
  *" ops operator-unlock "*|*" ops operator-revoke-sessions "*)
    cat >"$T/stdin"
    echo "Operator: Ruslan Əliyev (Tam səlahiyyət)"
    echo "LEAK-CANARY-7Q4K"
    exit "\$(cat "$T/rc" 2>/dev/null || echo 0)" ;;
esac
exit 0
EOF
  cat >"$T/bin/logger" <<EOF
#!/usr/bin/env bash
printf 'logger %s\n' "\$*" >>"$T/events"
EOF
  cat >"$T/bin/id" <<EOF
#!/usr/bin/env bash
[[ "\${1-}" == "-un" ]] && { echo root; exit 0; }
exec "$real_id" "\$@"
EOF
  cat >"$T/app/ops/alert.sh" <<EOF
#!/usr/bin/env bash
printf 'alert %s\n' "\$*" >>"$T/events"
EOF
  chmod +x "$T/bin/"*

  sed -e "s#^APP_DIR=/opt/attendanceqr\$#APP_DIR=$T/app#" "$here/operator-unlock.sh" >"$T/operator-unlock.sh"
  grep -qx "APP_DIR=$T/app" "$T/operator-unlock.sh" || t_no "the sandbox could not point the script at itself"
}

# The copy under test runs as if by root at a terminal.
past_root_and_terminal() {
  sed -i -e "s/^readonly REQUIRED_EUID=0\$/readonly REQUIRED_EUID=$(id -u)/" \
         -e 's/^have_terminal() {.*}$/have_terminal() { true; }/' "$T/operator-unlock.sh"
  grep -qx "readonly REQUIRED_EUID=$(id -u)" "$T/operator-unlock.sh" && grep -qx 'have_terminal() { true; }' "$T/operator-unlock.sh" \
    || t_no "the sandbox could not switch the root and terminal checks off"
}

# run <stdin> [NAME=value ...] -- <arguments>; answers the exit code, keeps the output in $T/out and $T/err.
run() {
  local input=$1
  shift
  local envs=()
  while [[ $# -gt 0 && "$1" != "--" ]]; do envs+=("$1"); shift; done
  shift
  (cd "$T" && printf '%s' "$input" \
    | env -u SUDO_USER -u SSH_CONNECTION PATH="$T/bin:$PATH" "${envs[@]}" bash "$T/operator-unlock.sh" "$@" >"$T/out" 2>"$T/err")
  echo $?
}

line_of() { grep -nF -- "$1" "$T/events" | head -n 1 | cut -d: -f1; }
AS_DEPLOY=(SUDO_USER=deploy "SSH_CONNECTION=203.0.113.5 51514 198.51.100.2 22")

# ─── refusals before anything runs ──────────────────────────────────────────────────────────────────
new_sandbox
for args in "" "$ID $ID" "--revoke-sessions" "--revoke-sessions $ID extra" "--show-code $ID" "not-an-id" "${ID}x" "--revoke-sessions not-an-id"; do
  # shellcheck disable=SC2086
  expect_eq "$(run "" -- $args)" "2" "arguments [$args] are refused"
done
expect_eq "$(wc -l <"$T/events" | tr -d ' ')" "0" "bad arguments run nothing"

if [[ ${EUID:-$(id -u)} -ne 0 ]]; then
  new_sandbox
  expect_eq "$(run "$REASON"$'\nruslan eliyev\n' "${AS_DEPLOY[@]}" -- "$ID")" "2" "a non-root user is refused"
  has "$T/err" "must run as root" "a non-root user is told why"
  expect_eq "$(wc -l <"$T/events" | tr -d ' ')" "0" "a non-root user runs nothing"
fi

new_sandbox
sed -i -e "s/^readonly REQUIRED_EUID=0\$/readonly REQUIRED_EUID=$(id -u)/" "$T/operator-unlock.sh"
expect_eq "$(run "$REASON"$'\nruslan eliyev\n' "${AS_DEPLOY[@]}" -- "$ID")" "2" "no terminal (a pipe, cron, CI) is refused"
has "$T/err" "needs a terminal" "no terminal: says why"
expect_eq "$(wc -l <"$T/events" | tr -d ' ')" "0" "no terminal: nothing runs"

# ─── the way through ────────────────────────────────────────────────────────────────────────────────
new_sandbox
past_root_and_terminal
expect_eq "$(run "$REASON"$'\nruslan eliyev\n' "${AS_DEPLOY[@]}" -- "$ID")" "0" "a confirmed request goes through"
has "$T/events" "$SHOW" "the operator's name is asked of the backend"
has "$T/events" "$UNLOCK" "the command runs inside the backend container with exactly these arguments"
expect_eq "$(cat "$T/stdin")" "$REASON" "the reason reaches the command on stdin"
has "$T/events" "logger -t qrlog-breakglass -- start command=operator-unlock employee=$ID by=deploy from=203.0.113.5" "syslog hears who, from where"
has "$T/events" "reason=$REASON" "syslog keeps the reason"
has "$T/events" "logger -t qrlog-breakglass -- end command=operator-unlock employee=$ID by=deploy from=203.0.113.5 rc=0" "syslog hears the outcome"
has "$T/events" "alert 🔐 Break-glass (operator-unlock): Ruslan Əliyev ($ID) — kod sahibin Telegram-ına göndərildi. İcraçı: deploy, 203.0.x.x." "the watchdog channel is told, the address masked"
lacks "$T/events" "alert 🔐 Break-glass (operator-unlock): Ruslan Əliyev ($ID) — kod sahibin Telegram-ına göndərildi. İcraçı: deploy, 203.0.113.5" "no full address in the alert"
lacks "$T/events" "LEAK-CANARY-7Q4K" "nothing the command printed travels to syslog or the alert"
has "$T/out" "Ruslan Əliyev (Tam səlahiyyət)" "the operator's name and role are shown"
[[ $(line_of "logger -t qrlog-breakglass -- start") -lt $(line_of "$UNLOCK") ]] && t_ok || t_no "syslog is written before the command runs"
[[ $(line_of "$UNLOCK") -lt $(line_of "alert ") ]] && t_ok || t_no "the alert comes after the command"
expect_eq "$(grep -c "^docker " "$T/events")" "2" "exactly two backend calls: show, then the command"

# The name is compared without regard to case or spacing.
new_sandbox
past_root_and_terminal
expect_eq "$(run "$REASON"$'\n  Ruslan   ELIYEV \n' "${AS_DEPLOY[@]}" -- "$ID")" "0" "the name may be typed in any case and spacing"

# Without sudo and SSH: the account and «local».
new_sandbox
past_root_and_terminal
expect_eq "$(run "$REASON"$'\nruslan eliyev\n' -- "$ID")" "0" "run at the console as root"
has "$T/events" "ops operator-unlock --employee $ID --by root --from local" "root at the console is recorded as root, local"
has "$T/events" "İcraçı: root, local." "the alert names root at the console"

# ─── refusals after the name ────────────────────────────────────────────────────────────────────────
new_sandbox
past_root_and_terminal
expect_eq "$(run $'qısa\nruslan eliyev\n' "${AS_DEPLOY[@]}" -- "$ID")" "2" "a reason under 10 characters is refused"
lacks "$T/events" "ops operator-unlock" "a short reason runs no command"
lacks "$T/events" "alert " "a short reason sends no alert"

new_sandbox
past_root_and_terminal
expect_eq "$(run "$REASON"$'\nsomebody else\n' "${AS_DEPLOY[@]}" -- "$ID")" "2" "a name that does not match is refused"
lacks "$T/events" "ops operator-unlock" "a wrong name runs no command"
has "$T/events" "refused: name not confirmed command=operator-unlock employee=$ID by=deploy from=203.0.113.5" "a wrong name is in syslog"

new_sandbox
past_root_and_terminal
expect_eq "$(run "$REASON"$'\n' "${AS_DEPLOY[@]}" -- "$ID")" "2" "no confirmation at all is refused"
has "$T/err" "not confirmed" "no confirmation: says why"
lacks "$T/events" "ops operator-unlock" "no confirmation runs no command"

new_sandbox
past_root_and_terminal
touch "$T/SHOW_FAILS"
expect_eq "$(run "$REASON"$'\nruslan eliyev\n' "${AS_DEPLOY[@]}" -- "$ID")" "2" "an id that is no operator is refused"
lacks "$T/events" "ops operator-unlock" "no operator: no command"

new_sandbox
past_root_and_terminal
expect_eq "$(run "$REASON"$'\nruslan eliyev\n' SUDO_USER='x;id' -- "$ID")" "2" "an odd SUDO_USER is refused"
expect_eq "$(run "$REASON"$'\nruslan eliyev\n' SUDO_USER=deploy 'SSH_CONNECTION=$(id) 1 2 3' -- "$ID")" "2" "an odd SSH_CONNECTION is refused"
lacks "$T/events" "docker" "odd identities run nothing"

# ─── the command's own answer is passed on ──────────────────────────────────────────────────────────
new_sandbox
past_root_and_terminal
echo 4 >"$T/rc"
expect_eq "$(run "$REASON"$'\nruslan eliyev\n' "${AS_DEPLOY[@]}" -- "$ID")" "4" "a code that could not be delivered: exit 4"
has "$T/events" "kod GÖNDƏRİLMƏDİ və ləğv edildi" "the alert says it was not sent"
has "$T/events" "rc=4" "syslog has the outcome"

new_sandbox
past_root_and_terminal
echo 3 >"$T/rc"
expect_eq "$(run "$REASON"$'\nruslan eliyev\n' "${AS_DEPLOY[@]}" -- "$ID")" "3" "refused by the server (switched off): exit 3"
has "$T/events" "server rədd etdi" "the alert says the server refused"

# ─── ending the sessions ────────────────────────────────────────────────────────────────────────────
new_sandbox
past_root_and_terminal
expect_eq "$(run "$REASON"$'\nruslan eliyev\n' "${AS_DEPLOY[@]}" -- --revoke-sessions "$ID")" "0" "--revoke-sessions goes through"
has "$T/events" "$REVOKE" "the revocation runs with exactly these arguments"
lacks "$T/events" "ops operator-unlock" "a revocation makes no code"
expect_eq "$(cat "$T/stdin")" "$REASON" "the revocation's reason reaches the command on stdin"
has "$T/events" "sessiyalar bitirildi" "the alert says the sessions were ended"

printf '%d passed, %d failed\n' "$pass" "$fail"
# Zero checks run is a broken suite, not a passing one.
(( pass > 0 && fail == 0 ))
