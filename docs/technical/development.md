# Development

- [Tools](#tools)
- [Building](#building)
- [Tests](#tests)
- [CI](#ci)
- [Adding a feature slice](#adding-a-feature-slice)
- [Conventions the build enforces](#conventions-the-build-enforces)

Setting up a machine, including a test database in a container and running the app on the
Android emulator, is in [installation.md](installation.md#part-2-set-up-to-develop); this
repository's own machines are in [HANDOFF.md](../HANDOFF.md#setting-up-a-machine).

## Tools

- The .NET SDK named in `global.json` (10.0.200, rolling forward to the latest feature band).
- PostgreSQL 18 with PostGIS 3.6, or Docker (`postgis/postgis:18-3.6`).
- Docker, for the compose stack and for Testcontainers.
- On Windows, Git Bash or WSL for `db/apply-schema.sh`.
- For the app: the MAUI Android workload (`dotnet workload install maui-android`), the Android SDK
  and a JDK; a Mac for iOS.

## Building

```bash
dotnet build
```

Analysers run at `latest-all` with warnings as errors, and package versions are central
(`Directory.Packages.props`). The solution file is `BrightTime.slnx`.

## Tests

Tests are xUnit v3 on Microsoft.Testing.Platform (`global.json` selects the runner), with Shouldly.

| Project | Covers | Needs |
|---|---|---|
| `BrightTime.SharedKernel.Tests` | Ids, results, paging, text | nothing |
| `BrightTime.Localisation.Tests` | Every key in all six catalogues, ICU syntax, plurals | nothing |
| `BrightTime.Architecture.Tests` | The module dependency order; contracts depend only on the shared kernel; only clocks read the time | nothing |
| `BrightTime.Ui.Shared.Tests` | The app's screens and offline roster, without a device: rendered to HTML, or pressed with bUnit | nothing |
| `BrightTime.Infrastructure.Tests` | Key vault, field encryption, outbox, job runner, audit | a database for some |
| `BrightTime.Modules.*.Tests` | Each module's rules | a database for most |
| `BrightTime.Seed.Tests` | The seed | a database |
| `BrightTime.IntegrationTests` | The schema, RLS, the tenant-isolation matrix, schema drift, migrations, tenant provisioning, the database rules (the conversation safety trigger and others) | a database, or Docker for Testcontainers |
| `BrightTime.Web.Tests` | Pages and consoles end to end in process, the console route matrix, the youth-record guard | `BRIGHTTIME_TEST_CONNECTION` |
| `BrightTime.Api.Tests` | Every API area end to end in process, including D65 and D66 | `BRIGHTTIME_TEST_CONNECTION` |
| `BrightTime.E2E.Tests` | Playwright in Chromium and WebKit: axe-core on every public route in six locales, keyboard-only use, the finder with JavaScript off | `BRIGHTTIME_TEST_CONNECTION` and installed browsers |

**Running them.** Point the tests at a cluster of their own, never one holding real data: the
fixtures create cluster-wide roles, and drop and recreate `brighttime_*` databases.

```bash
BRIGHTTIME_TEST_CONNECTION="Host=127.0.0.1;Port=5433;Database=brighttime;Username=postgres;Trust Server Certificate=true" dotnet test
```

- Apply the schema to that database first (`db/apply-schema.sh`), and again after any DDL
  change.
- **Without the variable, database tests skip silently and the run still passes.** The integration
  project starts its own container through Testcontainers instead; the Web, Api and E2E tests
  skip.
- One suite per database server at a time: the fixtures use fixed database names
  (`brighttime_apitest`, `brighttime_consoletest`, `brighttime_e2etest`, …).
- Run one class with `dotnet test --project tests/BrightTime.Api.Tests -- --filter-class "*BadgeApiTests"`.
- Install the E2E browsers once per machine, after a build:
  `pwsh artifacts/bin/BrightTime.E2E.Tests/debug/playwright.ps1 install chromium webkit`.
  A failure leaves a trace in `artifacts/e2e-traces/`.
- **Waiting for something after a response** (an account registration makes, an email, an
  audit row the dispatcher writes): use `Eventually.UntilAsync` or `Eventually.SomethingAsync`
  (`tests/Shared`, in every test project). It reads every 50 ms for up to 30 seconds and then
  throws, naming what it waited for and the last value it read (D175).
- **Testing an app screen.** Most app screen tests render the screen to HTML (`HtmlRenderer`) and
  read what it shows. To type, press, choose or submit, derive from `ScreenPressTests` (bUnit,
  D198). `StartAsync(api)` puts the app's own services over a `FakeApi` and signs in. Then:
  - `Render<TScreen>()`, and wait for what the screen loads (`WaitForAssertion`);
  - fire events with bUnit's async helpers (`ChangeAsync`, `InputAsync`, `KeyDownAsync`,
    `ClickAsync`, `SubmitAsync`): the analysers refuse the blocking ones;
  - read what was sent with `api.SentTo(method, path)`, whose `Body` was read as it arrived, and
    where the screen went with `Address`;
  - find a button by its words with `Button(screen, "Save")`; a screen for someone signed out
    starts with `StartAsync(api, signIn: false)`; a platform service (passkeys, location) is a
    stand-in registered before `StartAsync`, since the app's own registrations only fill gaps;
    `ScreenPressTests` has one for the share sheet (`ShareSheet`), the system browser (`Browser`)
    and push (`Phone`), each keeping what it was handed.
  bUnit is pinned at 2.11.3, the approved version; it takes ASP.NET Core 10.0.12 or later.
  Moving to a later bUnit is a package upgrade like any other.

The full suite is 2024 tests (at D200), all passing against PostgreSQL 18.6 and PostGIS 3.6.4.

**Windows isn't Linux.** CI and production run on Linux, and some failures only happen there:
native libraries, and code that is only thread-safe on Windows (`AesGcm` was, by luck). Run a
suspect test class in the SDK container, with a copy of the tree so the fixtures find
`db/schema`:

```bash
MSYS_NO_PATHCONV=1 docker run --rm \
  -e "BRIGHTTIME_TEST_CONNECTION=Host=host.docker.internal;Port=5434;Database=brighttime_main;Username=postgres;Trust Server Certificate=true" \
  -v "$PWD:/src:ro" -v "$HOME/.nuget/packages:/root/.nuget/packages" \
  mcr.microsoft.com/dotnet/sdk:10.0-noble bash -c \
  'mkdir /work && tar -C /src --exclude=./artifacts --exclude=./.git -cf - . | tar -C /work -xf - && cd /work && dotnet test --project tests/BrightTime.Infrastructure.Tests'
```

## CI

`.github/workflows/ci.yml` runs on every push to `main`, every pull request, and every Monday at
06:00 UTC. The weekly run is for NuGet's audit (D157): a restore fails on any package with a
known advisory, but only a restore that does something checks, so a new advisory against
packages that haven't changed waits for the next run.

| Job | Does |
|---|---|
| build and unit tests | Restore, a Release build, `dotnet format --verify-no-changes`, and `dotnet test` |
| Android app builds | Installs the MAUI Android workload and builds the app, with its format check |
| schema | Applies the DDL in order, checks every module table has row-level security, and checks the app role can't bypass it |
| finder query plans | Runs the seven finder scenarios at 50,000 listings, fails on a sequential scan of `listing_search` or estimates off by more than 10×, and keeps the plans |
| accessibility | The E2E gate against a PostGIS service, keeping traces of failures |
| web and API suites | Both suites against a PostGIS 18-3.6 service, with the `C.UTF-8` collation and 300 connections (D70) |
| backup and point-in-time restore | `deploy/backup/drill.sh`: a base backup and WAL of a seeded source, restored to a moment into a clean server and fingerprinted (D154) |

`.github/workflows/supply-chain.yml` runs on the same triggers (D157):

| Job | Does |
|---|---|
| image api, web, jobs, seed | Builds the image from `deploy/`, keeps a CycloneDX SBOM and a report of every known vulnerability, and fails on a HIGH or CRITICAL one that has a fix |
| Dockerfiles | Trivy's configuration checks on `deploy/`, failing on HIGH or CRITICAL |

Accepted risks go in `.trivyignore.yaml` (images) or as `NuGetAuditSuppress` in
`Directory.Build.props` (packages), each with a reason and a date it lapses; `SupplyChainTests`
fails on one without them. Every action not from `actions/` is pinned to a commit.

The build job sets no `BRIGHTTIME_TEST_CONNECTION`: there the integration suite runs on
Testcontainers and the database suites skip, because their own jobs run them.

Every job has a `timeout-minutes`, a few times its usual length, so a stuck step fails instead
of running for six hours. The accessibility job's browser install, which fetches system packages
from the runner's apt mirror, stops at 10 minutes and tries once more (D175).

**Line endings.** On Windows, a CRLF checkout fails `dotnet format --verify-no-changes` on every
file. Check formatting as CI does, in a clone made with `core.autocrlf=false`.

## Adding a feature slice

The order that has worked through D66:

1. **Decide.** Write the decision in [plan/08-decisions.md](../plan/08-decisions.md) as
   *proposed*: what, why, what deviates from the plan, and what isn't done yet.
2. **Schema.** Change `db/schema/` (and `99-rls-and-grants.sql` for any new table's policies and
   grants). A youth-record table goes in the actor guard's list. Rebuild your test database.
   Then add the migration that makes the same change to a database holding data
   ([below](#migrations)); `MigrationTests` fails until the two match.
3. **Mapping.** Map the tables in the module's `DbContext` exactly as the DDL has them, including
   `jsonb` and `citext` column types and the indexes. `SchemaDriftTests` holds the two together.
4. **Module.** Write the service in the module, reading inside `db.InTransactionAsync`. Talk to
   other modules only through their contracts; publish changes with `db.PublishAsync`. Return
   `Result<T>` with an `Error` code for every refusal.
5. **Permissions.** Add any new permission to `Permissions` and its roles to `BrightTimeRoles`.
   Check organisation scope with `OrganisationScopeRequirement`.
6. **Audit.** Record youth-record access with `AuditTrail.RecordInTransactionAsync` in the same
   transaction. Mark endpoints and pages `[YouthRecord(action)]` and DTOs `[YouthData]`.
7. **Endpoints or pages.** API routes map to `ApiProblems.From(error)` on failure. Console pages
   are static SSR forms: post, then redirect with `?done=`.
8. **Words.** Every new string, including each `error.<code>`, goes into all six catalogues. Mark
   machine-drafted text in `@@drafts`.
9. **Tests.** At least one end-to-end test through the API or the console, as the real login
   (not the superuser), so RLS and the actor guard are exercised.
10. **Docs.** Update [HANDOFF.md](../HANDOFF.md), the *Built* note in
    [plan/05](../plan/05-api-surface.md), and these documents where the slice changes them.

## Migrations

`db/schema` is what you read and change; `db/migrations` is how a deployed database gets there
(D171). Every change to `db/schema` comes with the next file in `db/migrations`:

- **Name** it `NNNN-lower-case-words.sql`, the next number. Two branches that take the same
  number can't both merge: the second has two files with one number.
- **Make the same change.** `MigrationTests` builds a database from `db/schema` and one from the
  migrations, and fails on any difference: columns, constraints, indexes, functions, triggers,
  policies, grants, owners, comments, and every table's rows. Its message lists them.
- **Add columns at the end** of the table in `db/schema` too. A migration can only add a column at
  the end, and the comparison ignores column order, so a column added in the middle of
  `db/schema` differs from production in a way no test sees.
- **Never edit a file that has run anywhere** outside your own machine, and never edit
  `0000-baseline.sql`. A database that ran it refuses to migrate once it changes. Fix forward.
- **One transaction per file.** It all happens or none of it does. For `create index
  concurrently`, which can't run in one, start the file with `-- migrate:no-transaction` and keep
  it safe to run again (`if not exists`).
- **Mind the locks.** Each file waits at most 10 seconds for a lock. Prefer changes that don't
  rewrite a big table, add a constraint `not valid` and validate it in a later file, and backfill
  in batches.
- **Data migrations** (a backfill, a permission every tenant's roles need) do nothing on an empty
  database, or the comparison sees rows `db/schema` doesn't make.
- **No `begin atomic` function bodies:** the runner splits files at semicolons, as psql does,
  and refuses them. Write the body dollar-quoted.

Try it on a database of your own: `dotnet run --project src/BrightTime.Migrate -- --connection
"…" --migrations db/migrations`.

## Conventions the build enforces

| Rule | Enforced by |
|---|---|
| Modules reference only the contracts they're allowed | `ModuleBoundaryTests` |
| Only clocks read the system time (`IClock`, `TimeProvider`) | An architecture test |
| EF mapping equals the DDL, both ways | `SchemaDriftTests` |
| `db/migrations` builds what `db/schema` builds, and the files are numbered with no gaps | `MigrationTests` (D171) |
| A cross-schema foreign key goes to a shared reference table, or into a module the owner may reference | `CrossSchemaForeignKeyTests` (D70) |
| Every module table has RLS; the app role can't bypass it | CI's schema job, `TenantIsolationMatrixTests` |
| Every console route refuses other tenants and other organisations | `ConsoleRouteMatrixTests` |
| An endpoint that can return youth data declares `[YouthRecord]` | The start-up guard, `YouthRecordGuardTests` |
| Every string exists in all six catalogues | `CatalogueTests` |
| A new public page is in `PublicRoutes`, so axe and the keyboard gate see it | `AccessibilityTests`, `KeyboardTests` |
| In-page links use `SamePageLink`, never a bare `#id` (`<base href="/">` sends it home) | Review, and the keyboard gate |
| Formatting, including `using` order (System first) | `dotnet format` in CI |
| No sequential scan in the finder's plans | CI's plans job |
| The app's privacy manifest, permissions, usage descriptions and packages match `Store/declarations.json` | `StoreDeclarationTests` (D167) |
| A module's `ISubjectErasure` is registered in the website as in the API and the worker | `DeleteAccountPageTests` (D167) |
| The privacy notice names every kind of data `Store/declarations.json` declares | `PrivacyNoticeTests` (D168) |

More of the traps, such as the static SSR form rule, draining queues in tests and shared test
accounts, are in [HANDOFF.md](../HANDOFF.md#conventions-that-bite).
