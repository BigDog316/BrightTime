# Installing BrightTime

How to get BrightTime running, from a quick look on one machine to a county's production install.

- [Part 1: Try it on one machine](#part-1-try-it-on-one-machine)
- [Part 2: Set up to develop](#part-2-set-up-to-develop)
- [Part 3: Install it for a county](#part-3-install-it-for-a-county)
- [Upgrading](#upgrading)

The settings named here are described in full in [configuration.md](configuration.md), and running
the system day to day in [operations.md](operations.md). Where this guide and those disagree,
those are the reference.

## Part 1: Try it on one machine

The whole system runs in containers with one command, seeded with Kettle County, a made-up New
York county with its organisations, listings and staff. Nothing here is fit for real people's
data: every password and key in the compose file is local only.

### What you need

- **Docker** with Compose: Docker Desktop on Windows or a Mac, or Docker Engine on Linux.
- **Git**, to get the code.
- Free ports on 127.0.0.1: **8000** (the site), **8025** (mail) and **5432** (the database).

### Start it

```bash
git clone https://github.com/BigDog316/BrightTime.git
```

```bash
cd BrightTime
docker compose -f deploy/compose.yml up --build
```

The first run builds four images (web, api, jobs and seed), then starts these:

| Service | What it is | Reached at |
|---|---|---|
| `postgres` | PostgreSQL 18 with PostGIS 3.6. The schema and the hosts' logins are made on first boot | `127.0.0.1:5432` |
| `seed` | Loads Kettle County, then exits | |
| `web`, `api`, `jobs` | The website and consoles, the API, and the worker | through nginx |
| `nginx` | The way in: `/api/` to the API, everything else to the website | `http://kettle.localhost:8000` |
| `mailpit` | Catches every email the system sends | `http://localhost:8025` |
| `clamav` | Virus-scans every upload | |

ClamAV downloads its signatures on first start, which takes a minute or two. Until then, uploads
are refused as unchecked.

### Use it

- **Browse `http://kettle.localhost:8000`.** Plain `localhost` gives a 404: the county is found
  from the host name. Browsers resolve `*.localhost` to your own machine without any setup.
- **Sign in as staff or an organiser** at `/dev/sign-in`, which lists the seeded accounts and
  signs in as one, without a password. For example, `organiser@kettle.example.org` is a network
  organiser and `admin@<organisation>.example.org` owns an organisation. This page exists only
  in development.
- **Make a family account** from the sign-in page, `/sign-in`. The email with a link to choose a
  password arrives in Mailpit, at `http://localhost:8025`.
- **Read the user guides** ([../user/README.md](../user/README.md)) for what each kind of
  person can do. They were written against this seed.

### Stop it, and start again clean

```bash
docker compose -f deploy/compose.yml down
```

The database is kept in a volume between runs. The schema is applied on first boot only, so after
pulling a change under `db/schema/`, remove the volumes and start again:

```bash
docker compose -f deploy/compose.yml down -v
```

`down -v` also removes ClamAV's signatures and, if you made one, the geocoder's import.

### Optional: searching near an address

Searching near an address needs the county's own geocoder, Nominatim. It's behind a profile because
its first import of New York State is long and needs a lot of disk. Kettle County is fictional, so
its own addresses aren't found; a real county's are.

```bash
docker compose -f deploy/compose.yml --profile geocoding up nominatim
```

Once the import has finished, start the stack with the hosts pointed at it:

```bash
BRIGHTTIME_GEOCODER_URL=http://nominatim:8080 docker compose -f deploy/compose.yml --profile geocoding up -d
```

## Part 2: Set up to develop

### Tools

- **The .NET SDK** named in `global.json` (10.0.200, rolling forward to the latest feature band).
- **Docker**, for the compose stack, a test database and Testcontainers.
- **PostgreSQL's client tools** (`psql`), and on Windows **Git Bash** or WSL, to run
  `db/apply-schema.sh`.
- **For the app:** the MAUI Android workload (`dotnet workload install maui-android`), the Android
  SDK and a JDK. Building for iOS needs a Mac
  ([below](#run-the-app-on-a-mac-the-ios-simulator-and-an-iphone)).

```bash
dotnet build
```

The solution is `BrightTime.slnx`. Analysers run with warnings as errors, and package versions are
set centrally in `Directory.Packages.props`.

### A database for the tests

Give the tests a PostgreSQL cluster of their own, **never one that holds real data**: the schema
makes cluster-wide roles, and the test fixtures drop and recreate `brighttime_*` databases and
`bt_*_login` roles. A container on a spare port does it (5434 here):

```bash
docker run -d --name brighttime-scratch -p 127.0.0.1:5434:5432 -e POSTGRES_HOST_AUTH_METHOD=trust postgis/postgis:18-3.6 -c max_connections=300
```

Apply the schema to it, from Git Bash or a Unix shell:

```bash
db/apply-schema.sh brighttime 127.0.0.1 5434 postgres
```

Apply it again after any change under `db/schema/`.

### Run the tests

Set the connection on every run. Without it, every database test is skipped and the run still
passes:

```bash
BRIGHTTIME_TEST_CONNECTION="Host=127.0.0.1;Port=5434;Database=brighttime;Username=postgres;Trust Server Certificate=true" dotnet test
```

The browser tests (`BrightTime.E2E.Tests`) need Playwright's Chromium and WebKit, installed once
per machine after a build:

```bash
pwsh artifacts/bin/BrightTime.E2E.Tests/debug/playwright.ps1 install chromium webkit
```

Without them those tests skip, except in CI, where they fail. [development.md](development.md)
says what each test project covers and the conventions the build enforces.

### Run the app on an Android emulator

1. Start the compose stack ([Part 1](#start-it)).
2. Boot an emulator from the Android SDK.
3. Build and deploy with the `Install` target. A plain `adb install` of a Debug build crashes on
   start, because Debug keeps its assemblies outside the APK:

   ```bash
   dotnet build src/BrightTime.Mobile -t:Install -f net10.0-android -p:JavaSdkDirectory="<your JDK>" -p:AndroidSdkDirectory="<your Android SDK>"
   ```

A Debug build talks to the compose stack at `http://10.0.2.2:8000/api/v1/` (the emulator's name
for your machine), as `kettle.localhost`. On Windows, a long checkout path can break the Android
build (`aapt2`), so keep the checkout near the root of a drive.

### Run the app on a Mac: the iOS simulator and an iPhone

**Not tried yet.** The iOS app has never been compiled, so this is the plan for its first build,
not a record of one. Expect the first build to find problems. The project only offers
`net10.0-ios` on a Mac.

On the Mac:

1. Install Xcode from the App Store, open it once, and let it install its components. If the
   build wants a different Xcode version, it says which.
2. Install the .NET SDK named in `global.json`, Docker, and the iOS workload
   (`dotnet workload install maui-ios`).
3. Clone the repository and start the compose stack ([Part 1](#start-it)).

**The address.** A Debug build calls `http://10.0.2.2:8000/`, which is the Android emulator's name
for the computer it runs on. The iOS simulator shares the Mac's own network, so give a simulator
build `localhost` instead. The `kettle.localhost` host header is set separately and stays as it
is:

```bash
dotnet build src/BrightTime.Mobile -f net10.0-ios -t:Run -p:BrightTimeApiBase=http://localhost:8000/api/v1/ -p:BrightTimeSiteBase=http://localhost:8000/
```

**Plain http.** iOS refuses plain http by default (App Transport Security), and
`Platforms/iOS/Info.plist` has no exception. If the app can't reach the stack, add one for local
addresses (`NSAllowsLocalNetworking`) to Debug builds only.

**An iPhone.** A phone can't reach the stack the way the simulator can:
- **The stack has to listen on your network.** `deploy/compose.yml` publishes nginx on
  `127.0.0.1:8000`, which only the Mac itself can reach. For a phone, change nginx's `ports` to
  publish on the Mac's network address instead, and build with the Mac's IP address in place of
  `localhost` in the two addresses. Anyone on the same network can then reach the stack, so do
  this on a network you trust.
- **Signing.** A device build has to be signed, with a provisioning profile for
  `org.brighttime.app` made in Xcode under your Apple ID. `Platforms/iOS/Entitlements.plist` asks
  for Associated Domains: universal links, and passwords and passkeys shared with the site (D35).
  As far as we know, a free Apple ID's personal team can't sign that. So either join the Apple
  Developer Program, or make the first device build without the entitlements, which leaves out
  links and passkeys.
- **Push notifications** need the paid program and a Firebase project in any case, with the
  project's config files in the app build. They aren't set up
  ([operations.md](operations.md#push-notifications)).

## Part 3: Install it for a county

There is no production deployment yet. This part puts together what one needs from what is built.
Read the [production checklist](configuration.md#a-production-checklist) alongside it.

### The pieces

| Piece | What it is | Notes |
|---|---|---|
| **PostgreSQL 18 with PostGIS 3.6** | One database for everything | Encrypted storage; WAL archived off the host |
| **Web** | The website and consoles | Image `deploy/web.Dockerfile`. Listens on 8080 in its container |
| **Api** | `/api/v1`, for the app, partners and the website's own calls | Image `deploy/api.Dockerfile`. Listens on 8080 |
| **Jobs** | The worker: emails, pushes, nightly jobs, retention | Image `deploy/jobs.Dockerfile`. One or more; they share the queue safely |
| **A reverse proxy** | TLS, and routing `/api/` to Api and the rest to Web | See [below](#7-the-reverse-proxy) |
| **clamd** | ClamAV's daemon, which scans every upload | Required; `clamav/clamav` keeps its signatures up to date |
| **An SMTP relay** | Account and notification email | Required. SPF, DKIM and DMARC for the sender's domain |
| **Migrate** and **Provision** | Tools an operator runs: the schema, and each county | Images `deploy/migrate.Dockerfile`, `deploy/provision.Dockerfile` |
| Optional | Nominatim, Stripe, Twilio, Firebase, sign-in providers | See [Optional services](#11-optional-services) |

The `seed` image loads the made-up Kettle County. It's for trying the system, not for a county.

### 1. Build the images

From the repository root:

```bash
docker build -f deploy/web.Dockerfile -t brighttime-web .
docker build -f deploy/api.Dockerfile -t brighttime-api .
docker build -f deploy/jobs.Dockerfile -t brighttime-jobs .
docker build -f deploy/migrate.Dockerfile -t brighttime-migrate .
docker build -f deploy/provision.Dockerfile -t brighttime-provision .
```

Push them to your registry. The supply-chain workflow scans images built the same way
([operations.md → Supply chain](operations.md#supply-chain)).

### 2. The database server

- PostgreSQL 18 with the PostGIS 3.6 extension available.
- Its data and its backups on **encrypted storage**. The parents' bill of rights tells families
  they are, and New York's `ny-ed-law-2d` pack requires it.
- For the finder's indexes, `shared_buffers` and `work_mem` of at least what compose uses (512 MB
  and 16 MB), and `max_connections` sized from the
  [connection budget](operations.md#connection-budget).
- **Point-in-time backups**: `wal_level = replica`, `archive_mode = on`, an `archive_command` that
  copies each segment off the host, `archive_timeout = 60`, and a base backup each night with
  `deploy/backup/base-backup.sh`. See [operations.md → Backups and restores](operations.md#backups-and-restores).
  A managed PostgreSQL's own point-in-time recovery can do the taking instead.

Make the database with the collation the schema is written for:

```sql
create database brighttime template template0 encoding 'UTF8' locale 'C.UTF-8';
```

### 3. Build the schema

The migrator builds an empty database from the frozen baseline, then applies every later
migration, and records what it ran. The first run needs a **superuser**, or a role that may create
the extensions and roles in the baseline. Run every later upgrade as that same role, since the
tables belong to the role that made them.

```bash
docker run --rm brighttime-migrate --connection "Host=…;Database=brighttime;Username=…;Password=…" --status
docker run --rm brighttime-migrate --connection "Host=…;Database=brighttime;Username=…;Password=…"
```

`--status` lists what has run and what would, and exits 3 when there's something to run.

### 4. The hosts' logins

The schema makes only group roles that can't sign in. Make one login per host, each with its own
strong password, and grant it its group:

```sql
create role bt_web_login  login password '…';
create role bt_auth_login login password '…';
create role bt_jobs_login login password '…';
grant brighttime_app, brighttime_finder to bt_web_login;
grant brighttime_auth to bt_auth_login;
grant brighttime_jobs to bt_jobs_login;
```

The hosts never connect as the superuser. Row-level security keeps each county's data apart, and
the superuser bypasses it.

### 5. Keys

Make each key once, keep it in your secret store, and give the same value to every host that
reads it. Generate a symmetric key with `openssl rand -base64 32`, and an RSA key with
`openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072`.

| Key | Setting | Hosts |
|---|---|---|
| The data master key: names, dates of birth, contacts and other sensitive fields are encrypted under keys derived from it | `Security__Keys__data-master-1`, and `Security__DataKeys__0__Version=1`, `Security__DataKeys__0__KeyRef=data-master-1` | Web, Api, Jobs |
| The data-protection ring key: sign-in cookies and form tokens | `Security__Keys__data-protection` | Web, Api |
| Access-token signing | `Auth__Tokens__SigningKeys__0__Id` (any name) and `__Key` | Api |
| The audit client hash | `Audit__ClientHashKey` | Web, Api |
| Badge signing, if badges are used (RSA, PEM) | `Security__SigningKeys__default` | Web, Api, Jobs |

**Back the keys up apart from the database.** A restored database is readable only with the same
data master key and ring key. Losing the data master key loses every encrypted field. How to rotate
each key, and what to do if one leaks, is in [operations.md → Keys](operations.md#keys).

### 6. Configure the hosts

Every setting is an environment variable, a double underscore standing for a colon. Besides the
keys above, the hosts need these:

| Setting | Web | Api | Jobs | Value |
|---|:-:|:-:|:-:|---|
| `ASPNETCORE_ENVIRONMENT` (Jobs: `DOTNET_ENVIRONMENT`) | ● | ● | ● | `Production` |
| `Finder__ConnectionString` | ● | | | As `bt_web_login` |
| `Auth__ConnectionString` | ● | | | As `bt_auth_login` |
| `ConnectionStrings__App` | | ● | | As `bt_web_login` |
| `ConnectionStrings__Auth` | | ● | | As `bt_auth_login` |
| `ConnectionStrings__Jobs` | | | ● | As `bt_jobs_login` |
| `Tenancy__PublicScheme` | ● | ● | ● | `https` |
| `Network__TrustedProxies__0` | ● | ● | | The reverse proxy's address |
| `Email__Host`, `__Port`, `__EnableSsl`, `__UserName`, `__Password`, `__From` | ● | ● | ● | Your SMTP relay, and a real sender |
| `Media__Clamd__Host` (and `__Port`, 3310 by default) | ● | ● | ● | Your clamd |
| `Auth__CheckBreachedPasswords` | ● | ● | | `true` |
| `Privacy__ErasureLedger` | | | ● | A folder synced off the host, like the WAL archive |
| `Privacy__BackupRetentionDays` | | | ● | How many days you really keep base backups and their WAL (14 by default) |

In containers, add `GSS Encryption Mode=Disable` to each connection string: the .NET images have no
Kerberos library. Leave `Auth__DevelopmentSignIn` unset. Outside Development, a missing required
setting stops the host at start-up, or stops the operation that needs it.

### 7. The reverse proxy

`deploy/nginx/dev.conf` is the model. The proxy must:
- route `/api/` and `/hubs/` to Api, and everything else to Web;
- pass `Host`, `X-Forwarded-For` and `X-Forwarded-Proto`;
- terminate TLS, with HSTS;
- add **no** security headers of its own: Web and Api send their own, and a second policy from
  the proxy would refuse the website's scripts and its widgets' framing;
- keep query strings out of its access log: they can carry what a family typed, such as an address;
- accept response headers well past 4 KB (`proxy_buffer_size 32k` in nginx). A network
  organiser's sign-in answers with about 4.3 KB of them, which nginx's default turns into a 502.

Give each county its own host name. The tenant file says which.

### 8. Start it

1. Run the migrator ([step 3](#3-build-the-schema)) whenever the images change, before the hosts.
2. Start clamd, then Web, Api and one or more Jobs workers.
3. Check each of Web and Api: `/health/live` says the process is up, and `/health/ready` says the
   database answers and the queues aren't behind. Health probes work by IP address, without a
   county's host name.

The hosts are up, but there's no county yet.

### 9. Bring on the first county

`BrightTime.Provision` makes a county from one file. The steps are in
[runbooks.md → Bringing a new tenant on](runbooks.md#4-bringing-a-new-tenant-on). In short:
1. **Write the tenant file** from `deploy/tenant-file.example.json`. It holds the county's name,
   time zone, languages, distance unit and privacy pack (`ny-ed-law-2d` for New York). It also
   holds its privacy contact and data location, its host names, places, school districts and
   schools, and at least two network organisers.
2. **Check it, then create it**, with a connection that bypasses row-level security (a superuser,
   or a login with `Options=-c role=brighttime_migrator`). The county is made closed: its site
   answers 503 until it's opened.

   ```bash
   docker run --rm -v "$PWD/county.json:/work/county.json:ro" brighttime-provision check --tenant /work/county.json --connection "…"
   docker run --rm -v "$PWD/county.json:/work/county.json:ro" brighttime-provision create --tenant /work/county.json --connection "…"
   ```
3. **Open it.** `activate` checks the county is complete, opens it, and emails each organiser a
   link to choose a password. It needs the mail settings:

   ```bash
   docker run --rm -e Email__Host=… -e Email__From=… -e Email__UserName=… -e Email__Password=… \
     -e Tenancy__PublicScheme=https brighttime-provision activate --slug <slug> --connection "…"
   ```

4. **Restart the worker**, which books each county's nightly jobs when it starts.
5. **Check** the site answers on its host name, both organisers can sign in, `/health/ready` is
   green, and the next morning the worker's log shows the county's nightly jobs ran.

Keep the tenant file: later changes to the county's host names, languages, places or schools are
made by editing it and running `plan`, then `update`.

### 10. The app

A release build of the app serves one county, named when it's built:

```bash
dotnet publish src/BrightTime.Mobile -f net10.0-android -c Release -p:BrightTimeApiBase=https://<county host>/api/v1/ -p:BrightTimeSiteBase=https://<county host>/ -p:BrightTimeLinkHost=<county host>
```

A release build without those three refuses to build. Signing it for the stores (a release
keystore for Android, a certificate for iOS) isn't set up in the repository, and the iOS app has
never been compiled. For the app's links and passkeys to work,
set `AppLinks__AndroidPackage`, `AppLinks__AndroidCertificateFingerprints__0` (and for iOS
`AppLinks__AppleAppIds__0`) in Web, and `Passkeys__AppOrigins__0` in Web and Api. Submitting to
the stores is in [store-submission.md](store-submission.md).

### 11. Optional services

Each is off until configured, and the system works without it.

| Service | What it adds | How |
|---|---|---|
| Nominatim | Sites placed on the map; searching near an address or school; address suggestions | Run it with the state's extract, set `Geocoding__Nominatim__BaseUrl` in Web, Api and Jobs. Never point it at a hosted geocoder: families' addresses must stay in the county ([operations.md → Geocoding](operations.md#geocoding)) |
| Stripe | Card payments for fees, on Stripe's own page | `Payments__Stripe__SecretKey` and `__WebhookSecret` in Api, and the webhook in Stripe ([operations.md → Payments](operations.md#payments)). Without it, fees are paid to the organisation and marked received by hand |
| Firebase Cloud Messaging | Push notifications to the app | `Push__Fcm__ProjectId` and `__ServiceAccountJson` in Jobs. Without it, pushes are only logged |
| Twilio | Reminders by text | `Sms__Twilio__AccountSid`, `__AuthToken`, `__MessagingServiceSid` in Web, Api and Jobs, the county's `notify.texts` switch, and A2P 10DLC registration first ([operations.md → Texts](operations.md#texts)) |
| Sign-in providers | Signing in with Google and others; Clever and ClassLink for schools | `Auth__External__<name>__…` in Web and Api ([configuration.md → Sign-in](configuration.md#sign-in-and-sessions)). School sign-in also needs the county's switch |
| District rostering | Grade and school from a district's OneRoster, Ed-Fi or SFTP files | A district connection in the console, with a signed agreement, and the credentials in `Security__Secrets__<ref>` for Jobs. Off until the county's switch is on |

### 12. Before real people use it

- Go through the [production checklist](configuration.md#a-production-checklist).
- Run the [restore drill](operations.md#backups-and-restores) against your own backups.
- Read what's still open before launch in the [M8 report](../m8-report.md#known-gaps): the
  penetration test, the manual accessibility audit, counsel's review of the legal texts, and
  native speakers' review of the translations.

## Upgrading

1. Build the new images.
2. Run the migrator's `--status`, then the migrator, as the role that owns the schema.
3. Restart Web, Api and the workers.

A migration that has run is never edited: a fix comes as a new one. A release that adds a
permission brings a data migration that gives it to existing counties' roles. If an upgrade goes
wrong, the way back is a newer migration or a restore, not a down migration.
