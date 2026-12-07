# M8 report: integrations, public API, hardening and launch readiness

The end-of-milestone report that [plan/09](plan/09-milestones.md) promises.
Written 2026-12-06. M8 ran from 2026-12-01 to 2026-12-06 in 52 slices, D149 to D200, and one fix
the report's own walk called for, D201:
- **for partners:** API keys and the public API's traffic (D149), widgets for partners' pages
  (D150), calendar feeds and the calendar widget (D151), and the map widget (D152);
- **hardening:** security headers and an enforced content security policy (D153), backups and the
  restore drill (D154), load testing and admission for the August opening (D155), one connection
  pool per connection string (D156), supply-chain scanning (D157), and key rotation (D159);
- **districts:** connections with their agreements (D158), the OneRoster sync (D160), roster
  retention (D161), school sign-in through Clever and ClassLink (D162), the Ed-Fi sync (D166), and
  OneRoster files over SFTP (D170);
- **people's rights and the law:** copies and corrections (D163), deleting an account (D164), the
  register of security incidents with Part 121's seven days (D165), store declarations (D167), the
  privacy notice and parents' bill of rights (D168), and the accessibility statement (D169);
- **running a county:** schema migrations (D171), provisioning a tenant (D172) and changing it
  (D174), and erasing again after a restore (D173);
- **retention**, Q4's periods kept by a nightly sweep (D176), then posts and messages (D177),
  attendance (D178), applications (D179), surveys (D180), media (D181), the audit log (D182) and
  idle households (D186);
- **finding things near you:** geocoding with the county's own Nominatim (D183), near a school
  and an address in the app (D184), miles (D185), an address in more than one place (D187),
  suggestions while typing (D192) and the address field as a combobox (D194);
- **notifications:** reminders by text (D188, D189), notification emails (D190), their settings on
  the website (D191), what can't reach an account (D193), one email a day (D195) and the tidy-up
  (D196);
- **quality:** test reliability (D175), typo tolerance (D197), and every app screen pressed in tests
  (D198 to D200).

The user guides and technical documentation were updated alongside each slice. Screenshots were
added to the guides on 2026-12-06.

**Not yet signed off, and not ready to be.** Three of the four acceptance criteria are met and
tested. The fourth, the pen test, waits on a vendor. Three more of plan/09's M8 lines need people
outside the team:
- the manual accessibility audit and screen-reader pass;
- store submission, with the iOS app never yet compiled;
- the vendor's penetration test and privacy review.

What can be built is built. The sections below give the detail.

## Acceptance

