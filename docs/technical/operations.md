# Operations

What to do when something goes wrong (an incident, a breach, a request about someone's data) and
how to bring a new tenant on are in [runbooks.md](runbooks.md).

- [The local stack](#the-local-stack)
- [The database](#the-database)
- [Deploying](#deploying)
- [Health and the worker](#health-and-the-worker)
- [Keys](#keys)
- [Backups and restores](#backups-and-restores)
- [Load testing](#load-testing)
- [Connection budget](#connection-budget)
- [Supply chain](#supply-chain)
- [Payments](#payments)
- [Push notifications](#push-notifications)
- [Mail](#mail)
- [Badges](#badges)
- [Geocoding](#geocoding)
- [Not yet in place](#not-yet-in-place)

## The local stack

Everything runs in containers with one command:

```bash
docker compose -f deploy/compose.yml up --build
```

| Service | What it is | Reached at |
|---|---|---|
| `postgres` | PostGIS 18-3.6, schema applied on first boot by `deploy/postgres/init-brighttime.sh` | `127.0.0.1:5432` |
| `seed` | Loads Kettle County, then exits ([seed.md](../seed.md)) | |
| `web`, `api`, `jobs` | The three hosts, in Development | through nginx |
| `nginx` | Routes `/api/` to the API and the rest to Web, with the security headers | `http://kettle.localhost:8000` |
| `mailpit` | Catches all mail | `http://localhost:8025` |
| `nominatim` | Self-hosted geocoding (D183), behind the `geocoding` profile and not started by default; see [Geocoding](#geocoding) | `127.0.0.1:8080` |

- Browse `http://kettle.localhost:8000`. Plain `localhost` is a 404, because the tenant comes from
  the host name.
- Sign in to the consoles at `/dev/sign-in` as any seeded account.
- **The schema is applied on first boot only.** After any change under `db/schema/`, or a change
  to role permissions, rebuild the volume:

  ```bash
  docker compose -f deploy/compose.yml down -v
  ```

Running the hosts outside containers, and the test databases, are covered in
[development.md](development.md) and [HANDOFF.md](../HANDOFF.md#setting-up-a-machine).

## The database

**Building one.** `db/apply-schema.sh <database> [host] [port] [user]` drops and recreates the
database, then applies `db/schema/*.sql` in order. It refuses any name not starting with
`brighttime`. Roles are cluster-wide and created only if absent, so give each environment its own
cluster. That's for development and tests: a deployed database is built and upgraded by the
migrator (below), so it keeps a record of what has run.

**Logins.** The DDL creates only `NOLOGIN` group roles. Create a login per host and grant it the
group:

```sql
create role bt_web_login  login password '…';
create role bt_auth_login login password '…';
create role bt_jobs_login login password '…';
grant brighttime_app, brighttime_finder to bt_web_login;
grant brighttime_auth to bt_auth_login;
grant brighttime_jobs to bt_jobs_login;
```

**Seeding.** `dotnet run --project src/BrightTime.Seed -- --connection "…"`, as a superuser or a
member of `brighttime_migrator`. It is safe to re-run ([seed.md](../seed.md)). A real tenant
is made with `BrightTime.Provision` from a tenant file (D172,
[runbooks.md](runbooks.md#4-bringing-a-new-tenant-on)).

**Building and upgrading a deployed one** (D171) is `BrightTime.Migrate`, from
`deploy/migrate.Dockerfile`:

```sh
docker run --rm brighttime-migrate --connection "Host=…;Database=…;Username=…;Password=…" --status
docker run --rm brighttime-migrate --connection "Host=…;Database=…;Username=…;Password=…"
```

- Run it before the new hosts start. It applies the files in `db/migrations` this database
  hasn't run, each in its own transaction, and records them in `brighttime_migration.applied`.
  Two at once are safe: one waits for the other, then has nothing to do.
- A new database starts empty and takes the baseline first, which needs a superuser (or a role
  that may create the extensions and roles in `00-extensions-roles.sql`). Run every later
  migration as that same role, since tables belong to the role that made them. The runner
  refuses another role unless `--allow-other-user`.
- It stops before changing anything if a file that has run here has changed or been renamed, or
  if this database has run a file the build doesn't have (an older build after a newer one).
- A failure names the file and the line. That file's transaction is rolled back, and the files
  before it stay. A file that has run anywhere is never edited: fix forward with a new one.
- Each file waits at most 10 seconds for a lock (`--lock-timeout <seconds>`), then fails rather
  than stall the queries queued behind it. Run it again when the long query has finished.
- A file marked `-- migrate:no-transaction` (for `create index concurrently`) commits a statement
  at a time, so a failure can leave part of it done. Such files are written to be run again.
- `--status` lists what has run and what would, and exits 3 when there's something to run, so a
  deployment can check before it starts the hosts.

**Settings the DDL expects:** collation `C.UTF-8` (citext comparison and index order depend on it),
and the extensions in `00-extensions-roles.sql`. Compose also sets `shared_buffers=512MB` and
`work_mem=16MB` for the finder's GIN and GiST indexes, and logs statements slower than 200 ms.

## Deploying

There is no production deployment yet. What one needs, from what is built:

- **Images:** `deploy/web.Dockerfile`, `api.Dockerfile`, `jobs.Dockerfile`, `seed.Dockerfile`,
  `migrate.Dockerfile` (run before the hosts start, D171) and `provision.Dockerfile` (an
  operator's tool for a new tenant, D172), built from the repository root.
- **A reverse proxy** in front of Web and Api, like `deploy/nginx/dev.conf`. It must:
  - route `/api/` (and `/hubs/`) to Api and everything else to Web;
  - pass `Host`, `X-Forwarded-For` and `X-Forwarded-Proto`;
  - add no security headers of its own: Web and Api send them (D153), and a second policy from
    the proxy would be enforced too, refusing the website's nonce'd script and its widgets' framing;
  - keep query strings out of the access log;
  - accept response headers well past 4 KB: a network organiser's sign-in answers with about
    4.3 KB of them, the sign-in cookie carrying every permission, and nginx's default 4 KB buffer
    turns it into a 502 (`proxy_buffer_size 32k` in `dev.conf`);
  - terminate TLS, with HSTS.

  List the proxy in `Network:TrustedProxies`.
- **One host name per tenant**, each with a row in `platform.tenant_domain`. The primary domain is
  the tenant's address in every link.
- **One or more workers.** Jobs are claimed with `SKIP LOCKED`, so workers can run side by side.
- **A clamd** (ClamAV's daemon, D123) that Web, Api and the worker can reach, with its signatures
  kept up to date (the `clamav/clamav` image runs freshclam). While it's down, uploads are refused
  as unchecked, and the log says `clamd couldn't scan an upload`.
- **Configuration** per [configuration.md](configuration.md#a-production-checklist).

## Health and the worker

Web and Api each serve:
- `/health/live`: the process is up;
- `/health/ready`: the database answers, plus the queue's lag from `platform.queue_health()`.
  It is degraded when the oldest undispatched outbox message is over a minute old, or the oldest
  due job over five.

Health probes skip the tenant lookup and the HTTPS redirect, so a load balancer can call them by IP
address.

**Looking at the queue** (as a superuser or `brighttime_migrator`):

```sql
-- what is waiting, running or dead, by type
select job_type, state, count(*), min(run_after) from platform.job group by 1, 2 order by 1, 2;

-- why the dead ones died
select id, tenant_id, job_type, attempts, last_error, created_at
from platform.job where state = 'dead' order by created_at desc limit 50;

-- outbox messages not yet dispatched
select message_type, count(*), min(occurred_at) from platform.outbox_message
where processed_at is null group by 1;
```

A job retries with backoff up to its `max_attempts` (10 by default), then is `dead`. To try a dead
job again once its cause is fixed:

```sql
update platform.job
set state = 'ready', attempts = 0, run_after = now(), last_error = null,
    locked_by = null, locked_at = null, lock_expires_at = null
where id = '…' and state = 'dead';
```

A claim that outlives `Jobs:LockDuration` is presumed abandoned and reclaimed, so a crashed worker
loses nothing.

**Retention** (Q4, D176). Each tenant's periods are rows in `platform.retention_policy`, one per
kind of data, made with the tenant from Q4's defaults (`platform.retention_defaults()`): search log
and deliveries 90 days, posts, messages and media 2 years, attendance, applications and idle
households 3, surveys 5, the audit log 7, and notifications that waited for a daily
email that never went (`daily_email_item`, D196) a week. Portfolios and field observations have no row, so
they're kept. Change a
county's period in SQL:

```sql
update platform.retention_policy set retain_days = 400, updated_at = now(), legal_basis = '…'
where tenant_id = '…' and data_class = 'attendance';
```

At half past three each night in the county's time the worker's `platform.retention_sweep` deletes
what's past its period, in batches of 5,000, for the kinds a module can prune: so far the search
log, notification deliveries, posts (a thread at a time, once its newest post is past) and
conversations (whole, once their last message is past), and attendance (an enrolment's records
together, once its last meeting is past, with devices' sync batches by arrival), and
applications (from their last change; an open one, or one whose enrolment is active, waits), and
survey responses (a survey's together, once it's over and its newest is past), and media (with
its bytes, once `unowned_since`, stamped the first night nothing points at it, is past), and
what waited for a daily email (D196). It then rebuilds the county's list of published words for
typo correction, `opportunity.search_word`, dropping words no published listing has and adding
any missing (`search_word` in the counts, D197). A thread or
conversation an open, triaged or escalated report is about waits until the report is closed
(D177). A pruned enrolment leaves a row in `attendance.pruned_enrollment` with only how many
records went, so the learner's portfolio keeps its hours (D178). An application a signed waiver
points at is emptied of its answers, eligibility, score and note rather than deleted (D179). A
household with no application or enrolment, and no account signed in to, within its period has
its owner's account deletion booked, due 30 days on, and its grown-ups emailed; the worker
carries it out as any deletion (D164) unless someone in the household signs in first or the
owner keeps the account (D186). The first night a county runs this books every household
already idle, so lengthen `household` first if old data shouldn't be emailed at once. It audits
the counts (`retention.pruned`; for `household`, deletions booked). Once a day it also
forgets dispatched outbox messages and finished jobs past `Retention:OutboxDays` and
`Retention:JobDays` (30 each), and ledger records past `Privacy:ErasureLedgerDays`. Messages never
dispatched and dead jobs are kept: they're what someone has to look at. The audit log isn't in
the nightly sweep: its months are every tenant's, so the daily partition upkeep drops a month once
it's past every tenant's audit period, and logs each one it drops (event 5104, D182). A tenant set
to keep its audit, or with no audit period, keeps every month for everyone.

## Keys

What each key is for is in [data-and-security.md](data-and-security.md#encryption-and-keys).
Every secret lives in the deployment's secret store or the vault, never in a committed file.
After any rotation, keep the old secret somewhere safe until whatever it protected has gone
(below), and write down in the deployment's change log what was rotated and when.

### Every secret, and how to rotate it

| Secret | Where | To rotate | If it leaks |
|---|---|---|---|
| Tenant data master key | `Security:DataKeys`, `Security:Keys:<ref>` (Web, Api, worker) | [Rotating the data keys](#rotating-the-data-keys) | The same, at once, and [below](#when-a-data-key-leaks) |
| Data-protection ring key | `Security:Keys:data-protection` (Web, Api) | The ring rotates its own keys. This key encrypts the stored ring, so changing it makes the ring unreadable: everyone is signed out and outstanding one-time links stop working. Plan it, don't just swap it | Change it anyway, and accept the sign-out |
| Access-token signing | `Auth:Tokens:SigningKeys` (Api) | Put the new key first and keep the old one second. Remove the old one after the access lifetime (10 minutes) | Put a new key first and remove the leaked one at once: every app signs in again with its refresh token |
| Badge signing | `Security:SigningKeys:<ref>` or `:default` (Api, worker) | Replace the PEM. The next award retires the old key (it stays in the DID document) and publishes the new one. Older credentials still verify | Mark its `learning.issuer_key` row `compromised`, which drops it from the DID document, then replace the PEM. Credentials it signed stop verifying, which is the point |
| Audit client hash | `Audit:ClientHashKey` (Web, Api) | Changing it breaks the link between old and new hashes of the same client. Change it only deliberately | Change it: what it hashes (addresses, browsers) is low value, and the break is the lesser harm |
| Database logins | `ConnectionStrings:*` (each host) | Give the login a new password (`alter role … password`), update the host's connection string, restart it. One login per host and role, so one at a time | The same, and look at `pg_stat_activity` and the server's log for the login's sessions |
| Stripe | `Payments:Stripe:SecretKey`, `:WebhookSecret` (Api) | Roll the key in Stripe's dashboard, which keeps the old one working for the time you choose; set the new one and restart. Roll the webhook secret the same way | Roll both in Stripe with no overlap |
| Twilio | `Sms:Twilio:AuthToken` (Api, Web, worker) | Make a secondary auth token in Twilio's console, promote it, set it, restart. Callbacks signed with the old token are refused once it's gone | Promote a new token at once; the old one stops |
| Firebase | `Push:Fcm:ServiceAccountJson` (worker) | Add a key to the service account in Google Cloud, set it, restart, then delete the old key there | Delete the leaked key in Google Cloud first |
| Mail | `Email:UserName`, `Email:Password` (Web, Api, worker) | Change it with the mail provider, then here | The same |
| Sign-in providers | `Auth:External:<name>:ClientSecret` (Web) | Add a second secret at the provider, set it, restart, delete the old one there | Delete it at the provider first |
| District OneRoster and Ed-Fi credentials | `Security:Secrets:<credential_ref>` (worker), as `{"client_id": "…", "client_secret": "…", "token_url": "https://…"}` (D160, D166; for Ed-Fi the key and secret, and the ODS/API's `/oauth/token`) | Have the district issue a second client, set it under a new name, change the connection's credential reference (which switches it off until someone else switches it on), then have the district revoke the old one | Have the district revoke it at once; the sync fails with `oneroster.token` (`edfi.token`) until a new one is set |
| District SFTP credentials | `Security:Secrets:<credential_ref>` (worker), as `{"username": "…", "private_key": "-----BEGIN …"}` (with `"passphrase"` if it has one) or `{"username": "…", "password": "…"}` (D170) | Make a new key pair, have the district add the new public key, set the private key under a new name, change the connection's credential reference (which switches it off until someone else switches it on), then have the district remove the old public key | Have the district remove the public key at once; the sync fails with `sftp.sign_in` until a new one is set |
| Partner API keys | Held by partners; only a hash here (D149) | **Rotate** it in **API keys**: the partner is given a new key, and the old one stops. To overlap, make a second client and revoke the first once the partner has moved | Revoke it in **API keys**. Every host refuses it within 30 seconds |
| The vault itself | Wherever `IKeyVault` reads (configuration, for now) | Its own procedure | Treat every key in it as leaked |

Sign-in codes, check-in codes and guardian links are stored only as SHA-256 hashes of random
secrets, so there's no key behind them to rotate.

### Rotating the data keys

Names, dates of birth, contact details, support needs, attendance notes, organisations' EINs and
push tokens are sealed under the tenant's data key, which is derived from a master key version
(D32, D159). Values sealed under an old version are sealed again under the new one each night,
and the old version can be dropped once nothing is left under it.

1. **Make the new master key** (32 random bytes or more) and put it in the vault under a new
   reference, e.g. `data-master-2`.
2. **Hold it everywhere first.** Add it to `Security:DataKeys` as version 2 in Web, Api and the
   worker, with `Security:EncryptKeyVersion` set to the current version (1). Deploy, rolling is
   fine. Every host can now read version 2, and none writes it.
3. **Switch writing to it.** Remove `Security:EncryptKeyVersion` (or set it to 2) and deploy
   again. New values are sealed under 2. Skipping step 2 is safe only if every host restarts at
   the same moment: a host still on the old list can't read what a newer one wrote.
4. **Let the worker move the rest.** It books a pass for each tenant when it starts and runs one
   at half past three each night in the county's time (`platform.reencrypt_fields`). A pass
   works for three minutes at a time and picks up where it stopped. `updated_at` isn't touched.
5. **Check what's left**, as the database owner, after a night has passed since the last host
   started on the new configuration:
   ```sql
   select key_version, sum(value_count) as values_left, min(checked_at) as oldest_check,
          count(distinct tenant_id) as tenants
     from platform.field_key_status
    where key_version <> current_version
    group by key_version order by key_version;
   ```
   Every tenant should have a row in `platform.field_key_status`, checked since then. A version
   with no rows here has nothing left under it.
6. **Values that stay** are in the worker's log (event 5203: can't be decrypted; 5204: the
   database refused the rewrite, e.g. a child account whose consent ran out). Each names the
   column and row id, never the value. Fix the row, and the next pass takes it.
7. **Drop the old version** from `Security:DataKeys` once nothing is left under it, unless it's the
   index key version (below). Don't destroy it: move it to the vault's archive. A backup taken
   before the pass still holds values under it, so keep it for as long as you keep those backups
   and their WAL (`Privacy:BackupRetentionDays`, 14 days by default). Restoring one of those means listing the version
   again; the worker then moves its values on.

**The index key version.** Lookups on encrypted values (an email or phone number, a young person's
pseudonym in the analytics, one survey answer per person, a phone's push token) compare keyed
hashes made when the value was saved. Their key is derived from one fixed version,
`Security:IndexKeyVersion` (1 unless set), not the newest, so adding a version changes none of
them. That version has to stay in `Security:DataKeys` for as long as those hashes are kept; there's
no job to remake them under another yet. A host whose list doesn't hold it refuses the first
lookup that needs it, rather than quietly finding nothing.

Before D159 the hashes followed the newest version: rotating as this page then said would have
broken every lookup without an error. Nothing had been rotated.

### When a data key leaks

A leaked master key alone reads nothing; with the database, or a backup of it, it reads every value
sealed under it, for every tenant.
1. Treat it as a breach: record it at once in `/organiser/incidents`, which keeps the
   student-privacy pack's clock (seven days under `ny-ed-law-2d`) and the notices
   ([runbooks.md](runbooks.md#2-breach-notification-part-121)). Find out which backups and
   copies of the database could have gone with it.
2. Rotate as above, at once. Skip step 2 if every host can restart together. Restart the worker
   last, so its first pass sees the new version everywhere, and watch step 5 until nothing is left.
3. Drop the leaked version and destroy it: a backup sealed under it is as exposed as the key, so
   there's nothing to keep it for. Take a new base backup straight away (see below) and let the
   older ones age out.
4. If the leaked version is the index key version, the lookup hashes stay under it: whoever has the
   key and the table can test guesses against them (a phone number has about 10 billion). Remaking
   them under a new version is a job not yet built; until then, say so in the breach assessment.

## Backups and restores

Point-in-time recovery from PostgreSQL's own tools (D154): a base backup each night and every WAL
segment archived, so the database can come back as it stood at any moment since the oldest base
backup kept. The scripts are in `deploy/backup/`. A managed PostgreSQL's own PITR can replace the
taking; the drill's checks still apply to what it restores.

**Taking them.**
- On the server: `wal_level = replica`, `archive_mode = on`, and an `archive_command` that copies
  each segment to durable storage off the database host and fails if the file is already there
  (the drill's is `test ! -f /archive/%f && cp %p /archive/%f`). `archive_timeout = 60` caps how
  much a lost server can lose at a minute of writes. Watch `pg_stat_archiver.failed_count`: while
  the command fails, WAL piles up on the server and recovery stops at the last archived segment.
- Nightly: `deploy/backup/base-backup.sh <new directory>`, as a role with `REPLICATION`. It writes
  `base.tar.gz`, `pg_wal.tar.gz` and `backup_manifest`, and checks every file against the manifest
  (`pg_verifybackup`). Copy the directory off the host too.
- Keep base backups, and the WAL since the oldest one kept, for as long as you want to be able to
  go back: 14 days unless the county decides otherwise. Set `Privacy:BackupRetentionDays` in the
  worker to what you keep.
- The erasure ledger (D173): the folder `Privacy:ErasureLedger`, where the worker writes one
  file for each deletion it completes. A restore rolls deletions back; this is how they're found
  again. Sync it off the host as the WAL archive is, at least as often. The worker deletes a
  record `Privacy:ErasureLedgerDays` (44) after its deletion, by the time in the file's name, and
  won't start unless that's longer than `Privacy:BackupRetentionDays` (D176). A sync that
  mirrors deletions keeps the off-host copy the same; one that only adds keeps every record.

**Restoring.**
1. Stop whatever writes to the old server, if it's still up.
2. `deploy/backup/restore.sh <base backup> <wal archive> <new data directory> ['<moment>']` into an
   empty directory, as the postgres user. Without a moment it replays the whole archive.
3. Start PostgreSQL on the new directory. It replays to the moment, stops before the first
   transaction that committed after it, and opens on a new timeline. Give it its own
   `archive_command` (a new location) before it takes writes.
4. `psql -X -q -tA -F '|' -f deploy/backup/fingerprint.sql` against the restored database gives
   every table's row count and digest; compare it with one taken before, when there is one.
5. Point Web, Api and the worker at it, with **the same keys**: names and contact details are
   encrypted in the database under the data keys, and the data-protection ring under
   `Security:Keys:data-protection`. Without the key vault's keys, a restore can't be read. Back up
   the vault apart from the database, and never in the same place.
6. Before the web and API hosts start, put the erasure ledger's latest copy where the worker
   reads it and run `BrightTime.Jobs replay-erasures` (`--ledger <folder>` to name another). It
   books for erasure every deletion the restored database lost, and skips any it has as
   completed, so it's safe to run twice. Then start the worker, which erases them, and then the
   hosts (runbooks §3).

**The drill** (`deploy/backup/drill.sh`, a CI job on every push) does all of it with Docker: a
seeded source archiving its WAL, a base backup, writes before and after a target moment, the
source thrown away, a clean server restored to the target. It then checks that every table matches
the source's fingerprint at the target, that what was written after it isn't there (and that the
fingerprint would have seen it), the new timeline, row-level security on every module table, and
PostGIS. Run it by hand from the repository root; `DRILL_PULL=never` uses only images Docker
already has. On a laptop the restore takes about 5 seconds for the seed's 24,000 rows; time a
restore of production's size before relying on a recovery time.

## Load testing

`tools/BrightTime.Load` (D155) is a console tool with plain HttpClient and no packages. It runs
two kinds of test; `dotnet run --project tools/BrightTime.Load -c Release -- help` lists the options. It
exits 0 when the run met its thresholds, 1 when it didn't, and 2 for a usage mistake.

**`finder`: people searching at once.** `--users` requests are in flight at all times. Each one
starts the next as it ends, for `--duration` seconds after `--warmup` seconds of ramping up, which
isn't counted.
- With `--web`, it requests the website's `/search`, with a random mix of words (including a
  misspelling), kind, age, free and sort, and `/listings/{slug}`.
- With `--api`, it requests the public API's `/api/v1/public/listings` and `/listings/{slug}`.

It reports p50, p95, p99 and maximum latency, requests per second, failures (5xx or no answer)
and 429s for each kind. The run fails when any kind's p95 or p99 is over `--p95-ms` (1000) or
`--p99-ms` (3000), when more than `--max-errors` (0.1%) failed, or when anything was rate limited.
A 429 means the run measured the limiter, not the service.
- Anonymous API calls are limited to `Api:PublicRequestsPerMinute` per network. Raise that for
  the run, or send a partner `--api-key` with a high enough rate.
- The website's pages aren't rate limited.

**`opening`: the August opening.** `--tokens` is a file with one line per family:
`<access token>,<member id>[,<listing id>]`. Every family applies at once, or spread over
`--spread` seconds, with its own Idempotency-Key. When told the county is busy, it waits for
`Retry-After` (give or take half) and tries again. The run fails when any family gets another
error, or hasn't got through after `--give-up` seconds. Afterwards, check that each member has
exactly one application.

**Running it on staging.** The expected peak is 200 searches at once for a county of about
250,000, in the evening after the registration emails go out, so 50 times that is 10,000.
- One machine won't hold 10,000 connections well. Run several copies, each with a share of
  `--users`, from machines near the staging network.
- Size the database pools first (below).
- Watch `pg_stat_activity` and the hosts' CPU while it runs, and the
  `brighttime.registration.running`, `.waiting` and `.refused` meters during an opening.
- `--connect <ip>` sends every connection to one address while keeping the URL's name, for TLS
  and the tenant, like curl's `--resolve`. Use it to test one server behind the load balancer,
  or `kettle.localhost` on Windows, which doesn't resolve it.

**A laptop baseline.** Measured on 2026-12-02. Load tool, Release hosts and the scratch database
were all on one laptop, so these numbers are a floor and not a capacity:

| Run | Requests a second | Search p50 / p95 | Listing page p50 / p95 | Errors |
|---|---|---|---|---|
| `finder`, 20 users | 324 | 34 / 47 ms | 107 / 142 ms | 0 |
| `finder`, 200 users | 482 | 202 / 256 ms | 788 / 912 ms | 0 |

A listing page costs about three times a search.

The `opening` run had 400 families, against a gate of 8 running, 32 waiting, a 5-second wait and
a 3-second Retry-After:
- every family got through, with one application each;
- 360 families were told "busy" 486 times;
- they got through at p50 4.4 s, p95 8.2 s, at most 9.1 s, in at most 4 tries.

**Don't load-test the compose stack.** It runs in Development, which logs every SQL command to
the container's console, and under load that console serialises requests. At 20 users it
stalled for seconds.

## Connection budget

A surge fills every connection pool. Whether it then queues or fails depends on whether the
pools fit in the database.
- When an Npgsql pool is full, the next request waits up to the connection string's `Timeout`
  (15 seconds) for a connection. That shows up as latency.
- When the server itself is out of connections, Postgres refuses the request (`53300`) and the
  family gets an error.

Without a budget, the opening run above gave 8 families of 200 a 500. Every pool had grown to its
default of 100, and together they passed the server's 300.

**One pool per connection string, per process (D156).** Each host makes one `NpgsqlDataSource`
for each connection string it uses. Entity Framework's module contexts and the code that opens
connections itself (the audit trail, tenant lookup, health, jobs, the finder's search) all draw on
it. A pool can grow to `Maximum Pool Size`, and the default is 100.

| Host | Connection string | Used by |
|---|---|---|
| Api | `ConnectionStrings:App` | Module contexts, the audit trail and health |
| Api | `ConnectionStrings:Auth` | Every signed-in request, to load its principal |
| Web | `Finder:ConnectionString` | Pages and search |
| Web | `Auth:ConnectionString` | Sign-in and the console's principal |
| Jobs | `ConnectionStrings:Jobs` | The worker |

Before D156 each of these was two pools, Entity Framework's beside the data source, so a
process could hold twice its budget.

Set `Maximum Pool Size` on every connection string so that the sizes, summed over every host,
every connection string and every instance, stay under the server's `max_connections`. Leave
some for migrations, backups (`pg_basebackup` takes two) and people.

A sketch for one instance of each host, on a server with `max_connections = 200`:

| Connection string | `Maximum Pool Size` |
|---|---|
| Api App | 50 |
| Api Auth | 30 |
| Web Finder | 50 |
| Web Auth | 10 |
| Jobs | 20 |
| **Total** | **160** |

That leaves 40 for everything else. Halve the sizes for two instances of a host.

Keep `Registration:Admission:Concurrent` below the API's App pool size, so application writes
leave connections for reads. The opening run above, with the API's pools at 20, peaked at 20
app connections and 20 auth. Before D156 the same run peaked at 40 app connections.

## Supply chain

Two things fail on a known vulnerability (D157):
- **A NuGet package**: every restore audits every package, transitive ones too, from low
  severity up, and the build fails with NU1901 to NU1904 naming the advisory. `ci.yml` also runs
  every Monday, so a new advisory against unchanged packages is caught within the week.
- **An image**: `supply-chain.yml` builds api, web, jobs and seed, and fails on a HIGH or
  CRITICAL vulnerability that has a fix. Each run keeps, as the artifact `supply-chain-<image>`,
  a CycloneDX SBOM (`sbom-<image>.cdx.json`) and every known vulnerability at any severity, fixed
  or not (`vulnerabilities-<image>.json`). It also checks the Dockerfiles.

**When one fails:**
1. Fix it if you can. For a package, raise its version in `Directory.Packages.props` (a
   transitive one too: central pinning lets you). For an image, the fix is usually a newer base
   image. The tags `10.0-noble` move, so rebuilding often picks the fix up.
2. If it can't be fixed yet, decide whether it reaches us: the vulnerable code, and whether
   BrightTime calls it.
3. Record an accepted risk only with a reason and a date to look again. Images:
   `.trivyignore.yaml`, with `statement` and `expired_at`. Packages: a `NuGetAuditSuppress` in
   `Directory.Build.props`, with `Reason` and `Until`. The entry lapses on its date, and
   `SupplyChainTests` fails until it is looked at.

**Trivy itself.** Trivy's GitHub Actions were hijacked on 2026-03-19 (GHSA-69fq-xp46-6x23). The
workflow pins the action to a commit and the binary to a release; move them on purpose, to an
immutable release, and never to a tag. The binary must stay at 0.71.1 or later
(GHSA-mcj4-mphf-j9ff).

To run the scans locally, the workflow's steps work with the `ghcr.io/aquasecurity/trivy` image
at the same version, given the Docker socket. Build with `--pull` first (`docker compose build
--pull`): a cached base image is only as new as its last pull, and the one on a laptop can be
weeks behind the tag.

## Payments

Without Stripe, payments use the **manual gateway**: a family's payment waits until an admin marks
it received or waives it.

To take card payments through **Stripe** (D56, D74):
1. Set `Payments:Stripe:SecretKey` and `Payments:Stripe:WebhookSecret` in the Api.
2. In Stripe, send webhooks to `https://<tenant host>/api/v1/webhooks/payments/stripe`, for
   `checkout.session.completed`, `.async_payment_succeeded`, `.async_payment_failed` and `.expired`,
   `payment_intent.succeeded`, `.processing`, `.requires_action`, `.payment_failed` and `.canceled`,
   and `charge.refunded`.
3. Card details are entered on Stripe Checkout's hosted page, in the phone's browser. They never
   reach BrightTime. Stripe returns the family to the site's `/payment/done`.
4. Try it with test keys before going live.

Webhooks are believed only by their signature, within `Payments:Stripe:WebhookTolerance`. The worker
applies them, so a payment's status only moves forward. A refund made in Stripe's dashboard is
reported back. Refunds started from BrightTime aren't built.

Open (D56): what to do when a waived fee is paid anyway (it is logged, not changed), and whether
organisations must be paid directly (Stripe Connect).

## Push notifications

Set `Push:Fcm:ProjectId` and `Push:Fcm:ServiceAccountJson` in the worker to send through Firebase
Cloud Messaging (D40). Without them, pushes are written to the log. Devices that FCM reports as gone
are revoked. The app's push registration also needs the Firebase project's config files in the app
build. Apple delivery goes through FCM as well, which needs the Apple developer account.

## Texts

Reminders by text (D188) need, on Api, Web and the worker, `Sms:Twilio:AccountSid`,
`Sms:Twilio:AuthToken` and `Sms:Twilio:MessagingServiceSid`, and for each county the feature flag
`notify.texts` on. Without either, texts aren't offered and nothing is sent.

In Twilio:
- **A2P 10DLC** (Q9): register the county's brand and a campaign for reminders, and put its
  numbers in a **Messaging Service**. Carriers block unregistered texts. This takes weeks.
- Turn on the Messaging Service's **Advanced Opt-Out**, which answers STOP and HELP.
- Set its incoming-message webhook to `https://<tenant host>/api/v1/webhooks/sms/twilio/inbound`
  (POST). The status callback is sent with each text, to the same host's
  `/api/v1/webhooks/sms/twilio/status`.

Callbacks are believed only by their signature, which covers the URL Twilio called. The proxy
must pass the original `Host` and `X-Forwarded-Proto`, or every callback is refused (403).
Delivery rows for texts are `notify.delivery` with channel `sms`; stopped and unreachable
numbers are in `notify.suppression_list`, by hash.

## Mail

Web, Api and the worker send account mail (registration, reset, consent, claim, invitations)
through SMTP (`Email:*`). Locally it lands in mailpit.

The worker also sends notification emails (D190), for the kinds a person switched on by email:
job `notify.send_email`, at most 20 a person a day, rows in `notify.delivery` with channel `email`
and provider `smtp`. Each carries `List-Unsubscribe` and `List-Unsubscribe-Post`, pointing at
`https://<tenant host>/api/v1/email/unsubscribe`, so the proxy must route `/api/` there. Mail
providers expect bulk senders to have SPF, DKIM and DMARC set up for the `Email:From` domain; that
is the deployment's to do. SMTP reports no bounces or complaints after it accepts a message, so
none are recorded; to stop mail to an address, add its keyed hash to `notify.suppression_list`
with channel `email`.

Someone can choose to have them once a day instead (D195). Their notifications, except deadline
and session reminders, wait in `notify.digest_item`, and job `notify.send_daily_email` sends one
email at `Notifications:DigestAt` (7:00 unless set) in the county's zone, with template
`email.digest` in `notify.delivery`. It counts once towards the 20. Switching back to "as each
comes" books that job at once for what waited (D196). The settings tell a person when their
address is on `notify.suppression_list` and to ask the county, so delete the row to start mail
again.

Three emails go straight to an address instead, so `notify.suppression_list` doesn't stop them:
- **Listing decisions** (D102), to whoever sent the listing in and the organisation's owners.
  They have no setting.
- **An incident's letter to a district** (D165), to the district's privacy contact. A refused
  send is retried; marking the district told some other way stops it.
- **A partner key's reminders** (D206), to the key's contact address, two weeks before its last
  day and once it has run out. A refused send is retried. To stop them, clear the key's contact
  under **Public API keys**.

## Badges

- Set `Security:SigningKeys:default` (or one key per organisation) in the Api before anyone awards
  a badge outside Development.
- The CLRs young people export are signed by the site itself, under the tenant's id, with the
  key reference `clr-issuer-<tenant>`; `Security:SigningKeys:default` serves it unless it has its own.
- Each organisation's DID resolves to `https://<tenant host>/api/v1/public/issuers/<org>/did.json`.
  The tenant's host name must be stable: changing it changes every issuer's DID, and older
  credentials stop resolving.
- **Check by hand before launch:** run a few credentials through 1EdTech's OB 3.0 validator, an
  exported CLR through its CLR 2.0 validator, and the OB 2.0 hosted assertions through an OB 2.0
  validator. This can't run in CI.

## Geocoding

Sites are found on the map, and families search near an address, through the county's own
Nominatim (Q7, D183). A family's typed address must not reach a third party (D8), so don't point
this at a hosted geocoder.
1. Run Nominatim with the state's extract. Locally that's the `nominatim` service, behind the
   `geocoding` profile: its first import is long and needs a lot of disk. Kettle County is
   fictional, so its addresses aren't found; a real county's are.
2. Set `Geocoding:Nominatim:BaseUrl` in Web, the Api and the worker (compose passes
   `BRIGHTTIME_GEOCODER_URL` through, for example `http://nominatim:8080`).
   `Geocoding:Nominatim:Timeout` bounds each call (3 seconds unless set): a family's search waits
   on it.
3. Restart the worker. On start it books a placement for every site still at its neighbourhood's
   centre. After that, saving a site books its own.
4. Don't turn on Nominatim's query log (`NOMINATIM_LOG_DB` or `NOMINATIM_LOG_FILE`): it would
   keep the addresses families type. A proxy in front of the hosts must log no query strings,
   as `deploy/nginx/dev.conf` does.
5. Address suggestions (D192) ask Nominatim as families type, once a pause in typing, through
   `/api/v1/geocode`: size it for several lookups per search, not one. Each network gets
   `Api:AddressSuggestionsPerMinute` (120); a school's or library's shared address may need more.
   The website asks on its own origin, so the proxy must send `/api/` to the API.

Without a base address, sites stay at their neighbourhoods' centres and the finder says address
search isn't available. A site whose address isn't found, or is found outside the neighbourhood
its organisation chose (event 4352, a warning), or in more than one place in it (event 4354, a
warning, D187), stays at that neighbourhood's centre. The organisation's sites list and the site
itself say which (`directory.site.placement_problem`), and saving the site tries again. A
geocoder that can't answer fails the placement job, which retries with backoff.

Nominatim is asked for five matches with their addresses. A family's address found in places more
than a kilometre apart is theirs to choose from, by each place's street and town (D187), so a
county whose map lacks hamlets and villages shows longer lines to choose from.

## Not yet in place

- Retention (Q4) for people's records: posts and messages (D177), attendance (D178),
  applications (D179), survey responses (D180), media (D181) and the audit log (D182) are
  deleted on time, and so are households nobody has used for three years (D186). Deletion
  versus audit (Q5) is answered and built (D164), and so is erasing again
  after a restore (D173).
- Object storage for media: undecided. Media bytes are kept in the database (D103), and reports
  are made on request.
- Texts (Q9): built behind the county's switch (D188), but the county must register its A2P 10DLC
  brand and campaign before turning it on.
- A permission a release adds for existing tenants' roles, such as `incident.manage` (D165),
  goes in a data migration (D171); none is needed until a tenant exists outside development. A
  tenant's own domains, languages, settings and geography change with `BrightTime.Provision
  update` (D174).
- Signed images and an attested SBOM, which wait for a registry and a release pipeline.
