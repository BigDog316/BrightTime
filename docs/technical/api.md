# API reference

The API host serves everything under `/api/v1` on each tenant's own host name, for example
`https://kettle.example.org/api/v1/`. It is what the app uses. 196 routes are listed below, grouped
by area. In Development the host also serves the full OpenAPI document at `/api/v1/openapi.json`.

- [Conventions](#conventions)
- [Errors](#errors)
- [Authentication](#authentication)
- [Public reads](#public-reads)
- [Your account](#your-account)
- [Children and consent](#children-and-consent)
- [Family profile and shares](#family-profile-and-shares)
- [Applications, waivers and payments](#applications-waivers-and-payments)
- [Attendance](#attendance)
- [Messages and devices](#messages-and-devices)
- [Learning: portfolio, badges and playlists](#learning-portfolio-badges-and-playlists)
- [Learning: goals, skills and projects](#learning-goals-skills-and-projects)
- [Organisation routes](#organisation-routes)
- [Organiser and webhook routes](#organiser-and-webhook-routes)

## Conventions

- **Tenant.** The host name selects the tenant. A request to an unknown host is a 404.
- **Auth.** `Authorization: Bearer <access token>` on every route not marked *public*. Public routes
  are anonymous and rate-limited per client address (`Api:PublicRequestsPerMinute`, 300 by
  default); a refused request is a 429 with `Retry-After: 60`. A partner may send a key the county
  issued instead (see [Partner keys](#partner-keys)).
- **Language.** `?locale=`, then the signed-in person's own language, then `Accept-Language`, then
  the tenant's default. The response states the one used in `Content-Language`.
- **JSON.** camelCase. Instants are ISO 8601 with an offset, always UTC. Dates are `yyyy-MM-dd`.
  Ids are UUIDs.
- **Paging.** Lists that page return `{ "items": [...], "nextCursor": "..." }`. Pass `cursor` back
  for the next page. A cursor fixes the instant the search was computed at, so pages don't
  drift.
- **Idempotency.** `POST /applications` and `POST /payments/intents` require an `Idempotency-Key`
  header. A retry with the same key returns the first result rather than creating another.
  Elsewhere, retries are made safe by the operation itself: attendance batches are deduplicated
  per mark, a badge is awarded once, a decision is a state change.
- **Versioning.** Additive. New fields and routes may appear in `v1`; unknown query parameters are
  ignored.
- **Youth records.** Routes that return or change a young person's data are audited on every call
  (see [data-and-security.md](data-and-security.md#audit)).

## Errors

Errors are RFC 9457 problem documents with a stable `type` per reason:

```json
{
  "type": "urn:brighttime:problem:badges.already_awarded",
  "title": "This young person already holds this badge.",
  "status": 409,
  "traceId": "00-…"
}
```

| Status | When |
|---|---|
| 400 | Validation. `urn:brighttime:problem:validation` carries `errors` keyed by field; a module's refusal carries its own code (`badges.criteria`) |
| 401 | No valid token |
| 403 | Signed in but not allowed. The code says why (`badges.forbidden`, `portfolio.showcase`, `family.link_forbidden`) |
| 404 | Not found, or not yours to see |
| 409 | A conflict with the current state (`badges.not_published`, `seats.full`) |
| 412 | A stale version on a concurrent edit |
| 429 | Rate limited |

The `title` is English. A client shows the person the catalogue string `error.<code>` (for example
`error.badges.already_awarded`) in their language, falling back to the title. That's what the
app's `Words.Problem` does. Values a message needs travel as extensions on the problem.

## Authentication

| Route | | |
|---|---|---|
| `POST /auth/register` | public | `{ email, birthMonth }`. Under 13 is refused; 13 to 17 makes a youth account. Emails a link to choose a password |
| `POST /auth/token` | public | `{ email, password, deviceId }` → `{ accessToken, refreshToken, … }`. Rate-limited |
| `POST /auth/token/refresh` | public | `{ refreshToken }`. Rotates the refresh token; a reused token revokes its family |
| `POST /auth/logout` | | Ends this session |
| `POST /auth/passkeys/assert/options`, `POST /auth/passkeys/assert` | public | Sign in with a passkey |
| `POST /auth/passkeys/options`, `POST /auth/passkeys` | | Add a passkey |
| `GET /auth/external/providers` | public | The external providers this tenant offers |
| `POST /auth/external/token` | public | Redeem the one-time code from the web's external flow, with the PKCE verifier |
| `POST /auth/external/connect` | | `{ code, verifier }` from the web's connect flow: connects that provider to this account. Needs a sign-in in the last 15 minutes (D162) |
| `GET /me/external-logins`, `DELETE /me/external-logins/{provider}` | | The providers offered and this account's connections; removing one needs a recent sign-in |
| `POST /auth/password/forgot`, `POST /auth/password/reset` | public | The reset email, and setting a new password with its token. The forgot answer is the same for every address |
| `POST /auth/claim` | public | A young person takes over the profile a guardian made, with the claim token |

## Public reads

All anonymous and rate-limited.

### Partner keys

A partner the county has given a key (D149) sends it on public reads as `X-Api-Key: {client id}.{secret}`.
The call is then limited at the partner's own rate (in `X-RateLimit-Limit`) and counted under its
name. A key that's wrong, disabled or revoked is a 401 `api_client.invalid`, even where the call
would work without it. Each route needs a scope: `listings.read` for `/public/listings` and what's
under it, `collections.read`, `geography.read` (`/public/neighbourhoods`, `/public/schools`, `/public/assets`),
`orgs.read` (`/public/organisations`) and `taxonomy.read`; `/public/tenant` takes any key. Any other
public route (portfolios, badges, issuers, playlists, the showcase, reports, surveys) refuses a
keyed call, as does a route outside the key's scopes: 403 `api_client.scope`. A key that lists
sites refuses a call from a browser on another (`Origin`): 403 `api_client.origin`. A key may have
a last day (D205): it works through that day in the county's time, and from the next a call with it
is a 401 `api_client.expired`, with the day in `date`. Only a caller that sends the whole key, secret
included, is told it ran out; a wrong secret is `api_client.invalid` as before. From 14 days before
the last day, each answer to a keyed call carries `Sunset` (RFC 8594): the moment the key stops, the
start of the next day in the county's time, as an HTTP date (D206).

| Route | |
|---|---|
| `GET /public/tenant` | Branding, locales and feature flags, and `distanceUnit` (`mi` or `km`) with `radiusChoicesMetres`, the radii a search offers in it (D185) |
| `GET /public/listings` | Search. Parameters: `q`, `kind` (repeatable), `category` (repeatable, any of), `accommodation` (repeatable, all of), `age`, `grade`, `from`, `to`, `free`, `maxCost` (whole dollars), `mealsProvided`, `transportProvided`, `dropIn`, one place at most of `nearNeighbourhood` (a code), `nearSchool` (an id from `/public/schools`, D184) and `nearAddress` (geocoded in the request and kept nowhere, D183), `addressChoice` (which of an address's places was meant, D187), `radiusM` (100 to 80,000, with a school or an address), `orgId`, `sort`, `cursor`, `limit`. Malformed values are a 400, as is an address not found in the county, and one found in more than one place, whose labels come back in `nearAddressChoices` for `addressChoice`; an unknown kind or a stale cursor is dropped and reported in `notices`, as is a geocoder that couldn't answer. When `q`'s words match nothing and the nearest words of the county's listings find something, those are searched instead and `notices` says so: `finder.notice.corrected`, with `text`, the words searched, in lower case (D197) |
| `GET /geocode?q=` | Address suggestions (D192), outside `/public` and anonymous: the county's addresses matching what's typed, `{ available, suggestions }`, labels only, best first, up to 5. Under 6 characters asks nothing; `available` is false when the geocoder couldn't answer. `no-store`, limited by network (`Api:AddressSuggestionsPerMinute`), and a keyed call is refused |
| `GET /public/listings/{slug}` | One listing |
| `GET /public/listings/{slug}/eligibility` | Its eligibility rules, as families see them |
| `GET /public/listings/{slug}/form` | Its registration form, in the request's language |
| `GET /public/collections`, `GET /public/collections/{slug}` | Curated collections |
| `GET /public/neighbourhoods`, `GET /public/neighbourhoods/{code}` | Neighbourhoods, and one with its boundary and what's on |
| `GET /public/schools` | The county's active schools with a place (id, name, `location`), by name: what `nearSchool` takes (D184) |
| `GET /public/organisations/{slug}` | An organisation's public page |
| `GET /public/taxonomy/{vocabulary}` | `category`, `interest`, `accommodation` or `skill`, named in the request's language |
| `GET /public/assets` | `?kind=&neighbourhood={code}`: the county's verified assets (D137), by name, each with its kind, address, `latitude` and `longitude`, its `neighbourhood` code, phone, website, `features` (`code` and `name` in the request's language) and approved `photos` (media ids, at the website's `/media/{id}`). An unknown kind is `assets.kind`, an unknown neighbourhood `assets.neighbourhood` |
| `GET /public/portfolios/{slug}` | A portfolio its owner chose to show (D65). `noindex` when link-only. The website shows it to people at `/portfolios/{slug}` (D77) |
| `GET /public/issuers/{orgId}/did.json` | An organisation's DID document (`application/did+json`), every non-compromised key (D66). With the tenant's own id, the county's, which signs CLRs (D68) and training badges (D135) |
| `GET /public/issuers/{orgId}/ob2` | The OB 2.0 Issuer; the county's at the tenant's id (D135) |
| `GET /public/issuers/{orgId}/revocations` | The `1EdTechRevocationList` of its revoked credentials (`no-store`); the county's at the tenant's id (D135) |
| `GET /public/issuers/{orgId}/image` | The organisation's logo as it is now (PNG or JPEG, kept an hour), which its credentials name as the issuer's image; 404 without one (D110) |
| `GET /public/badges/classes/{id}` | A published badge as an OB 3.0 Achievement |
| `GET /public/badges/classes/{id}/ob2` | As an OB 2.0 BadgeClass |
| `GET /public/badges/classes/{id}/image.svg` | Its generated image |
| `GET /public/badges/{slug}` | A credential's standing (`valid`, `expired`, `revoked`), with the credential and its JWT. `no-store`, `noindex` |
| `GET /public/badges/{slug}/ob2` | The OB 2.0 hosted assertion, or `410 Gone` with `revoked: true` and the reason |
| `GET /public/playlists`, `GET /public/playlists/{slug}` | Published playlists: steps, estimated hours, the badge at the end, and any badge needed to start (D67). A step to attend names its activity: `listingTitle`, and `listingSlug` while it's published (D79) |
| `GET /public/listings.ics` | A calendar feed (D151) of what `/public/listings` finds with the same filters (`sort`, `cursor` and `limit` are the feed's): each session in the next 90 days, at most 1,000, earliest first, in UTC, with the listing file's UIDs and the page's places (a private site's name and neighbourhood). `text/calendar`, `public, max-age=900`, an ETag (304 on `If-None-Match`). A key needs `ical.read`. A malformed filter is a 400 |
| `GET /public/collections/{slug}/calendar.ics` | The same for a collection's listings, named for it; 404 for an unknown one |
| `GET /public/widgets/{key}` | A live widget (D150), anonymous or with any key: `key`, `label`, `kind` (`search`, `collection`, `single_listing`, `calendar`, `map`), `presets` (`categories`, `neighbourhood`, `age`, `freeOnly`, `kinds`, `collection`, `listing`), `accent`, `locale`, and the website's `embedUrl` and `scriptUrl`. A widget that's off, unknown or under a disabled or revoked key is a 404 |
| `GET /terms` | The current terms of use, with their hash |

## Your account

| Route | |
|---|---|
| `GET /me` | The signed-in person |
| `GET /me/capabilities` | What the account may do now (enrol, be messaged, post, upload, showcase), so the app gates on the server's answer |
| `GET /me/terms`, `POST /me/terms` | Whether the person has agreed to the current terms, and agreeing (by hash) |
| `DELETE /me/sessions` | Sign out everywhere |
| `GET /me/passkeys`, `DELETE /me/passkeys/{id}` | The account's passkeys |
| `GET /me/feed` | The personal feed, paged, each item with why it was shown |
| `GET`, `PUT /me/interests` | Interests, with weights |
| `GET`, `PUT /me/search-preferences` | The anchor neighbourhood and distance |
| `GET /me/saved-items`, `PUT`, `DELETE /me/saved-items/{listingId}` | Saved listings, with an optional note |
| `GET`, `POST /me/reminders`, `DELETE /me/reminders/{id}` | Reminders before a session or a deadline, booked as jobs |
| `GET /me/notifications`, `POST /me/notifications/{id}/read` | The inbox |
| `GET`, `PUT /me/notification-preferences` | Channels per kind, and quiet hours. Everything is on until changed, except email, which is off until chosen (D190). Both answer with `held`: the channels that send this account nothing whatever is ticked, and why (`under_13`: email; `needs_consent`: email and push), or null (D193); and, for email alone, `no_email`, `email_unconfirmed` or `email_suppressed` (D196). `dailyEmail`: email once a day in the morning instead of as each comes, false until chosen; a `PUT` without it leaves it as it was (D195); setting it false sends what waited at once, in one email (D196) |
| `GET`, `PUT /me/texts` | Reminders by text (D188): `offered` (Twilio set up and the county's `notify.texts` on), `eligibility` (`allowed`, `needs_guardian`, `not_for_this_account`), `phone` (masked, once confirmed), `choices` (`kind`, `enabled` for `deadline_reminder` and `session_reminder`) and `terms` (`version`, `text`, `hash`). `PUT` takes `choices` and needs a phone |
| `POST /me/texts/phone`, `POST /me/texts/phone/confirm`, `DELETE /me/texts/phone` | `{ phone, termsHash }` texts a 6-digit code (202, `expiresAt`); `{ phone, code }` confirms it, records the terms and turns both reminders on; `DELETE` removes the phone (204, or 404 if none). Both posts are under the sign-in rate limit. Refusals are `texts.*`: `not_offered`, `terms_stale`, `phone`, `needs_guardian`, `not_for_this_account`, `stopped`, `too_many_codes`, `unavailable_now`, `phone_cannot_text`, `code`, `code_wrong`, `code_expired`, `code_attempts`, `no_phone`, `unknown_kind` |
| `GET /me/schedule` | My schedule (D97): `from`, `until` (four weeks on), `meetings` (each enrolled activity's meetings for the household the person owns and their own enrolments: `who` (first name), `listingSlug`, `listingTitle`, `place`, `startsAt`, `endsAt`), `deadlines` (of saved activities, and of ones with a draft application, then with `applicationId` and `who`) and `offers` waiting for an answer. Audited, `no-store` |
| `GET /me/schedule/calendar` | The same meetings and deadlines as an .ics, with alarms, in the request's language and with no names; made on request, never kept (D97) |
| `GET /me/subject-requests` | What the person has asked about their data (D163), newest first, 100: `id`, `kind` (`export`, `correct`, `delete` (D164)), `state`, `forChild`, `subjectName` (a child profile's first name), `details`, `note` (the county's answer), `createdAt`, `dueAt`, `closedAt`, `availableUntil` (a copy's last day, while it's kept), `heldFor` (a deletion's holds: `safety`, `household`, `child_profiles`, `organisation`), `idle` (a deletion the county asked for, nobody in the household having used BrightTime for three years, D186; the person keeps the account by withdrawing it) |
| `POST /me/subject-requests` | `{ kind, childId?, details? }`, recent sign-in (15 minutes, else 403 with no code). `export` makes a copy at once (201); `correct` needs `details` (10 to 2,000) and goes on the county's list. `childId` is a child profile of a verified guardian, not yet claimed (`subject_request.child_not_found` 404, `.guardian_view`, `.child_claimed` 403). One copy a day (`subject_request.too_soon` 409, `hours`). `delete` (D164) is carried out 14 days on (`dueAt`) unless withdrawn, one open at a time (`subject_request.already_asked` 409); one's own signs the person out on every device |
| `GET /me/subject-requests/{id}/copy` | The zip, `no-store`, for its asker only, for 7 days (else 404 `subject_request.no_copy`); recent sign-in |
| `GET /me/security-notices` | The families' notices of a security incident the person was sent (D165), newest first: `id`, `title`, `body`, `sentAt` |
| `POST /me/subject-requests/{id}/withdraw` | A correction nobody has answered, or a deletion still `received` (`subject_request.not_open` 409) |
| `GET /me/record-log` | Who has seen my record (D96): every time someone else read or changed the person's records, newest first, 50 a page (`?older=` the page's `older` cursor). Each entry: `at`, `what` (a short code), `refused`, `who` (`staff`, `guardian`, `organiser`, `public`, `system`, `person`), `organisation`, `role` and `title` for staff, `basis` when access was checked |

## Children and consent

| Route | |
|---|---|
| `GET`, `POST /children`, `GET /children/{id}` | A guardian's child profiles: a given name and a birth month only |
| `GET /consent/disclosures` | The exact text of each consent scope, with its hash |
| `POST /children/{id}/consents`, `DELETE /children/{id}/consents/{scope}` | Give consent to a scope (by the disclosure's hash), or withdraw it |
| `POST /children/{id}/claim` | Hand a child of 13 or over their own sign-in, by email |
| `POST /guardian-links/{id}/verify` | Confirm the guardianship with the consent email's token |
| `POST /guardian-links/{id}/consent-email` | Send the consent email again |
| `POST /guardian-links/{id}/revoke` | Stop managing the profile; ends every consent |

## Family profile and shares

The owner alone reads or changes a family profile.

| Route | |
|---|---|
| `GET`, `PUT /family-profile` | The household |
| `POST /family-profile/members`, `PUT`, `DELETE /family-profile/members/{id}` | Members; names and dates of birth are encrypted |
| `PUT /family-profile/members/{id}/support-needs` | A member's support needs |
| `PUT /family-profile/members/{id}/account` | Link a youth or child member to the owner's own account or a verified-guardian child's (`{ userId }`, `null` unlinks; D65) |
| `POST /family-profile/contacts`, `PUT`, `DELETE /family-profile/contacts/{id}` | Emergency and other contacts |
| `GET`, `POST /family-profile/shares`, `DELETE /family-profile/shares/{id}` | What the family shares with an organisation: members, fields, optionally one listing, until a date. Deleting withdraws it at once |

## Applications, waivers and payments

| Route | |
|---|---|
| `GET /applications`, `POST /applications` | The family's applications; start a draft (`Idempotency-Key` required) |
| `GET`, `PATCH /applications/{id}` | One application; answer its form |
| `GET /applications/{id}/form` | The questions it answers: the form version the draft began on, in the family's language (D72) |
| `POST /applications/{id}/submit` | Submit once: checks completeness, hard eligibility rules and required waivers, and shares the applicant as chosen |
| `POST /applications/{id}/withdraw` | Withdraw |
| `POST /applications/{id}/offer/accept`, `/offer/decline` | Answer a place offered from the waitlist |
| `GET /applications/{id}/waivers`, `POST /applications/{id}/waivers/{waiverId}/sign` | The waivers it needs, and signing one (by the text's hash) |
| `GET /applications/{id}/fees` | The fees and price levels that apply |
| `GET /applications/{id}/payments` | Its payments, newest first (D73) |
| `POST /payments/intents`, `GET /payments/intents/{id}` | Pay a fee at a price level (`Idempotency-Key` required). With Stripe, returns `hostedPaymentUrl`, Stripe Checkout's page for the phone's browser (D74); otherwise the payment waits to be marked received. A one-time or seasonal fee already paid or waived is `payments.already_paid` (D73) |

## Attendance

| Route | |
|---|---|
| `GET /me/attendance` | A family's own attendance, each record with its activity's title (`listingTitle`, D76) |
| `GET /me/attendance/activities` | The family's current enrolments, each with its activity's title and its meeting on now or next (D76) |
| `POST /me/attendance/badges` | A two-minute, single-use check-in code for an enrolment, for staff to scan; `validForSeconds` says how long (D76) |
| `POST /attendance/checkin` | Check in by scanning a kiosk's one-minute code |
| `POST /attendance/devices/contact` | A device's check-in with the server, without signing in: says whether it's revoked and must wipe |

## Mentors

| Route | |
|---|---|
| `GET`, `PUT /me/mentor-profile` | A mentor's own profile (D129): `displayName`, `headline`, `bio`, `languages` (codes of the county's `language` terms), `skills` (term ids), `homeNeighbourhoodId`, `willingVirtual`, `weeklyHoursSought`, `maxTravelM`, `listed`. The answer adds `availability`, `status`, `isMentor`, `findable` and `organisations`. Only someone with a mentor's role (`mentors.not_mentor`) |
| `PUT /me/mentor-profile/availability` | `{ slots: [{ dayOfWeek, from, to }] }`, 0 for Sunday, in the county's time, up to 14; replaces what was there |
| `GET /org/{orgId}/mentors/search` | `?skill=&dayOfWeek=&neighbourhood=&virtual=`, for the organisation's staff with `mentors.search`: listed mentors with a mentor's role and every required clearance current; each says `trainingCurrent` (D130), and lists the county's training `badges` they hold, valid now, each a `name` and its check `page` (D135) |
| `GET /courses` | The county's published courses (D130), for adults with a role at an organisation: each with `units`, `done`, `state` (`not_started`, `in_progress`, `completed`, `expired`), `expiresOn` and `required`. A young person is refused (`training.adults_only`), as is someone with no role (`training.no_role`) |
| `GET /courses/{slug}` | A published course with its units (`title`, `body` in plain Markdown, `link`, `minutes`), the units the caller has `done`, `state`, `completedAt` and `expiresOn` |
| `PUT /courses/{courseId}/units/{unitId}/complete` | Marks a unit done, starting the course if need be; the last one completes it until today plus its validity. A unit of a run-out completion starts it again. Answers as `GET /courses/{slug}` |
| `GET`, `POST /org/{orgId}/gigs` | The organisation's gigs (D131), for its admins with `gigs.post` (`POST`, and `GET`) or staff with `gigs.decide` (`GET`). `POST` takes `title`, `description`, `compensationKind` (`volunteer`, `hourly`, `stipend`, `course_credit`), `amountCents` (the hourly rate or stipend), `payUnit` (a stipend's `session`, `week`, `month` or `project`), `hoursPerWeek`, `startsOn`, `endsOn`, `openings`, `skills`, `courses`, `isVirtual`, `neighbourhoodId` and `closesOn`; answers `201` with `id`. A new gig is a draft |
| `GET`, `PUT /org/{orgId}/gigs/{id}` | One gig; `PUT` replaces its fields as `POST` takes them. A closed gig is refused (`gigs.closed`) |
| `POST /org/{orgId}/gigs/{id}/status` | `{ status }`: `open` (from a draft or paused, with an opening left and before its last day), `paused` (from open) or `closed` |
| `GET /org/{orgId}/gigs/{id}/applications` | For staff with `gigs.decide`: each application with the mentor's name, headline, email address and note, its `state`, and the `match` now (`score`, `explanation`: `factors`, `skillsMatched`, `skillsMissing`, `coursesMissing`, `cleared`, `hasFreeTimes`, `hoursFit`, `place`), with `scoreWhenApplied`. Audited |
| `POST /org/{orgId}/gig-applications/{id}/decide` | `{ decision, note }`: `shortlist`, `offer` (needs an opening left) or `reject`; the mentor sees the note |
| `GET /org/{orgId}/gigs/{id}/assignments` | For staff with `gigs.decide` (D132): the gig's `assignments` (each with `status`: `active`, `suspended`, `completed`, `ended_early`; `startedOn`, `endedOn`, `clearanceVerifiedAt`, `trainingVerifiedAt`, `suspendedAt`, `suspendedFor`: `clearance`, `training`) and the accepted offers `waiting` to start, each with its `gate` now (`cleared`, `coursesMissing`, `holds`) |
| `POST /org/{orgId}/gig-applications/{id}/start` | `{ startsOn }`, from 30 days ago to a year ahead: starts an accepted offer as an assignment, once the mentor is cleared for the organisation (its record or a county-wide one; `gigs.not_cleared`) and holds the training required (`gigs.not_trained`); answers `201` with `id`. Once per offer (`gigs.already_started`) |
| `POST /org/{orgId}/gig-assignments/{id}/resume` | Makes a suspended assignment active again once both gates hold |
| `POST /org/{orgId}/gig-assignments/{id}/end` | `{ outcome, endedOn, note }`: `completed` or `ended_early`, from its start to today. Ending early gives the opening back |
| `GET /me/assignments` | The mentor's assignments, running first, each with its gig, organisation and status, and its hours `approvedMinutes` and `pendingMinutes` (D133) |
| `GET /me/assignments/{id}/hours` | One of the mentor's assignments with its hours, newest day first (each with `status`: `pending`, `approved`, `rejected`, and `rejectedReason`), and the days open for logging (`logFrom`, `logUntil`; null with `closed`: `suspended`, `ended`, `not_started`) |
| `POST /me/assignments/{id}/hours` | `{ workedOn, minutes, activity, note }`: logs hours, from the start to today (at most 60 days back), or up to the end for 14 days after it; not while suspended (`hours.suspended`). One entry per day and activity, and 16 hours a day at most. Answers `201` with `id` |
| `PUT /me/hours/{id}` | The same body: changes a waiting or rejected entry, which sends it again. Approved hours are fixed (`hours.approved`) |
| `DELETE /me/hours/{id}` | Withdraws a waiting or rejected entry |
| `GET /org/{orgId}/hours` | For staff with `hours.approve`: the organisation's assignments with hours waiting, longest waiting first, each with its `pending` entries |
| `GET /org/{orgId}/gig-assignments/{id}/hours` | One assignment's hours, all of them |
| `POST /org/{orgId}/gig-assignments/{id}/hours/approve` | Approves all its waiting entries; answers `{ count }` |
| `POST /org/{orgId}/hours/{id}/approve` | Approves one waiting entry. Never one's own (`hours.own`); a decided one is `hours.decided` |
| `POST /org/{orgId}/hours/{id}/reject` | `{ reason }`, required: rejects one waiting entry, and the mentor is told |
| `GET /curriculum` | The curriculum library (D134): every vetted curriculum, by title, with its author, ages, sessions, hours and how many organisations use it. For adults with a role at an organisation, and organisers; a young person gets `curriculum.adults_only` |
| `GET /curriculum/{slug}` | One vetted curriculum with its `sessions` and `resources` (each with `sessionId`, null for the whole curriculum) |
| `GET /org/{orgId}/curriculum` | For admins with `curriculum.submit`: the curricula the organisation wrote, with `reviewState` (`draft`, `submitted`, `vetted`, `changes_requested`, `rejected`) and `status` (`draft`, `published`, `archived`) |
| `POST /org/{orgId}/curriculum` | `{ slug, title, summary, ageMin, ageMax, licence, sessions: [{ title, objectives, plan, minutes }], resources: [{ label, link, kind, session }] }`, where `session` is a session's number: writes a draft. Answers `201` with `id` |
| `GET /org/{orgId}/curriculum/{id}` | One of its curricula in any state, with the county's `reviewNote` |
| `PUT /org/{orgId}/curriculum/{id}` | The same body: changes a draft or one sent back, replacing its sessions and resources. Waiting is `curriculum.under_review`, vetted is `curriculum.fixed` |
| `DELETE /org/{orgId}/curriculum/{id}` | Deletes one never vetted and not waiting |
| `POST /org/{orgId}/curriculum/{id}/submit` | Sends it to the county: needs a summary and a session (`curriculum.incomplete`) |
| `POST /org/{orgId}/curriculum/{id}/archive` | Takes its vetted curriculum out of the library |
| `POST /org/{orgId}/curriculum/{id}/adopt` | For staff with `curriculum.adopt`: `{ listingId, note }`, `listingId` one of its own listings or null. Answers `201` with `id`; twice is `curriculum.adopted` |
| `GET /org/{orgId}/curriculum-adoptions` | The curricula it uses, archived ones too, with `listingId` and `listingTitle` |
| `DELETE /org/{orgId}/curriculum-adoptions/{id}` | Stops using one |
| `GET /organiser/curriculum` | For organisers with `curriculum.vet`: those waiting, the longest waiting first, then every other but organisations' drafts |
| `GET /organiser/curriculum/{id}` | One of them |
| `POST /organiser/curriculum/{id}/vet` | `{ decision, note }`: `vet` publishes it, `changes` and `reject` need a `note`. Never one from an organisation the organiser belongs to (`curriculum.own`); the submitter is told |
| `POST /organiser/curriculum/{id}/archive` | Takes any vetted curriculum out of the library |
| `GET /organiser/assets` | For organisers with `assets.manage` (D137): `?kind=&status=&neighbourhood={id}&q=`, proposed first, at most 500 |
| `POST /organiser/assets` | `{ kind, name, address, locality, postalCode, latitude, longitude, phone, website }`: enters one, proposed, in the neighbourhood its point falls in. Answers `201` with `id` |
| `POST /organiser/assets/import` | A `text/csv` body (header `kind,name,latitude,longitude` and optionally `address,locality,postal_code,phone,website,source_ref`), up to 2,000 rows: answers `{ added, skipped, problems: [{ line, code }] }`. A `source_ref` imported before is skipped |
| `GET /organiser/assets/{id}` | One asset with its `features` (term ids), `photos` (with `reviewState`), `mergedInto` and `mergedFrom` |
| `PUT /organiser/assets/{id}` | The same body as `POST`: changes it. A duplicate can't change (`assets.duplicate`) |
| `GET /organiser/assets/{id}/duplicates` | Proposed and verified assets that may be the same place: a similar name within 150 m or the same kind within 30 m, with `distanceMetres` |
| `POST /organiser/assets/{id}/verify` | A proposed or rejected asset, verified |
| `POST /organiser/assets/{id}/reject` | `{ note }`, required: a proposed asset rejected |
| `POST /organiser/assets/{id}/close` | A verified asset marked closed |
| `POST /organiser/assets/{id}/merge` | `{ into }`: this asset merged into that one, its features and photos moved, marked a duplicate |
| `GET /field/assignments` | The caller's field assignments (D138), the open ones first, with the campaign, neighbourhood, state and counts |
| `GET /field/assignments/{id}/bundle` | What the device takes offline: the assignment, the campaign's `protocol`, `targetKinds`, `requiresPhoto` and `endsOn`, the neighbourhood's `area` outline, the verified and proposed `assets` there, the `features` to tick and the `kinds` |
| `POST /field/observations/batch` | `{ deviceId, observations: [{ clientRecordId, assignmentId, kind, assetId, assetKind, name, features, note, latitude, longitude, accuracyM, capturedAt }] }`, 1 to 100: each answered `created`, `duplicate` (sent before from this device: the first one's `id`) or `refused` with a `code`. Only while the campaign is active and the assignment open; a guardian-managed young person needs the guardian's location-use consent |
| `POST /field/observations/{id}/photo` | The image as the body (`image/png` or `image/jpeg`, up to 5 MB), once, while the observation waits; private |
| `GET /field/assignments/{id}/observations` | The caller's observations on it, with each `reviewState` and `reviewNote` |
| `POST /field/assignments/{id}/submit` | The collector says it's done |
| `GET /field/supervising` | The assignments the caller supervises, each with its `observations` |
| `GET /organiser/field/campaigns` | For organisers with `field.review`: every campaign, with assignments and observations waiting |
| `POST /organiser/field/campaigns` | `{ name, protocol, startsOn, endsOn, targetKinds, requiresPhoto, minCollectorAge }`: begins one, planning. `PUT /organiser/field/campaigns/{id}` changes one; `GET` reads one with its assignments |
| `POST /organiser/field/campaigns/{id}/status` | `{ status }`: `active`, `paused` or `closed` |
| `POST /organiser/field/campaigns/{id}/assignments` | `{ collectorEmail, neighbourhood, supervisorEmail }` (the neighbourhood's code): refused for a collector under the campaign's age (`field.too_young`), a guardian's consent missing, or a supervisor who isn't a cleared adult (`field.supervisor`) |
| `POST /organiser/field/assignments/{id}/accept` | A submitted assignment accepted: nothing more syncs |
| `POST /organiser/field/assignments/{id}/return` | `{ note }`: a submitted assignment sent back |
| `GET /organiser/field/review-queue` | `?campaign=`: observations waiting, the longest waiting first, with `outsideArea` |
| `POST /organiser/field/observations/{id}/review` | `{ decision, note }`: `accept` changes the inventory (a new place proposed; a confirmation updates and corroborates; a closure closes); `reject` and `followup` need a note |
| `GET /public/surveys/{id}` | An open resident survey (D140): its `title`, `intro`, `closesAt`, `questions` (`key`, `kind`: `single`, `multiple`, `scale`, `text` or `barriers`, `text`, `required`, `options`) and the `neighbourhoods` to choose from |
| `POST /public/surveys/{id}/responses` | Anonymous, 30 an hour per address: `{ neighbourhood, ageBand, answers: { key: { choice, choices, scale, text } } }`. Words with personal information are refused (`screening.personal_information`); nothing names who answered |
| `GET /surveys` | For a young person of 13 to 17: the youth surveys open now, each with `answered` |
| `GET /surveys/{id}` | An open youth survey, as above |
| `POST /surveys/{id}/responses` | A young person's answer, once (`surveys.answered`): `{ neighbourhood, answers }`; the age band comes from their account and the response holds no account |
| `GET /organiser/surveys` | For organisers with `surveys.author`: every survey, with its state and responses. `POST` begins one, `{ kind, title, intro, closesAt }` (`resident_needs` or `youth_voice`); `GET` and `PUT /{id}` read and change one |
| `POST /organiser/surveys/{id}/questions` | `{ kind, text, required, options }` on a draft; `DELETE /{id}/questions/{key}` and `POST /{id}/questions/{key}/move` (`{ direction }`) too |
| `POST /organiser/surveys/{id}/status` | `{ status }`: `open` (needs a question, fixes them) or `closed` |
| `GET /organiser/surveys/{id}/results` | With `surveys.view_responses`: counts suppressed at the county's `survey` threshold, the words once enough have answered, and barriers by neighbourhood and age band, with a `suppression` summary |
| `GET /organiser/census` | With `census.load` (D141): the years of population figures loaded, by source, with how many neighbourhoods each covers |
| `POST /organiser/census?year=&source=` | A CSV body (`neighbourhood`, `age_band` of `5_9`, `10_14`, `15_17` or `5_17`, `population`, `margin_of_error`), up to 1 MB and 5,000 rows; `source` is `acs5`, `decennial` or `local_estimate`. All or nothing: `{ neighbourhoods, rows, problems: [{ line, code }] }`. Replaces that year's figures for the neighbourhoods in it, then works supply out again |
| `GET /landscape/supply?ageBand=&category=` | With `dashboard.ecosystem`: the latest supply against need for a band (`5_17` unless given) and a category (all unless given): `asOf`, `computedAt`, `rows` (each neighbourhood's `population`, `marginOfError`, `vintage`, `programs`, `seats`, `freeSeats`, `seatsPer1000`, `medianCostCents`), the `categories` to filter by, and the county's `totals` |
| `POST /landscape/supply/compute` | With `analytics.refresh` (D147; network organisers): works supply against need out now, `{ rows }` |
| `GET /landscape/supply/travel-time?origin=&mode=` | With `dashboard.ecosystem` (D142): from a neighbourhood's centre to each program site, quickest first, up to 90 minutes: `siteId`, `site`, `mode` (`walk` or `transit`; both unless given), `minutes`, `transfers`. Leaving between 3 and 4 pm on a weekday |
| `GET /family-profile/overview` | The family dashboard (D148), for the household's owner: one card per young person, with `enrolled`, `waiting` (with `position`), `next` (`title`, `startsAt`), `deadlines` (next 30 days) and `toDo` (`kind`: `draft`, `offer`, `waivers` with `count`, `fee` with `amountCents`; each with its `applicationId`). Audited |
| `GET /landscape/dashboard?days=&by=&org=` | With `dashboard.ecosystem` (D144; civic viewers too, D147). With `org`, that organisation's own view as `GET /org/{id}/dashboard` gives it. Otherwise: the ecosystem dashboard for the last `days` (30, 90 or 365), broken down `by` `neighbourhood`, `age_band` or `category`: `totals` and `rows` (each with `key`, `name`, `youthServed`, `present`, `sessions`, `capacity`, `filled`, `waitlisted`, `unfilled`; counts of people null where hidden), `rolledUpAt` and a `suppression` summary |
| `GET /org/{orgId}/dashboard?days=&by=` | With `dashboard.provider` at that organisation (D145): its own dashboard, as `GET /landscape/dashboard`, `by` `listing` (the default, each row named by its title) or `age_band`; waitlists are per listing |
| `GET /research/exports` | With `research_export.request` (D146): the caller's own research exports, newest first. `POST` asks for one: `{ purpose, from, to, k }` (purpose 40 to 2,000 characters, up to 730 days ending by today, k 5 to 50) |
| `GET /research/exports/{id}/download` | The extract's zip (`research.csv` and `README.txt`), for its requester only, while available (`research.unavailable` otherwise); audited |
| `GET /organiser/research/exports` | With `research_export.approve`: every export, waiting ones first, with who asked |
| `POST /organiser/research/exports/{id}/approve` | `{ duaReference }`: approves someone else's request (`research.own` for your own) and makes the extract |
| `POST /organiser/research/exports/{id}/reject` | `{ note }`: refuses a waiting request, with the reason the requester reads |
| `POST /organiser/research/exports/{id}/revoke` | Withdraws an available extract and deletes its file |
| `POST /landscape/dashboard/refresh` | With `analytics.refresh` (D147; network organisers): runs the analytics rollup now: `{ from, to, attendanceRecords, participationRows, listings }` |
| `GET /landscape/deserts?ageBand=` | With `dashboard.ecosystem` (D143): the desert scores for a band (`5_17` unless given), most of a desert first: each neighbourhood's `score` (0 to 100), `rank`, and `breakdown` (`drivers`: `key`, `value`, `median`, `shortfall`, `weight`, `points`, adding up to the score; `leftOut`: `key`, `reason`), the `unscored` neighbourhoods (no population figure), and the published `weights` |
| `GET /organiser/transit` | With `transit.load`: the county's feeds, each with its `agency`, `stops`, afternoon `trips`, the `serviceDate` its timetable holds, and `validFrom`/`validTo` |
| `POST /organiser/transit` | A GTFS zip as the body, up to 25 MB. One feed per agency, replaced when loaded again. Refused with `transit.not_a_zip`, `transit.gtfs_files`, `transit.gtfs_invalid` (the file and line in `title`), `transit.no_service` or `transit.too_big`. Then travel times and supply are worked out again |
| `DELETE /organiser/transit/{id}` | Removes a feed and its stops; travel times are worked out again without it |
| `GET /gigs` | For mentors with `gigs.apply`: open gigs, best match first, `?skill=&virtual=`; each with `gig`, `match`, and the caller's `applicationId` and `applicationState` |
| `GET /gigs/{id}` | An open gig, or one the mentor applied for, with their match |
| `POST /gigs/{id}/apply` | `{ coverNote }`; needs a mentor profile (`gigs.no_profile`); once per gig (`gigs.already_applied`); answers `201` with `id`. A missing clearance or course doesn't stop it |
| `GET /me/gig-applications` | The mentor's applications, newest first, with their gigs |
| `POST /me/gig-applications/{id}/accept`, `/decline`, `/withdraw` | Accepting or declining an offer (accepting takes an opening; `gigs.full` when none is left), or withdrawing an application still open |
| `GET /me/training` | `{ required: [...], current }`: each course the caller's roles require, with `appliesTo`, `isBlocking`, `state`, `expiresOn`, `dueBy` and `current`; `current` when every blocking course counts |
| `GET /me/training/badges` | The county's badges for courses the caller completed (D135), newest first: `name`, `issuedOn`, `expiresOn`, `status` (`valid`, `expired`, `revoked`), the check `page`, the OB 3.0 `credential` and its `jwt`, and the `courseEnrollmentId` |

## Messages and devices

| Route | |
|---|---|
| `GET /conversations`, `GET /conversations/{id}` | The person's conversations, each with its organisation's name (`orgName`, D75); reading one marks it read |
| `POST /conversations/{id}/messages` | Reply. A message from an adult to a minor may be held for a moderator |
| `POST /reports` | `{ targetKind, targetId, reason, details }`: a `message` or a `post` the person can see and didn't write (D115, D121), or a `showcase_item` (D128) |
| `POST /public/reports` | Anonymous, ten an hour per address: `{ targetKind: "showcase_item", targetId }` or `{ targetKind: "portfolio", slug }`, with a reason (D128). No reporter is kept when nobody's signed in |
| `POST /devices`, `DELETE /devices/{id}` | Register a phone for push, and forget it |

## Learning: portfolio, badges and playlists

| Route | |
|---|---|
| `GET`, `PUT /me/portfolio` | The young person's portfolio and its settings (display name, headline, bio, visibility, link name). Each record carries its `listingId`, the activity a project can name (D78) |
| `POST /me/portfolio/participation/{id}/hide`, `/show` | Hide a record from the total and any shown page, or show it again |
| `POST /me/portfolio/export` | `{ format }`: `pdf` (a printable portfolio in the person's language), `json_ob3` (their badges' OB 3.0 credentials and JWTs) or `clr2` (a CLR 2.0 VC-JWT signed by the site, `application/jwt`; needs at least one badge). Returned at once, never stored (D68) |
| `GET /children/{id}/portfolio` | A child profile's portfolio, for its verified guardian (D93): `totalHours`, `participation`, `badges` (as `/me/badges`) and `skills`. Refused once the child claims the account (`portfolio.child_claimed`), or when the link doesn't allow seeing their activity (`portfolio.guardian_view`); 404 for anyone else |
| `POST /children/{id}/portfolio/export` | The child's files, as `/me/portfolio/export` makes them, for the same guardian |
| `GET /children/{id}/record-log` | A child profile's log, as `/me/record-log`, for the same guardian (D96), without their own actions; refused as the portfolio is (`record_log.child_claimed`, `record_log.guardian_view`, 404 `record_log.child_not_found`) |
| `GET /me/badges` | Badges held, revoked ones marked, each with its credential JWT, `verify` (the credential's address, which is its id) and `page` (the website's check page, `/badges/{slug}`, D77) |
| `POST /playlists/{id}/enroll` | Start a published playlist: needs the account's sign-up capability and any badge the playlist asks for. Starting one already started returns it |
| `GET /me/playlists` | Playlists started, each step with its state (`not_started`, `submitted`, `completed`, `needs_rework`), whether it's open yet, and any reviewer's note; with the playlist's `description` and `completionBadge` (D79) |
| `PUT /me/playlists/{id}/steps/{stepId}` | Mark a step done (`{ reflection }` for a reflection step): completed, or submitted when it needs review. Completing the last required step completes the playlist and awards its badge |

## Learning: goals, skills and projects

| Route | |
|---|---|
| `GET /me/learning/terms` | The county's `skill` and `interest` terms with their ids, named in the request's language, for the skill and goal routes below (D78) |
| `GET`, `POST /me/goals`; `PUT /me/goals/{id}` | Private goals: a title, detail, an optional interest or skill term, a target date, and `active`, `achieved`, `paused` or `abandoned` (D69) |
| `GET /me/skills` | Skills, each with its level (1 to 4), and whether and by which organisation it was endorsed |
| `POST /me/skills` | `{ termId, level }`: list a skill from the `skill` vocabulary as one's own, or change its level |
| `DELETE /me/skills/{id}` | Remove a skill, endorsed or not |
| `GET`, `POST /me/projects`; `PUT`, `DELETE /me/projects/{id}` | Projects: a title, a description, and the listing it came from (one the person took part in). Changing an approved or published project makes it a private draft again |
| `POST /me/projects/{id}/submit` | Ask the listing's organisation to approve it |
| `PUT /me/projects/{id}/visibility` | `{ visibility }`: `public` or `link_only` once approved (needs the showcase capability), or `private` |

## Organisation routes

All under `/org/{orgId}`. Each needs a live membership in that organisation with the permission and
minimum role shown. *Admin* means owner or admin.

| Route | Who | |
|---|---|---|
| `GET /family-shares`, `GET /family-shares/{id}` | Staff | Families' live shares with the organisation |
| `GET`, `POST /forms`; `GET`, `PUT /forms/{id}`; `POST /forms/{id}/publish`, `/revise`, `/retire` | Admin | Registration forms |
| `PUT`, `DELETE /listings/{listingId}/form` | Admin | Attach or detach a published form |
| `GET`, `POST /waivers`; `GET`, `PUT /waivers/{id}`; `POST /waivers/{id}/publish`, `/revise`, `/retire` | Admin | Waivers |
| `PUT`, `DELETE /listings/{listingId}/waivers/{waiverId}` | Admin | Ask for a waiver on a listing, required or optional |
| `GET`, `PUT /listings/{listingId}/eligibility`; `POST …/eligibility/preview` | Admin | Rules (`age_at_start`, `grade_range`, `neighbourhood_in`, `badge_required`, `playlist_completed`), and a dry run against a made-up applicant, who may hold `badgeClassIds` and `playlistIds` |
| `GET /listings/{listingId}/applications`; `GET /applications/{id}` | Staff | The queue, and one application as the family's share allows |
| `POST /applications/{id}/decide`, `POST /applications/bulk-decide` | Staff | Decide singly or in bulk; the bulk answer lists any left and why |
| `GET /listings/{listingId}/seats`; `POST /listings/{listingId}/waitlist/offer` | Staff | Places taken and waiting; offer freed places to the front of the waitlist |
| `PUT /listings/{listingId}/seats` | Admin | Set places and waitlist places |
| `GET`, `PUT /listings/{listingId}/fees`; `GET /listings/{listingId}/payments` | Admin | Fees and price levels; payments |
| `POST /payments/{id}/received`, `POST /payments/{id}/waive` | Admin | Mark received; waive with a reason |
| `GET /attendance/meetings`; `GET /listings/{listingId}/roster` | Staff | Meetings, and a meeting's roster |
| `GET`, `POST /attendance`; `PATCH /attendance/{id}` | Staff | Records; record a mark; correct one with a reason |
| `POST /attendance/batch` | Staff, registered device | An offline batch. Each mark comes back `accepted`, `duplicate`, `conflict` or `rejected` |
| `POST /attendance/scan` | Staff | Check in by scanning a family's code |
| `POST /checkin-tokens` | Staff | A kiosk's one-minute code |
| `GET /kiosk-devices` | Admin | Phones and kiosks registered to sync |
| `POST /kiosk-devices`; `POST /kiosk-devices/{id}/revoke` | Staff | Register a device; revoke one, which asks it to wipe on its next contact |
| `POST /conversations` | Staff | Start a conversation with a family (an admin joins when a minor is in it) |
| `POST /broadcasts` | Staff | An announcement to an activity's families |
| `GET /reports/catalogue`; `POST /reports/runs` | Staff | Reports, made on request as PDF, Excel or CSV and never stored |
| `GET`, `POST /badge-classes`; `PUT /badge-classes/{id}` (a draft only); `POST …/publish`, `/retire` | Admin to define; staff to list | Badges (D66) |
| `GET`, `POST /badge-classes/{id}/awards` | Staff | Awards, named as the family's share allows; award one (`{ enrollmentId, narrative }`) |
| `POST /badge-assertions/{id}/revoke` | Admin | Revoke with a reason |
| `GET /projects`; `POST /projects/{id}/review` | Staff (`projects.review`) | Projects about the organisation's activities waiting for approval, named by portfolio display name only; approve, or send back (`{ approve, note }`) |
| `POST /skills/endorse` | Staff (`skills.endorse`) | `{ enrollmentId, termId, level }`: endorse a skill for a young person enrolled with the organisation |
| `GET`, `POST /playlists`; `GET`, `PUT /playlists/{id}` (a draft); `PUT /playlists/{id}/steps` (a draft); `POST …/publish`, `/archive` | Staff (`playlists.author`) | Playlists (D67) |
| `GET /playlists/{id}/submissions`; `POST /playlists/{id}/steps/{stepId}/review` | Staff (`playlists.review_steps`) | Steps waiting for review, named by portfolio display name only; approve, or send back with a note (`{ enrollmentId, approve, note }`) |

Organisations' listings, sites, staff and profile are managed in the web console, not the API.

## Organiser and webhook routes

| Route | |
|---|---|
| `GET /organiser/subject-requests` | With `subject_request.fulfil` (D163; network organisers, platform admins; else `subject_request.forbidden`): waiting ones, soonest due first, or `?all=true` the last 200: `id`, `kind`, `state`, `requester`, `subjectName`, `details`, `note`, `createdAt`, `dueAt`, `closedAt`, `overdue`, `taken`, `handledByMe`, `own`, `heldFor`, `idle` (D186). Deletions are listed, but only corrections are taken or answered |
| `POST /organiser/subject-requests/{id}/take` | Takes one on (`subject_request.not_open` once taken or closed; `subject_request.own` about oneself) |
| `POST /organiser/subject-requests/{id}/complete`, `/reject` | `{ note }` (1 to 1,000, `subject_request.note`): corrected, or why not. The asker is told |
| `GET /organiser/incidents` | With `incident.manage` (D165; network organisers, platform admins; else `incident.forbidden`): the register, newest first, `?open=true` for open ones only: `id`, `title`, `state`, `discoveredAt`, `notifyBy`, `districts`, `districtsTold`, `late`, `closedAt` |
| `POST /organiser/incidents` | `{ incident: { title, summary, dataElements, discoveredAt, occurredFrom?, occurredTo? }, connectionIds }` → 201, the incident. `notifyWithinDays` comes from the tenant's pack (7 for `ny-ed-law-2d`, else 30). Each connection needs a privacy contact (`incident.no_contact`); refusals are `incident.*`: `title` (5 to 200), `summary` (20 to 4,000), `elements`, `discovered` (not in the future), `window` |
| `GET /organiser/incidents/{id}` | The incident: its facts, `notifyBy`, `late`, each district (`connectionId`, `connectionName`, `contactName`, `contactEmail`, `notifiedAt`, `notifiedHow` (`email` or `by_hand`), `notifiedNote`, `late`) and each notice (`id`, `audience`, `familiesScope`, `organisationIds`, `body`, `draftedBy`, `draftedAt`, `approvedBy`, `approvedAt`, `sentAt`, `recipients`) |
| `PUT /organiser/incidents/{id}` | The same fields as opening it. Discovery can only move earlier (`incident.discovered_later`); a closed one can't change (`incident.closed`) |
| `POST /organiser/incidents/{id}/districts`, `DELETE …/districts/{connectionId}` | `{ connectionIds }` adds districts; one not yet told can be taken off (`incident.district_told`) |
| `POST /organiser/incidents/{id}/districts/{connectionId}/told` | `{ note }` (5 to 1,000, `incident.told_note`): told another way |
| `POST /organiser/incidents/{id}/notices` | `{ audience, body, familiesScope?, organisationIds? }` → 201, the incident. `audience` is `districts` or `families`; `familiesScope` is `district_students`, `organisations` (with `organisationIds`) or `everyone`; `body` 20 to 6,000 (`incident.body`, with `min` and `max`). Replaces that audience's waiting draft; a districts' one needs a district (`incident.no_districts`) |
| `POST /organiser/incidents/{id}/notices/{noticeId}/approve` | Sends it: never by whoever drafted it (`incident.own_draft` 403). Refusals: `incident.notice_not_found`, `.notice_approved`, `.closed`, `.all_told` (a districts' one with nobody left to tell) |
| `POST /organiser/incidents/{id}/close` | `{ note }` (5 to 2,000, `incident.close_note`), once every district is told (`incident.districts_untold` 409) |
| `GET /organiser/api-clients` | With `api_clients.manage` (D149; network organisers, platform admins): `{ clients, anonymous }`, each client (`id`, `name`, `clientId`, `scopes`, `ratePerMinute`, `allowedOrigins`, `contactEmail`, `isEnabled`, `createdAt`, `keyRotatedAt`, `revokedAt`, `expiresOn`) with `lastDay`: `requests`, `refused`, `throttled`, `failed`, `lastSeen` over 24 hours |
| `POST /organiser/api-clients` | `{ name, contactEmail, scopes, ratePerMinute, allowedOrigins, expiresOn }` → 201 `{ client, key }`, the only time the key is shown (`no-store`). `PUT /{id}` changes the same fields; the key stays. `expiresOn` (D205) is the key's last day, `yyyy-MM-dd`, or null for none: today or later and at most three years away (`api_client.expires`, with `years`), except that a `PUT` may leave a past day as it is |
| `POST /organiser/api-clients/{id}/rotate` | A new key, `{ client, key }`; the old one stops at once |
| `POST /organiser/api-clients/{id}/disable`, `/enable`, `/revoke` | Stops a key until enabled; starts it again; stops it for good (`api_client.revoked` after) |
| `GET /organiser/widgets` | With `api_clients.manage` (D150): each widget (`id`, `key`, `clientId`, `clientName`, `clientLive`, `label`, `kind`, `presets`, `accent`, `locale`, `allowedOrigins`, `isEnabled`, `createdAt`) |
| `POST /organiser/widgets` | `{ clientId, label, kind, presets, accent, locale, allowedOrigins }` → 201, the widget. `PUT /{id}` changes the same fields; `POST /{id}/disable` and `/enable` switch it off and on. Refusals are `widget.*`: `client` (not a live key), `categories`, `neighbourhood`, `age`, `kinds`, `collection`, `listing`, `accent`, `accent_contrast` (with `ratio`), `locale`, `origins` |
| `POST /organiser/guardian-links/{id}/attest` | A network organiser confirms a signed consent form (`consent.attest_signed_form`) |
| `POST /webhooks/payments/{provider}` | The payment provider's webhook (`stripe`). Believed only by its signature; applied by the worker |
| `POST /email/unsubscribe?t=…` | A notification email's one-click unsubscribe (D190, RFC 8058), anonymous: the link says whose email of which kind to turn off; the daily email's link turns off every kind (D195). 200, or 404 for a link that isn't good. `GET` is not allowed |
| `POST /webhooks/sms/twilio/status`, `POST /webhooks/sms/twilio/inbound` | Twilio's callbacks (D188), anonymous, believed only with `X-Twilio-Signature` for the URL as called (403 otherwise). Status is applied by the worker, only forward; inbound STOP and START stop and restart texts to the number. Each answers empty TwiML |