| Criterion | Status | Kept true by |
|---|---|---|
| A partner embeds a working search widget | Met. A widget is a page of the website, `/embed/{key}`, which a partner frames. Its page sends `frame-ancestors` naming only the widget's sites. `embed.js` on the partner's page fits the frame to the height the widget reports (D150). **Walked in Edge on 2026-12-06** on the compose stack. A partner page on `http://127.0.0.1:8099`, the widget's listed site, framed a free-only search widget made through the API. It showed 24 listings, and the frame fitted to them (5,496 pixels). A search for "swim" typed inside the frame showed 12 in the frame. The same page served from `:8098` was refused by the browser under `frame-ancestors 'self' http://127.0.0.1:8099`. **The walk found a bug, fixed in D201:** the frame grew but never shrank. A search that found nothing left 340 pixels of widget in a 5,496-pixel frame, because `embed-frame.js` reported the document's scroll height, which is never less than the frame's own | `WidgetEmbedTests` (E2E, Chromium and WebKit, D201: a partner's page on a loopback port of its own frames the widget, the frame fits it growing and shrinking, and an unlisted origin is refused by `frame-ancestors`); `WidgetApiTests` (made, read by anyone, gone when off or its key revoked); `WidgetConsoleTests` (framed only by its sites, no `X-Frame-Options`, links opening outside, a view counted); `MapWidgetWebTests`; `CalendarFeedWebTests` |
| The public API cannot be granted a youth-data scope (constraint-tested) | Met. `ck_api_client_scopes` allows only `listings.read`, `orgs.read`, `taxonomy.read`, `geography.read`, `collections.read` and `ical.read`. The API refuses any other scope (`api_client.scopes`). A public route that names no scope refuses keyed calls, so a key reaches nothing about a young person: the showcase, portfolios, badges, issuers, playlists, reports and surveys stay anonymous-only (D149) | `ApiClientApiTests.Only_the_county_manages_keys_and_none_reaches_a_young_person` (the API refuses `youth.read`, and an insert with it fails on `ck_api_client_scopes`); `ApiClientApiTests.A_key_reads_what_its_scopes_name_from_its_site_at_its_rate_and_is_counted` (a key refused the showcase) |
| Restore from backup into a clean environment verified | Met. `deploy/backup/drill.sh` runs as CI's **backup and point-in-time restore** job on every push. A source server archives its WAL; a base backup is taken, and writes follow it. A clean server built from the image alone is restored to a moment between them. The drill passes when every table's fingerprint matches the source's at that moment, the later writes aren't there, the timeline is new, row-level security is still on every module table, and PostGIS answers (D154). Locally: 184 tables, 24,030 rows, promoted in about 5 seconds. Deletions rolled back by a restore are erased again from a ledger kept off the host (D173), which the drill doesn't exercise | The `restore-drill` job, which passed on d16df6d; `ErasureLedgerTests`; `SubjectErasureApiTests` (a simulated restore) |
| Pen-test findings triaged with fixes or accepted risks documented | **Not met.** No penetration test has been done. [07-threat-model](plan/07-threat-model.md) makes it a vendor's line item | — |

## plan/09's M8 scope

| Scope | Status |
|---|---|
| OneRoster and Ed-Fi connectors, Clever and ClassLink SSO, all flag-gated and disabled, with the DPA constraint live | Built. Connections need a signed, current agreement (`ck_district_enabled_needs_dpa`) and a second person to switch them on (`ck_district_enabled_by_another`), behind the county's switch, off by default (D158). OneRoster's API (D160), Ed-Fi through the district's API Profile (D166), and OneRoster CSV files over SFTP from a pinned host key (D170) match a district's students to the families who added them. They never make records, and only the agreement's fields are read. What a district filled in is taken back when the agreement lapses or an organiser asks (D161). Clever and ClassLink sign in only to accounts that already exist, behind a second switch (D162). **None has met a real district's server** |
| Public read API with scoped clients and rate limits | Built (D149): optional keys, shown once and hashed, with scopes, a limit of 1 to 6,000 calls a minute, origins, rotation and revocation, and traffic counted per minute on the console's page |
| iCal feeds | Built (D151): a search's and a collection's sessions for the next 90 days, publicly cacheable with ETags. No personal feed, by design |
| Embeddable search, collection, map and calendar widgets with origin allowlists | Built: search, collection and single listing (D150), calendar (D151), map (D152). Each is an iframe framed only by its listed sites, under a live key, with an accent checked for contrast |
| Dependency and container scanning, SBOM | Built (D157): NuGet's audit at every severity, written down; Trivy on each image, with a CycloneDX SBOM and a gate on fixable HIGH and CRITICAL; Trivy's configuration checks on `deploy/`; accepted risks that lapse; actions pinned by commit. Weekly as well as on push |
| CSP, security headers | Built (D153): an enforced policy with a nonce, no `unsafe-inline`, on both hosts; every E2E test fails on anything it refuses |
| Secret rotation runbook | Built (D159): a runbook for every secret, and the data keys re-encrypted by the worker. A bug was fixed first: the blind index had been keyed from the newest data key, so adding one would have silently broken every lookup. Remaking blind indexes under a new key isn't built |
| Backup and restore drill, PITR verification | Built (D154), with PostgreSQL's own tools. Shipping backups off the host is deployment's |
| Load testing: the finder at 50× expected concurrent search; registration admission under a simulated August opening | Built (D155, D156): `tools/BrightTime.Load`, and admission control for every application write. **Run on a laptop only:** 200 searches in flight (482 requests a second, search p95 256 ms); 400 families through a gate of 8, every one with one application. The 10,000-search run is for staging, which doesn't exist yet. The opening run found two connection pools per connection string, now one |
| Accessibility: full manual audit, screen-reader pass, published conformance statement | **Partly.** `/accessibility` claims partial conformance with WCAG 2.2 AA, says what isn't checked, and takes barrier reports into an organisers' queue (D169). The manual audit and screen-reader pass need people using NVDA, JAWS, VoiceOver and TalkBack; the worksheet is [accessibility/audit.md](accessibility/audit.md) |
| Store submission: Apple privacy manifest, Google Data Safety, kids-category review, both checklists | **Ready to submit, not submitted.** One declarations file is checked against the app by tests: its manifest, permissions, usage descriptions, device APIs and packages (D167). The privacy notice and deletion page the stores ask for are public (D167, D168). The listings declare 13 and over plus parents, outside both kids programs. **The iOS app has never been compiled**, so Xcode's privacy report hasn't run, and the developer accounts don't exist yet |
| External penetration test and privacy review (vendor) | **Not started** |
| Runbooks: incident response, breach notification within Part 121's 7 days, data-subject requests, tenant onboarding | Built: [technical/runbooks.md](technical/runbooks.md). Behind them: the incident register, with the seven-day clock and notices approved by a second person (D165); copies, corrections and deletion (D163, D164); and the provisioning tool (D172, D174) |

