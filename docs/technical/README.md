# Technical documentation

How BrightTime is built and run, as of D200 (2026-12-06). This set describes the system as it is.
For why it is that way, follow the decision numbers (D1 to D200) into
[plan/08-decisions.md](../plan/08-decisions.md). For the plan as approved, see
[plan/](../plan/README.md).

| Document | Read it to… |
|---|---|
| [Installing](installation.md) | try it on one machine, set up to develop, or install it for a county: the database, the schema, keys, the hosts, the proxy and the first county |
| [Architecture](architecture.md) | understand the three hosts, the modules, how modules talk, tenancy and the request pipeline |
| [Data and security](data-and-security.md) | understand the schema, row-level security, encryption and keys, sign-in, permissions, audit and the youth-safety rules the database enforces |
| [API reference](api.md) | call `/api/v1`: conventions, errors, paging, idempotency, and every route |
| [Configuration](configuration.md) | configure a host: every setting, its default, and which hosts read it |
| [Operations](operations.md) | run the stack, apply the schema, seed, keep the worker healthy, rotate keys, back up and restore, load-test, size the connection pools, triage the supply-chain scans, set up payments, push and mail |
| [Development](development.md) | build, test, and keep CI green, including the conventions the tests enforce |
| [Store submission](store-submission.md) | answer the App Store's and Google Play's privacy, age and deletion questions, and keep the app's declarations true |
| [Runbooks](runbooks.md) | respond to an incident, tell districts and families of a breach within Part 121's seven days, answer requests about a person's data, bring a new tenant on |

## The system in one paragraph

BrightTime is a modular monolith on .NET 10 and PostgreSQL 18 with PostGIS. Three hosts share one
database: **Web** (Blazor static server rendering: the public finder and the consoles), **Api**
(`/api/v1`, used by the MAUI app and integrations) and **Jobs** (the worker: outbox delivery and
background jobs). Each module owns one schema and one EF Core context, and talks to other modules
only through their `.Contracts` assemblies or through outbox messages. Tenants are told apart by
host name; row-level security isolates them in the database, and a second, restrictive policy
keeps every youth-record table closed to a request with no signed-in actor. The DDL in
`db/schema/` is the source of truth, and EF is mapped to it.

## Status by area

| Area | Built | Milestone |
|---|---|---|
| Tenancy, finder, consoles, sign-in, audit, localisation, import | Yes | M1 |
| Public read API, consent, youth accounts, passkeys, notifications, the app | Yes (app: Android built and run on the emulator; iOS written, not compiled) | M2 |
| Family profile, shares, forms, eligibility, applications, waivers, decisions | Server and provider console; in the app, the household and its shares (D71) and applying, waivers and offers (D72) | M3a |
| Attendance (with offline sync), messaging, fees and payments (manual and Stripe), reports | Server, provider console and the app's offline roster; in the app, a family's fees and payments (D73, D74), messages (D75), and check-in codes and attendance (D76); no scanner for staff yet | M3b |
| Participation and portfolio (D65), Open Badges (D66), playlists and gated listings (D67), portfolio exports as PDF, OB 3.0 and CLR 2.0 (D68), goals, skills and projects with staff approval (D69) | Server; in the app, a young person's portfolio and badges (D77) and their skills, projects and goals (D78) and playlists (D79), downloads (D81); on the website the pages their links open; in the provider console, reviewing young people's work (D82), endorsing skills (D84), badges (D85) and their images (D87), and writing playlists (D86); a revoked badge's reason in the app (D88); notifications when work is checked or a badge earned (D83) | M4 |
| Attendance completing steps (D91), quizzes (D92), a guardian's view of the portfolio (D93), organiser collections and neighbourhood pages (D94, D95), who has seen my record (D96), my schedule (D97), staff clearances and their rules (D98 to D100), pending edits to published listings (D101), decisions emailed (D102), pictures and media kept in PostgreSQL (D103 to D112), typo tolerance (D113) | Server, consoles and the app | M4 |
| Moderation: screening what people write (D117, D118), held messages and reports (D114 to D116, D121), muting and suspending (D119), media scanning (D123); spaces and posts (D120); challenges, feedback and rubrics (D122, D125); the showcase (D124, D126 to D128) | Server, consoles and the app | M5 |
| Workforce: mentors and availability (D129), training (D130) and training badges (D135), the gig board (D131) and assignments (D132), hours (D133), the curriculum library (D134), notices (D136) | Server and consoles | M6 |
| Landscape and analytics: the asset inventory (D137) and field collection in the app (D138, D139), surveys (D140), supply against need (D141), transit reach (D142), desert scores (D143); the ecosystem, provider and family dashboards (D144, D145, D147, D148); research exports (D146) | Server, consoles and the app | M7 |
| Integrations and hardening: partners' API keys (D149), widgets (D150, D152), calendar feeds (D151), security headers and CSP (D153), backups and the restore drill (D154), load testing and registration admission (D155), one pool per connection string (D156), supply-chain scanning (D157), district connections and their agreements (D158), key rotation (D159), the OneRoster sync (D160), roster retention (D161), school sign-in (D162), requests about one's data (D163), deleting an account (D164), security incidents and the runbooks (D165), the Ed-Fi sync (D166), OneRoster files over SFTP (D170), store readiness and deletion on the web (D167), the privacy notice and parents' bill of rights (D168), the accessibility statement and barrier reports (D169), schema upgrades (D171), tenant provisioning (D172), re-erasing after a restore (D173), changing a tenant from its file (D174), test reliability (D175), retention (D176), for posts and messages (D177), for attendance (D178), for applications (D179), for surveys (D180), for media (D181), for the audit log (D182), geocoding with the county's own Nominatim (D183), near a school and an address in the app (D184), miles or kilometres (D185), idle households (D186), an address in more than one place (D187), reminders by text (D188), in the app (D189), notification emails (D190), settings on the website (D191), address suggestions (D192), what can't reach an account (D193), the address combobox (D194), one email a day (D195), the email tidy-up (D196), typo correction from the catalogue's words (D197), the app's screens pressed in tests (D198), every form in the app pressed (D199), every other screen pressed (D200), a widget's frame that shrinks (D201) | Server, consoles and CI | M8, reported ([m8-report.md](../m8-report.md)) |
| The manual accessibility audit and screen-reader pass; counsel's review of the privacy notice and bill of rights; the store listings themselves (D167 prepares their answers); the pen test | Not built | M8 |
