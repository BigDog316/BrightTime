# Handoff

Where the work stands, for picking it up on another machine or in a new session.
User guides and technical documentation for the application as built are in
[README.md](README.md).
Written 2026-10-18 at commit c97444d. Updated on the Windows machine through 2026-10-20 (M2's
server work: D30 to D41; M3 from D42).

## State

**Where things stand (2026-12-06, through D200).** M1 to M7 are built.
- **Signed off:** M1 (2026-10-19) and M3 (2026-10-22).
- **Reported, not yet signed off:** M4, M5, M6, M7 and M8, each with a report in this folder.
- **M8 is reported** ([m8-report.md](m8-report.md), 2026-12-06), and can't be signed off yet: the
  pen test, the manual accessibility audit and store submission wait on people outside the team.
  - built: partners' API keys (D149), widgets (D150, D152), calendar feeds (D151),
    security headers and CSP (D153), backups and the restore drill (D154), load testing and
    admission (D155), one connection pool per connection string (D156), and supply-chain
    scanning (D157), district connections with their agreements (D158), key rotation (D159),
    the OneRoster sync, matching students to the families who added them (D160), roster
    retention, taking back what a district filled in (D161), school sign-in, Clever and
    ClassLink behind the county's switch (D162), requests about one's data: copies at once
    and corrections the county answers (D163), deleting an account (D164), and the register of
    security incidents with the seven-day clock and notices, plus the runbooks (D165), the
    Ed-Fi sync, read through the district's API Profile (D166), and store readiness: the app's
    declarations held to the app, and deleting an account on the website (D167), and the
    privacy notice and parents' bill of rights, the latter with a live supplement for each
    district agreement (D168), the accessibility statement with barrier reports and the
    audit worksheet (D169), OneRoster files over SFTP from a server whose key is pinned
    (D170), upgrades for a database that holds data: numbered migrations from a frozen
    baseline, proved against `db/schema` (D171), and a tool that makes a county from one file
    and emails its first organisers a link to choose a password (D172), and a ledger of
    deletions kept off the host, so a restore is followed by erasing them again (D173), and
    changing a tenant later from the same file, `plan` then `update` (D174), and time limits on
    every CI job, a retried browser install, and test waits that fail saying what they waited
    for (D175), and retention: Q4's periods for every tenant and the nightly sweep that keeps to
    them, so far for the search log, deliveries, the outbox, jobs and the erasure ledger (D176),
    and for posts and messages, whole threads and conversations, held while reported (D177),
    and for attendance, a whole enrolment at a time with its portfolio hours kept (D178), and
    for applications, from their last change, held while open or enrolled, a signed one emptied
    (D179), and for surveys, a survey's responses together once it's over (D180), and for
    media, two years after nothing pointed at it (D181), and for the audit log, whole months once
    past every tenant's period (D182), and geocoding with the county's own Nominatim: sites found
    at their addresses, and families searching near an address that's kept nowhere (D183), and
    near a school, with the address and the school in the app too (D184), and distances in
    miles unless a county chooses kilometres (D185), and households nobody has used for three
    years deleted after a month's notice (D186), and an address in more than one place: the family
    chooses, and a site isn't placed at a guess (D187), and reminders by text through Twilio,
    behind the county's switch, with the phone added on the website and in the API (D188), and
    in the app (D189), and notification emails, off until chosen, with one-click unsubscribe
    (D190), and notification settings on the website too (D191), and address suggestions while
    typing, through the API's geocode proxy (D192), and settings that say what can't reach an
    account, under 13 or without consent (D193), and the address field as a combobox the arrow
    keys move through (D194), and notification emails once a day in the morning for those who
    choose it (D195), and the settings saying when an address stops email, what was waiting sent
    on switching back, and a week's retention for what waited (D196), and a misspelt search
    corrected against the catalogue's own words, then searched by them (D197), and the app's
    screens pressed in tests with bUnit, which found quiet hours set in the app weren't saved
    (D198), and every other screen with a form pressed for a save and a refusal, which found the
    place screen wiping the search distance and two refused saves offering a reload (D199), and
    the 23 screens that act by buttons pressed too, which found a challenge's typed work lost on
    checking for feedback, a dead check-in code shown again, refusals said nowhere, and action
    refusals said with the page's reload (D200);
  - left: counsel's review of the notice, rights and terms, the manual accessibility audit and
    screen-reader pass (`docs/accessibility/audit.md`), the store checklists, and the vendor pen
    test (plan/09).
- **The full suite** is 2070 tests, all passing on Windows against PostgreSQL 18.6 and PostGIS
  3.6.4. CI runs on Linux, so check `gh run list --branch main --limit 1` after each push.

What follows is the record as it was built, oldest first at the top, with the latest slices
gathered further down.

M1 feature slices are built; the full suite passes (2026-10-20, after D35) against PostgreSQL 18.6 + PostGIS 3.6.4.
They cover tenancy, the finder, consoles, sign-in, audit, localisation, provider management,
organiser review, the tenant-isolation matrix, the finder plan gate, the outbox, the API host
with token auth, and health endpoints.

`docker compose -f deploy/compose.yml up --build` is green (D29). It reaches the seeded site
at `http://kettle.localhost:8000` from an empty volume. Compose, CI and the Testcontainers
fixture now pin PostGIS 18-3.6.

The axe-core and e2e gate is green as well (`tests/BrightTime.E2E.Tests`, CI job `e2e`), on
Chromium and WebKit. It found and fixed a paging bug: relevance drifted with the clock between
pages.

The keyboard-only pass is done ([accessibility/keyboard.md](accessibility/keyboard.md)) and
gated by `KeyboardTests`, so every M1 acceptance item is now green. The typo-tolerance fix
is merged (`cec1ed6`).

**M1 was signed off on 2026-10-19** ([m1-report.md](m1-report.md)). Read
[plan/08-decisions.md](plan/08-decisions.md) for every decision and open question.

**M2 is under way** (mobile and parental consent). It is server-side first:
- **Slice 1, the public read API** (D30): `/api/v1/public/**` serves the finder to the app.
- **Slice 2, the consent core** (D31): child profiles, scoped grant and revoke, organiser
  attestation of signed forms, and capability recomputation with `/me/capabilities`.
- **Personal data and reminders** (D33): saved items, interests, a neighbourhood anchor, the
  personalised feed, and reminders booked as jobs.
- **Notifications** (D33): the new `notify` module holds encrypted push devices, preferences
  with one quiet window, the inbox, and delivery from `NotificationRequested`. Push goes
  through `LoggingPushSender` until the Firebase and Apple accounts exist.
- **Keys** (D32): `IKeyVault` with HKDF tenant data keys. The worker also runs the job that
  recomputes capabilities on birthdays.
- **Shared words and mail** (D34): the catalogues and `Text` are in
  `BrightTime.Localisation` (no ASP.NET, so the app can use them), account mail is in
  `BrightTime.Hosting/Mail`, and the API host sends mail. On top of that: the email-plus round
  trip (consent email, `POST /guardian-links/{id}/verify`, confirmatory email) and
  `POST /auth/register`.
- **Youth accounts and the web's side of the app's links** (D35):
  - Registration takes a birth month. Under 13 is refused, and 13 to 17 makes a youth account.
  - A guardian hands a 13-year-old their profile: the claim email, then `/account/claim` or
    `POST /auth/claim`.
  - The consent link works on the web (`/app/guardian-links/{id}/verify`, with
    `consent-link.js`).
  - The app-link files are served from `AppLinks:*`.
  - The server words pushes and the inbox (`notify.*`).
- **The app** (D36): `BrightTime.Ui.Shared` (screens, client, session; tested
  anywhere), `BrightTime.Ui.Design` (styles) and `BrightTime.Mobile` (the MAUI host).
  - The Android build runs on the emulator against the compose stack.
  - The iOS build is written but not compiled; it needs the Mac.
  - Still to do: push, the map (Q7), local notifications, a run on physical devices, and the
    release identifiers.
- **Terms and passkeys** (D37, D38):
  - A young person agrees to the terms (versioned, pinned by hash) and may then sign up for
    programs themselves.
  - Passkeys work through the API, sharing the web's store and relying party.
  - In the app: a terms page, "Sign in with a passkey", and a passkeys page. Android uses
    Credential Manager (compiled, not run on a device).
- **Shared key ring, terms sweep, passwords from the app** (D39):
  - The data protection keys are in `platform.data_protection_key`, encrypted under
    `Security:Keys:data-protection`, which production must set in both hosts.
  - The worker recomputes capabilities left stale by a terms change.
  - `/auth/password/forgot` and `/auth/password/reset`, with the breached-password check.
- **Push through FCM, terms on the web** (D40): `FcmPushSender` sends once
  `Push:Fcm:*` is set, and revokes devices FCM has forgotten. The app's push registration waits
  for the Firebase project's config files. The web has `/terms`.
- **External sign-in from the app** (D41): the provider's flow runs on the web in the
  system browser and hands the app a one-time code, bound to its PKCE challenge, which
  `POST /auth/external/token` redeems. Only accounts already connected to the provider get one.

**M3 has started** (D42): M3a is registration (no money, no offline), M3b is
operations. The new `Enrollment` module holds:
- **The family profile** (D43): a household, its members, their support needs and its
  contacts, under `/api/v1/family-profile`. The owner alone reads or changes it, the youth fields
  are encrypted, and every read, change and refusal is audited.
- **Profile shares** (D44): the family shares chosen members and fields with an
  approved organisation, optionally for one listing and until a date. The organisation's
  staff read exactly that, while the share is live, under `/api/v1/org/{orgId}/family-shares`.
  `profile_share` gained `member_ids`.
- **Registration forms** (D45): an organisation's admins draft typed questions, then
  publish (fixed from then on), revise into new versions, and attach a published form to a
  listing. Families read it in their language at `/api/v1/public/listings/{slug}/form`.
- **Applications and eligibility** (D46):
  - Age, grade and neighbourhood rules, with a provider dry run and a public view.
  - Families draft against the listing's form, then submit once. Submitting checks
    completeness and the hard rules, and shares the applicant as the family chose.
  - Sensitive answers are sealed.
  - `waiver_signature`'s references now restrict deletes.
- **Waivers** (D47):
  - Versioned like forms, and attached to listings as required or optional.
  - A parent signs a child's waiver for the exact text, by its hash. The signature is
    append-only evidence.
  - Submitting needs every required waiver signed.
  - Someone 18 or over signs for themselves, which waits on account linking.
- **Decisions, seats and waitlists** (D48):
  - Staff review, accept, waitlist and decline, singly or in bulk.
  - Seats are taken under a `FOR UPDATE` row lock, so the last seat goes to exactly one
    applicant.
  - Freed seats are offered to the front of the waitlist, and the family takes or declines
    them.
  - The organisation sees who applied only through the family's live share.
  - New permissions: `applications.view` and `applications.decide`.

**M3a is built** (2026-10-21): family profile, shares, forms, eligibility, applications,
waivers, decisions. M3b (attendance with offline sync, messaging, payments, reports) is next.
Rebuild the compose volume first: the schema and the role permissions changed.

**M3b has started** with attendance (D49):
- A new Attendance module: rosters per meeting, records, idempotent offline batch sync, and
  corrections that supersede.
- A family's own view at `/me/attendance`.
- Staff see display names only through the family's share. Every read and write is audited.
- **Check-in by QR** (D50): families show a two-minute single-use badge that staff
  scan, or scan a kiosk's one-minute code. Codes are random, hashed, and name nobody.