## What was built beyond plan/09's list

M8 also closed gaps that earlier milestones and launch readiness left:
- **Schema upgrades** (D171): numbered migrations from a frozen baseline, run by our own
  `BrightTime.Migrate`, and proved in tests to build exactly what `db/schema` builds.
- **Tenants from a file** (D172, D174): `BrightTime.Provision` makes a county, emails its first
  organisers a link to choose a password, and later plans and applies changes from the same file.
- **Retention** (D176 to D182, D186): Q4's periods for every tenant. A nightly sweep keeps to them,
  one record class at a time, each with its own rule. Households nobody has used for three years
  are deleted after a month's notice.
- **Near an address or a school** (D183 to D185, D187, D192, D194): the county's own Nominatim, so
  no typed address leaves the county. Results are in miles unless a county chooses kilometres.
  Suggestions appear while typing, in a combobox.
- **Texts and emails** (D188 to D191, D193, D195, D196): reminders by text through Twilio, behind
  the county's switch. Notification emails are off until chosen, with one-click unsubscribe and a
  daily option. The settings, on the website and in the app, say why something can't reach an
  account.
- **Search** (D197): a misspelt search is corrected against the catalogue's own words, then
  searched by them.
- **Tests that press** (D198 to D200): every app screen, rendered with bUnit, typed into and
  pressed for its action and a refusal.

## How to run it

```bash
docker compose -f deploy/compose.yml down -v
```

```bash
docker compose -f deploy/compose.yml up --build
```

Rebuild the volume: M8 changed the schema (below). A deployed database is upgraded with
`BrightTime.Migrate` instead ([technical/operations.md](technical/operations.md), The database).

Sign in at `/dev/sign-in` as `organiser@kettle.example.org` for the county's pages: **Public API
keys**, **Widgets**, **District connections**, **Security incidents**, **Requests about people's
data** and **Accessibility reports**.
- **Off by default:** the county's switches for district connections, school sign-in and texts.
- **Not in the stack:** Twilio, Clever and ClassLink, districts' servers, and Nominatim, which is
  behind the `geocoding` profile. Kettle County is fictional, so Nominatim finds none of its
  addresses.

**Run by hand for M8:**
- the compose stack, rebuilt from main on 2026-12-06, with a made-up family, a young person and an
  organisation's records added through the API for the guides' screenshots;
- the app on the Android emulator on the same day, for the screenshots: the home, child, schedule,
  household, applying, messages, check-in, portfolio, projects and goals screens;
- the search widget from two partner origins in Edge (above). D201's fix was proved by its tests,
  not walked on the stack;
