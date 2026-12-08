#!/usr/bin/env bash
# B1.1 break-glass: a one-time «keçid kodu» for an operator who is locked out of the console (admin.qrlog.az). The code
# goes to the owner's own Telegram; this script never sees it and nothing here prints it. And the reverse tool: end every
# session of an operator.
#
#     sudo /opt/attendanceqr/ops/operator-unlock.sh <employee-id>
#     sudo /opt/attendanceqr/ops/operator-unlock.sh --revoke-sessions <employee-id>
#
# OFF BY DEFAULT. docker-compose.prod.yml sets OperatorUnlock__Enabled "false", and the command inside the container then
# refuses to make a code. It is turned on only by a release, after the owner's preconditions (the B1.1 plan, kept outside
# the repository). Ending sessions is not behind the switch: it opens nothing.
#
# What this script adds around the command — a record, not a lock: whoever has root can run the command without it.
#   - root and a terminal only: not cron, CI or the release path;
#   - the operator's name and role are shown, and the name must be typed back;
#   - a reason of at least 10 characters, handed to the command on stdin (never as an argument);
#   - who ran it (SUDO_USER) and from where (the SSH client's address) go with the command and into syslog
#     (logger -t qrlog-breakglass);
#   - a notice to the watchdog channel (ops/alert.sh) — never with the code.
#
# Exit codes are the command's: 0 done, 2 refused here or a bad request, 3 refused by the server (switched off, not an
# operator, a limit), 4 the code could not be delivered and was revoked.
set -uo pipefail
export LC_ALL=C

APP_DIR=/opt/attendanceqr
COMPOSE_FILE=docker-compose.prod.yml
readonly REQUIRED_EUID=0
readonly TAG=qrlog-breakglass
readonly UUID_RE='^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'

usage() {
  printf 'usage: %s <employee-id>\n       %s --revoke-sessions <employee-id>\n' "$0" "$0" >&2
  exit 2
}

refuse() {
  printf 'REFUSED: %s\n' "$*" >&2
  exit 2
}

# Both ends on a terminal: a person is at the keyboard.
have_terminal() { [[ -t 0 && -t 1 ]]; }

say_syslog() { logger -t "$TAG" -- "$*"; }

# The backend's own command, inside the running container — the container's configuration, its database, its bot.
backend_ops() {
  docker compose -f "$COMPOSE_FILE" exec -T backend dotnet AttendanceQR.Api.dll ops "$@"
}

# Lower case, one space between words, none at the ends — how the confirmation is compared.
fold_words() {
  printf '%s' "$1" | tr '[:upper:]' '[:lower:]' | tr -s '[:space:]' ' ' | sed -e 's/^ //' -e 's/ $//'
}

# An address as a chat message may carry it (B1.1 plan §4: no full IP in a message); syslog keeps it whole.
mask_ip() {
  if [[ "$1" =~ ^([0-9]+)\.([0-9]+)\.[0-9]+\.[0-9]+$ ]]; then
    printf '%s.%s.x.x' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  elif [[ "$1" == *:* ]]; then
    printf '%s:…' "${1%%:*}"
  else
    printf '%s' "$1"
  fi
}

main() {
  local mode=unlock id
  case "$#" in
    1) id=$1 ;;
    2) [[ "$1" == "--revoke-sessions" ]] || usage
       mode=revoke
       id=$2 ;;
    *) usage ;;
  esac
  [[ "$id" =~ $UUID_RE ]] || refuse "not an employee id (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx)"
  (( EUID == REQUIRED_EUID )) || refuse "must run as root (sudo)"
  have_terminal || refuse "needs a terminal: a person runs this, never cron, CI or a release"

  local by from
  by=${SUDO_USER:-$(id -un)}
  [[ "$by" =~ ^[A-Za-z_][A-Za-z0-9_.-]{0,31}$ ]] || refuse "cannot tell which account is running this"
  from=local
  if [[ -n "${SSH_CONNECTION:-}" ]]; then
    from=${SSH_CONNECTION%% *}
    [[ "$from" =~ ^[0-9A-Fa-f:.]{2,45}$ ]] || refuse "cannot read the SSH client's address"
  fi

  cd "$APP_DIR" || refuse "no $APP_DIR"

  # Whose account is this? Name and role only — the command prints no phone and no e-mail.
  local info name role confirm
  if ! info=$(backend_ops operator-show --employee "$id" </dev/null); then
    say_syslog "refused: operator-show failed employee=$id by=$by from=$from"
    refuse "this id is not an operator, or the backend did not answer"
  fi
  info=${info//$'\r'/}
  name=$(sed -n 's/^name=//p' <<<"$info" | head -n 1)
  role=$(sed -n 's/^role=//p' <<<"$info" | head -n 1)
  confirm=$(sed -n 's/^confirm=//p' <<<"$info" | head -n 1)
  [[ -n "$name" && -n "$confirm" ]] || refuse "the backend named nobody for this id"

  local action command
  if [[ "$mode" == revoke ]]; then
    action="END EVERY SESSION of"
    command=operator-revoke-sessions
  else
    action="send a break-glass code (to the owner's Telegram) for"
    command=operator-unlock
  fi
  printf '\nAbout to %s:\n    %s (%s)  %s\n\n' "$action" "$name" "$role" "$id"

  local reason typed
  IFS= read -r -p "Səbəb / reason (ən azı 10 simvol): " reason || refuse "no reason given"
  reason=$(printf '%s' "$reason" | tr -s '[:space:]' ' ' | sed -e 's/^ //' -e 's/ $//')
  (( ${#reason} >= 10 )) || refuse "a reason of at least 10 characters is required"
  IFS= read -r -p "Təsdiq üçün adı yazın / type the name to confirm ($confirm): " typed || refuse "not confirmed"
  if [[ "$(fold_words "$typed")" != "$confirm" ]]; then
    say_syslog "refused: name not confirmed command=$command employee=$id by=$by from=$from"
    refuse "the name does not match — nothing was done"
  fi

  say_syslog "start command=$command employee=$id by=$by from=$from reason=$reason"
  printf '%s\n' "$reason" | backend_ops "$command" --employee "$id" --by "$by" --from "$from"
  local rc=$?
  say_syslog "end command=$command employee=$id by=$by from=$from rc=$rc"

  # The watchdog channel hears of every run — the outcome, never a code (this script never has one).
  local outcome
  case "$rc" in
    0) if [[ "$mode" == revoke ]]; then outcome="sessiyalar bitirildi"; else outcome="kod sahibin Telegram-ına göndərildi"; fi ;;
    3) outcome="server rədd etdi (söndürülüb, operator deyil və ya limit)" ;;
    4) outcome="kod GÖNDƏRİLMƏDİ və ləğv edildi" ;;
    *) outcome="alınmadı (rc=$rc)" ;;
  esac
  if ! bash "$APP_DIR/ops/alert.sh" "🔐 Break-glass ($command): $name ($id) — $outcome. İcraçı: $by, $(mask_ip "$from")." >/dev/null 2>&1; then
    printf 'warning: the watchdog channel was not told (ops/alert.sh)\n' >&2
  fi
  exit "$rc"
}

main "$@"