- **Devices** (D51): phones and kiosks register to sync. Sync refuses unknown or
  revoked devices. Revoking asks for a wipe, which the device learns on contact without
  signing in.
- **The app's offline roster** (D52): staff take today's roster onto the phone and mark
  it without a signal. Marks are sealed (AES-GCM, with the key in the keychain), synced once,
  and wiped when the server says revoked. The roster locks after 72 hours without contact. The
  Android build compiles; it hasn't been run on a phone yet.
- **Messaging** (D53): staff open conversations with families. A young person is never
  in one with a single adult: an admin observes, or it is refused, and the database decides who
  is a minor. Every route to a pair is tested at the database. Contact-exchange attempts to a
  minor are held. Pushes say only who wrote.
- **Broadcasts** (D54): one announcement to every family with a child enrolled in a
  listing. Families don't reply and never see each other. Young people are included only with
  their consent and an admin observing.
- **Fees and payments** (D55): listings' fees with sliding-scale tiers. Families pay the
  tier their household fits, and no income is kept. Payments go behind `IPaymentGateway`, with a
  manual gateway that admins mark received, or waive with a reason.
- **Stripe** (D56): when `Payments:Stripe:SecretKey` and `:WebhookSecret` are set, payments go to
  Stripe, and the card is entered in Stripe's element. Its webhooks are believed only by signature
  and applied by the jobs host, which now runs the Enrollment context, so a status only moves
  forward. Without both secrets the gateway stays manual.
- **Reports** (D57): an organisation's roster, attendance and participation, as PDF, Excel or
  CSV. They are made when asked for and never stored. Names appear only where the family shares
  them, and participation hides small counts. Each run is recorded and audited.
- **The provider console** (D58) now runs Enrollment and Attendance on the same modules as the
  API. Its first M3 screen is Reports, which downloads a report straight away.
- **Applications in the console** (D59): each activity's queue, with names only as families
  share them. Staff set places, decide singly or in bulk (the page names any left as they were,
  and why), and offer freed places to the waitlist.
- **Attendance in the console** (D60): a week of meetings, each meeting's roster, marks saved for
  the whole roster at once, corrections with a reason, and what was corrected.
- **Fees and payments in the console** (D61): owners and admins set fees and price levels a form at
  a time, and waive a payment with a reason or mark one paid in person received. It also fixed a
  D55 bug that dropped a fee's default flag when the fee was changed.
- **The form builder in the console** (D62): forms started with their first question, questions
  added, edited, moved and translated (labels) a form at a time, and versions published, attached
  to listings, revised and retired. Keys come from the English.
- **Eligibility and waivers in the console** (D63): each activity's rules written out in words,
  added, removed, and tried against a made-up applicant without saving anything. Waivers are
  written, published (then locked), asked for on listings as required or optional, revised and
  retired.
- **Messaging in the console** (D64): staff's conversations with families, opened from an
  application or a roster row, answered on the thread, and announcements to an activity's families.
  Every safety rule is the module's. This finishes D58's list: the provider console now covers
  M3's provider screens.
- **M4 has started** (D65): a new Learning module. Families link a young member to their own
  account, attendance becomes that young person's participation on the worker, and the portfolio
  is theirs: private until they show it, records they can hide, and a page for anyone with the
  link that never names them beyond the display name they chose.
- **Open Badges** (D66): an organisation defines and publishes badges and awards them to young
  people enrolled with it. Each is an OB 3.0 credential signed RS256 under the organisation's own
  `did:web` DID, and an OB 2.0 hosted assertion; revoked with a reason that verifiers see at
  once. Keys live in the vault: production must set `Security:SigningKeys:default` (an RSA PEM) or
  one per organisation in the API host; Development makes one up. The console screens for
  badges, and a check with 1EdTech's validator, are still to do.
- **Playlists** (D67): an organisation's ordered or unordered steps (attend a listing, an
  activity elsewhere, a reflection, a check-in with staff), some reviewed by staff, with a badge
  at the end. Completing one awards the badge, and a listing's eligibility can now ask for a badge
  or a completed playlist, so M4's acceptance path runs end to end. Enrollment asks Learning
  through `IAchievementQueries`, which the Web host now registers too. No console or app screens
  for playlists yet. The app has them since D79; the console still doesn't.
- **Portfolio exports** (D68): the young person's printable portfolio (PDF), their badges as OB
  3.0 credentials, and a CLR 2.0 that the county's site signs under its own `did:web` DID, nesting
  the badges' JWTs. Made when asked, never stored.
- **Goals, skills and projects** (D69): private goals; skills the young person lists and skills an
  organisation endorses through an enrolment; projects about an activity they took part in,
  approved by that organisation's staff before they can be shown. The shown portfolio carries
  published projects and skills (through `learning.public_skills`), and the PDF export carries both.
- **CI and the module order** (D70): a new CI job runs the Web and Api suites against a PostGIS
  service, and `CrossSchemaForeignKeyTests` holds cross-schema keys to the module order. One
  wrong-way key, on the unused `notify.broadcast`, was dropped.
- **The household in the app** (D71): a family keeps its household in the app: its
  details, its people (with a young member's support needs and the account they are linked to),
  its contacts, and who it is shared with, with Stop sharing. No server changes: the screens use
  the family-profile routes D43 and D44 built. Applying, waivers, paying and messages come next.
- **Applying in the app** (D72): Apply on an activity that takes registrations here,
  after its rules are worded; the activity's questions (from the new `GET /applications/{id}/form`,
  the version the draft began on), its waivers signed by typed name, what the organisation may
  see and until when, then Send. **Your applications** lists each with its status; an offered
  place can be taken or turned down; a sent one withdrawn, a draft deleted. Fees and paying next.
- **Fees and paying in the app** (D73): an accepted or offered application shows its fees
  and the price levels that fit the household, what's been paid, and how to pay. The manual
  gateway works end to end. Two server changes: a one-time or
  seasonal fee already paid or waived now refuses a second charge (`payments.already_paid`), and
  `GET /applications/{id}/payments` lists an application's payments.
- **Cards through Stripe Checkout** (D74): a payment is now a Checkout session, opened in
  the phone's browser; the client secret is gone. Stripe returns the family to `/payment/done`, and
  only signed callbacks settle a payment. Checked against Stripe's documentation and a stand-in
  only. Before going live, add the `checkout.session.*` events in Stripe and try it with test keys.
- **Messages in the app** (D75): **Messages**, under Account and atop the Inbox, lists
  the family's conversations and announcements by organisation, with what's new. A conversation
  always says who is in it and, with a young person, that the organisation's admin reads it;
  replies go from the thread, and an announcement takes none. The new-message push now lands on
  it. One server change: conversations carry `orgName`.
- **Check-in and attendance in the app** (D76): **Check-in**, under Account, lists
  the family's current activities with the meeting on now or next, and their attendance. **Show
  check-in code** draws D50's two-minute badge as a QR (QRCoder), with a countdown; when it runs
  out the QR goes. Server changes: `GET /me/attendance/activities`, `listingTitle` on the family's
  records, and `validForSeconds` on a code. Nothing scans the badge yet but the API: a staff
  scanner (camera) is the next attendance slice.
- **A young person's portfolio and badges in the app** (D77): **Your portfolio**, under
  Account for a young person's own account, shows who can see it (with its link to share), the
  hours and activities with **Hide** and **Show again**, and the badges held. **Who sees your
  portfolio** sets the display name, headline, bio, visibility and link name; the server decides.
  The website now has the pages those links open, without signing in: `/portfolios/{link name}`
  and `/badges/{verification name}`. One server change: `/me/badges` gives each badge its `page`.
  Goals, skills, projects, playlists and downloads aren't in the app yet.
- **A young person's skills, projects and goals in the app** (D78): three screens under
  **Your portfolio**. **Your skills** lists skills with their level and who endorsed them, and adds
  and removes them. **Your projects** takes a project from draft to sent, approved and shown, and
  says what each step needs. **Your goals** keeps private goals and moves them between working on
  it, done, on hold and set aside. Server changes: `GET /me/learning/terms` (skills and interests
  with ids) and `listingId` on portfolio records. The walk found the organisation's review list
  showed a project once per participation record; fixed. Playlists and downloads remain.
- **Playlists in the app** (D79): **Playlists** in the Account menu lists the ones a
  young person started, with how far along they are, then the county's others to try. A
  playlist's screen says what it is, offers **Start** to an account that can sign up for itself,
  and once started shows each step, where it stands and what it takes: a link to the activity to
  attend, a button to open an activity elsewhere, a box for a reflection, the note from staff who
  sent a step back. Server changes: each step to attend names its activity (`listingTitle`,
  `listingSlug`), and `/me/playlists` carries the description and the badge at the end.
  Downloads remain.
- **Young people's work in the provider console** (D82): a **Young people's work** tab
  lists the projects sent about the organisation's activities and the playlist steps its staff
  check, each approved or sent back with a note, the young person named only by their display
  name. Approving a playlist's last required step completes it and awards its badge. No server
  change. Browsing it on the compose stack found the development proxy dropping `:8000` from every
  console redirect; `deploy/nginx/dev.conf` passes `$http_host` now. Writing playlists and badges in the console
  remain (endorsing skills is D84).
- **Telling a young person when their work is checked** (D83): approving or sending back
  a project or playlist step, and awarding a badge (by staff or for finishing a playlist), queue a
  notification with the change. It names the organisation, the playlist and the badge, never what
  the young person wrote, and opens the project, the playlist or the portfolio. Two kinds a person
  can switch off: `work_reviewed` (new in `ck_notification_kind`: replace the constraint or rebuild
  the compose volume) and `badge_awarded`.
- **Endorsing skills in the provider console** (D84): **Endorse skills** on an
  activity's roster lists everyone enrolled, and for each young person with their own account the
  skills the organisation endorsed through that enrolment: endorse one from the county's list at a
  level, change the level, or **Withdraw** it. Withdrawing is new in the module and the API
  (`POST /org/{id}/skills/withdraw`). The young person is told of an endorsement. The browser
  check found the compose hosts each making up their own data key, so the console couldn't read
  names the API wrote; `deploy/compose.yml` shares local-only keys now. Rebuild an older compose
  volume (`down -v`): its encrypted data is under keys that are gone.
- **Badges in the provider console** (D85): a **Badges** tab lists the organisation's
  badges and, for owners and admins, makes a new one as a draft. A badge's page changes and
  publishes a draft, awards a published badge to someone enrolled with their own account (chosen
  by activity), lists who holds it, revokes with a reason and retires it. The young person is now
  told when a badge is revoked, without the reason.
- **Writing playlists in the provider console** (D86): a **Playlists** tab lists the
  organisation's playlists and begins a new one as a draft. A draft's page saves its details and
  writes its steps (add, change, move, remove, each saving the whole list), then publishes it;
  published, it's read-only and can be archived. `Badges.CountyAsync` lists the county's badges
  a playlist can ask for. Console checkbox fields now sit beside their labels.
- **A badge's own image** (D87): a draft badge takes a PNG or JPEG (up to 512 KB, 64 to
  2,048 px), cleaned of metadata by hand, kept in the new `learning.badge_image` (media storage is
  still open). Served at `/public/badges/classes/{id}/image`, falling back to the generated one;
  `…/image.svg` still answers for older credentials. Schema: apply `badge_image` or rebuild the
  compose volume.
- **A revoked badge's date and reason in the app** (D88): `/me/badges` carries
  `revokedAt` and `revocationReason`, and the portfolio shows them.