- the load tool's two runs on a laptop (D155, D156);
- the provisioning tool, the migration runner and `replay-erasures` against the test database
  (D171 to D173);
- the supply-chain scans with Trivy on images built here (D157).

**Not walked by hand:** text reminders, since the stack has no Twilio; notification emails in
Mailpit; address suggestions against a real Nominatim; school sign-in; and any district sync. Each
is covered by its tests against fakes of the outside service.

**Found by hand on 2026-12-06 and fixed:** a network organiser's sign-in through nginx answered
502. Its headers (about 4.3 KB, because the cookie carries every permission) passed nginx's 4 KB
default. `deploy/nginx/dev.conf` now allows 32 KB, and operations.md says a deployment's proxy
must too.

## Test results

2,028 tests, all passing on Windows against PostgreSQL 18.6 + PostGIS 3.6.4 at D201, in 1,453 test
methods. CI passed on Linux at d16df6d, before D201.

| Project | Methods | | Project | Methods |
|---|---:|---|---|---:|
| Web | 300 | | SharedKernel | 45 |
| Ui.Shared | 246 | | Directory module | 44 |
| API | 230 | | Identity module | 42 |
| Opportunities module | 191 | | Architecture | 28 |
| Integration | 190 | | Platform module | 26 |
| Infrastructure | 57 | | Localisation | 20 |
| E2E (Playwright, axe) | 16 | | Seed | 18 |

M7 ended at 1,538 tests in 1,089 methods, so M8 added 490 tests in 364 methods.

Each M8 slice's flow runs end to end as the real logins, with row-level security in force. For
example:
- **Partners:** `ApiClientApiTests`, `WidgetApiTests`, `CalendarFeedApiTests`, `WidgetConsoleTests`,
  `MapWidgetWebTests`, and `WidgetEmbedTests` in two browsers;
- **Districts:** `DistrictConnectionTests`, `RosterSyncTests`, `SchoolSignInTests`;
- **Rights and incidents:** `SubjectRequestApiTests`, `SubjectErasureApiTests`,
  `SecurityIncidentTests`;
- **Running a county:** `MigrationTests`, `ProvisionTests`, `ErasureLedgerTests`;
- **Retention:** `RetentionApiTests` and `AuditTableTests`.

The architecture tests now hold more rules:
- `SupplyChainTests`: audit settings, exceptions that lapse, actions pinned by commit;
- `StoreDeclarationTests`: the app matches what the stores are told.

Every E2E test fails on a content-security refusal.

Found by tests and runs, not by reading:
- **Field encryption corrupted values on Linux** (found by main's CI on D155's surge test, fixed in
  `ab1d6a8`): one `AesGcm` per tenant was shared across requests, and concurrent use on Linux
  corrupted 18,361 ciphertexts of 20,000 in its concurrency test. Each operation now makes its own.
  Nothing was in production.
- **Two connection pools per connection string** (found by the opening run in D155): Entity
  Framework's, and the host's own data source for the same string. With every pool at 100, 8
  families of 200 got a 500. Now one pool (D156).
- **Quiet hours set in the app weren't saved** (found by bUnit in D198).
- **Four faults in app screens with forms** (found in D199):
  - the place screen wiped the search distance;
  - refused saves on the place and interests screens offered a reload that undid them;
  - making an account repeated the email with the spaces typed around it.
- **Faults in screens that act by buttons** (found in D200):
  - a challenge's typed work was lost on checking for feedback;
  - a refused new check-in code brought the dead one back;
  - some refusals were said nowhere, such as a refused phone set-up with a roster open, and a
    refused agreement to the terms.
- **Organiser sign-in through nginx**, and **the widget frame that never shrank** (D201), found
  by hand (above).

## Schema changes during M8

The DDL stayed the source of truth. Since D171 every change is also a numbered migration:
`0001` to `0012` in `db/migrations`, after the frozen baseline `0000`.

