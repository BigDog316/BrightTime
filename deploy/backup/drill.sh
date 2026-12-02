#!/usr/bin/env bash
# The restore drill (D154): proves a base backup and the WAL archive bring the database back, in a
# clean environment, exactly as it stood at a chosen moment. CI runs it on every push; run it by
# hand from the repository root (Docker and the .NET SDK needed):
#
#   deploy/backup/drill.sh
#
# 1. A source server archiving its WAL, seeded with the Kettle County tenant from db/schema.
# 2. A marker row, then a base backup (base-backup.sh, verified against its manifest).
# 3. A second marker, now only in the archive; the fingerprint of every table (fingerprint.sql);
#    the target moment.
# 4. After the target: a third marker and a change to a collection, which the restore must not
#    have, and which the fingerprint must see (the control). The WAL is switched and archived,
#    and the source is stopped: it's gone.
# 5. A clean server from the image alone, restored by restore.sh to the target, promoting itself.
# 6. The checks: the same fingerprint as the source's at the target; the first two markers and not
#    the third; a new timeline; row-level security on every module table, and the app role still
#    unable to bypass it; PostGIS working.
#
# Settings: DRILL_IMAGE (postgis/postgis:18-3.6), DRILL_PULL (missing; "never" to use only what
# Docker already has), DRILL_PORT (5441, the source's port on 127.0.0.1 for the seed).
set -euo pipefail
export MSYS_NO_PATHCONV=1

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
image="${DRILL_IMAGE:-postgis/postgis:18-3.6}"
pull="${DRILL_PULL:-missing}"
port="${DRILL_PORT:-5441}"
password="drill-only-not-a-secret"
database="brighttime_drill"
name="brighttime-drill-$$"
source="$name-source"
restored="$name-restored"
archive="$name-archive"
backups="$name-backups"
work="$(mktemp -d)"

