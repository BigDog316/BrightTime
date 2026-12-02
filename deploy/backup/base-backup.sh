#!/usr/bin/env bash
# A base backup of the whole cluster (D154), for point-in-time recovery together with the WAL
# archive. Run it on a schedule (nightly) as a role with REPLICATION, with the usual PG* settings
# (PGHOST, PGPORT, PGUSER) or as the postgres user on the database host:
#
#   deploy/backup/base-backup.sh /backups/base-2026-12-02
#
# The directory must not exist. It gets base.tar.gz, pg_wal.tar.gz (the WAL the backup itself
# needs, streamed while it runs) and backup_manifest, which pg_verifybackup then checks every file
# against. The server must already archive its WAL (archive_mode = on; see operations.md): a base
# backup restores to its own end on its own, but to any later moment only with the archive.
set -euo pipefail

dest="${1:?usage: base-backup.sh <new directory>}"
if [ -e "$dest" ]; then
  echo "base-backup.sh: $dest already exists" >&2
  exit 2
fi

started="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
pg_basebackup \
  --pgdata="$dest" \
  --format=tar \
  --gzip \
  --wal-method=stream \
  --checkpoint=fast \
  --manifest-checksums=SHA256 \
  --label="brighttime base backup $started" \
  --no-password

# Every file against the manifest's checksums. A tar backup's WAL can't be parsed in place, so
# that part is left to the restore, which replays it.
pg_verifybackup --no-parse-wal --exit-on-error --quiet "$dest"

echo "base-backup.sh: $dest taken at $started and verified"