- **Badge and playlist rules on the eligibility page** (D89): **Add a rule** offers
  "holds a badge" and "completed a playlist", choosing from the county's badges and published
  playlists, and **Try the rules** can say the made-up applicant holds them. No server change.
- **Attendance counts towards playlists** (D91): after projecting participation, the
  worker does every open step to attend an activity the young person attended, in order, and a
  playlist finished that way awards its badge on the worker. The same check runs after a step is
  done or approved. New `ISiteAddress` gives the worker the site's address; the jobs host now
  reads `Tenancy:PublicScheme`/`PublicPort` and needs `Security:SigningKeys`.
- **Quiz steps** (D92): multiple choice, 1 to 20 questions, a pass mark; written in the
  console's step form, answered in the app, marked at once, kept only as the number right and the
  tries. The right answers are in the organisation's views only. Schema: `playlist_step.quiz`,
  `quiz_pass_percent`; `playlist_step_progress.quiz_correct`, `quiz_attempts`.
- **A guardian's view of a child's portfolio** (D93): `GET /children/{id}/portfolio` and
  `/export` for a verified guardian, while the account is still a child profile; once claimed it's
  the young person's. In the app, **See their portfolio** on the child's page. No schema change.
- **Who has seen my record** (D96): `GET /me/record-log` and
  `/children/{id}/record-log` list every time someone else read or changed the person's records,
  refusals marked, staff named by organisation, role and job title; each module says which of its record ids
  are a person's (`IAuditSubjects`). In the app, under Account and on a verified child's page.
  No schema change.
- **My schedule** (D97): `GET /me/schedule` gives the next four weeks of meetings for
  the household's enrolments and the young person's own, the deadlines of what was saved or
  begun, and offers waiting; `/me/schedule/calendar` is the same as an .ics with no names, made
  on request (no subscription link). In the app, first under Account. No schema change.
- **Staff clearances** (D98): owners and admins record their staff's clearances
  (status and dates only) on a staff member's Clearances page; organisers reach it from the
  organisation's review and may record county-wide ones. Readiness against the minimum shows on
  the Staff page and the review, not enforced. A nightly sweep on the worker marks lapses and
  notices expiries within 45 days, telling owners and admins in the inbox and by email.
  Schema: `staff_clearance.expiry_notice_for` (add it to the compose volume:
  `alter table directory.staff_clearance add column expiry_notice_for date`).
- **Clearance rules** (D99): an organiser turns on enforcement at
  `/organiser/settings/clearances` and may add kinds; then everyone at an organisation, owners
  included, needs current clearances for anything on a named young person's record, refused by
  `ClearanceGateHandler` on every organisation-scoped check (console and API) and audited. Off
  by default. Nobody records their own clearances. No schema change.
- **Clearance refusals explained, and approval** (D100): a 403 the gate caused comes
  back from the API as `clearances.not_current` with the kinds missing and expired, and the app
  says so (the attendance screen and offline sync too). With the rules on, approval needs every
  active owner cleared. The gate now acts only where the permission and role would otherwise pass.
- **Showcase notices** (D126): a young person is told, in the inbox and by push, when staff ask to
  show their work; a new `showcase_request` kind they can switch off. Rebuild the compose volume.
- **Rubrics and scores** (D125): an organisation's admins write rubrics (a top score from 2 to 10,
  up to 8 weighted criteria) on the console's new **Rubrics** page; staff choose one as they set a
  challenge, and score every criterion or none with their feedback; the young person sees the
  criteria and the weighted total. A rubric is fixed once scored with. Rebuild the compose volume.
- **The showcase** (D124): an organisation's staff propose accepted challenge work or an approved
  project from the console's new **Showcase** page, with a screened caption; the young person says
  yes or no in the app (**Portfolio** › **Showcase**); yes puts it on the public `/showcase` page
  under their portfolio's name, while they may publish there (13+, and a guardian's consent where one
  decides). They, the organisation and the county (`/organiser/moderation/showcase`) take it down.
  New `showcase.approve` permission; Community now uses Learning's contracts. Rebuild the compose
  volume.
- **Media safety** (D123): every picture uploaded is virus-scanned by clamd as it came, then made
  again from its pixels (upright, at most 4,096 pixels a side) before it's kept; one the scan finds
  something in is refused and audited (`media.infected`), and when the scan can't be done the
  picture isn't kept either. The jobs worker scans pictures kept before. `Media:Clamd:Host` is
  required outside Development; compose runs ClamAV. Rebuild the compose volume.
- **Challenges and submissions** (D122): a space's staff set a challenge (title, brief, due
  date) from the space's page in the console; its young people write their work in the app's
  **Groups**, save it and send it (screened: work with personal information isn't sent, and they're
  told why); staff comment, accept it or send it back, and close the challenge. Work is seen by its
  author and the space's staff (and the organisation) only. New `submissions.give_feedback`
  permission. Rebuild the compose volume.
- **Reporting a post, and a post's history** (D121): members of a space report someone
  else's post, from the app's **Groups** or the space's page in the console, into the same
  **Moderation** queue as messages; a moderator removes it, dismisses or escalates, with a note.
  A post taken down that has replies stays as a line saying so, its replies under it. A post's
  story is at `/organiser/moderation/history?post=`, and the recent decisions include posts. No
  schema change.
