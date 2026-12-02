# M7 report: landscaping, field collection and ecosystem dashboards

The end-of-milestone report that [plan/09](plan/09-milestones.md) promises.
Written 2026-12-01. M7 ran from 2026-11-29 to 2026-12-01 in twelve slices, D137 to D148:
- **the county's map of places:** the asset inventory (D137), field collection on the server
  (D138) and in the app offline (D139);
- **what people say:** resident and youth surveys with barriers (D140);
- **supply against need:** census populations and seats per 1,000 (D141), transit reach from our
  own router (D142), and the desert score explained by its drivers (D143);
- **the dashboards and data out:** the analytics rollup and the ecosystem dashboard (D144), an
  organisation's own dashboard (D145), research exports (D146), civic viewers and per-organisation
  views (D147), and the family dashboard (D148).

The user guides and technical documentation were updated alongside each slice.

**Not yet signed off.** All three acceptance criteria are met and tested. Two things are worth
weighing first:
- **The rollup lives outside the modules (D144).** plan/01 said Analytics "reads events, not other
  modules' tables". The facts are read through each module's contracts by `BrightTime.Rollup`
  instead, and plan/01 now says so.
- **The desert score's weights are published constants (D143),** not a county setting.

Open beyond that are a map (Q7), the questions carried from earlier milestones, and work for later.
The sections below give the detail.

## Acceptance

| Criterion | Status | Kept true by |
|---|---|---|
| A youth collector records 30 assets offline across a neighbourhood and syncs cleanly | Met. The server takes a batch of observations idempotently. Each has the device's own `clientRecordId`, so sending the same batch again changes nothing (`ux_field_obs_client_record`). Photos follow, scanned and made again (D138). On the phone, records and photos are sealed in the offline store, sent once and kept across signing out (D139). A young collector needs the campaign's youngest age and, where a guardian decides, the guardian's consent to location use, and to media capture if photos are needed. Consent is checked again at each sync. **Walked on the emulator** in D139, which found the Android freeze in airplane mode, since fixed | `FieldApiTests.A_young_collector_records_thirty_assets_offline_and_syncs_them_cleanly` (30 new assets in one batch, sent twice, one record each); `OfflineFieldTests.Thirty_places_recorded_without_a_signal_are_sent_once_and_their_photos_follow` |
| The desert score for a neighbourhood can be explained from its drivers without reading code | Met. Each score is stored with its drivers. Each driver has its value, the county's median, the shortfall, its weight and the points it adds, and the score is those points added up. A driver left out carries its reason (no centre, too few survey responses, age gaps outside 5 to 17). **Desert scores** explains each neighbourhood in words: "Seats per 1,000 young people: 20, against the county's middle neighbourhood's 40. Short by 50%, weighted 30: 15 points." `GET /landscape/deserts` gives the same (D143) | `SupplyApiTests` (each score is its drivers' points added up, the seats driver is the supply figure, and the left-out drivers have their reasons); `DesertMathTests` (three neighbourhoods worked by hand); `SupplyConsoleTests` (the page explains a score) |
| `brighttime_readonly` has no grant on any fact table, asserted by test | Met. The role reaches exactly the two suppressed analytics views and four reference tables of places and categories, for any privilege, across every module schema. The schema already held this; nothing asserted it until D143. The research export (D146) goes through the app with approval, not this role | `ReadonlyRoleTests` |

## plan/09's M7 scope

| Scope | Status |
|---|---|
| Asset inventory, features, photos with review, merge and dedupe | Built (D137): entered by hand or imported from open data, verified, merged with duplicate candidates by name and distance, and photos reviewed before anyone else sees them |
| Field campaigns, area assignment with mandatory supervisor | Built (D138): campaigns with a protocol and kinds of place; an assignment per collector and neighbourhood, always with a cleared supervisor (`ck_field_assignment_supervisor`), never the collector |
| Offline bundle download, offline capture with photo and GPS | Built (D138, D139): the bundle goes onto the phone; places are recorded without a signal, the position asked for only on saving, photos made smaller and stripped on the phone |
| Idempotent sync, review and validation queue | Built (D138): batches of up to 100, idempotent per device record; organisers accept a new place into the inventory, confirm or close one, reject or ask for a follow-up |
| Resident and youth surveys, barrier capture | Built (D140): county surveys answered anonymously, residents on a public page and young people of 13 to 17 in the app, once each; results with small counts hidden; barriers recorded for the desert score |
| Census import (ACS 5-year) | Built (D141), as a CSV by neighbourhood code of the census's school-age bands, all or nothing. **Loading ACS tracts and splitting them by area isn't**: the county does that before upload |
| GTFS import, travel-time precomputation (transit and walk) | Built (D142): uploaded GTFS zips, our own RAPTOR router (no new package), weekday afternoons; walking by straight line plus a quarter |
| Supply-vs-need metrics | Built (D141, D142): programs, seats, free seats, seats per 1,000, the middle price and seats within 45 minutes, by neighbourhood, band and category, nightly |
| Opportunity-desert scoring with published driver breakdown | Built (D143) |
| Dashboards: youth, guardian, provider, organiser, civic, all through suppressed views | Built: the organisers' ecosystem dashboard (D144); an organisation's own (D145); civic viewers' read-only access and any organisation's view from the county's (D147); the family dashboard for guardians and a young person's record so far (D148). Every count of people is suppressed |
| Research export pipeline with approval, k-anonymity and DUA | Built (D146): requested with a purpose, approved by another organiser with a data-use agreement, made k-anonymous with pseudonyms for that export alone, downloaded by its requester for 30 days |

