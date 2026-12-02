#!/usr/bin/env bash
# Restores a base backup into a new, empty data directory (D154), to the end of the WAL archive
# or to a moment, then lets the server promote itself when it gets there:
#
#   deploy/backup/restore.sh <base backup> <wal archive> <new data directory> ['2026-12-02 14:05:00+00']
#
# Then start PostgreSQL on the new directory (as its owner, the postgres user). It replays the
# archive up to the moment, stops before the first transaction that committed after it, and opens
# on a new timeline. Never point a restored server's own archive_command at the archive it was
# restored from; give it a new one before it takes writes.
set -euo pipefail

base="${1:?usage: restore.sh <base backup> <wal archive> <new data directory> [target time]}"
archive="${2:?usage: restore.sh <base backup> <wal archive> <new data directory> [target time]}"
data="${3:?usage: restore.sh <base backup> <wal archive> <new data directory> [target time]}"
target="${4:-}"

for file in base.tar.gz pg_wal.tar.gz backup_manifest; do
  if [ ! -f "$base/$file" ]; then
    echo "restore.sh: $base has no $file: is it a base backup from base-backup.sh?" >&2
    exit 2
  fi
done

if [ ! -d "$archive" ]; then
  echo "restore.sh: no WAL archive at $archive" >&2
  exit 2
fi

if [ -d "$data" ] && [ -n "$(ls -A "$data")" ]; then
  echo "restore.sh: $data isn't empty; restore only into a new directory" >&2
  exit 2
fi

mkdir -p "$data/pg_wal"
chmod 700 "$data"
tar -xzf "$base/base.tar.gz" -C "$data"
tar -xzf "$base/pg_wal.tar.gz" -C "$data/pg_wal"

{
  echo
  echo "# Added by deploy/backup/restore.sh on $(date -u +%Y-%m-%dT%H:%M:%SZ)."
  echo "restore_command = 'cp \"$archive/%f\" \"%p\"'"
  if [ -n "$target" ]; then
    echo "recovery_target_time = '$target'"
    echo "recovery_target_action = 'promote'"
  fi
} >> "$data/postgresql.auto.conf"
touch "$data/recovery.signal"

echo "restore.sh: $data holds the backup; start PostgreSQL on it to recover${target:+ to $target}"
