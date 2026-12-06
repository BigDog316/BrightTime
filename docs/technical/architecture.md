# Architecture

- [Hosts](#hosts)
- [Solution layout](#solution-layout)
- [Modules](#modules)
- [How modules talk](#how-modules-talk)
- [Tenancy](#tenancy)
- [The request pipeline](#the-request-pipeline)
- [The outbox and the job queue](#the-outbox-and-the-job-queue)
- [The finder](#the-finder)
- [The app](#the-app)
- [Localisation](#localisation)

## Hosts

```
                 ┌───────────────── nginx (TLS, host names) ─────────────────┐
                 │                                                           │
        ┌────────▼────────┐                                         ┌────────▼────────┐
        │  BrightTime.Web │  finder (static SSR), consoles,          │  BrightTime.Api │  /api/v1 for the app
        │                 │  account pages, app-link files           │                 │  and integrations
        └────────┬────────┘                                         └────────┬────────┘
                 │                 ┌──────────────────┐                      │
                 └────────────────►│ PostgreSQL 18 +  │◄─────────────────────┘
                                   │ PostGIS 3.6      │
                                   └────────▲─────────┘
                                            │
                                   ┌────────┴─────────┐
                                   │ BrightTime.Jobs  │  outbox dispatch, delivery jobs,
                                   │  (worker)        │  scheduled sweeps
                                   └──────────────────┘
```

| Host | Project | What it serves | Database logins |
|---|---|---|---|
| Web | `src/BrightTime.Web` | The public finder (works with JavaScript off, D7), listing, collection, neighbourhood and organisation pages, account pages (sign-in, reset, claim, security, terms), the provider and organiser consoles, `/.well-known` app-link files | `Finder:ConnectionString` (a member of `brighttime_app`; enters `brighttime_finder` for search, D13), `Auth:ConnectionString` (`brighttime_auth`) |
| Api | `src/BrightTime.Api` | `/api/v1`: JSON for the app, public reads, webhooks, Open Badges documents | `ConnectionStrings:App`, `ConnectionStrings:Auth` |
| Jobs | `src/BrightTime.Jobs` | No HTTP surface. Dispatches the outbox, runs delivery and scheduled jobs. Web's and Api's readiness probes report its queue lag | `ConnectionStrings:Jobs` (`brighttime_jobs`) |

The three hosts are composed from the same modules, so a module's rules hold whichever host runs
it. `BrightTime.Hosting` holds what Web and Api share: tenancy, the principal, audit, health,
localisation middleware, mail and the data-protection key ring.

A one-shot **seed** container (`src/BrightTime.Seed`) loads the Kettle County tenant
([seed.md](../seed.md)).

## Solution layout

| Path | Contents |
|---|---|
| `src/BrightTime.SharedKernel` | Ids, `Result` and `Error`, paging cursors, `IClock`, privacy attributes (`[YouthData]`, `[YouthRecord]`), text helpers |
| `src/BrightTime.Abstractions` | Interfaces for things outside the process: `IKeyVault`, payments, geocoding, storage, screening, reporting, messaging |
| `src/BrightTime.Infrastructure` | EF base context and tenancy interceptor, one data source (pool) per connection string (D156), outbox, job runner, audit trail, field encryption, key vault, email |
| `src/BrightTime.Hosting` | Shared host plumbing (above) |
| `src/BrightTime.Localisation` | The six catalogues (`Strings/*.json`) and `Text`, with no ASP.NET dependency so the app can use them |
| `src/BrightTime.Modules.<Name>` and `.Contracts` | One module each (below) |
| `src/BrightTime.Reporting` | Report rendering (PDF with QuestPDF, Excel, CSV) and the provider report runner |
| `src/BrightTime.Ui.Shared`, `.Ui.Design`, `.Mobile` | The app: Razor screens and API client, styles, and the MAUI host |
| `src/BrightTime.Seed` | The Kettle County seed |
| `db/schema/` | The DDL, applied in file order by `db/apply-schema.sh` |
| `db/queries/`, `db/explain/` | The finder's reference query, and its measured plans |
| `deploy/` | Dockerfiles, `compose.yml`, nginx and Postgres init |
| `tests/` | One project per area (see [development.md](development.md)) |

## Modules

Each module owns one PostgreSQL schema and one EF Core `DbContext` (`SchemaName`, its own
migrations-history table name). Other modules see it only through its `.Contracts` assembly.

| Module | Schema | Owns | State |
|---|---|---|---|
| Platform | `platform` | Tenants and domains, geography (neighbourhoods, schools), taxonomy, wording overrides, the outbox and job queue, audit, data-protection keys | Built |
| Identity | `identity` | Accounts, credentials and passkeys, refresh tokens, roles, guardian links, consent, youth capabilities, terms | Built |
| Directory | `directory` | Organisations, sites, hours, memberships and invitations, clearances (status only), vetting | Built |
| Opportunities | `opportunity` | Listings, sessions and occurrences, revisions, the search projection, collections, saved items, interests, reminders | Built |
| Enrollment | `enrollment` | Family profile, shares, forms, eligibility, applications, waivers and signatures, seats and waitlists, enrolments, fees and payments | Built |
| Attendance | `attendance` | Attendance records, sync batches, check-in tokens, devices | Built |
| Notifications | `notify` | Push devices, preferences, the inbox, deliveries | Built |
| Community | `community` | Conversations, messages, broadcasts, screening holds (M3); the moderation queue for held messages (D114) and reported messages (D115). Spaces and posts are M5 | Messaging, reports and moderation of messages built |
| Learning | `learning` | Learner profiles, participation, issuers and keys, badge classes and assertions, playlists and progress, unlock rules (D65 to D67). Goals, skills, projects and exports to come | Partly built |
| Workforce | `workforce` | Mentor profiles and availability (D129); training courses, requirements and progress (D130); the gig board's gigs and applications (D131); assignments behind clearance and training, with a nightly sweep on the worker (D132); hours logged and approved (D133); the curriculum library, vetted by the county and adopted for listings (D134); courses awarding the county's badge, which Learning signs on the worker (D135); a morning sweep on the worker for training running out and hours waiting (D136). It reads Opportunities' contracts for listings | Mentors, training, gigs, assignments, hours and curriculum built |
| Landscape | `landscape` | The asset inventory: entered, imported, verified, merged, with reviewed photos (D137); field campaigns, supervised assignments, offline bundles, idempotent sync and review (D138), captured in the app (D139); resident and youth surveys with barriers, answered anonymously, read suppressed (D140); census populations by neighbourhood and supply against need, worked out nightly (D141); GTFS timetables, travel times by our own RAPTOR router and seats within reach (D142); the opportunity desert score, explained by its drivers (D143). Dashboards and the research export to come | Assets, field collection, surveys, supply against need, transit reach and desert scores built |
| Analytics, Integrations | `analytics`, `integration` | Suppressed rollups; external systems | Schema only |

**Dependencies.** A module may reference the contracts of the modules beneath it in this order,
and never the other way:

| Module | May reference the contracts of |
|---|---|
| Platform | none |
| Identity | Platform |
| Directory | Platform, Identity |
| Opportunities | Platform, Identity, Directory |
| Notifications | Platform, Identity |
| Enrollment | Platform, Identity, Directory, Opportunities |
| Attendance | Platform, Identity, Directory, Opportunities, Enrollment |
| Learning | Platform, Identity, Directory, Opportunities, Enrollment, Attendance, Workforce |
| Community | Platform, Identity, Directory, Opportunities, Enrollment, Learning |
| Workforce | Platform, Identity, Directory, Opportunities |
| Landscape | Platform, Identity, Directory, Opportunities |
| Analytics | Platform, Identity (the facts come in from `BrightTime.Rollup`, outside the modules, D144) |

`ModuleBoundaryTests` in `BrightTime.Architecture.Tests` fails the build on any other reference,
and on a module referencing another module's implementation rather than its contracts.

## How modules talk

1. **Asking.** A module calls another's query interface (`IDirectoryQueries`,
   `IEnrolmentQueries`, `IAttendanceQueries`, …), implemented in the owning module and
   registered by the host. It returns contract records. No `DbContext` crosses a module line, and
   application SQL never joins across schemas. The one exception is the finder's search
   projection, `opportunity.listing_search`, a read model fed by messages.
2. **Reacting.** The originating module publishes a contract message in the same transaction as
   its change:

   ```csharp
   await db.PublishAsync(tenant.TenantId, new AttendanceChanged(enrollmentId), ct);
   ```

   The message lands in `platform.outbox_message`. The worker's dispatcher fans it out to one
   delivery job per handler (`IModuleMessageHandler<T>`, registered with
   `services.AddMessageHandler<TMessage, THandler>()`), so one failing handler retries alone (D27).

Messages and their handlers today:

| Message | Published by | Handled by |
|---|---|---|
| `SiteChanged`, `OrganisationStatusChanged`, `TaxonomyTermChanged` | Directory, Platform | Opportunities: re-projects affected listings into search |
| `NotificationRequested` | Any module | Notifications: the inbox and push, under the person's preferences and quiet hours. Email delivery of notifications isn't built yet |
| `AttendanceChanged` | Attendance (every write path) | Learning: rebuilds that enrolment's participation record |
| `EnrolmentAccountChanged` | Enrollment (linking a member to an account) | Learning: moves participation to or from the account |
| `FamilyNamesChanged` | Enrollment (a member added, changed or linked) | Learning: makes a shown portfolio private if its display name now carries a family name, and asks for a notification (D80) |

3. **Asking upwards.** Sometimes a lower module needs an answer only a higher one has. The lower
   module states the question as an interface in its own contracts, and the higher module
   implements it. Eligibility (Enrollment) asks what a young person has achieved through
   `IAchievementQueries`; Learning answers it (D67). Enrollment registers a default that answers
   "nothing", and a host that runs Learning replaces it.

## Tenancy

A tenant is a county or region. Every request belongs to exactly one:

- **By host name** (`Tenancy:Mode=Host`, the default). The request's host is looked up in
  `platform.tenant_domain`, the only table readable before a tenant is known. An unknown host is
  a 404, which is why `localhost` alone shows nothing in development: use `kettle.localhost`.
- **Fixed** (`Tenancy:Mode=Fixed` with `Tenancy:TenantId`), for a single-tenant install.

The tenant's own address (`SiteContext.BaseUrl`) is built from its primary domain, never from the
request's `Host` header. Every link BrightTime puts in an email, a calendar file, a passkey relying
party or a badge comes from it.

Inside the database, the tenant is a transaction-local setting (`brighttime.tenant_id`) that
every module context sets at the start of each transaction. Module code therefore reads inside
`db.InTransactionAsync(...)`. See [data-and-security.md](data-and-security.md) for the policies
that use it.

## The request pipeline

Api (`src/BrightTime.Api/Program.cs`), in order:

1. Exception handler and status-code pages; HSTS and HTTPS redirection outside Development
   (health probes are exempt).
2. `ApiTenantMiddleware`: host → tenant.
3. Rate limiting: the `public` policy (300 requests a minute per client by default) and the
   sign-in policy (10 a minute).
4. Authentication: bearer JWT.
5. `ActorMiddleware`: the signed-in person, their memberships and capabilities; sets
   `brighttime.actor_id` for the database.
6. `ApiLocaleMiddleware`: the response language (`?locale=`, then the person's choice, then
   `Accept-Language`, then the tenant default), reported in `Content-Language`.
7. Authorization: policies and requirement handlers.
8. `AuditFlushMiddleware`: the request's audit rows are written before the response.
9. Endpoints, under `/api/v1`.

The Web host runs the same sequence with cookie authentication, a remembered language cookie,
antiforgery, and Blazor's static server rendering.

## The outbox and the job queue

- **Queue.** `platform.job`, a hand-rolled Postgres queue (D2): `JobRunner` claims due jobs with
  `FOR UPDATE SKIP LOCKED`, holds a lease (`Jobs:LockDuration`), retries with backoff, and marks a
  job `dead` after its last attempt.
- **Outbox.** `OutboxDispatcher` polls `platform.outbox_message` every second and enqueues one
  delivery job per registered handler.
- **The worker's role.** `brighttime_jobs` has a permissive policy on the queue and outbox tables
  only, so it can claim across tenants there and nowhere else. Every job runs under its message's
  tenant.
- **Scheduled work** runs as jobs or background services in the worker: reminders, capability
  recomputation on birthdays and after a terms change (`TermsSweep`), Stripe events, listing
  projection, and audit partition upkeep (`AuditPartitionMaintenance`).
- **Health.** `/health/ready` reports the oldest undispatched message and the oldest due job,
  degraded past one and five minutes (`Health:*`).

## The finder

- Public search reads only `opportunity.listing_search`, the projection, through the
  `brighttime_finder` role (`BYPASSRLS`, select on that table and its word list, D13, D197),
  entered with `SET LOCAL ROLE`. The query is `db/queries/search-listings.sql`.
- Text search is full text, stemmed in English and Spanish (D6), in the county's configuration.
  A listing is indexed in its own language, so when the words as written match nothing there
  (D113), they are tried as every catalogue language reads them. When they match nothing there
  either, each word not among the county's published words (`opportunity.search_word`) becomes
  its nearest one there by strict word similarity, and the corrected words are searched, with a
  notice saying so (D197).
- The map is a server-drawn SVG of the tenant's neighbourhoods: no tiles, no coordinates (D21).
- Paging is by cursor, and every page of one search is computed at the same instant
  (`SearchQuery.AsOf`), so relevance can't drift between pages.
- Measured plans for seven scenarios at 50,000 listings are committed under `db/explain/`, and CI
  fails on a sequential scan of `listing_search`.

## The app

`BrightTime.Mobile` is a .NET MAUI Blazor Hybrid host for Android and iOS. Its screens and API
client are in `BrightTime.Ui.Shared`, which runs and is tested without a device.

- It talks to the Api host only, with 10-minute access tokens and rotating refresh tokens kept in
  the platform's secure storage.
- Passkeys use Credential Manager on Android and the system API on iOS. External sign-in runs in
  the system browser and hands the app a one-time code bound to its PKCE challenge (D41).
- The offline roster (D52) seals marks with AES-GCM under a key in the keychain, syncs them once
  through `/org/{orgId}/attendance/batch`, locks after 72 hours without contact, and wipes itself
  when the server says the device is revoked.
- Field capture (D139) keeps a collector's packs, records and photos in the same sealed store,
  named by their account, sends them through `/field/observations/batch` 100 at a time under a
  field device id of its own, and takes the position only when a record is saved.
- Debug builds talk to `http://10.0.2.2:8000/api/v1/` as `kettle.localhost`, which is the
  compose stack seen from the Android emulator.

## Localisation

- Six locales: `en`, `es`, `zh-Hans`, `bn`, `ht`, `ar`. Arabic is right to left throughout.
- Catalogues are JSON with ICU plurals (D20) in `src/BrightTime.Localisation/Strings/`. Every key
  must exist in all six (`CatalogueTests`). Text awaiting review is listed by key prefix in each
  catalogue's `@@drafts`.
- A tenant overrides any string per locale (**Wording** in the organiser console), stored in
  `platform.resource_override` and loaded per request.
- The API returns error codes rather than prose. Clients show `error.<code>` from the catalogue
  in the person's language (see [api.md](api.md#errors)).
- Listing content is translated per listing (`listing_translation`). Machine translations are
  marked as such on the page.