New tables:
- **`platform`:** `field_key_status` (D159) and `accessibility_report` (D169);
- **`identity`:** `subject_request` (D163, D164) and `external_link_code` (D162);
- **`integration`:** the security incident tables: `security_incident`, `_district`, `_notice`,
  `_recipient` (D165);
- **`enrollment`:** `roster_fact` (D161);
- **`attendance`:** `pruned_enrollment` (D178);
- **`opportunity`:** `search_word` (D197);
- **`notify`:** `email_digest` and `digest_item` (D190, D195).

New functions: `platform.retention_defaults` and `.seed_retention_policy` (D176),
`.pseudonymise_audit` (D164), `.drop_expired_audit_partitions` (D182), and `search_words` (D197).

Changed tables, among others:
- `platform.api_client` (D149);
- `integration.district_connection`, with its agreement, four-eyes and purge columns
  (D158, D161);
- `platform.media_object.unowned_since` (D181);
- the tenant's distance unit (D185);
- notification settings' email opt-in and daily choice (D190, D195).

New modules, tools and packages:
- **`BrightTime.Modules.Integrations`** (D149): API traffic, widgets, district connections, the
  roster syncs and security incidents.
- **Tools:** `BrightTime.Load` (D155), `BrightTime.Migrate` (D171), `BrightTime.Provision` (D172),
  and the worker's `replay-erasures` command (D173).
- **Packages:**
  - `SSH.NET` 2026.0.1, for SFTP (D170);
  - `bunit` 2.11.3, in the app's tests only (D198).

## Known gaps

From M8's scope:
- **The pen test and privacy review** (vendor).
- **The manual accessibility audit and screen-reader pass.**
- **Store submission**, with the iOS app compiled for the first time. It needs Firebase and Apple
  developer accounts, the app identifiers and signing fingerprints.
- **Load testing at 10,000 searches**, on staging.
- **No real outside service has been met:**
  - a district's OneRoster, Ed-Fi or SFTP server;
  - Clever or ClassLink;
  - Twilio;
  - a real Nominatim.

  Each is tested against a fake, and the decisions list what's unverified (D166, D170, D192).

Left for later, by decision:
- **Partners:** CORS for the public API; a key in a query string; key expiry; partners making their
  own widgets; a map of one organisation's sites.
- **Hardening:**
  - images pinned by digest, signed, with an attested SBOM;
  - a CSP report endpoint;
  - remaking blind indexes under a new key;
  - per-tenant wrapped keys.
- **Districts:** Ed-Fi change queries; recording which roster file was read; offering a family the
  match before it's applied.
- **Rights:**
  - a request logged by the county on someone's behalf;
  - a "send me a link" to confirm an address;
  - bounce and complaint handling, which waits for a mail provider that reports them.
- **Retention:** a console setting for the periods; the household itself, which outlives its
  applications until the account is deleted.

## Decisions needed

| | Question | Needed by |
|---|---|---|
| — | A penetration-test and privacy-review vendor, and when | M8's acceptance |
| — | Who runs the manual accessibility audit and screen-reader pass | Claiming full conformance |
| — | Firebase and Apple developer accounts, the app identifiers and signing fingerprints for `AppLinks:*` | Push, the iOS build, store submission |
| — | Counsel's review of the terms, the privacy notice, the bill of rights and its handling, the consent texts and emails, and D31's email-plus rule | Launch |
| Q7 | Map tiles: which library and where they're served from (geocoding is answered: Nominatim, D183) | Maps of neighbourhoods, assets, travel and deserts |
| Q9 | The county's A2P 10DLC brand and campaign | Turning texts on |
| Q13 | Who reviews the translations | Launch |
| — | D57's QuestPDF licence and fonts for Bengali, Chinese and Arabic; D56's waived fees paid anyway and Stripe Connect; D46's deletes against append-only tables | Before each is relied on |
| Q1 | Which county is the first real tenant (its boundaries, GTFS feed and census vintage) | Production configuration |
| — | Carried: Q8 (the hosted abuse classifier), Q10 (funder reporting), and sign-off of M4 to M7 | Their milestones |