## What was built

**The county's places** (D137 to D139):
- **Assets** at `/organiser/assets` (`assets.manage`): entered or imported, verified, closed,
  merged; features from the county's taxonomy; photos private until reviewed. Verified ones are in
  the public API and on neighbourhood pages.
- **Field campaigns** at `/organiser/field` (`field.review`): collectors and their supervisors
  assigned to neighbourhoods, and what they record reviewed into the inventory.
- **In the app:** **Field work** takes an assignment onto the phone, records places without a
  signal, and sends them once a signal comes back.

**Surveys** (D140), at `/organiser/surveys` (`surveys.author`, `surveys.view_responses`):
- **What residents need** is answered on a public page with no account. **Young people's voice**
  is answered in the app by 13 to 17-year-olds, once each.
- **Anonymous:** no response holds an account, nothing about answering is audited, and words with
  personal information are refused.
- **Results** hide counts under the county's threshold, with complementary suppression, and count
  barriers by neighbourhood and age.

**Supply against need** (D141 to D143), at `/organiser/supply`, `/organiser/census`,
`/organiser/transit` and `/organiser/deserts`:
- **Population figures** by neighbourhood (`census.load`).
- **Timetables** by agency (`transit.load`).
- **Each night** (or on request, `analytics.refresh`), the programs running in the next 90 days are
  counted against them with travel times from each neighbourhood, and each neighbourhood scored.

**Analytics** (D144 to D148):
- **The nightly rollup** stores pseudonymous facts: participation by day, and today's seats and
  waitlists.
- **The ecosystem dashboard** (`dashboard.ecosystem`) is for organisers and civic viewers. The
  organisation's own (`dashboard.provider`) is for its staff.
- **Research exports** (`research_export.request`, `.approve`).
- **The family dashboard** is on the app's Home.

**API:** every M7 flow is in the API too ([technical/api.md](technical/api.md)).

## How to run it

```bash
docker compose -f deploy/compose.yml down -v
```

```bash
docker compose -f deploy/compose.yml up --build
```

Rebuild the database volume: M7 changed the schema (below). `down -v` also clears the geocoder's
and ClamAV's volumes; to keep those, stop the stack and remove only `brighttime_postgres-data`.

The worker runs M7's nightly jobs in the county's time:
- the analytics rollup at 01:30, which also expires research exports;
- supply against need at 02:00, which works out travel times and desert scores with it.

Each is booked to run once as the worker starts.

Sign in at `/dev/sign-in` as `organiser@kettle.example.org` for everything above.
- **Seeded:** the county's map, its 18 neighbourhoods and the bus agency's stops, with no timetable,
  so only walking counts until one is loaded.
- **Not seeded:** population figures, surveys, field campaigns, research requests and a civic
  viewer.
- **For supply per 1,000 and desert scores,** load figures under **Population figures** (a CSV by
  neighbourhood code; the page shows the format).

**Run by hand for M7:**
- the compose stack after the rebuild on 2026-12-01: the site, the API and health checks answer,
  and the worker's first rollup and supply run succeeded;
- field capture on the Android emulator (D139).

**Not walked on the emulator:** the app screens from D140 (surveys) and D148 (the family
dashboard); they're covered by rendered-screen tests. The router hasn't met a real agency's GTFS
feed or been timed on one.

## Test results

1,538 tests, all passing against PostgreSQL 18.6 + PostGIS 3.6.4, in 1,089 test methods:

| Project | Methods | | Project | Methods |
|---|---:|---|---|---:|
| Web | 255 | | Directory module | 44 |
| Opportunities module | 188 | | Identity module | 42 |
| API | 162 | | SharedKernel | 39 |
| Ui.Shared | 123 | | Localisation | 20 |
| Integration | 119 | | Seed | 18 |
| Infrastructure | 45 | | Platform module | 13 |
| E2E (Playwright, axe) | 11 | | Architecture | 10 |

Each M7 slice's flow runs end to end as the real logins, with row-level security in force:
- **API:** `AssetApiTests`, `FieldApiTests`, `SurveyApiTests`, `SupplyApiTests`,
  `TransitApiTests`, `DashboardApiTests`, `CivicViewerApiTests`, `ResearchApiTests` and
  `FamilyOverviewApiTests`;
- **Console:** `AssetsTests`, `FieldConsoleTests`, `SurveyConsoleTests`, `SupplyConsoleTests`,
  `TransitConsoleTests`, `DashboardConsoleTests` and `ResearchConsoleTests`;
