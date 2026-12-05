#!/usr/bin/env bash
# Clears Docker's build leftovers.
#
# Every deploy leaves roughly 700 MB of build cache behind. Nothing removes it, so it grows with each
# release until the disk fills — and a full disk stops Postgres accepting writes, which presents as
# "nobody can check in" with no obvious cause. One day of releases had already left 11 GB.
#
# Only cache older than a week goes: recent layers are what make the next deploy fast, and throwing
# them away would turn every build into a full rebuild.
set -euo pipefail

APP_DIR=/opt/attendanceqr
LOG="$APP_DIR/backups/prune.log"

exec >>"$LOG" 2>&1
echo "--- $(date -Is) prune start"

BEFORE=$(df --output=used / | tail -1)

# The containers' logs that deploys archive (ops/deploy-prod.sh): older than 30 days go, then the oldest until the
# rest fit in 1 GB, the newest always kept — the same rule the deploy applies, here so that it holds in a week with
# no deploy too. First, and on its own: a docker that fails below must not keep the age limit from holding
# (review of Faza 1.1, N10).
LOG_ARCHIVE=/var/log/qrlog/containers
LOG_KEEP_DAYS=30
LOG_KEEP_MB=1024
if [ -d "$LOG_ARCHIVE" ]; then
  find "$LOG_ARCHIVE" -maxdepth 1 -type f -name '*.log.gz*' -mmin +$((LOG_KEEP_DAYS * 1440)) -delete || true
  find "$LOG_ARCHIVE" -maxdepth 1 -type f -name '*.log.gz' -printf '%T@ %s %p\n' | sort -rn |
    awk -v cap=$((LOG_KEEP_MB * 1048576)) '{ total += $2 } NR > 1 && total > cap { sub(/^[^ ]+ [^ ]+ /, ""); print }' |
    while IFS= read -r old; do rm -f -- "$old"; done || true
  echo "container logs kept: $(find "$LOG_ARCHIVE" -maxdepth 1 -type f -name '*.log.gz' | wc -l) archives, $(du -sk "$LOG_ARCHIVE" | cut -f1) KB"
fi

# Each may fail — a busy daemon, a prune already running — without stopping the other or the summary below.
docker builder prune -af --filter 'until=168h' 2>&1 | tail -2 || echo "docker builder prune FAILED"
# Images no container references. Keeps the running ones; only superseded builds go.
docker image prune -af --filter 'until=168h' 2>&1 | tail -2 || echo "docker image prune FAILED"

AFTER=$(df --output=used / | tail -1)
echo "freed $(( (BEFORE - AFTER) / 1024 )) MB · disk now $(df -h / | tail -1 | awk '{print $5}') full"
echo "--- $(date -Is) prune done"