- **Spaces and posts** (D120), M5's social space: staff open one space per
  activity under **Spaces** and choose its staff; the activity's enrolled young people with
  consent to post join once two staff are in it, and leave with their enrolment. Members post and
  reply (the app's **Groups**); what young people write is screened and a held post waits under
  **Posts held** in **Moderation**. The database refuses a minor with fewer than two adult staff.
  New `spaces.*` permissions. Rebuild the compose volume.
- **Muting and suspending a person** (D119): from a message's history, a moderator mutes
  an adult from writing to young people, or suspends their account, for 24 hours, 7 days or 30
  days, with a reason; either can be lifted early. A suspension sets the account `suspended`,
  ends its sessions and books its own end. New `community.person_restriction` and
  `identity.app_user.suspended_until`: rebuild the compose volume.
- **Screening the rest of what young people write** (D118): projects (when sent for
  approval, pictures' words included), playlist reflections and the portfolio are screened by the
  same rules, and refused with what to take out; each check is a `screening.checked` audit event.
  The screen moved to `BrightTime.Infrastructure.Screening`. No schema change.
- **Screening what young people write** (D117): every message a young person sends
  goes through `LocalPiiScreen` (phone, email, street address, handle, link; rules, nothing leaves)
  and is held for a moderator if it shares any, with them told why; each screen is recorded in
  `screening_result`. Q8 answered in part: local only; the hosted abuse classifier is still open.
- **Moderation history** (D116): `/organiser/moderation/history` rebuilds a message's
  story in order (screened, held or let through, released, reported, taken on, escalated,
  removed, the escalation closed), each step with who decided and their note, from
  `screening_result`, `report` and `moderation_action`; screening now writes `screening_result`.
  Escalated reports wait in the queue until their outcome is recorded. No schema change.
- **Reporting a message** (D115): anyone in a conversation reports a message someone
  else wrote (`POST /reports`, from the app's thread). Grooming and self-harm are critical: top of
  the queue, overdue after an hour unacknowledged, and every moderator not of the organisation is
  emailed. The queue (now **Moderation**) takes a report on, then removes the message, dismisses
  the report or escalates it (the mandated-reporter hand-off), each with a note, in
  `moderation_action` and the audit log. No schema change.
- **Held messages: the moderation queue** (D114), M5's first piece: the county's
  moderators and network organisers release or remove the messages D53's screen held, each with
  a reason, in `moderation_action` and the audit log. Nobody of the sender's organisation decides.
  A released message is delivered as sent then; a removed one shows only to its sender, marked so.
  New permissions `moderation.triage` and `moderation.remove`; the seed gains
  `moderator@kettle.example.org`. No schema change; reseed for the moderator.
- **Typo tolerance as a fallback** (D113): a text search asks first whether its words
  match anything with its filters; if so it's full text alone, if not `<<%` alone. "robotics"
  30 → 23 ms on the synthetic load; a misspelt query costs the same as before (plan/03 says
  why). A correctly spelt word no longer gathers near misses. No schema change.
- **Badge pictures in the media store** (D112): a draft's own picture is a public
  media object with its copies, pointed at by `badge_class.image_media_id`; `learning.badge_image`
  and `BadgeImageFile` are gone; the console and check page show the 480-wide copy; the badge's
  image address is unchanged. Rebuild the compose volume.
- **Pictures on the badge check page** (D111): `/badges/{slug}` shows the badge's
  picture (described) and the issuer's logo beside its name (not read out), both greyed once the
  badge is revoked or expired. No schema change.
- **The logo as the badge issuer's image** (D110): while an organisation has a logo,
  its OB 3.0 credentials (issuer and achievement creator) and OB 2.0 Issuer name
  `/api/v1/public/issuers/{org}/image`, which serves its logo as it is now, so credentials signed
  before a change still show one. No schema change.
- **Organisation logos** (D109): owners and admins add one on the profile page,
  live at once (a public media object with its copies, at most four to one); it's beside the name
  on the organisation's page and in its listings' bylines (web and app), and in the API; an
  organiser can take it down from the review page. No schema change.
- **Tagged PDFs** (D108): every report PDF is PDF/UA-1, with its language,
  headings, table headers and each picture's description for screen readers; from the second
  page the title is a running head that isn't read out. No schema change.
- **Project pictures in the printable portfolio** (D107): each approved project is a
  section of the PDF with its pictures two to a row and their captions, each made a JPEG of at
  most 1,000 pixels a side as the PDF is made (`IMediaLibrary.GetPrintCopyAsync`), never kept.
  Reports can have groups after their tables. No schema change.
- **Smaller copies of pictures** (D106): every public picture gets WebP copies 480 and
  1,280 wide (SkiaSharp), made as it's added and by the jobs worker for those added before, and
  served at `/media/{id}/480` and `/1280`; cards take the small one, main pictures a `srcset`.
  Every upload is now decoded, so a file that isn't a picture is refused. Schema:
  `media_object.sized_at` and `media_variant`; rebuild the compose volume.
- **Pictures of listings** (D105): a main picture and up to four more, on a page of
  their own in the console. On a published listing a new one waits with the pending edit until an
  organiser approves it; removing, describing and choosing the main one act at once. The main one
  is on the listing's page and card (`listing_search.hero_media_id`), the rest on its page, and
  both in the public API and the app. Schema: `listing_media.state`, two `listing_search` columns;
  rebuild the compose volume.
- **Pictures of young people's work** (D104): up to six pictures on a project, checked
  and cleaned as D103 does, private, and seen by the young person, by staff while it waits for
  their review, and by anyone only on a published project of a shown portfolio. Adding one makes
  the project a draft again; removing one doesn't. Playlists can have an upload step, whose
  evidence is a project with a picture, always checked by staff. No schema change.
- **Media storage and curation pictures** (D103): media bytes live in
  `platform.media_blob` beside `media_object`, written in one transaction, behind `IObjectStore`;
  `IMediaLibrary` checks and cleans PNG and JPEG (`ImageCleaner`, which keeps a JPEG's orientation)
  and the website serves clean, public media at `/media/{id}`. Organisers put a picture with a
  description on collections and neighbourhood pages. Schema change: apply `media_blob` and the
  `hero_alt` columns to the compose volume.
- **Telling providers what an organiser decided** (D102): every organiser decision on
  a listing (published, changes asked for, rejected, taken down, an edit approved or sent back) is
  emailed to whoever sent it in and the organisation's owners and admins, with the organiser's
  note, through the jobs host (`opportunity.listing_decision_email`). Email only, always on. No
  schema change.
- **Pending edits to published listings** (D101): a change to what a published
  listing says waits in `opportunity.listing_pending_edit` for an organiser (*Edits waiting for
  approval*: approve, or send back with a note), while families see the approved version; its
  schedule, places and deadline still go live at once. Imports are held the same way. Schema
  change: apply the new table to the compose volume.
- **Collections in the organiser console** (D94): `/organiser/collections` lists and
  begins them; a collection's page writes it, words it in other languages, orders its published
  activities with notes, features it on the home page, and publishes or archives it. The link name
  is fixed once published. No schema change.
- **Neighbourhood pages in the organiser console** (D95): `/organiser/neighbourhoods`
  lists every neighbourhood and its page; a neighbourhood's page begins one, writes its sections
  (text, getting around, questions, people to ask, activities here, a collection) one language at
  a time, orders them, and publishes or archives the page. A language is a whole version of the
  page, as the public page has always read it. No schema change.
- **System.Formats.Cbor pinned** (D90, now 10.0.16): a DoS advisory (CVE-2026-118747) on
  the 9.0.0 that Fido2 brings made every fresh restore fail NuGet audit. Central transitive
  pinning is on. Drop the pin when Fido2 takes a fixed version. Since 2026-12-15 the Microsoft
  packages are on .NET 10.0.16, with `Microsoft.Bcl.Cryptography`, `Microsoft.Extensions.Identity.Core`
  and `Microsoft.Extensions.Validation` pinned there too, for the advisories of 2026-12-10.
- **Downloading a portfolio in the app** (D81): *Take it with you* on **Your
  portfolio** makes the printable PDF, and once they hold a badge, the badges (OB 3.0) and a
  learner record (CLR 2.0), with D68's route. The phone's share sheet saves or sends the file. The
  app keeps only the last file, in its cache, and deletes it on signing out and at a start with
  nobody signed in. No new package: MAUI's own `ShareFileRequest`. One server fix: export files
  and provider reports are named by the region's day, not UTC's.
- **The family-name rule, widened** (D80): a shown portfolio's display name is checked
  against every member of a household the young person owns, not only members linked to their
  account. Enrollment publishes `FamilyNamesChanged` when a member is added, changed or linked;
  on the worker, Learning makes a shown portfolio private if its name now carries one, and tells
  the young person why.
- **District connections** (D158):
  - **District connections** (`/organiser/districts`, `/api/v1/organiser/district-connections`)
    records where a district's data would come from and the agreement that allows it.
  - Behind the county's flag `integrations.district_connections`, off by default. Turning it off
    switches every connection off.
  - Switching one on needs a current agreement, a purpose and fields, and someone other than
    whoever last changed it; the schema holds both rules. A change while on switches it off.
  - Each night, a lapsed agreement switches its connection off and the organisers are told;
    they're warned 30 days ahead. OneRoster connections sync from D160, Ed-Fi from D166, files
    over SFTP from D170.
- **Key rotation** (D159):
  - A nightly pass (`platform.reencrypt_fields`) seals again under the current data-key version
    every value sealed under an older one, and records what's left in `platform.field_key_status`.
  - The blind index and token hashes are keyed from a fixed version, `Security:IndexKeyVersion`.
    Before this, adding a data-key version would have broken every lookup silently.
  - `Security:EncryptKeyVersion` lets a new version reach every host before any writes with it.
  - operations.md has the runbook for every secret, and for a leaked data key.
- **The OneRoster sync** (D160):
  - Job `integration.roster_sync`, nightly at 04:30 county time and on **Sync now**
    (`POST …/district-connections/{id}/sync`); runs at `GET …/{id}/runs`.
  - Reads only the agreement's fields (`fields=`), with client credentials from the vault
    (`credential_ref`, `Security:Secrets:<ref>`); anything sent unasked is named and dropped.
  - A student is matched to a young person in a household of a guardian whose **confirmed**
    account email the district lists, by name and day of birth if given. Never creates anything.
  - A match fills in grade and school when allowed (the district's value wins, audited) and is
    remembered under a keyed hash of the student id. Runs store counts and a code, nothing else.
- **Roster retention** (D161):
  - `enrollment.roster_fact` records each grade or school a district filled in and what the
    family had; `IRosterMatching.RestoreAsync` puts the family's back where the district's is
    still there.
  - A purge (`DistrictDataRetention`) restores everything and forgets every student: when the
    agreement lapses (the night's sweep), or on **Remove this district's data**
    (`POST …/{id}/purge`, connection off, job `integration.district_purge`).
  - Each night: students not matched for 30 days forgotten, fields the agreement dropped taken
    back, runs over a year deleted. A sync switched off part-way stops (`sync.switched_off`).
- **School sign-in** (D162):
  - Clever and ClassLink are `Auth:External` providers with `School: true`, offered and honoured
    at every step only while `integrations.school_sign_in` is on (`ExternalProviders`); the switch
    is on `/organiser/districts`.
  - The portal starts one at `/sign-in/external/{provider}/launch?iss=`; a callback with no state
    starts again from there.
  - The app connects one: `/sign-in/external/app/{provider}/connect` hands back a code for the
    identity (`identity.external_link_code`, two minutes, PKCE-bound), redeemed by the signed-in
    app at `POST /auth/external/connect`; **Account → Connected accounts** lists and removes them.
- **Requests about one's data** (D163):
  - `identity.subject_request`; Q5 answered (pseudonymise, keep), deletion next.
  - A copy is made at once in the API from every module's `ISubjectData` (Infrastructure.Privacy):
    rows with encrypted columns decrypted, secrets and other people's ids dropped
    (`SubjectRows.Keeps`), pictures, the record log and a README; kept 7 days for the asker
    (job `identity.subject_copy_expires`), one a day; a guardian's for a verified, unclaimed child
    profile. A test fails on any column naming a person that no module covers or leaves out.
  - Corrections go to `/organiser/subject-requests` (`subject_request.fulfil`, network organisers
    and platform admins): take, mark corrected or not with a note; never one's own. Due in 30 days.
  - App: **Account → Your data**. Asking and downloading need a recent sign-in.
- **Deleting an account** (D164):
  - `kind: "delete"` on `POST /me/subject-requests`: carried out 14 days on by the worker's
    `identity.subject_erase` job; one's own signs out every device; kept by signing in again and
    withdrawing. Young people of 13 to 17 delete their own (guardians told); a guardian deletes a
    child profile.
  - Every module's `ISubjectErasure` (Infrastructure.Privacy) erases its part, Identity last,
    leaving the account a tombstone (`status = 'deleted'`, no name, email or password) that kept
    records still point at; `Columns` decides every column naming a person, held to the database
    by a test. Then `platform.pseudonymise_audit` (jobs only) swaps the id in the audit log.
  - Holds (`held_for`): safety (reports, mutes, held messages, restricted contacts), household,
    sole guardian of a child profile, last owner or admin of an organisation. Looked at again
    daily. Listed on `/organiser/subject-requests`; nothing to answer.
- **Security incidents** (D165):
  - `/organiser/incidents` and `/api/v1/organiser/incidents`, under `incident.manage` (network
    organisers and platform admins). An incident records the districts whose students' data is
    involved; each is to be told within `notify_within_days` of discovery (7 under
    `ny-ed-law-2d`, 30 otherwise as a placeholder), fixed when it's opened. Keepers are reminded
    a day before and at the deadline (`integration.incident_deadline`); late is shown.
  - Notices: one waiting draft per audience; the drafter can't approve (database check).
    Approving the districts' notice emails each untold district's privacy contact
    (`integration.incident_district_mail`, retried); the families' notice goes to the matched
    students' households, chosen organisations' households, or everyone
    (`integration.incident_families`), in the app (`GET /me/security-notices`, **Account →
    Notices about your data**) and by email to adults.
  - District connections need `privacy_contact_name`/`_email` to be on; changing only the
    contact keeps one on.
  - Runbooks: `docs/technical/runbooks.md` (incident response, breach notification, requests
    about one's data, bringing a tenant on).
  - Existing databases need `incident.manage` added to their roles' claims by hand.
  - Also fixed: main's CI was red after D164 (`YourDataScreenTests` expected old wording).
- **The Ed-Fi sync** (D166):
  - Ed-Fi has no `fields=`, so an Ed-Fi connection names the district's API Profile
    (`district_connection.api_profile`, `ck_district_api_profile`) and can't sync without it;
    every read sends `Accept: application/vnd.ed-fi.{resource}.{profile}.readable+json`. A 406
    or 415 is `edfi.profile`. Fields still sent beyond what's used are named
    `{resource}.{field}`. A change of profile switches a connection off.
  - `EdFiClient` (client-credentials token, pages of 500) and `EdFiRoster` read students, their
    current school association (grade from `entryGradeLevelDescriptor`, inactive when ended),
    DS5 contacts or, on a 404, DS4 parents, and schools by NCES id or name, into a `RosterRead`
    that `RosterSync` matches as OneRoster's. Only legal guardians, or a Mother, Father, Parent
    or Guardian relation, are used.
  - Unverified against a real ODS/API: lower-case profile media types, and the status for a
    missing profile. Change queries aren't used.
- **Store readiness** (D167):
  - `src/BrightTime.Mobile/Store/declarations.json` declares audience (13+, not Kids or
    Families), no tracking or ads, each kind of data with its Apple and Google types, what isn't
    collected, permissions, usage descriptions and packages. `StoreDeclarationTests` holds the
    privacy manifest (now with `NSPrivacyCollectedDataTypes`), `AndroidManifest.xml` (now
    removing `AD_ID`), `Info.plist`, device APIs and the app's packages to it.
  - `/account/delete`: public how-to and what's kept; signed in, a recent sign-in asks for
    deletion and signs out at once; signing in again shows the day, holds and **Keep my
    account**. Footer and **Sign-in and security** link to it.
  - `AccountDeletions` (Identity) is shared by the API and the website; the website registers
    every `ISubjectErasure` (now references Notifications).
  - `docs/technical/store-submission.md` has each console's answers. Missing before submission:
    counsel's review of the privacy notice (D168), an iOS build through Xcode's privacy report,
    a review account.
- **Privacy notice and parents' bill of rights** (D168):
  - `PrivacyNotice` (Identity) holds the notice's words and version; `/privacy` fills in the
    tenant's name, `privacy_contact_email` and `data_location` (new tenant columns).
    `PrivacyNoticeTests` holds it to `declarations.json`, which now names `privacyPolicy`.
  - `/privacy/student-data`, only under `ny-ed-law-2d`: `ParentsBillOfRights` (Integrations)
    and a supplement for each connection that's on (`DistrictConnections.InForceAsync`).
  - Linked from every footer, the web consent page and the app's **Account**. All the words are
    drafts for counsel.
- **Accessibility statement** (D169):
  - `/accessibility`: WCAG 2.2 AA, partial for now (`AccessibilityStatement` in Platform), how
    it's checked, what doesn't work well yet, and a form to report a barrier (no account
    recorded; the public report rate limit).
  - `platform.accessibility_report`; `/organiser/accessibility` under the new
    `accessibility.respond` (organisers, platform admins); closing forgets the reply address.
  - `docs/accessibility/audit.md`: the worksheet for the manual audit.
- **OneRoster files over SFTP** (D170):
  - New package: SSH.NET 2026.0.1 (with BouncyCastle.Cryptography 2.7.0), in Integrations only.
  - A `csv_sftp` connection pins its server's host key (`district_connection.host_key`, SHA-256
    fingerprint; `ck_district_host_key`, `ck_district_enabled_needs_host_key`); it can't be on
    without one, and a change of key switches it off.
  - `SftpRosterDrop` (`IRosterFileDrop`) takes the newest `.zip` in the folder into a temporary
    file deleted on close; `OneRosterFiles` refuses one over 8 days old; `OneRosterCsv` reads
    1.1 or 1.2 bulk CSV (`roles.csv` or the `role` column) into a `RosterRead` that `RosterSync`
    matches as the APIs'. Unused values are named `students.`/`guardians.`/`demographics.{column}`,
    `others.{role}`, or by file.
  - Codes `sftp.*` and `csv.*`. Not run against a real SFTP server: only a refused connection
    reaches SSH.NET in the tests.
- **Schema upgrades** (D171):
  - `db/migrations/0000-baseline.sql` is `db/schema` frozen at 9618bdc. A schema change now edits
    `db/schema` and adds the next `NNNN-name.sql` that does the same to a database holding data.
    `MigrationTests` builds a database each way and fails on any difference in the catalogs or
    the rows.
  - `src/BrightTime.Migrate` (`deploy/migrate.Dockerfile`, now scanned with the other images):
    the journal `brighttime_migration.applied` with each file's SHA-256, an advisory lock, a
    transaction per file, a 10-second lock timeout, `-- migrate:no-transaction`, `--status`.
    It refuses a changed, renamed or unknown file, and a role other than the last one's.
  - Tests, CI, compose and `apply-schema.sh` still build from `db/schema`.
- **Tenant provisioning** (D172):
  - `src/BrightTime.Provision` (`deploy/provision.Dockerfile`, scanned with the other images):
    `check`, `create`, `activate`, `invite`, from a tenant file like
    `deploy/tenant-file.example.json`. Runbooks §4 is now the tool's steps.
  - `create` writes everything in one transaction, `provisioning`; `activate` refuses until the
    tenant is ready, then emails each organiser a reset link that lasts 3 days
    (`PasswordAccounts.CreateInvitationAsync`, by account id: the tool bypasses RLS).
  - The account emails' shape moved into `LinkEmail` (Hosting). New keys
    `email.organiser_invite.*`, drafts.
  - No undo or edits: a tenant's rows change in SQL after `create`.
- **Re-erasing after a restore** (D173):
  - `IErasureLedger` (Infrastructure/Privacy): the worker writes a file per completed deletion
    to `Privacy:ErasureLedger` before marking it completed. Required outside Development.
  - `BrightTime.Jobs replay-erasures`: books every ledgered deletion the database doesn't have
    as completed (`SubjectRequests.ReplayDeletionAsync`), then the worker erases them. Runbooks
    §3 and operations' restore steps say the order.
  - The worker prunes it after `Privacy:ErasureLedgerDays` (D176); not part of the restore drill.
- **Changing a tenant later** (D174):
  - `BrightTime.Provision plan` and `update` (`TenantUpdater`): the whole change in one
    transaction, the tenant read before and after; `plan` rolls back, so it lists exactly what
    `update` writes.
  - Places by code, districts and schools by NCES id, else name. Left out: removed if nothing
    refers to it (read from the foreign keys), else a place or school is retired
    (`effective_to`, `is_active`); a district still referred to is refused.
  - The slug and organisers never change; the time zone only while `provisioning`.
- **Test reliability** (D175):
  - Every CI job has `timeout-minutes`; the E2E browser install stops at 10 minutes and tries
    once more (it once took 53 on a slow apt mirror).
  - `Eventually` (`tests/Shared`, compiled into every test project): wait up to 30 s for what
    happens after a response, then throw naming what was awaited and the last value read. Use
    it, or `ApiFixture.RegisteredIdAsync`, rather than a loop of your own.
- **Retention** (D176):
  - `platform.retention_defaults()` and a trigger on `platform.tenant` give every tenant Q4's
    periods (attendance 3 years); migration `0001-retention-defaults` writes them for existing
    tenants.
  - `platform.retention_sweep` (Platform module) runs each night per tenant and calls each
    module's `IRetentionPruner` (Infrastructure/Retention) with its period: so far
    `SearchLogPruner` and `DeliveryPruner`. A new data class gets a pruner in its module and an
    `AddRetentionPruner` line in the worker.
  - `PlatformRetention` forgets dispatched outbox messages and finished jobs after 30 days, and
    ledger records after `Privacy:ErasureLedgerDays`, which must exceed
    `Privacy:BackupRetentionDays`.
  - Posts and messages (D177): `PostPruner` and `MessagePruner` in Community take a thread or
    conversation whole once its newest item is past 2 years, unless a report on it is open,
    triaged or escalated. Pictures go through `IMediaLibrary.RemoveIfUnusedAsync`, which now
    treats `restrict_violation` as in use too (it threw before, breaking account deletion).
  - Attendance (D178): `AttendancePruner` takes an enrolment's records whole once its last
    meeting is past 3 years, with sync batches by arrival, and leaves a row in
    `attendance.pruned_enrollment` (migration `0002-attendance-pruned-enrollment`). `ParticipationProjector` then keeps that enrolment's
    participation as counted (`IAttendanceQueries.WasPrunedAsync`) rather than removing it.
  - Applications (D179): `ApplicationPruner` in Enrollment, from the latest of started,
    submitted, decided, withdrawn and updated; held while open or while its enrolment is active.
    One a signed waiver points at is emptied (answers, eligibility, score, note) rather than
    deleted, since signatures are append-only.
  - Surveys (D180): `SurveyResponsePruner` in Landscape deletes all of a survey's responses,
    with their answers and reported barriers, once it's over (as the submit function judges)
    and its newest response is past 5 years. The survey stays.
  - Media (D181): `MediaPruner` in Platform stamps `platform.media_object.unowned_since` on
    media nothing points at (every foreign key to it, read from the catalogue), clears it if
    something does again, and deletes, with the bytes, what was stamped over 2 years ago
    (migration `0003-media-unowned-since`). Every column pointing at media now has an index.
  - The audit log (D182): `platform.drop_expired_audit_partitions()` (migration
    `0004-audit-partition-expiry`), called by the daily `AuditPartitionMaintenance`, drops a
    month's partition once it's past every tenant's audit period; a tenant that keeps its audit
    keeps every month. No row is deleted. Every data class with a period now has its deletion.
- **Geocoding** (D183, Q7 answered: self-hosted Nominatim):
  - `NominatimGeocoder` (Platform) at `Geocoding:Nominatim:BaseUrl`, inside the county's box
    (`IGeographyQueries.GetExtentAsync`); its HTTP client has no loggers, and its errors never
    carry the address. Without a base address the hosts get `NoGeocoder`.
  - Sites: saving one whose address changed (or a new one) puts it at its neighbourhood's centre
    and books `directory.place_site` (`SitePlacement`), which moves it to a street-or-better
    match inside the neighbourhood chosen, publishes `SiteChanged` and audits `site.placed`. An
    edit that leaves the address alone now keeps the site's place. The worker books every
    waiting site when it starts.
  - Search: `nearAddress` and a radius on `/search` and `/api/v1/public/listings` (`radiusM`),
    geocoded in the request, only the point used. Feeds refuse it; a geocoder down is a notice.
- **Near a school, and an address in the app** (D184):
  - `IGeographyQueries.GetSchoolPlacesAsync` and `GET /api/v1/public/schools`: the active
    schools with a place.
  - `nearSchool` on `/search` and `/api/v1/public/listings`: the school's place is the origin,
    with `radiusM`. One place per search (neighbourhood, school or address). Feeds take a school,
    never an address.
  - The app's filter sheet: a school, an address, a radius and "Nearest"; `PlaceChoice` keeps one
    place. A refused address is said beside the field. No geocode proxy (Sam's call).
- **Miles or kilometres** (D185): `platform.tenant.distance_unit` (`mi` by default, migration
  `0005-tenant-distance-unit`), set by the tenant file's `distanceUnit`. The radius list, the
  headings and each result's distance follow it on the website, in the API's reasons and
  `/public/tenant`, and in the app. Distances stay in metres underneath. The consoles still show
  metres.
- **Idle households** (D186): retention class `household` (3 years, migration
  `0006-household-retention`). `HouseholdPruner` finds households with no application or
  enrolment in the period; Identity passes over any whose accounts were signed in to, and books
  D164's deletion of the owner's account (`origin = 'retention'`), due 30 days on, emailing the
  household's grown-ups (`IdleHouseholdMailHandler`). Keep my account, or anyone in the household
  signing in before the day, keeps it; the sign-in is checked when it falls due.
- **An address in more than one place** (D187): the geocoder returns up to five matches with
  labels (street and town), and `GeocodePlaces.Distinct` merges those within a kilometre. Several
  places: the website lists them as links, the API answers 400 with `nearAddressChoices`, the app
  shows buttons; `addressChoice` (a label) goes with the same address. A site is placed at the one
  match in its own neighbourhood; none or two leave it at the centre, with the reason in
  `directory.site.placement_problem` (migration `0007-site-placement-problem`) on the sites list
  and the site.
- **Reminders by text** (D188): Twilio (`TwilioSmsSender`, `Sms:Twilio:*`) and the tenant flag
  `notify.texts`, both needed. `IAccountPhones` (Identity) keeps the confirmed phone, encrypted, and
  asks the capability calculator who may; `TextMessages` sends and checks the 6-digit code and
  records the `sms_terms` consent. Deadline and session reminders a person has on by text book
  `notify.send_text` for 8 am to 9 pm outside their quiet hours, at most 5 a day. Twilio's status
  and STOP/START webhooks are signature-checked; status goes through `notify.text_status`. Stopped
  and unreachable numbers go on `notify.suppression_list` by hash. `/me/texts` in the API,
  `/account/texts` on the website; migration `0008-delivery-provider-ref`. A2P registration (Q9)
  is the county's.
- **Texts in the app** (D189): `TextReminders` (`/account/texts`) on `BrightTimeApi`'s
  `TextSettingsAsync`, `SendTextCodeAsync`, `ConfirmTextPhoneAsync`, `SetTextChoicesAsync` and
  `RemoveTextPhoneAsync`; reached from **Notification settings** only where the county offers
  texts. Not walked on the emulator: the compose stack has no Twilio.
- **Notification emails** (D190): email is off until chosen (`NotificationPreferences.DefaultOn`;
  migration `0009-email-notifications-opt-in` turned every stored email setting off). The handler
  books `notify.send_email` (`NotificationEmailJob`) for a kind on by email: adult or young person
  with a confirmed address, not under 13, 20 a day, sent through `Email:*`. `EmailUnsubscribe`
  signs `{user}.{kind}` links: `List-Unsubscribe` to `POST /api/v1/email/unsubscribe`, and the
  footer to the website's `/unsubscribe`, which asks first. No bounce handling: SMTP reports none.
- **Notification settings on the website** (D191): `/account/notifications` (`AccountNotifications`),
  linked from **Sign-in and security** and from `/unsubscribe`: the app's choices and quiet window
  through `NotificationPreferences`, a half window refused, and the text reminders link where
  offered.
- **Address suggestions** (D192): `GET /api/v1/geocode?q=` (`GeocodeEndpoints`, anonymous,
  `no-store`, labels only, `Api:AddressSuggestionsPerMinute` by network) over
  `NearAddress.SuggestAsync`; the app's search sheet and the website's `address-suggest.js` ask
  on a 400 ms pause from 6 characters. Nominatim matches whole words only. Not tried against a
  real Nominatim: the compose stack runs none.
- **What can't reach an account** (D193): `ChannelsHeld.For` (under 13: email; without account
  consent: email and push), asked by the push path, `NotificationEmailJob` and
  `NotificationPreferences.HeldAsync`. The API's settings answer with `held`; the website and the
  app say it above the choices. The app refuses half a quiet window, as the website does.
- **The address field as a combobox** (D194): `role="combobox"` over a `role="listbox"`, focus in
  the field, `aria-activedescendant` on the option the arrows are on; Enter takes it, Escape
  closes. `address-suggest.js` adds the attributes on the website; the app's state is
  `SuggestionList`. The E2E site sets `Geocoding:Nominatim:BaseUrl`, and `AddressComboboxTests`
  answers the geocode route in the browser.
- **One notification email a day** (D195): `notify.email_digest` marks who chose it; the handler
  keeps their notifications (but deadline and session reminders) in `notify.digest_item` and books
  `notify.send_daily_email` (`DailyEmailJob`) once a day at `Notifications:DigestAt` (7:00) in the
  county's zone. One email, rechecked and newest first; its unsubscribe stops every kind
  (`EmailUnsubscribe.AllKinds`). Migration `0010-daily-notification-email`.
- **Notification email tidy-up** (D196): `HeldAsync` adds `no_email`, `email_unconfirmed` (fixed
  through "Forgot your password?") and `email_suppressed` after consent and age, from
  `IIdentityQueries.GetEmailOnFileAsync`. Saving "as each comes" books `notify.send_daily_email`
  at once when something waited. `daily_email_item` (7 days, migration
  `0011-daily-email-retention`) and `DigestItemPruner` forget what no email took.
- **Typo tolerance through the catalogue's words** (D197): when a search's words match nothing in
  the county's language, the finder tries them in every catalogue language (one `tsquery`, since
  a listing is indexed in its own language); when they match nothing there either,
  `SearchQueryBuilder.BuildCorrection` swaps each word not in `opportunity.search_word` for its
  nearest one there (GiST `ix_search_word_trgm`, distance order, strict similarity 0.5), and
  full text runs on the corrected words; `ix_ls_fuzzy` and the `<<%` arm are gone. The projector
  adds a published listing's words, and `SearchWordUpkeep` (the first `ITenantUpkeep`) rebuilds
  the list nightly. The finder may read the list. `FinderPage.CorrectedText`; the API and the
  website say `finder.notice.corrected`. Migration `0012-catalogue-words`.
- **The app's screens pressed in tests** (D198): bUnit 2.11.3 in `BrightTime.Ui.Shared.Tests`
  (it takes ASP.NET Core 10.0.12 or later). `ScreenPressTests` puts the app's services over a
  `FakeApi`, which now keeps each request's body (`SentTo`). Notification settings, text
  reminders, the address combobox and the corrected-search notice are typed into and pressed.
  The first test found the quiet-hours fields' `@bind` read only `HH:mm:ss`, so a window typed in
  was saved as none; they now read `HH:mm` too.
- **Every form in the app pressed** (D199): `AccountPressTests`, `HouseholdPressTests`,
  `LearningPressTests` and `ApplicationPressTests` press the 18 screens with a form D198 left, for
  a save and a refusal. `ScreenPressTests` gained `StartAsync(api, signIn: false)`, `Address` and
  `Button(screen, words)`. Fixes: `HomeArea` sends back the distance it loaded and says a refused
  save beside it, as `Interests` now does; `Register` keeps the email trimmed.
- **Every screen in the app pressed** (D200): `AccountScreensPressTests`, `ActivityPressTests`,
  `PortfolioPressTests`, `AssignmentPressTests` and `AttendancePressTests` press the 23 screens
  that act by buttons alone. `ScreenPressTests` gained stand-ins for the share sheet, the system
  browser and push (`ShareSheet`, `Browser`, `Phone`). Fixes: `ChallengeDetail` fills the box
  from the saved work only on opening; `CheckInCode` starts the clock only for a new code;
  `Attendance` says a refused set-up beside it and a refused take on its meeting; `Terms` says a
  refused agreement beside "I agree"; `Home`'s More, `Saved`, `SpaceFeed`'s take-down, `Goals`,
  `Projects`, `Portfolio`'s hide and `PortfolioShowcase` say an action's refusal on its card or
  beside its button, never in the page's reload notice.
- **The M8 report** ([m8-report.md](m8-report.md)), not signed off. Three of four acceptance
  criteria are met and tested: a partner's search widget (walked in Edge from two origins, which
  found that the frame never shrank, fixed in D201), no youth scope for the public API, and the
  restore drill.
  The pen test isn't done. Also waiting on outside parties: the manual accessibility audit, store
  submission, the 10,000-search staging run, and a first meeting with each real outside service.
- **A widget's frame fits it when it gets shorter** (D201): `embed-frame.js` reports the body's
  height and observes the body, where the document's scroll height could only grow. The new E2E
  `WidgetEmbedTests` frames a search widget from a partner's page on a loopback port of its own (a
  `TcpListener`, since Chromium's local network access checks refuse a page the browser was
  handed), fits it growing and shrinking, and has an unlisted origin refused by `frame-ancestors`.
- **The consoles' tables, filter links and text boxes styled** (D202): nine tables that
  `app.css` never ruled (the applications queue, the roster, payments, API keys and five with no
  class) get ruled rows, the queue's status filters are a row, not a bulleted list, and a field's
  text boxes and text areas look like its selects, with an edge of 3:1 or more.
  `StylesheetTests` checks all three from the `.razor` files and the stylesheet.
- **The audit log fits its page, and every table scrolls inside itself** (D203): the nine
  tables outside `.table-scroll` (the audit log, the review queue's four, and four more) are in
  it; the audit log's email addresses and request paths may break, so its table fits the column;
  the audit and wording filter forms use `.field`. `StylesheetTests` checks both.
- **No bare browser controls left on the website** (D204): the home page's search, the calendar
  address, the incident form's dates and times, a widget's snippet and a select beside its button
  join the field rule. The E2E `ControlStyleTests` checks every public route and 21 console pages
  in Chromium for a text box, select or text area without it.
- **Partners' API keys can run out** (D205): `api_client.expires_on`, a last day in the
  county's time set under **Public API keys** (today to three years ahead). A key works through it;
  from the next day the middleware refuses it, after the hash, with 401 `api_client.expired`, and
  its widgets stop showing. The console shows the days left. The nightly
  `integration.api_key_expiry` tells holders of `api_clients.manage` two weeks before and once it
  has run out (kind `api_key_expiry`). Migration `0013-api-key-expiry`.
- **A partner hears before its key runs out** (D206): the same sweep books
  `platform.api_key_expiry_mail` for each key with a contact address. The worker emails that
  address, in the county's language, two weeks before and once it has run out, once for each last
  day (`api_client.contact_warned_for`, `contact_lapsed_for`). Keyed calls within 14 days of the
  last day carry a `Sunset` header. Migration `0014-api-key-contact`.
- **The field cipher on Linux** (`ab1d6a8`, a fix, no decision): `AesGcmFieldCipher` shared one
  `AesGcm` per tenant across requests, and on Linux concurrent use corrupted ciphertexts
  (18,361 of 20,000 in its concurrency test). Main's CI caught it on D155's surge test. Each
  operation now makes its own. Any value written before the fix by concurrent requests may not
  decrypt; nothing was in production.
- **Supply-chain scanning** (D157):
  - NuGet's audit is explicit in `Directory.Build.props`: every package, transitive ones too,
    from low severity up, as build errors. `ci.yml` also runs weekly, so a new advisory is caught
    without a push.
  - `supply-chain.yml` builds the four images, keeps an SBOM and a full vulnerability report of
    each, and fails on a fixable HIGH or CRITICAL; Trivy also checks the Dockerfiles.
  - Accepted risks go in `.trivyignore.yaml` or as `NuGetAuditSuppress`, each with a reason and
    a date it lapses.
  - Trivy's actions were hijacked in March 2026. Keep the action pinned by commit and the
    binary at a release of 0.71.1 or later; `SupplyChainTests` holds both.
- **One connection pool per connection string** (D156): each host's `DataSources` makes one
  `NpgsqlDataSource` per string, and module contexts use it through `UseNpgsql(dataSource)`, so
  Entity Framework no longer makes a second pool beside the host's. Register a host's own data
  source with `AddDataSource` / `AddKeyedDataSource`, never `NpgsqlDataSource.Create`.
- **Load testing and admission for the August opening** (D155):
  - A family's application writes pass a gate for each county: 32 at once, 256 waiting, first
    come first served. Past that, a calm 503 `registration.busy` with Retry-After, which the app
    words as "your answers are kept; try again in N seconds".
  - `tools/BrightTime.Load` runs `finder` (searches at once, percentiles, thresholds) and
    `opening` (families applying at once and retrying).
  - Operations has the runs, a laptop baseline, and a connection budget: one pool per
    connection string in each process (D156); size them so the sum fits the server.
- **Backups, point-in-time restore, and the drill** (D154): `deploy/backup/` takes a verified
  base backup (`pg_basebackup`, manifest checked) with WAL archiving, restores to a moment into a
  clean directory, and fingerprints every table. `drill.sh` (a CI job) restores a seeded source
  to a target into a clean server and checks every table matches, what came after is absent, and
  row-level security survives. Operations has the procedure; keys are backed up apart.
- **Security headers and an enforced content security policy** (D153): a nonce'd policy on every
  website page (no inline script or style without the nonce, forms only to this site and the
  sign-in providers, framing as D150 has it); `nosniff`, a referrer policy and a permissions policy
  on both hosts; the API locked down to `default-src 'none'`. The E2E gate fails on any refusal.
  The dev proxy no longer adds headers of its own.
- **The map widget** (D152): the county's neighbourhoods with how many listings each has, of a
  collection or a search; choosing an area lists its listings in the frame.
- **Calendar feeds, and the calendar widget** (D151):
  - Every search and collection has a calendar feed: its sessions in the next 90 days, one event
    each, at most 1,000, with the page's places. The website's search results and collection
    pages offer **Subscribe in your calendar app**; the API serves `GET /public/listings.ics` (the
    search's filters) and `/public/collections/{slug}/calendar.ics`, for keys with `ical.read`.
    Kept a quarter hour, with an ETag.
  - A new widget kind, the calendar: the next four weeks day by day, of a collection or a search,
    with its own feed.
- **Widgets for partners' pages** (D150):
  - Organisers make widgets at **Widgets**: a search with fixed filters, a collection or one
    listing, with an accent, a language and the sites it may be shown on, under one of their API
    keys. Each shows its live preview and the snippet a partner pastes.
  - The widget is the website's `/embed/{key}` page in an iframe: framed only by the county's
    site and the widget's sites, none of the website's scripts, links opening on the county's
    site, views counted under its key. `GET /public/widgets/{key}` describes a live one.
  - Every other website page may now be framed only by the county's site. Rebuild the compose
    volume: the widget table changed.
- **Partners' keys for the public API** (D149, M8's first slice):
  - Organisers (and platform admins) make keys at **Public API keys**, shown once and kept as a
    hash; rotate, disable, enable, revoke, all audited.
  - A keyed call (`X-Api-Key`) reads only what its scopes name, from its sites if it lists any, at
    its own limit; routes that touch young people refuse keys. Anonymous calls are unchanged.
  - Every public call is counted per minute into `integration.api_request_metric` by the new
    Integrations module; the page shows each key's last 24 hours. Rebuild the compose volume: the
    schema and the role permissions changed.
- **The M7 report** ([m7-report.md](m7-report.md)), not yet signed off. All three acceptance
  criteria are met and tested: 30 assets offline, the desert score explained by its drivers, and
  the readonly role reaching no fact table. Weigh: the rollup outside the modules (D144) and the
  desert score's fixed weights (D143). Open: a map (Q7), search logging for unmet demand, and
  who signs data-use agreements.
- **The family dashboard** (D148):
  - The app's Home shows a household's owner one card per young person: programs they're in and
    waiting for, the next meeting, deadlines, and what to do (drafts, offers, waivers, fees), each
    opening the application.
  - Young people see their sessions, hours and badges so far.
- **Civic viewers and per-organisation views** (D147):
  - Civic viewers read the ecosystem dashboard, supply and need and desert scores.
  - **Work it out now** is the new `analytics.refresh`, organisers only.
  - The ecosystem dashboard has an **Organisation** choice for one organisation's own view.
- **Research exports** (D146):
  - Researchers and organisers ask for a de-identified extract at **Research data**, with a
    purpose, a period and k.
  - Another organiser approves it with a data-use agreement at **Research requests**, which makes
    it, or refuses it with a reason.
  - The extract has one row per young person, area and category, generalised until every group has
    k people, with pseudonyms made for that export alone. It's the requester's to download for 30
    days, unless withdrawn. Everything is audited.
  - Also fixed: young people only absent no longer count as served. Rebuild the compose volume.
- **An organisation's own dashboard** (D145):
  - Program staff and provider admins have a **Dashboard** tab (`dashboard.provider`). It shows their
    programs' young people served, attendances, meetings, seats and waitlists, by listing or age band.
  - It uses the same nightly facts and the same suppression as the county's dashboard.
- **The analytics rollup and the ecosystem dashboard** (D144):
  - Each night at 01:30, `BrightTime.Rollup` reads attendance, enrolments, seats and listings through
    the modules' contracts. The new Analytics module stores them as pseudonymous facts:
    participation by day, today's seats and waitlists.
  - **Ecosystem dashboard** shows young people served, attendances, meetings, seats and waiting for
    the last 30, 90 or 365 days. It's broken down by neighbourhood, age band or category, with small
    counts hidden and complementary suppression.
  - The rollup lives outside the modules so Analytics keeps to Platform and Identity (plan/01).
    Rebuild the compose volume.
- **The opportunity desert score** (D143):
  - Each neighbourhood gets 0 to 100 per age band, from five drivers with published weights. Seats
    per 1,000 (30), seats within reach (30), the free share (20), age bands with none (10) and
    reported barriers (10, only with enough survey responses).
  - Each driver is the shortfall from the county's median neighbourhood. The drivers' points add up
    to the score.
  - **Desert scores** ranks them and explains each in words. `ReadonlyRoleTests` now asserts the
    readonly role reaches no fact table. Rebuild the compose volume.
- **Transit reach** (D142):
  - The county's organisers upload each agency's GTFS zip at **Transit timetables**. The busiest
    coming weekday's afternoon is kept on the feed, and its stops go on the map.
  - Each night with supply, our own RAPTOR router works out how long each program site takes from
    each neighbourhood's centre, on foot and by bus, leaving between 3 and 4 pm.
  - **Supply and need** gains the seats within 45 minutes, and per 1,000. The transit page shows
    travel times from a neighbourhood.
  - New permission `transit.load`. Rebuild the compose volume.
- **Supply against need** (D141):
  - The county's organisers load how many young people live in each neighbourhood at
    **Population figures**: a CSV by neighbourhood code of the census's bands (5 to 9, 10 to 14,
    15 to 17), all or nothing.
  - Each night at 02:00, the worker counts the published in-person programs meeting in the next 90
    days against those figures: programs, seats, free seats, seats per 1,000 and the middle price,
    by band and category.
  - **Supply and need** shows it, fewest seats per 1,000 first, and can work it out now.
  - New permissions `census.load` and `dashboard.ecosystem`. Rebuild the compose volume.
- **Resident and youth surveys** (D140):
  - The county's organisers write surveys at **Surveys**: choices, a 1-to-5 scale, a few words,
    and what gets in the way (the county's barrier list).
  - Residents answer on a public page with no account; young people of 13 to 17 answer in the app,
    once each. No response holds an account, nothing about answering is audited, and words with
    personal information are refused.
  - Results hide counts under the county's threshold, with complementary suppression, list the
    words only once enough have answered, and count barriers by neighbourhood and age.
  - New permissions `surveys.author` and `surveys.view_responses`. Rebuild the compose volume.
- **Field capture in the app** (D139):
  - **Field work** in the app lists a collector's assignments; one is taken onto the phone, and
    places are recorded without a signal (new, as it is, or closed), with the position taken at
    saving and a photo made smaller on the phone.
  - Everything waits sealed on the phone for its collector's session and is sent with **Send now**:
    records 100 at a time, safe to resend, then photos. Refusals are listed to look at. The
    collector submits the assignment and reads each record's review.
  - Android now asks for fine location and the camera. No schema change.
  - Found on the emulator walk, fixed: with no network at all, Android's HTTP handler threw a
    `WebException` the shared client didn't treat as offline, which froze the app (every screen).
    The Android host now translates it.
- **Field collection on the server** (D138):
  - The county's organisers run campaigns at **Field campaigns** and send collectors (young people
    of the campaign's minimum age, with a guardian's consents where the guardian decides, and
    adults) to a neighbourhood, each with a cleared adult supervisor.
  - The collector's device takes an offline bundle and syncs observations idempotently through the
    API, with photos. Organisers review each one, and an accepted one changes the inventory.
  - Supervisors see their collectors' work at `/field/supervising`. The app's offline capture is
    next.
  - New permission `field.review`. Rebuild the compose volume.
- **The asset inventory** (D137), M7's start and the Landscape module's:
  - The county's organisers enter assets at **Assets**, or import a CSV of open data. Each is
    proposed until verified, and sits in the neighbourhood its coordinates fall in.
  - Organisers merge near duplicates and review photos, which stay private until approved.
  - Verified assets show on neighbourhood pages and at `GET /public/assets`. No map yet (Q7).
  - New permission `assets.manage`. Rebuild the compose volume.
- **The M6 report** ([m6-report.md](m6-report.md)), not yet signed off: both acceptance criteria
  are met and tested, for the access mentors have: an active assignment is all of it, so a
  suspended one is the whole of losing access. Open: mentors seeing named young people, mentor
  feedback on challenges (from M5), a printable certificate, and Q10 for hours.
- **Workforce notices** (D136):
  - Each morning at 06:30, county time, the worker warns adults whose training runs out within 30
    days, and tells those whose training has just run out, once each, in the inbox and by email.
  - On Mondays, each organisation's approvers hear about hours that have waited 3 days or more.
  - Submitting a curriculum tells the county's organisers at once.
  - Rebuild the compose volume.
- **Training badges** (D135):
  - A published course's page can make the county's badge for it: a draft from the county's
    issuer, its criteria the course's units, renamed and given a picture before it starts.
  - Starting it awards it, on the worker, to everyone whose completion still counts and to everyone
    who completes the course after. It expires with the completion. Stopping it, or retiring the
    course, retires it.
  - Adults see theirs on `/training`; mentor search shows a mentor's valid ones.
  - The county issuer's OB 2.0 profile and revocation list now answer at the tenant's id.
  - Rebuild the compose volume.
- **The curriculum library** (D134):
  - An organisation's admins write a curriculum on the new **Curriculum** tab, session by session
    with `https` links, and submit it. The county's organisers vet it into the library (at
    **Curriculum vetting**), ask for changes, or reject it, never one from their own organisation.
    Vetted, it's fixed; archiving takes it out.
  - Staff, admins, mentors and organisers read the library at `/curriculum`. Programme staff and
    admins adopt a curriculum for the organisation or one of its listings, whose public page names
    it.
  - Rebuild the compose volume.
- **Hours** (D133):
  - A mentor logs hours on their assignment's gig page: from its start to today, and for 14 days
    after it ends, not while it's suspended. They change or withdraw an entry until it's approved.
  - The organisation's programme staff and admins approve them on the new **Hours** tab, all at
    once or one by one, or reject one with a reason the mentor is told. No one decides on their
    own hours.
  - Assignments carry approved and waiting totals.
  - Rebuild the compose volume.
- **Assignments** (D132):
  - An accepted offer starts as an assignment on the gig's page once the mentor is cleared for that
    organisation (its record or a county-wide one) and holds the training required. The schema
    refuses an active one otherwise.
  - The worker's nightly sweep (00:15, county time) suspends any whose clearance or training has
    run out and tells both sides. Staff resume it once the gates hold, or end it; ending early
    gives the opening back.
  - The match's *cleared* now means for the gig's organisation.
  - Rebuild the compose volume.
- **The gig board** (D131): organisations' admins post gigs at `/provider/orgs/{org}/gigs` and open
  them; mentors see open gigs at `/gigs`, best match first, with a score out of 100 that explains
  itself (skills, time, place, training) and flags a missing clearance or course; they apply anyway,
  and the organisation's staff shortlist, offer or reject; an accepted offer takes an opening.
  Assignments and hours are next. New permissions `gigs.post`, `gigs.apply`, `gigs.decide`.
  Rebuild the compose volume.
- **Training** (D130): the county's organisers write courses unit by unit at `/organiser/training`,
  publish them (fixing their units) and require them of mentors, staff or organisations' admins,
  with a grace in days. Adults with a role at an organisation take them at `/training`, marking
  each unit done; the last completes the course for its validity. Mentor search shows whether a
  mentor's training is up to date. New permission `courses.author`. Rebuild the compose volume.
- **Mentors, M6's start** (D129): a new Workforce module. An organisation's admin makes someone a
  mentor on the staff page; the mentor keeps a county-wide profile and free times at
  `/mentor/profile` and lists it; organisations' staff search mentors at `/provider/orgs/{org}/mentors`,
  finding only those with every clearance the county requires current. New permissions
  `mentor_profile.manage_own` and `mentors.search`. Rebuild the compose volume.
- **Reporting from anywhere** (D128): anyone, signed in or not (ten an hour per address), reports
  an item on the showcase or a shown portfolio from its page or `POST /public/reports`; staff report
  a young person's challenge work. Moderators take them down (off the showcase, the work removed, the
  portfolio made private by Learning). Rebuild the compose volume.
- **The M5 report** ([m5-report.md](m5-report.md)), not yet signed off: all three acceptance
  criteria are met and tested within stated limits. Open: Q8's abuse classifier, redaction, mentor
  feedback (M6), and CSAM detection with its legal path.
- **The county's showcase take-downs in the moderation record** (D127): with a required reason, as
  a `moderation_action`.
- **The M4 report** ([m4-report.md](m4-report.md)), not yet signed off: two of three acceptance
  criteria are met; the third needs a validator check on a public host. Evidence uploads (media
  storage) remain of M4's scope; quizzes are built (D92).
- **M3 was signed off on 2026-10-22** ([m3-report.md](m3-report.md)). Every acceptance criterion is
  met. The funder packet (Q10) and SMS (Q9) carry forward, waiting on answers. Rebuild the compose volume: the schema and the role permissions
  changed.

- What waits on you: push accounts, the app identifiers, Q5 for export and delete, and Q13.
  *Q5 answered 2026-12-03; copies and corrections built in D163, deletion in D164.*

## Waiting on Sam

Every decision through D206 is accepted (D30 and D31 on 2026-10-19, D32 to D46 on 2026-10-20, D47 to D57 on 2026-10-21, D58 to D66 on 2026-10-22, D67 to D70 on 2026-10-25, D71 on 2026-10-29, D72 to D74 on 2026-10-31, D75 and D76 on 2026-11-04, D77 to D81 on 2026-11-05, D82 and D83 on 2026-11-06, D84 to D93 on 2026-11-21, D94 to D100 on 2026-11-22, D101 to D103 on 2026-11-23, D104 and D105 on 2026-11-24, D106 to D112 on 2026-11-26, D113 to D120 on 2026-11-27, D121 to D132 on 2026-11-28, D133 to D138 on 2026-11-29, D139 to D143 on 2026-11-30, D144 to D149 on 2026-12-01, D150 to D162 on 2026-12-02, D163 to D172 on 2026-12-03, D173 to D187 on 2026-12-04, D188 to D194 on 2026-12-05, D195 to D202 on 2026-12-06, D203 and D204 on 2026-12-07, D205 on 2026-12-09, D206 on 2026-12-15).
D74 leaves two things for you before cards go live: add the `checkout.session.*` events to the webhook endpoint in Stripe, and try it with test keys.
D57 leaves two things open: QuestPDF's licence (Community is free only under US$1M revenue) and fonts for names in Bengali, Chinese and Arabic.
D56 leaves two things open: what to do when a waived fee is paid anyway (it is logged now, not changed), and whether organisations must be paid out directly (Stripe Connect).
D46 reports that deleting an organisation, listing or community report would fail against append-only tables; that needs a decision before anything deletes them.
Counsel should also review the terms' draft text (`AccountTerms.Current`).
Q3 is answered (email plus, with a signed-form fallback), and the youth 30-minute refresh idle stays for now.

- **Counsel:** confirm D31's rule that email plus covers only scopes that don't disclose a
  child's information. Also review the draft consent texts (`ConsentDisclosures`) and the
  consent, confirmation and registration emails (each catalogue's `@@drafts`) before launch.
- **Open questions:**
  - Q7 (map tiles and geocoding) and Q13 (translations).
  - Q4 is answered (D176); every record class now has its pruner.
  - Firebase and Apple developer accounts, for push in M2, and the app identifiers and
    signing fingerprints for `AppLinks:*`.

## Candidate next work

These have not been asked for yet:

- a hand check of a tagged PDF in veraPDF or PAC, with names in Arabic, Bengali and Chinese
  (D108; fonts are D57's open question);
- the app on iOS (the Mac), and on physical phones, which M2's acceptance asks for.

## Setting up a machine

1. **Install the tools.**
   - The .NET SDK named in `global.json`.
   - PostgreSQL 18 with PostGIS 3.6.
   - On Windows, run `db/apply-schema.sh` from Git Bash or WSL.
2. **Give the tests their own cluster, never a server holding real data.** The schema creates
   cluster-wide roles, and the fixtures create and drop `brighttime_*` databases and `bt_*_login`
   roles.
   - **Mac:** a cluster on 127.0.0.1:5433 with trust auth.
   - **Windows:** port 5433 there is Sam's own PostgreSQL service, so leave it alone. The
     scratch cluster is a container on 5434. Use these commands, and the same connection
     string below with `Port=5434`:
     ```bash
     docker run -d --name brighttime-scratch -p 127.0.0.1:5434:5432 -e POSTGRES_HOST_AUTH_METHOD=trust postgis/postgis:18-3.6 -c max_connections=300
     ```
     ```bash
     PATH="/c/Program Files/PostgreSQL/18/bin:$PATH" db/apply-schema.sh brighttime 127.0.0.1 5434 postgres
     ```
   - **Two checkouts, one cluster:** the other Windows session changes `brighttime`'s
     schema, so this checkout tests against its own database, `brighttime_main`. Apply the
     schema to it the same way, and set `Database=brighttime_main`.
   - **API test accounts:** each API test signs in as its own seeded admin, chosen by index,
     so parallel classes don't collide. Indices 20–29 are consent, 30–37 are email plus and
     registration, 40–44 are the personal finder, 45–49 are notifications, 50–53 are youth
     accounts, 54 and 57 are the app's contract tests, and 55, 56 and 58 are terms, passkeys and password resets. Pick a new range for a new class. The web tests' `YouthAccountPagesTests` use
     the admins at indices 40–43 of the web fixture's own database.
   - **No connection string:** without `BRIGHTTIME_TEST_CONNECTION`, the integration project
     starts its own PostGIS container through Testcontainers, and the web and API tests skip.
3. **Apply the schema:**
   ```bash
   db/apply-schema.sh brighttime 127.0.0.1 5433 postgres
   ```
   Re-apply it after any change under `db/schema/`, or the new schema tests fail with 42883.
4. **Run the tests.** Set the connection inline on every run. Without it, every database test
   skips silently and the run still passes:
   ```bash
   BRIGHTTIME_TEST_CONNECTION="Host=127.0.0.1;Port=5433;Database=brighttime;Username=postgres;Trust Server Certificate=true" dotnet test
   ```
5. **Run the web app** (`.claude/launch.json` is not committed, so recreate it).
   - Start `src/BrightTime.Web` with these settings:
     - `Finder:Mode=Sql`.
     - `Finder:ConnectionString` and `Auth:ConnectionString` pointing at `brighttime_consoletest`
       as `bt_web_login` and `bt_auth_login`. The web tests seed that database, and their
       fixture holds the test-only password.
     - `Tenancy:PublicScheme=http` and `Tenancy:PublicPort=5175`.
     - `Auth:DevelopmentSignIn=true`.
   - Browse `http://kettle.localhost:5175`; plain `localhost` returns 404. Sign in at `/dev/sign-in`.
6. **Or run the whole stack in containers.** This needs nothing but Docker:
   ```bash
   docker compose -f deploy/compose.yml up --build
   ```
   - Browse `http://kettle.localhost:8000`. Mailpit is at `http://localhost:8025`.
   - After a change under `db/schema/`, run `down -v` first, because the schema is applied
     on first boot only.
   - It publishes Postgres on 127.0.0.1:5432, so stop it before using that port for
     anything else.
7. **Run the app on the Android emulator.** Visual Studio's Android SDK and JDK are enough.
   Start the compose stack (step 6), boot an emulator, then deploy with the build's `Install`
   target. A plain `adb install` of a Debug APK crashes on start, because Debug uses fast
   deployment and keeps the assemblies outside the APK.
   ```bash
   dotnet build src/BrightTime.Mobile -t:Install -f net10.0-android -p:JavaSdkDirectory="C:\Program Files\Android\openjdk\jdk-21.0.8" -p:AndroidSdkDirectory="C:\Program Files (x86)\Android\android-sdk"
   ```
   - Debug talks to `http://10.0.2.2:8000/api/v1/` as `kettle.localhost`.
   - A long checkout path breaks aapt2 (Windows path length). The repository's
     `artifacts/` paths are short enough.
8. **Install the browsers for the e2e tests.** Do this once per machine, after a build. Without
   them, `BrightTime.E2E.Tests` skips locally and fails under CI:
   ```bash
   pwsh artifacts/bin/BrightTime.E2E.Tests/debug/playwright.ps1 install chromium webkit
   ```

## Conventions that bite

- **Transactions.** Module EF contexts are read inside `InTransactionAsync`, because
  RLS tenancy is set per transaction.
- **Schema drift.** `SchemaDriftTests` fails if a mapped table differs from the DDL in
  either direction.
- **UI text.** New UI and email text goes into all six catalogues under
  `src/BrightTime.Localisation/Strings/`, or `CatalogueTests` fails. Copy that needs legal
  review goes in each catalogue's `@@drafts` as well.
- **Mail in tests.** Web and API fixtures capture mail with `CapturedMail`. It is sent after
  the response, so wait with `WaitForAsync(address, alreadySeen)`.
- **API test accounts.** API tests each sign in as their own seeded admin:
  `TokenAuthTests` uses 0 to 8, `ConsentApiTests` 20 to 29, `EmailPlusTests` 30 to 36, and
  `RegistrationTests` 37.
- **Static SSR forms.** A form's handler runs only if that form renders during its own POST.
- **Draining queues in tests.** Tests that publish module messages drain with
  `TestHost.DrainAsync`, not `JobRunner.DrainAsync` alone.
- **Shared test databases.** Web and API tests share one seeded database per project. A
  test that changes an account must use a seed account that no other test uses.
- **Random order.** xUnit v3 shuffles tests, within a class too. Two tests that write to the same
  listing or organisation must not count each other's rows: give each its own, or assert only on
  what the test made (D70).
- **State from the database, not the seed.** A test that needs something in a given state, such
  as an organisation that isn't approved or a listing with no places, finds it in the database
  when it runs. The seed's state may already have changed, because other classes approve
  applicants and enrol young people in whatever order they run.
- **Green here isn't green in CI.** CI runs on Linux. It was red from D100 to D155 without anyone
  noticing. After each push, check it with `gh run list --branch main --limit 1`.
- **Waiting for what happens after a response** (the account, the email, the audit row) uses
  `Eventually`, never a loop that gives up quietly: a slow runner then fails where the wait ran
  out, not three steps later (D175).
- **Native assets.** A project that calls SkiaSharp itself, tests included, also references
  `SkiaSharp.NativeAssets.Linux.NoDependencies`. Without it, Linux has no `libSkiaSharp`.
- **A new public page** belongs in `PublicRoutes`, or neither the axe nor the keyboard gate sees it.
- **Links to a spot on the same page** use `SamePageLink`, never a bare `href="#id"`, which
  `<base href="/">` sends to the home page.
- **E2E failures leave a trace.** Each one leaves `artifacts/e2e-traces/<test>.zip` (CI
  uploads them). Open it with `playwright.ps1 show-trace <zip>`. Browser steps go through
  `SiteFixture.RunAsync`.
- **One suite per database server at a time.** The fixtures drop and recreate fixed names
  (`brighttime_e2etest`, `brighttime_consoletest`, `brighttime_apitest`, …), so two checkouts
  testing against the same server at once break each other.
- **The finder's instant.** `SearchQueryBuilder.Build` needs `SearchQuery.AsOf`, or a cursor
  that carries one. Finders take it from `IClock` on the first page. Only clocks may read
  the system time (an architecture test).
- **Crypto objects aren't shared.** `AesGcm`, `HMAC`, `IncrementalHash` and their kind aren't
  thread-safe. On Linux an `AesGcm` is one OpenSSL context, and one shared by a singleton across
  requests corrupted ciphertexts under load (18,361 of 20,000 in `AesGcmFieldCipherTests`), while
  Windows never showed it. Make one per operation, or use the static one-shot methods; cache
  keys, not cipher objects. A concurrency test only proves this on Linux: run it in
  `mcr.microsoft.com/dotnet/sdk:10.0-noble` with the repo mounted.
- **Line endings on Windows.** `dotnet format --verify-no-changes` reports every file in a
  CRLF checkout. To check as CI does, run it in a clone made with `core.autocrlf=false`.
- **Commits.** Commits end with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
  `.claude/` is never committed.