- **App:** `OfflineFieldTests`, `SurveyScreenTests` and `FamilyCardsScreenTests`;
- **Arithmetic, with no database:** `SupplyMathTests`, `TransitTests`, `DesertMathTests`,
  `RollupTests` and `ResearchExtractTests`, worked by hand.

**Date edge:** `ResearchConsoleTests` failed in D148's full run, during the New York evening. It
asked for a period ending on UTC's today, which is already tomorrow in the county, and the request
was rightly refused. The test now ends the period yesterday. This is the same edge M6 noted in
`AttendanceApiTests`.

Found by tests and runs, not by reading:
- **Young people only absent counted as served** (found in D146). D144's rollup put every day with
  a record on the young-person roster, absent or not. It now holds only days they were there.
- **A survey's response count could unlock a hidden cell** (found in D140). The list and the
  survey's page showed exact counts that the results hid. Both now hide them below the threshold.
- **The Android app froze in airplane mode** (found on the emulator in D139). A Java network error
  escaped the HTTP client and stopped the renderer.

## Schema changes during M7

The DDL stayed the source of truth. In `landscape`:
- **Assets and field collection** (D137, D138): the asset, photo and merge checks and indexes, and
  field campaign, assignment and observation fields and checks.
- **Surveys** (D140): `survey.updated_at` and the text, age band, locale and token checks; and
  `landscape.submit_survey_response`, a definer function, since a resident has no session.
- **Census** (D141): `census_denominator.loaded_by` and its band, margin and year checks.
- **Supply** (D141, D142): `supply_metric.computed_at`, `reachable_per_1000` and its checks.
- **Transit** (D142): `transit_feed` gains the uploaded timetable, service date, counts and
  `loaded_by`. `feed_url` is now nullable, and one feed per agency.
- **Deserts** (D143): `opportunity_desert`'s band check.

In `analytics` (D144, D146):
- `seat_utilisation_daily.category_term_id` and `computed_at`;
- `participation_youth_day.present_count` and `attendance_minutes`;
- `research_export`'s decision columns, the artifact, and its k and state checks.

New modules and edges:
- **`BrightTime.Modules.Landscape`** (D137) reads Platform, Identity, Directory and Opportunities'
  contracts. The last came with supply (D141), as plan/01 had it.
- **`BrightTime.Modules.Analytics`** (D144) reads only Platform and Identity.
  **`BrightTime.Rollup`**, outside the modules, feeds it.
- **New contract methods:**
  - `ISupplyQueries`;
  - `IAttendanceQueries.BetweenAsync`;
  - `IEnrolmentQueries.PeopleAsync` and `.SeatsAsync`;
  - `IGeographyQueries.GetNeighbourhoodListAsync`;
  - `IDirectoryQueries.GetOrganisationNamesAsync`.

## Known gaps

From M7's scope:
- **A map** (Q7): neighbourhood outlines, assets and travel times are lists and tables; drawn
  campaign areas wait for it too.
- **ACS tracts split by area,** rather than a CSV by neighbourhood.
- **Zero-result searches** in unmet demand: the finder logs no searches yet, a privacy decision of
  its own (D144).
- **Retention cohorts and badge metrics** in the rollup.

Left for later, by decision:
- **Field collection:** drawn areas; a collector's track; photos of confirmations reviewed apart.
- **Surveys:** providers' feedback surveys and the schema's other kinds; translating a survey's
  own words; exporting responses.
- **Supply and transit:**
  - departure bands other than weekday afternoons;
  - a street network for walking;
  - bikes; step-free journeys;
  - fetching feeds automatically.
- **Deserts:** county-set weights or targets; scores on public neighbourhood pages; trends.
- **Dashboards:**
  - survey results and ecosystem reports for civic viewers;
  - notices when a family has something new to do;
  - a child's own read-only view;
  - a web version of the family dashboard.
- **Research exports:** l-diversity or differential privacy; extracts of other facts; more than
  one approver.

## Decisions needed

| | Question | Needed by |
|---|---|---|
| Q7 | A map: which tiles and library, and where they're served from | Maps of neighbourhoods, assets, travel and deserts; drawn campaign areas |
| — | Whether to log finder searches (what's hashed, how long kept) so unmet demand can count zero-result searches | Unmet demand from searches |
| — | Whether the desert score's weights (30/30/20/10/10) and the 45-minute reach should be the county's to set, and who sets them | Publishing scores beyond organisers |
| — | Whether desert scores go on public neighbourhood pages: a public label of "desert" is the county's policy call | Public pages |
| — | Who signs data-use agreements for research exports, and whether one approver is enough | Research access at launch |
| Q13 | Who reviews the translations (M7's new strings are machine drafts in `@@drafts`) | Launch |
| — | Carried: Q8, Q9 (SMS), Q10 (funder reporting) and T19 from earlier milestones, and the OB 3.0 validator check from M4 | Signing off M4 to M6 |