cleanup() {
  docker rm -f "$source" "$restored" >/dev/null 2>&1 || true
  docker volume rm -f "$archive" "$backups" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

step() { printf '\n==> %s\n' "$*"; }
fail() { printf '\nDRILL FAILED: %s\n' "$*" >&2; exit 1; }

# Docker on Windows takes Windows paths; Git Bash has cygpath to make them.
host_path() { if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi; }

sql() {
  local container=$1
  shift
  docker exec -u postgres "$container" psql -X -q -v ON_ERROR_STOP=1 -d "$database" "$@"
}

value() { sql "$1" -tA -c "$2" | tr -d '\r'; }

# Ready over TCP: the image's first-boot server listens on its socket only.
wait_ready() {
  for _ in $(seq 1 120); do
    if docker exec "$1" pg_isready -q -h 127.0.0.1 -U postgres >/dev/null 2>&1; then
      return 0
    fi
    if [ "$(docker inspect -f '{{.State.Running}}' "$1")" != "true" ]; then
      docker logs "$1" >&2 || true
      fail "$1 stopped"
    fi
    sleep 1
  done
  docker logs "$1" >&2 || true
  fail "$1 didn't become ready"
}

scripts_into() {
  docker cp "$(host_path "$here")/." "$1:/drill/" >/dev/null
}

step "Volumes for the WAL archive and the backups"
docker volume create "$archive" >/dev/null
docker volume create "$backups" >/dev/null
docker run --rm --pull="$pull" -v "$archive:/archive" -v "$backups:/backups" --entrypoint chown "$image" postgres:postgres /archive /backups

step "The source, archiving every WAL segment"
docker run -d --name "$source" --pull="$pull" \
  -e POSTGRES_PASSWORD="$password" \
  -e POSTGRES_INITDB_ARGS="--locale=C.UTF-8 --encoding=UTF8" \
  -p "127.0.0.1:$port:5432" \
  -v "$archive:/archive" -v "$backups:/backups" \
  "$image" postgres \
  -c wal_level=replica \
  -c archive_mode=on \
  -c "archive_command=test ! -f /archive/%f && cp %p /archive/%f" \
  -c archive_timeout=60 >/dev/null
wait_ready "$source"
scripts_into "$source"

step "The Kettle County seed, built from db/schema"
(cd "$root" && dotnet run --project src/BrightTime.Seed -c Release -- \
  --connection "Host=127.0.0.1;Port=$port;Database=$database;Username=postgres;Password=$password;GSS Encryption Mode=Disable" \
  --recreate)

step "A marker, then the base backup"
sql "$source" -c "create schema drill;
                  create table drill.marker (name text primary key, written_at timestamptz not null default clock_timestamp());
                  insert into drill.marker (name) values ('before the backup');"
docker exec -u postgres "$source" bash /drill/base-backup.sh /backups/base

step "After the backup, before the target: a second marker, only in the archive"
sql "$source" -c "insert into drill.marker (name) values ('after the backup');"
sql "$source" -tA -F '|' -f /drill/fingerprint.sql | tr -d '\r' > "$work/source.txt"
target="$(value "$source" "select clock_timestamp()")"
tables="$(wc -l < "$work/source.txt" | tr -d ' ')"
rows="$(awk -F'|' '{ s += $2 } END { print s }' "$work/source.txt")"
echo "target: $target ($tables tables, $rows rows)"
sleep 2

step "After the target: what the restore must not have"
collection="$(value "$source" "select id from opportunity.collection order by id limit 1")"
[ -n "$collection" ] || fail "the seed has no collection to change"
sql "$source" -c "insert into drill.marker (name) values ('after the target');
                  update opportunity.collection set title = title || ' (after the target)' where id = '$collection';"
segment="$(value "$source" "select pg_walfile_name(pg_switch_wal())")"
for _ in $(seq 1 60); do
  archived="$(value "$source" "select coalesce(last_archived_wal, '') from pg_stat_archiver")"
  if [[ "$archived" > "$segment" || "$archived" == "$segment" ]]; then
    break
  fi
  sleep 1
done
[[ "$archived" > "$segment" || "$archived" == "$segment" ]] || fail "segment $segment was never archived (last: $archived)"
failed="$(value "$source" "select failed_count from pg_stat_archiver")"
[ "$failed" = "0" ] || fail "archive_command failed $failed times"
echo "archived through $archived"

# The control: the fingerprint sees the change after the target, so a match below means something.
sql "$source" -tA -F '|' -f /drill/fingerprint.sql | tr -d '' > "$work/after.txt"
diff -q "$work/source.txt" "$work/after.txt" >/dev/null && fail "the fingerprint doesn't see the change after the target"
{ diff "$work/source.txt" "$work/after.txt" || true; } | grep '^>' | cut -d'|' -f1 | sed 's/^> /changed after the target: /'

step "The source is lost"
docker stop "$source" >/dev/null

step "A clean server from the image alone, restored to the target"
began="$(date +%s)"
docker create --name "$restored" --pull="$pull" \
  -e POSTGRES_PASSWORD="$password" \
  -v "$archive:/archive:ro" -v "$backups:/backups:ro" \
  --entrypoint bash "$image" \
  -c "set -e; bash /drill/restore.sh /backups/base /archive \"\$PGDATA\" '$target'; chown -R postgres:postgres \"\$PGDATA\"; exec docker-entrypoint.sh postgres" >/dev/null
scripts_into "$restored"
docker start "$restored" >/dev/null
wait_ready "$restored"
for _ in $(seq 1 300); do
  if [ "$(value "$restored" "select pg_is_in_recovery()")" = "f" ]; then
    break
  fi
  sleep 1
done
[ "$(value "$restored" "select pg_is_in_recovery()")" = "f" ] || fail "the restored server never left recovery"
echo "promoted after $(( $(date +%s) - began )) s"
docker logs "$restored" 2>&1 | grep -E "recovery stopping|recovery target|selected new timeline" || true

step "The checks"
sql "$restored" -tA -F '|' -f /drill/fingerprint.sql | tr -d '\r' > "$work/restored.txt"
if ! diff -u "$work/source.txt" "$work/restored.txt"; then
  fail "the restored data isn't the data at the target"
fi
echo "ok: all $tables tables match the source at the target, row for row"

markers="$(value "$restored" "select string_agg(name, ', ' order by written_at) from drill.marker")"
[ "$markers" = "before the backup, after the backup" ] || fail "markers are '$markers'"
echo "ok: the markers before the target, and not the one after"

title="$(value "$restored" "select title from opportunity.collection where id = '$collection'")"
case "$title" in *"(after the target)") fail "the change after the target came back" ;; esac
echo "ok: the change after the target is not there"

sql "$restored" -c "checkpoint;"
timeline="$(value "$restored" "select timeline_id from pg_control_checkpoint()")"
[ "$timeline" -gt 1 ] || fail "still on timeline $timeline"
echo "ok: on timeline $timeline"

unsecured="$(value "$restored" "select coalesce(string_agg(format('%s.%s', n.nspname, c.relname), ', '), '')
  from pg_class c join pg_namespace n on n.oid = c.relnamespace
 where c.relkind in ('r', 'p') and not c.relispartition and not c.relrowsecurity
   and n.nspname in ('platform','identity','directory','opportunity','enrollment','attendance','learning',
                     'community','workforce','landscape','analytics','notify','integration')")"
[ -z "$unsecured" ] || fail "tables without row-level security: $unsecured"
bypass="$(value "$restored" "select count(*) from pg_roles where rolname = 'brighttime_app' and (rolbypassrls or rolsuper)")"
app="$(value "$restored" "select count(*) from pg_roles where rolname = 'brighttime_app'")"
[ "$app" = "1" ] && [ "$bypass" = "0" ] || fail "brighttime_app is missing or can bypass row-level security"
echo "ok: row-level security on every module table, and brighttime_app can't bypass it"

postgis="$(value "$restored" "select postgis_lib_version()")"
distance="$(value "$restored" "select round(st_distance('POINT(-73.75 42.65)'::geography, 'POINT(-73.76 42.66)'::geography))")"
[ -n "$distance" ] && [ "$distance" -gt 0 ] || fail "PostGIS doesn't answer"
echo "ok: PostGIS $postgis"

printf '\nDRILL PASSED: restored to %s in %s s, %s tables and %s rows as they were.\n' \
  "$target" "$(( $(date +%s) - began ))" "$tables" "$rows"
