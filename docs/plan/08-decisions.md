# 08 — Where I disagree, and open questions

You asked to be told when I disagree with something in the prompt. Nothing
here is changed in the plan; each item states what I would do instead and
waits for your answer.

## Disagreements and recommendations

### D1 — Split functional area C into four modules (**already reflected in the plan; say if you want it merged**)
The prompt says "one module per functional area". Area C (provider tools) is
organisation management + registration + attendance + messaging + reporting —
four different write patterns, three different consistency requirements, and
attendance alone needs offline sync. I split it into `Directory`,
`Enrollment`, `Attendance` and `Notifications`. This is the one place I
deviated from the prompt's structure in the plan itself, because the module
map was undeliverable otherwise. Revert if you disagree.

### D2 — Hand-rolled Postgres job queue, not Hangfire
The prompt says "background jobs backed by Postgres", which Hangfire can do.
I recommend against it: Hangfire's Postgres storage is community-maintained,
owns its own schema, and knows nothing about tenancy — every job would need
tenant context threaded manually, and its dashboard would be a second
authorisation surface over our data. A `platform.job` table with
`FOR UPDATE SKIP LOCKED` and `LISTEN/NOTIFY` is ~400 lines, gives us
tenant-aware jobs, audit integration, a `unique_key` for debouncing
reprojection, and one schema to review. **Decision needed:** confirm, or name
Hangfire/Quartz if you want an off-the-shelf scheduler.

*Implemented (approved with the plan).* `JobStore` claims with `FOR UPDATE SKIP LOCKED`,
completes and fails only jobs the same worker still holds, retries with exponential
backoff (5 s doubling to an hour), dead-letters after `max_attempts`, and reaps jobs
whose worker stopped responding. Two schema corrections came out of building it:

- The debounce index covered running jobs as well as waiting ones, so an edit made while
  a projection ran would have collapsed into it and been lost. It now covers waiting
  jobs only.
- `platform.job` was tenant-isolated with no worker exception, so a worker serving every
  tenant could claim nothing. `job_worker_claims` lets `brighttime_jobs` alone see every
  job; requests still enqueue only for their own tenant.

Not yet built: `LISTEN/NOTIFY` (the worker polls every 2 s), and the `job_schedule` cron
runner. Until the latter exists, nothing re-projects a listing whose `next_start_at` has
passed, so the soonest sort drifts until the listing is next edited.

### D3 — Open Badges 3.0 is more expensive than it looks
OB 3.0 is W3C Verifiable Credentials 2.0. That means DID management, Ed25519
key custody and rotation, a proof format choice, and a verifier. My
recommendation:
- Issuer identity: `did:web`, served from `/.well-known/did.json` on the
  tenant's own host. Simplest thing that is actually resolvable, no ledger.
- Keys: Ed25519, private material **only** as a vault reference
  (`issuer_key.private_key_ref`), never in the database.
- Proof: `VC-JOSE` (compact JWT) as primary, since more verifiers handle it.
- **Also emit OB 2.0 hosted assertions.** A meaningful share of consumers —
  LinkedIn, several LMSs, some state systems — still do not read 3.0. A badge
  a young person cannot show anywhere is not a credential.
**Decision needed:** confirm dual 2.0/3.0 issuance. It is roughly a week of
extra work in M4 and I think it is the difference between a badge and a
picture.
*Confirmed 2026-10-22: issue both. Every badge is an OB 3.0 credential and an OB 2.0 hosted
assertion.*

### D4 — RLS for tenancy; application for everything else
Confirming the prompt's intent and stating the boundary explicitly, because
it is the kind of thing that drifts. RLS carries tenant isolation plus one
coarse RESTRICTIVE "is there an authenticated actor" guard. Per-record
authorisation stays in the application. Reasons: a five-way join in a policy
predicate produces plans nobody can reason about; RLS cannot return *why*
access was denied; and a youth should be told "your guardian hasn't verified
the link yet", not shown an empty page. Note the trap this avoids: multiple
PERMISSIVE policies are **OR**-ed, so a second permissive policy weakens
isolation — the actor guard must be RESTRICTIVE, which it is.

### D5 — `text` + `CHECK` instead of Postgres enum types
The prompt doesn't specify. I used `text` with named `CHECK` constraints
throughout. `ALTER TYPE ... ADD VALUE` cannot be used in the same transaction
that adds it, values cannot be removed or reordered, and the EF mapping is
less portable. A `CHECK` constraint is altered transactionally in a migration
like anything else. Cost: ~2 bytes per row versus a 4-byte enum, and no
ordering guarantee. Tenant-configurable sets (categories, interests,
accommodations) are lookup tables, not either.

### D6 — Postgres full-text search will not carry four of your six languages
This is the technical point I most want you to see before M1.

Core Postgres has Snowball stemmers for English and Spanish. For Chinese,
Bengali, Haitian Creole and Arabic it has nothing. Specifically, Chinese has
no whitespace tokenisation, so `to_tsvector` produces one giant token per run
of characters and `@@` effectively stops working.

Plan: real stemming for en/es; trigram n-grams as the **primary** path for
zh/bn/ht/ar via `ix_ls_fuzzy`; `unaccent` everywhere. This is adequate for
launch. `ISearchProvider` is a seam so Meilisearch or OpenSearch is a
provider swap, and I would pull that trigger when zh/ar volume becomes
material or a tenant passes ~100k published listings.
The alternatives I rejected: `zhparser`/`pg_bigm` are often unavailable on
managed Postgres, and committing to them constrains your hosting.
**Decision needed:** accept the trigram-based approach for M1, or budget a
search engine from the start.

### D7 — The finder must be static SSR, not interactive Blazor
The prompt says "server-rendered public pages for SEO and fast first load,
interactive where needed". I want to go further and be explicit: the entire
public finder — search, results, listing detail, collections, neighbourhood
pages, badge verification — is a **GET form with server-rendered HTML and
link-based pagination, working with JavaScript disabled**. Interactive
islands are additive, for the map and typeahead only.

Three reasons: the low-bandwidth requirement is real for the population this
serves; a static page is cacheable at nginx, which makes the finder survive a
backend degradation during the one week in August when registration opens;
and it is the most reliable route to WCAG 2.2 AA.

### D8 — Never persist a youth's home address or coordinates
Stronger than the prompt's "collect the least data". The search anchor is a
*neighbourhood or a school*, both of which are public geography. A typed
address is geocoded in-request and discarded; nginx strips `nearAddress` from
logs; there is no column for it. A home address for a minor is the one piece
of data whose breach is unrecoverable, and the feature works without it.
This does mean "distance from my house" is approximate. I think that is the
right trade and want you to agree before M1.

### D9 — Users are per-tenant, not global
A white-label region is a separate data controller with its own DPA, its own
retention policy and its own privacy pack. A global user table would mean one
breach spans every region and a subject-deletion request has ambiguous scope.
Cost: a family moving from one county to another re-registers. I think that is
acceptable and the right default; flag it if you want cross-tenant identity.

### D10 — Family profile sharing must be per-organisation and revocable
"One application serves many programs" (discoverDYCD) is a real benefit and a
real risk: it tends to mean every provider sees everything. The plan has
`enrollment.profile_share` with an explicit field list, per organisation, per
listing, revocable, plus `family_member_support_need.share_with_providers` as
a separate opt-in. Slightly more friction at application time; far less
standing exposure.

### D11 — Audit one row per operation, not per record
"An audit log of every read and write of youth records" read literally means a
roster view of 40 youth writes 40 rows. At scale the audit table becomes the
largest and hottest thing in the database. One row per operation with
`subject_ids uuid[]` and `subject_count` satisfies the requirement — you can
still answer "who read child X and when" via the GIN index on `subject_ids` —
at ~1/40th the write volume. Confirm this reading is acceptable to your
counsel.

### D12 — Where I think the prompt under-specifies the hard part
Not a disagreement, a flag. The two things most likely to sink this product
are not in the technical requirements:
1. **Provider data entry.** Everything downstream — search quality,
   landscaping, dashboards — depends on small organisations keeping listings
   current. The schema has seasonal cloning, bulk import, broken-link
   detection and `expires_at`; I would add a provider-facing "your listing
   goes stale in 14 days" nudge and an organiser freshness dashboard in M1
   rather than M7.
2. **Moderation staffing.** A moderation queue with a 1-hour critical SLA
   implies a rota. The software cannot supply that.

### D13 — The public finder reads listing_search outside row-level security (**decided: option 2, implemented**)

**What was measured.** With RLS on, the finder's search table is read by a sequential
scan for keyword, date, fuzzy and combined queries. With RLS bypassed, the same
queries use the index and take well under a millisecond, except fuzzy matching at
17 ms. At 50,000 rows the RLS cost is 12–65 ms. The cost grows with the table, so
it will be larger at the 220,000 rows in the capacity plan.
Details: `docs/plan/03-indexing-and-query-plans.md`, "Measured plans".

**Why it happens.** The tenant policy is a security barrier. PostgreSQL will not
move the application's non-leakproof filters below it, so the index cannot serve
them. Three ways to make the function leakproof, or to stop it being inlined,
were tried and did not change the plan.

**Options.**

1. **Keep RLS on the search table (the status quo).** Isolation is enforced by
   the database. Cost: the sequential scans above, growing with the table.
2. **Read the public finder through a dedicated role that bypasses RLS.** The role
   is granted `SELECT` on `opportunity.listing_search` and nothing else. Isolation
   for this one surface then rests on the explicit tenant predicate that
   `SearchQueryBuilder` always emits, plus the fact that the table holds only
   published, public data and no youth data. RLS stays on every other table and
   on every write path. Measured ceiling: the no-RLS column above.
3. **Leakproof wrappers.** Superuser-created, leakproof functions and an operator
   class over them, so the containment and distance checks can run below the
   barrier. Keeps RLS, but is fragile, needs a DBA, and is hard to review.

**Recommendation: option 2**, with an integration test that a query through the
finder's role cannot return another tenant's rows, and a documented rule that no
youth-data table may ever be read through a bypassing role.

**Why it needs a decision.** Option 2 narrows the defence-in-depth described in
D4 and T7 for one table. That is a judgement about risk, and it is yours.

**Decided 2026-10-16: option 2.** As implemented:

- `brighttime_finder` is `NOLOGIN BYPASSRLS`, with `SELECT` on
  `opportunity.listing_search` and no privilege on any other table.
- The application enters it with `SET LOCAL ROLE` inside the finder's transaction.
  The bypass reverts at commit, so a pooled connection never carries it. The
  application's login role must be granted membership of `brighttime_finder`.
- `SqlListingFinder` refuses an empty tenant before it opens a connection.
- Three guards, each tested:
  1. `99-rls-and-grants.sql` fails the migration if the finder role gains any
     other table privilege, or if any other BrightTime role can bypass RLS.
     Tested by widening the role in a transaction: the migration names the leak.
  2. Integration tests: the role cannot read identity, enrolment, attendance,
     community, audit or listing tables; it cannot write the search table; and two
     tenants with identical listings never see each other's.
  3. A unit test that the tenant predicate survives every filter combination.
- Measured result: every finder scenario now uses an index. Figures are in
  `03-indexing-and-query-plans.md`.

### D14 — Development sign-in until Identity sign-in exists (**accepted 2026-10-17**)

The provider console and the review queue need a signed-in person with permissions and
organisation memberships; nothing signs anyone in yet. Building ASP.NET Core Identity
(passwords, passkeys, OIDC, reset) is its own M1 slice, so the consoles were built against
a seam instead:

- `BrightTimePrincipalFactory` builds the principal from the database: tenant, account
  kind, permission claims from `app_user_role` → `app_role_claim`, and one membership claim
  per active `org_membership`. Identity rows are read as `brighttime_auth`; memberships as
  the application, with the user as the actor.
- The cookie scheme, authorization handlers and pages are the production ones.
- The only stub is how someone proves who they are: `/dev/sign-in` lists seeded accounts
  and signs in as one. It is mapped only when the environment is Development **and**
  `Auth:DevelopmentSignIn` is true; otherwise the route does not exist (404), which a test
  checks. Production therefore has no way to sign in until Identity lands, which is the
  safe failure.

Identity sign-in replaces `/dev/sign-in` and calls the same factory.

*Update (password sign-in implemented).* `/sign-in` now takes an email and password, and
`/account/forgot` and `/account/reset` set or reset one by emailed link; both call the same
factory. See T21 in the threat model for the controls. `/dev/sign-in` stays as a development
convenience under the same two conditions. Seeded accounts have no password until they use
the reset flow.

*Update (passkeys implemented).* A signed-in person adds passkeys at `/account/security` and
signs in with one from `/sign-in`, through the same factory. External OIDC followed; see D17.

### D15 — Edits to a published listing go live and are reviewed after (**accepted 2026-10-17**)

`ListingLifecycle` gates first publication (a provider submits, an organiser publishes) but
said nothing about editing a listing that is already live. Re-review before the change shows
would pull a running program off the site, or freeze a corrected time, for as long as the
queue takes. So:

- An approved organisation's edit to a published listing is saved and projected at once.
- The listing then appears in the review queue's **Changed since review** lane
  (`updated_at > reviewed_at`). The organiser marks it reviewed, or unpublishes it with a
  reason the provider sees.
- A listing is never published without an organiser having seen it once.

The side-by-side diff in the screen inventory needs stored revisions; until those exist,
the lane shows the current version and when it changed.

*Accepted as is for now.* The long-term direction is stored revisions: the published version
stays live while an edited revision is reviewed, which is what the review queue's
side-by-side diff needs. That is a later slice: a revision table, editor changes and the diff
view.

*Revisions and the diff, 2026-10-17:*
- `opportunity.listing_revision` stores the editor's form as JSON at each submission and
  each organiser review: publish, request changes, reject, or "changes are fine".
- The review page shows field by field what changed since the last review, for a
  resubmission and for the "changed since review" lane.
- Edits still go live (D15 as accepted). Keeping the published version live while an edit
  waits for review is the remaining step. It now needs only the editor to write an edited
  revision instead of the listing. *That step is D101.*

### D16 — Consoles are server-rendered forms, not interactive components (**accepted 2026-10-17**)

The screen inventory marks the provider and organiser consoles "Interactive". They are
built as static server-rendered forms (GET pages, POST with antiforgery), like the finder.
They work without JavaScript, every action is a plain HTTP round trip that the tests drive
directly, and there is no circuit to hold per editor. The schedule preview is a
server round trip ("Preview sessions") rather than live. Interactivity can be layered on
where it earns its keep.

### D17 — External sign-in signs in; it never creates or matches accounts (**accepted 2026-10-17**)

Any number of OpenID Connect providers can be configured under `Auth:External:<name>`
(Google, Microsoft Entra for a district, and so on). Each is an authorization-code flow with
PKCE. ASP.NET Core's handler checks state, nonce, signature, issuer, audience and lifetime.
The rules around it:

- **An external account signs in only to the BrightTime account it was connected to.** It
  is identified by the validated issuer plus subject, the pair the provider promises never
  to reuse.
- **Email is never used.** Not to find an account and not to connect one. A provider's email
  claim can be unverified, or recycled when a domain changes hands. Matching on it would let
  whoever holds that address at the provider take the account, which is the usual takeover
  path in external sign-in. A test signs in externally with an existing person's email
  and shows that nothing connects.
- **Connecting needs the person signed in already**, from Sign-in and security. They prove
  both accounts, and the flow is finished only for the session that started it.
- **No sign-up through a provider.** An unconnected external account creates nothing and is
  told to sign in another way and connect. Self-registration is its own design (guardian and
  youth registration with consent is M2).
- **One BrightTime account per external account per deployment.** That is
  `pk_app_user_login`, global across tenants, consistent with the one-identity-per-tenant
  default (Q-level note above). A person who is staff in two tenants connects their Google
  account in one of them.
- **Query response mode**, not form_post: the return from the provider is then a top-level
  GET, so the correlation and nonce cookies stay SameSite=Lax.

Providers are deployment-wide configuration for now. Per-tenant providers, such as each
district's own Entra, arrive with host-based tenant resolution.

### D18 — A request's tenant comes from its host (**accepted 2026-10-17**)

`Tenancy:Mode=Host` (the default with a database) resolves each request's tenant from
`platform.tenant_domain`, before anything reads it.

- **Normalised hosts:** lower case, no port, no trailing dot, internationalised names as
  punycode. An IP-address host never resolves.
- **Unknown host:** 404 with a generic body, so no tenant is named and no tenant page runs.
- **Inactive tenant** (provisioning, suspended, archived): 503.
- **Aliases:** a tenant's other domains redirect permanently (308, which keeps the method) to
  its primary domain. Each tenant's real traffic then runs on one host, so a passkey's
  relying party and a session cookie mean one thing.
- **The tenant's address** is `{Tenancy:PublicScheme}://{primary domain}`, built from the
  database and never from the Host header. It is used for reset links, the passkey relying
  party (now per tenant, built per request) and calendar files. This replaces the single
  `Auth:PublicBaseUrl`, which remains only for `Tenancy:Mode=Fixed`.
- **Cache:** lookups are cached, 5 minutes when found and 30 seconds when not, with a bound
  of 10,000 entries. A suspension takes up to five minutes to reach every instance, and a
  flood of made-up hosts costs at most one query per host per half-minute.

`Tenancy:Mode=Fixed` with `Tenancy:TenantId` serves one tenant regardless of host, for a
single-tenant install. Sample data always serves the fictional tenant. `Finder:TenantId` is
gone. External OIDC providers are still deployment-wide; per-tenant providers can now key on
the resolved tenant.

### D19 — Audit rows are written by the operation, not by an EF interceptor (**accepted 2026-10-17**)

The architecture sketch had an `AuditInterceptor`. An interceptor sees rows and commands, not
operations: a roster read is one query, a listing save is a dozen statements, and neither knows
why it ran. D11 asks for one row per operation, with its subjects and a reason, so the operation
writes it.

- **Changes:** `IAuditWriter.RecordInTransactionAsync` writes the row through the change's own
  transaction. The change and its trace commit or roll back together. Organisation decisions
  and listing saves, moves and reviews do this.
- **Request events** (sign-in, sign-out, step-up, account security, explorer searches): these
  are buffered per request. They are flushed in one transaction before the response starts,
  so an audited read is on record before its data leaves. A failed flush fails the request.
- **Background work** (the password-reset dispatcher) records and flushes in its own scope.
- **The safety net stays:**
  - The boot guard refuses to start when an endpoint can return a `[YouthData]` type without
    `[YouthRecord]`.
  - An attributed endpoint that records nothing writes an `error` row naming itself.
- **Client details:** the address and user agent are stored only as HMAC-SHA256 under
  `Audit:ClientHashKey`, a deployment secret that is required outside Development. A plain
  hash of an IPv4 address is reversible by enumeration.
- **Not recorded:** an address typed into sign-in or "forgot password" that has no account.
  The audit log must not become a list of who tried which emails.

Reversible: an interceptor could be added later for a "nothing touched a youth table
unaudited" cross-check. It would add to these rows, not replace them.

### D20 — Interface strings are JSON catalogues with ICU plurals, not .resx (**accepted 2026-10-17**)

The plan asked for "the `en` resource file" without saying which format. These are flat JSON
files, one per locale, using a subset of ICU MessageFormat.

- **Why not .resx:**
  - It has no plural forms, and Arabic needs six. `IStringLocalizer` would leave plurals to
    `if (n == 1)` in every page, which is wrong in five of the six languages.
  - Translation tools (Crowdin, Weblate, Lokalise) read flat JSON with ICU directly.
  - A tenant override has to be checked against the shipped string's arguments, which needs
    the template parsed. Here it is.
- **What it costs:** about 500 lines of parser, catalogue and service (`BrightTime.Localisation`
  since D34),
  tested on their own. Apostrophes are ordinary characters, unlike ICU, which quotes with them
  and turns "don't" into a silent bug.
- **Rules CI enforces:**
  - every locale has exactly English's keys;
  - the same arguments, and the plural forms its language needs;
  - every key the code uses exists, and every key exists because the code uses it;
  - every module error has an entry;
  - no arrows that flip in Arabic;
  - reading level for youth-facing text;
  - logical-only CSS.

Reversible: the catalogue sits behind `Text`, so a move to `IStringLocalizer` with a
MessageFormat library would change one service, not the pages.

### D21 — The M1 map is a drawing of the tenant's neighbourhoods, not a tile map (**accepted 2026-10-17**)

The plan said "MapLibre + OSM, clustered pins". What shipped is a server-rendered SVG of the
tenant's own neighbourhood boundaries (`platform.neighbourhood`), shaded and labelled with how
many listings each has under the search's filters. Each area is a link that narrows the search.

- **Fictional geography.** Kettle County's coordinates sit over a real county. Street tiles would
  show real roads and places under made-up names.
- **Privacy:**
  - A count per area is all the map shows, so a site whose address is private cannot be read
    off it (T6). Pins would need to be coarsened for those sites anyway.
  - No tile server learns a young person's IP address or where they are looking.
- **Low bandwidth and no JavaScript.** The map is a few kilobytes of HTML and works with
  scripts off, as the finder must. The plan's `?lowbw=1` list-only mode is unnecessary.
- **What it is not.** It has no street-level detail, no "near me" and no clustering of
  individual sites. A real tenant will want street context.

**MapLibre + OSM stays the direction** for a real tenant, as an island over this drawing. It
needs two things from you: approval to download MapLibre GL JS (a pinned version from npm,
vendored, with no CDN at run time), and an answer to Q7 on which tile source to use. Ours, or a
paid provider's; OSM's public tile servers forbid this use. Until then the drawing is the map.

### D22 — Saved listings live on the device until accounts exist; reminders come through the calendar (**accepted 2026-10-17**)

M1 has no registration, so there is no account to save to. `saved_item` and
`listing_reminder` both need one.

- **Saved:** a cookie holding listing ids, and nothing about the person. It is HttpOnly,
  SameSite=Lax, kept for 90 days, at most 50 ids. Plain forms and redirects, so it works
  without JavaScript. Ids that are no longer published are dropped when shown.
- **Reminders:** `/saved/calendar.ics` gives every saved listing's upcoming sessions and
  deadlines, with an alarm an hour before each session and a day before each deadline. The
  person's own calendar reminds them, and BrightTime holds no email or phone number for a
  minor it has no consent for.
- **Cost:** saving is per browser, and anyone sharing that browser sees the list (T14). The
  saved page says so beside a button that clears it.

When accounts arrive (M2), signing in moves the cookie's ids into `saved_item`, and server
reminders use `listing_reminder` under the consent rules. The cookie path stays for people who
never sign in.

### D23 — Provider sign-up and invitations make adult accounts without saying who already has one (**accepted 2026-10-17**)

M1 has no registration, but the acceptance test starts with a provider applying, and an owner
has to invite staff. Both start from an email address someone typed, which may not be theirs.

- **Apply** (`/providers/apply`, public, rate limited with the sign-in routes):
  - **New address:** an adult account with no password is made. The applicant owns the
    organisation at once, because only the address's owner can set the password. The email
    carries the reset link, which also confirms the address.
  - **Existing address:** the owner membership is an invitation, accepted after signing in.
    The email carries a sign-in link.
  - **Youth, child or erased address:** nothing is made and no email is sent.
  - The answer is the same page in all three cases.
  - **Signed-in adult:** owns the new organisation at once, since the session proves the
    address.
- **Invite** (owners and admins): always an invitation, accepted after signing in. A new
  address gets the set-password link first. The answer is the same, and a youth address is
  quietly not invited, so an organisation's admin learns nothing about who uses the platform.
- **Roles:** the global role is granted when a membership becomes active, never when an
  address is typed. Owners and admins get `provider_admin`; staff and viewers get
  `program_staff`. The role stays after the membership ends: organisation-scoped
  permissions also need a live membership, so it reaches nothing. Accepting refreshes the
  session, so the organisation opens on the next page.
- **Email:** sent after the response by `AccountMailDispatcher`, which grew out of the
  reset dispatcher and keeps its rules (T21).
  - The set-password link is the 60-minute reset token. When it runs out, "Forgot password"
    sends another.
  - Making or finding the account happens in the request. An insert and a no-op differ by
    about a millisecond, which is accepted.
- **Cost:** anyone can file an application that names any address. That puts an `applied`
  organisation in the organiser's queue and sends one email, which says to ignore it. It
  cannot get anyone into the account. The answer is rate limiting per client address plus
  vetting. If spam becomes real, the next step is a CAPTCHA or confirming the email first,
  either of which needs your call.

Rejected: requiring sign-up first. There is no registration in M1, and a sign-up form has the
same enumeration problem.

### D24 — Cross-module changes travel as jobs until the outbox has a dispatcher (**accepted 2026-10-17; superseded by D27**)

The plan sends module events through `platform.outbox_message`, but nothing dispatches it
yet. `IOutboxWriter` has no implementation. Provider management needs one such event:
editing or closing a site must re-project the listings held there, because search copies
the site's place.

What shipped: `SiteEditor` queues a `directory.site_changed` job (`SiteChangedJob` in
Directory.Contracts) in the same transaction as the change. Opportunities handles it by
queueing a projection for each listing at that site. This gives the guarantee the outbox
exists for: no change without its event, no event without its change. Jobs debounce on
the site id.

Moving to the outbox later means publishing `SiteLocationChanged` instead and subscribing
the same handler. One call site changes.

### D25 — Vetting is a checklist the organiser saves; approval needs the contact verified (**accepted 2026-10-17**)

The screen inventory's "checklist, documents, decision with a reason".

- **The checklist:** contact verified, website and public details checked, safeguarding
  policy seen, and the expiry on the insurance certificate seen.
  - It is saved as a vetting event that leaves the status unchanged, so vetting can take
    days and the history shows what was checked and when.
  - Approval records the checklist it was judged on.
- **Approval needs, beyond an open site and an active owner:**
  - the contact verified. An applicant's address proves nothing about the organisation it
    names (D23), so someone must reach the owner through the organisation's public record.
  - a current insurance certificate, where the tenant sets the flag
    `vetting.insurance_required`. It is off by default; Kettle doesn't set it.
- **Clearances:** the checklist shows how many staff and mentors have no current background
  check, but doesn't block approval. Clearances can't yet be recorded in the console, and
  which kinds a tenant requires is a tenant setting that doesn't exist yet. Both come with
  roster access (M3), which is where clearances gate a person, not an organisation.
  *Recorded in the console from D98; enforcement is still to come.*
- **Documents:** not uploaded yet. `organisation_document` needs media storage with virus
  scanning, which isn't built. The organiser records what they saw instead.
- **Suspension takes listings out of search:** a listing is live only while its
  organisation is approved. Any status change queues `directory.organisation_changed` (D24),
  which re-projects the organisation's listings, and the public listing page checks the
  status directly.

The contact check is my call for M1's acceptance test. Name the tenant's actual vetting
policy and the checklist follows it.

### D26 — Taxonomy codes are permanent; terms are retired, not deleted (**accepted 2026-10-17**)

- **Codes:** a term's code is in facet values (`cat:stem`), links and saved searches, so it
  never changes once made.
- **Retiring:** a retired term leaves the editors' pickers and the finder's filters. Listings
  already tagged keep its facet until they are re-tagged, and history still names it. A
  category with active interests can't be retired, and an interest can't be restored under
  a retired category.
- **Names:** every term needs an English name, because every page falls back to English
  when a translation is missing. The other languages are optional, and the list shows how
  many each term has.
- **Search:** renaming, retiring or restoring queues `platform.term_changed` (D24), which
  re-projects the listings tagged with the term, so search matches its current name.

### D27 — The outbox: publish in the caller's transaction, deliver as one job per handler (**accepted 2026-10-18**)

The outbox now has a dispatcher, and D24's three stopgap jobs are module messages:
- `SiteChanged`, which replaces the unused `SiteLocationChanged`;
- `OrganisationStatusChanged`, with `OrganisationApproved` and `OrganisationSuspended`
  published as well where they apply;
- `TaxonomyTermChanged`.

- **Publishing:** `db.PublishAsync(tenant, message)` writes to `platform.outbox_message`
  through the module context's own connection and transaction, as `EnqueueJobAsync` does
  for jobs. That gives no change without its message and no message without its change.
  - The plan's `IOutboxWriter`, which staged messages until "the unit of work commits",
    was never implemented, and is removed. Our module contexts commit inside
    `InTransactionAsync`, so an explicit write in that transaction is simpler and visibly
    atomic.
  - The tenant policy stops the application publishing for any tenant but its own.
- **Dispatching:** in the jobs host, `OutboxDispatcher` claims unprocessed messages with
  `FOR UPDATE SKIP LOCKED`. In the same transaction that marks a message processed, it
  writes one `outbox.deliver` job per subscribed handler.
  - Each handler then has the job runner's tenant scoping, retries, backoff and dead
    letter, so one failing handler neither blocks the others nor makes them run twice.
  - A delivery job carries the message id and the handler name, never the message's
    content, keeping to the job table's ids-only rule.
  - The jobs role reads every tenant's messages through a named policy,
    `outbox_dispatch`, the same shape as `job_worker_claims`. The tenant matrix allows
    exactly that.
- **Guarantees:** delivery is at least once, so handlers are idempotent. Messages are
  dispatched in the order they were written, but deliveries run in any order, so handlers
  read current state and don't rely on order. The three reprojection handlers do both:
  queueing a projection twice collapses into one.
- **Handler names:** a handler is named by its type's full name. Renaming one strands
  deliveries already queued for it, which fail until dead.
- **Not done yet:**
  - Processed messages are kept. Deleting them is a retention-policy number (Q4); I
    propose 30 days after processing.
  - Outbox lag on `/health/ready` comes with the health endpoints.
  - Dispatch polls once a second when idle. LISTEN/NOTIFY would cut that, as for jobs,
    and is a follow-up.

### D28 — API tokens: short access tokens checked against the database, rotating refresh tokens (**accepted 2026-10-18**)

The mobile app signs in through the API host, which until now was a stub.

- **Access tokens:** JWT, HS256, 10 minutes. They carry the subject, the tenant, the
  account's security stamp, and when and how the person signed in.
  - Not roles, permissions or memberships: each request rebuilds the principal from the
    database, as the web's cookie validator does. The token is refused if the account
    isn't active or the stamp has changed.
  - The cost is one account read and one membership read per request. The benefit is
    that a suspension, a removed membership or "sign out everywhere" applies at once,
    not at token expiry. A short-lived cache keyed on the token id is the next step if
    that load matters.
  - Symmetric signing, because the API issues and verifies and nothing else needs to.
    Keys live in `Auth:Tokens:SigningKeys`; the first signs, all verify, so keys rotate
    without breaking live tokens.
  - The issuer is the tenant's own address, so a token from one tenant is refused by
    another before its tenant claim is read.
- **Refresh tokens:** opaque, 256 random bits, stored as SHA-256 hashes in
  `identity.refresh_token`, rotating and family-chained (T14).
  - Presenting a spent token revokes the family: the real holder signs in again, and a
    copy is dead.
  - Two refreshes racing with one token are the same case, so clients must not refresh
    concurrently.
  - Lifetimes: a youth's session ends after 30 minutes unused (T14), an adult's after
    30 days, and none outlives 90 days.
  - Each token row carries how the family's sign-in was proved, so a refreshed session
    keeps its original sign-in time and never counts as a fresh one for step-up.
  - A password reset revokes every family. Signing out everywhere revokes them and
    changes the stamp, which also ends web sessions.
- **Shared hosting code:** tenancy by host, the principal factory, the actor and
  client-address middleware, the audit wiring and health checks moved from the web host
  into `BrightTime.Hosting`, so the API and web hosts can't drift apart.
- **What waits:** sign-in by passkey or external provider through the API, the other
  `/me` endpoints, registration and consent (M2), and a list of a person's sessions by
  device.
- **Question for you:** 30 minutes idle is right for a shared device. For a youth's own
  phone it means signing in most times the app opens. Passkeys or device binding in M2
  are the better fix than a longer idle window.
  *Answered 2026-10-19: keep 30 minutes for now, and revisit with passkeys or device binding on
  the app.*

### D29 — The local stack: built from db/schema on first boot, seeded on every up (**accepted 2026-10-18**)

`docker compose -f deploy/compose.yml up --build` now goes from an empty volume to the
seeded Kettle County site at `http://kettle.localhost:8000` in about 30 seconds (Q11).

- **Database:** PostGIS 18-3.6, the same 18.6 / 3.6.4 the suite is verified on. Compose,
  CI and the Testcontainers fixture all moved from 17-3.4.
- **Schema and logins:** on first boot, `deploy/postgres/init-brighttime.sh` applies
  `db/schema` in order as the superuser.
  - It then creates `bt_web_login` (app + finder), `bt_auth_login` and `bt_jobs_login`
    with a local-only password. The DDL still creates only NOLOGIN group roles.
  - A schema change needs `down -v`. EF migrations are not in the picture (Q12).
- **Seed:** a one-shot `seed` service runs `BrightTime.Seed` as the superuser on every
  `up`. It is idempotent and takes about 12 seconds. The hosts wait for it to finish.
- **Exposure:** only nginx (8000), mailpit's UI (8025) and Postgres (5432) are published,
  all on 127.0.0.1. Tenants' addresses carry port 8000, so nginx is the way in.
- **Removed:** minio. Nothing reads `Storage:*`, and `minio/minio` is no longer published
  on Docker Hub. Object storage comes back with the media-storage decision.
- **Images:** jobs and seed run on the aspnet runtime, because the modules reference the
  ASP.NET Core shared framework. Connection strings turn off GSS encryption, because the
  images have no Kerberos library and Npgsql tries GSS by default.
- **Verified through compose, without JavaScript:**
  - All 396 published listings page through `/search`.
  - Every filter, sort and the text search narrow the results.
  - All six locales render, and Arabic is `dir="rtl"`.
  - Listing pages and `.ics` downloads work.
  - Dev sign-in reaches the organiser console.
  - Approving a listing there projects it through the jobs container into search.

### D30 — The app's public read API (**accepted 2026-10-19**)

`/api/v1/public/**` serves the finder to the app with no account. It covers listings
(search and detail), collections, neighbourhoods, organisations, taxonomy and the tenant.
It uses the web's services and visibility rules, so the two can't disagree about what is
published.
- **Filters:** `category[]` matches any of its values, and `accommodation[]` requires all of
  them. `SearchQuery` has one any-of list, so `interest`, `language`, `dayOfWeek` and
  `modality` wait. `nearAddress` came with D183 and `nearSchool` with D184. `maxCost` is whole dollars,
  as on the web.
- **Errors:** RFC 9457 problems whose `type` is a URN per error class
  (`urn:brighttime:problem:validation`, `…:consent.method_insufficient`). Validation errors
  are keyed by parameter.
- **Language:** `?locale=`, then the account's own language, then `Accept-Language`, then
  the tenant's default. The choice is sent back in `Content-Language`, with
  `Vary: Accept-Language`.
- **Caching and limits:** responses may be cached publicly for 60 seconds. Each client
  address gets 300 requests a minute (`Api:PublicRequestsPerMinute`).
- **"Why it matched":** catalogue keys with arguments. The app renders them in its own
  language, with catalogues it shares with the web.
- **Privacy:** neighbourhood boundaries are public geography, the areas the web's map draws
  (D21), and no site's position is exposed. A private site's address is now stripped
  inside `SqlListingDetails` on the public path, as `OrganisationProfiles` already did, so
  no page, feed or API has to remember to hide it.
- **Not yet:** a separate OpenAPI document and CORS policy for third parties.

### D31 — Child profiles and scoped parental consent (**accepted 2026-10-19**)

M2's consent core, on the schema the plan laid down. Q3 was answered as recommended.
- **Child profiles:** a guardian is any adult account with a confirmed email.
  - A child profile is an under-13 account with no password. It holds a first name (an
    Identity `given_name` claim) and a birth month, nothing more.
  - It stays `pending_consent` until the guardian's link is verified. The schema's
    trigger refuses an active child account without an `account` consent.
  - Young people aged 13 and over make their own accounts.
- **Method by scope (for counsel to confirm):** COPPA permits email plus only where a
  child's information is not disclosed (16 CFR 312.5(b)(2)(vi)).
  - Email plus can stand behind `account`, `enrollment`, `attendance_photo`,
    `media_capture` and `location_use`.
  - A signed form reviewed in person is needed for `messaging`, `district_data_share`
    and `research_use`.
  - `community_participation` and `showcase_publication` aren't offered for under-13s at
    all, since the capability floor makes them moot.
- **Disclosures:** versioned, and pinned by `consent_text_hash`. A grant must name the
  hash of the text shown, and a stale hash is refused (409). **The texts are drafts:**
  legal review and translation are needed before launch.
- **Signed-form fallback:** `POST /organiser/guardian-links/{id}/attest` verifies the link
  and records the `account` consent. It needs the new permission
  `consent.attest_signed_form`, granted to network organisers only. Provider staff get it
  with enrolment (M3), when it has a scope. Nobody attests their own link.
- **One transaction per change:** each grant, revoke or link change commits with its audit
  row and a recompute of `youth_capability`.
  - A revoke takes effect on the child's next request, because principals are rebuilt
    every time (D28). This meets M2's acceptance that revoking removes the ability at once.
  - Revoking a link ends every consent given through it.
  - `ck_guardian_verified` makes a revoked link drop `verified_at`, and the audit log keeps
    when and how it was verified.
- **Email plus** (the consent email and its confirmation) came next, in D34, once account
  mail and localisation had moved out of the web host.

### D32 — Field-encryption keys: a vault reference per version, a derived key per tenant (**accepted 2026-10-20**)

The schema encrypts fields such as `push_device.token_enc` with AES-256-GCM in the
application (07-threat-model). Until now, no host had a key provider.
- **Vault:** `IKeyVault` resolves a key by reference.
  - `ConfiguredKeyVault` reads `Security:Keys:<ref>` (base64, 32 bytes or more), for local
    use and single-server installs.
  - Production binds a managed vault behind the same interface. References never change.
- **Tenant keys:** each tenant's data key is HKDF-SHA256 of the version's master key, with
  the tenant id as salt and the version in the info. None is stored, and nothing is
  provisioned when a tenant is created.
- **Rotation:** `Security:DataKeys` lists the versions held. The newest encrypts, and every
  listed version decrypts.
- **Development:** without configuration, Development makes up version 1 for the life of
  the process, as the audit hash key and token signing keys do. Anywhere else, a missing
  key stops the first encryption.
- **Tokens:** opaque tokens (push tokens) are found by an exact, purpose-separated HMAC
  under the tenant key (`HmacTokenHasher`). The blind indexer folds case, which would merge
  two case-sensitive tokens.
- **Limit:** destroying one tenant's data by destroying its key needs a wrapped key per
  tenant, not derivation. That provider can replace this one if offboarding requires it.

### D33 — The app's personal data, reminders and notifications (**accepted 2026-10-20**)

- **Personal data on the server:** saved listings, interests, a search anchor and a feed,
  under `/me/*`.
  - Up to 200 saved listings, each with an optional note, follow a signed-in person between
    devices. The web keeps its device cookie (D22).
  - Interests are codes from the region's vocabulary, weighted 1 to 5.
  - The anchor is a neighbourhood, never an address (D8). The feed searches from its centre.
  - The feed is the finder, with the person's interests as ranking tokens, which is where
    each item's "why" comes from. With no interests, it shows what starts soonest nearby.
- **Age recompute:** every capability recompute books the next one for the day the age band
  changes, keyed so a repeat books nothing twice. Nothing scans every account nightly.
  - A child profile keeps the under-13 floor after 13: the calculator reads its kind, and
    protections hold until the young person has a sign-in of their own.
  - The day is audited (`consent.turned_13`).
- **Reminders:** up to 50 waiting, before a listing's next deadline or next session. Each
  books a job for its moment. The job publishes `NotificationRequested`, which lives in
  Platform's contracts so any module can ask without referencing Notifications.
- **Notifications module** (planned as its own module, D1; depends on Platform and Identity):
  - Push devices store the token encrypted (D32). A phone that changes hands moves to the
    account now signed in on it.
  - Preferences cover each kind and channel, with one quiet window for pushes.
  - Delivery always writes the inbox (unless that kind is off there), and pushes outside
    quiet hours to accounts that may be messaged.
  - It's idempotent: the notification id is derived from the tenant and the request's dedupe
    key, so a retry inserts nothing and pushes nothing.
- **Text:** notification titles are catalogue keys, which the app renders as it does search
  results' "why". The `notify.*` strings join the shared catalogues with the app's own.
  *Amended by D35: the server words pushes and the inbox.*
- **Not yet:**
  - A real push provider: Firebase and APNs need your accounts. *The server side is built in
    D40.* Until then
    `LoggingPushSender` logs the kind and platform, never the token or content.
  - Email delivery, which waits on the shared mail library.
  - SMS, which waits on Q9.

### D34 — Shared words and mail, email plus, and registration from the app (**accepted 2026-10-20**)

M2's third slice: what the API host and the app need from the web host, and the email-plus
round trip D31 left for it.
- **The words move to `BrightTime.Localisation`,** a new plain library. It holds the six
  catalogues, the ICU subset, `Catalogue`, `Text` and the wording-set types. It depends on the
  shared kernel and logging abstractions only.
  - **Why not `BrightTime.Hosting`:** Hosting is an ASP.NET Core library over Infrastructure
    (EF, Npgsql), and the MAUI app can reference neither. The app needs the same catalogues,
    for D30's "why it matched" keys and for its own strings.
  - **The server half stays in Hosting.** `Text` reads its tenant, locale and time zone through
    `ITextContext`. Hosting adapts the tenant context to it, reads overrides from
    `platform.resource_override` (`SqlWordingOverrides`) and registers it all with
    `AddBrightTimeText`. The app will bring its own context, and no overrides for now.
  - The web keeps its locale middleware, cookie and pages. The catalogue, template and
    reading-level tests move to `tests/BrightTime.Localisation.Tests`.
- **Account mail moves to `BrightTime.Hosting/Mail`:** `AccountMailDispatcher`, plus
  `AddBrightTimeEmail` (`Email:*`, `SmtpEmailSender`) and `AddAccountMail`. The web's mail is
  unchanged. The API host registers both, and compose points it at mailpit.
- **Email plus:**
  - **The token.** Making a child profile issues a 256-bit token. Only its SHA-256 is stored,
    on `guardian_link` (`email_token_hash`, `email_token_issued_at`, `email_token_expires_at`).
    `ck_guardian_email_token` allows one on a pending link only, and verifying by either
    method, or revoking, clears it. It lasts 3 days.
  - **The consent email** carries the `account` disclosure word for word, since its hash is
    what the consent row records. Its link is `https://{tenant}/app/guardian-links/{id}/verify#token=…`.
    The token is in the fragment, which no server or proxy log sees.
  - **The answer.** `POST /api/v1/guardian-links/{id}/verify {token}` must come from that
    link's guardian, signed in, so a forwarded email is no use to anyone else.
    - Wrong, replaced and spent tokens are all refused the same way (403 `consent.token_invalid`).
    - Only the right token can learn it has expired (412 `consent.token_expired`).
    - A verified link answers 409, and the row is locked for the check, so a double tap
      verifies once.
  - **The plus.** On success `VerifyCoreAsync` records the `account` consent with method
    `email_plus`. A confirmatory email then says consent was given, repeats the disclosure and
    says how to withdraw it.
  - Both emails are audited, as `consent.email_sent` and `consent.confirmation_sent`, with
    whether the mail server took them.
  - `POST /guardian-links/{id}/consent-email` replaces a lost or expired email, at most once a
    minute (429).
- **Registration from the app:** `POST /api/v1/auth/register {email}` answers 202 for every
  well-formed address, as D23 does.
  - The account is found or made (`FindOrCreateAdultAsync`), and the email composed, after
    the response, so neither the answer nor its timing says whether the address had an account.
  - A new account gets a set-password link. An existing one gets a reset link and a line
    saying it already exists, in the email only its owner reads. A youth or child address
    gets nothing.
  - Audited as `auth.registration.requested`, with whether the account was made.
- **Drafts (Q13):** the new email and error strings are machine-drafted in five languages and
  listed in each catalogue's `@@drafts`, which a test keeps the same everywhere. The disclosure
  itself stays English: translating it means a disclosure version per language, each with its
  own hash, which waits on counsel and Q13. A non-English email says so and marks that
  paragraph `lang="en"`.
- **Not yet:**
  - The app's page for `/app/guardian-links/{id}/verify`, and the app-link files
    (`apple-app-site-association`, `assetlinks.json`). Until then the link is a 404 on the web.
    *Done in D35.*
  - A forgot-password route in the API. The set-password link opens the web's
    `/account/reset`, as D23's does.
  - Mail is queued in process, as on the web, so a restart loses a queued email and the
    person asks again.

### D35 — Youth accounts, the child-to-youth claim, and the pages behind the app's links (**accepted 2026-10-20**)

The rest of M2's server work: young people's own accounts, and what a consent email's link
opens when no app claims it.
- **Registration by age:** `POST /api/v1/auth/register {email, birthMonth}`. The app asks the
  month and year of birth first, as a neutral age question, and the server takes the younger
  reading of the month, as everywhere.
  - **Under 13:** 403 `register.under_13`, with nothing kept or sent. A child's account is
    their guardian's to make (D31). The server cannot stop someone changing the month and asking
    again, so the app should remember the answer on the device.
  - **13 to 17:** a youth account. It keeps the birth month only, as a child profile does, with
    no date of birth. Nobody is signed in to recompute its capabilities, so the worker does,
    booked at once.
  - **18 or older, or no month:** an adult account, as D34 makes it. No birth month is kept.
  - The answer is 202 for every address, as in D34, and depends on the month alone. An existing
    account is left as it was, whatever kind it is.
- **T2 in the calculator:** a youth with no guardian link may upload, and organisations may
  message them, only once an organisation has vouched for them. That was already the rule for
  posting.
  - Nothing sets "vouched for" until enrolment (M3). Until then a self-registered youth can
    browse, save and enrol (with the terms accepted), and no more.
  - A youth with a guardian link follows the guardian's consents, as before.
- **The claim (child to youth):**
  - **The request.** From the day the child turns 13, by the younger reading, their guardian asks
    `POST /api/v1/children/{id}/claim {email}`, naming the young person's own address. The answer
    is 202, and the endpoint is rate limited.
  - **The email.** After the response, a link goes to that address. It works once, for 3 days,
    and is kept like a reset token: only its hash, with the address it is for. If the address
    already has an account, its owner is told instead, and nothing changes.
  - **The hand-over.** The young person chooses a password, at `/account/claim?token=…` on the
    web or with `POST /api/v1/auth/claim {token, password}` from the app. Only then does the
    account change hands: in one statement it becomes a youth account, with the address
    confirmed and the password set. Until then it is a child profile, with the under-13 floor.
  - **The guardian stays.** The link and its consents carry on. The guardian still sees the
    account (`accountKind: youth`) and still consents for it, as the calculator says for a
    managed teen. The scopes closed to under-13s (`community_participation`,
    `showcase_publication`) can now be granted, if the link's verification method allows them.
    For the young person to consent for themselves, the guardian ends the link. There is no
    route yet for the young person to ask for that.
  - **The record.** The worker recomputes the capabilities, booked at once. The steps are audited
    as `consent.claim_requested`, `consent.claim_email_sent` and `consent.account_claimed`.
- **The consent link on the web:** `/app/guardian-links/{id}/verify`, the page a consent email's
  link opens when no app claims it.
  - The guardian, signed in, sees the child's name and the account disclosure, and gives consent
    as the API does. The confirmatory email follows.
  - The token stays in the fragment. `consent-link.js` keeps it in the tab's session storage
    while the guardian signs in, puts it in the form, and forgets it once the link is verified.
  - Without JavaScript the page can't read the token, and says to turn it on or use the app.
  - The consent email now says the link works in the app or on the website.
- **App links:** `/.well-known/apple-app-site-association` and `/.well-known/assetlinks.json`,
  built from `AppLinks:*`. They answer 404 until an app is configured.
  - They claim `/app/*` only. Claim and reset links stay on the web.
  - They also share passwords and passkeys between the site and the app (`webcredentials`,
    `get_login_creds`).
- **Notification text (amends D33's "Text"):** the server words pushes and the inbox.
  - A request names `notify.<what>`, whose `.title` and `.body` are in the shared catalogues.
  - A push is worded in the language its phone was registered in. The inbox is worded in the
    request's language, so the two always match.
  - Instants are written as a day and time in the tenant's zone, and names are isolated.
  - A push needs words, so it can't be left to the app.
  - The jobs host now has the shared catalogue and the tenant's wording overrides.
- **Not yet:**
  - "Vouched for by an organisation" has no source until enrolment (M3).
  - A young person has no route to accept the terms, which self-enrolment needs.
  - The API checks no passwords against breaches (the web's PwnedPasswords check), so a claim
    from the app skips that check. The web page makes it. *Done in D39.*
  - The real app identifiers for `AppLinks:*` wait on the developer accounts.
  - A young person's own export and delete requests wait on Q5. *Copies and corrections in D163.*

### D36 — The app: MAUI Blazor Hybrid over a shared, tested library (**accepted 2026-10-20**)

M2's app, as docs/plan/01 lays it out.
- **Three projects:**
  - **`BrightTime.Ui.Shared`** holds the screens, the API client, the session and the region's
    words. It is plain `net10.0`, so it builds and is tested on any machine.
  - **`BrightTime.Ui.Design`** holds the stylesheet. Every margin, padding and alignment is
    logical, so Arabic mirrors with no second stylesheet. Tap targets are at least 44px, focus
    is always visible, and dark mode is included.
  - **`BrightTime.Mobile`** is the MAUI host: a BlazorWebView and the device services. It builds
    for Android anywhere the workload is; iOS needs the Mac.
  - The host is not in `BrightTime.slnx`, so the main build and CI need no mobile workloads. CI
    builds it in its own job (`mobile`).
- **One build per region:** each region is its own white-label app.
  - The region's addresses are build properties (`BrightTimeApiBase`, `BrightTimeSiteBase`,
    `BrightTimeLinkHost`), written into `BuildConfig`. A release build without them fails.
  - Debug points at the local stack from the Android emulator (`10.0.2.2:8000`). It sends
    `Host: kettle.localhost`, because the stack tells regions apart by host. Only `10.0.2.2`
    may use plain HTTP.
- **Sign-in (D28's tokens):**
  - The access token is kept in memory only, and refresh tokens rotate.
  - An adult's refresh token is kept in the iOS keychain or Android Keystore, so they stay
    signed in.
  - A young person's never is (docs/plan/06: no "remember me", since devices are often shared),
    so closing the app signs them out.
  - Refreshes run one at a time, because a refresh token used twice ends the whole family.
  - Offline doesn't sign anyone out.
- **Words:**
  - The shared catalogues, with 124 new `app.*` strings drafted in six languages and listed in
    `@@drafts`.
  - The reading-level gate now covers `app.*`.
  - Times are written in the region's zone, not the phone's.
  - Problems are worded from the error code, never from the server's English title.
- **The API's shapes** are written out in the app, not shared with the server.
  `AppClientContractTests` runs the app's client against the real API, which keeps the two in
  step.
- **Screens:**
  - home: the feed with "why", or what starts soonest;
  - search with a filter sheet;
  - listing detail, with save, remind, share and calendar;
  - saved items, readable offline;
  - sign-in, and registration with a neutral age question;
  - interests and home area;
  - the inbox and notification settings;
  - language and account;
  - family: children, adding one, the consent centre with each scope's exact disclosure, and the
    claim at 13;
  - the consent link.
- **Capabilities:** what a young person's account may do is read from `/me/capabilities` and
  shown as the server says. The app works out nothing about consent itself.
- **The device:**
  - "Near me" asks for a coarse, foreground position only when tapped. The nearest
    neighbourhood is chosen on the phone, and only its code is sent (D8).
  - Saved items are kept as JSON in the app's private folder, so the list opens offline.
  - Share, a provider's website and the calendar file go to the system.
  - "Forgot your password?" opens the web page, as the emailed links do.
- **Links (D35):**
  - Android claims `https://{region}/app/*` (auto-verified), and iOS through associated
    domains. Each link is passed to the UI.
  - A consent link's token stays in the fragment, and in memory while the guardian signs in.
- **The age question:** an under-13 answer sends nothing and is remembered on the device for a
  day.
- **Checked on the emulator** (Pixel 7, Android 16) against the compose stack: the feed, a
  listing, Arabic laid out right to left, and a consent link opening the app from cold.
- **Not yet:**
  - **iOS:** the build and its universal-link handling are written but not compiled. They need
    the Mac.
  - **Push:** `IPushRegistrar` returns nothing until Firebase and APNs are set up, so the inbox
    works and the phone gets no pushes.
  - **Map:** waits on the tile proxy (Q7).
  - **My schedule and local notifications:** wait on enrolments (M3). *The schedule is D97;
    local notifications are still to do.*
  - **Passkeys** in the app.
  - **The release:** real app identifiers and signing (the entitlements name `kettle.localhost`)
    and store compliance (M8).
  - **Physical devices:** M2's acceptance asks for physical iOS and Android devices. Only the
    emulator has run it so far.

### D37 — The terms of use, agreed to by version (**accepted 2026-10-20**)

Self-enrolment for a young person needed the terms accepted (the calculator's `TermsAccepted`),
and nothing could accept them.
- **One current version**, kept in code (`AccountTerms.Current`) and pinned by the SHA-256 of
  its exact words, as a parental consent's disclosure is (D31).
- **The record:** agreeing writes a `consent_record` (`terms`, the version, the hash, the client
  address's hash), the table the schema already had for a person's own agreements. It is now
  mapped. `app_user.terms_accepted_at` is set too.
- **Capabilities read agreement to the current hash, not to any version.** A new version is
  agreed to afresh before self-enrolment works again.
  - Accounts recompute when they agree.
  - Stored rows from before a new version change only at the next recompute. A deployment that
    changes the terms should book one for every youth account. *Built in D39: the worker's terms
    sweep.*
- **The API:**
  - `GET /api/v1/terms` (anyone) gives the words, version and hash.
  - `GET /api/v1/me/terms` says where the person stands.
  - `POST /api/v1/me/terms {hash}` records agreement. A stale hash gets 409 `terms.stale`.
    Agreeing twice changes nothing.
  - A child profile can't agree, since it has no sign-in; its guardian consents for it.
  - The recompute runs in the request, as the person is signed in.
- **The app:** a terms page, linked from Account and from the "can't sign up yourself yet" line.
- **The text is a draft.** It is plain-language, written for a 13-year-old, and English only
  until counsel reviews it and it is translated (Q13). The web shows no terms page yet.
  *It does since D40.*
- Audited as `account.terms_accepted`, with the version.

### D38 — Passkeys from the app (**accepted 2026-10-20**)

docs/plan/05's `/auth/passkeys` routes, which T21 prefers for young people.
- **The same passkeys as the web.** The same store (`user_credential`) and the same relying party:
  the region's site, by host. A passkey made on the web signs in to the app, and the other way
  round.
- **The app's origins:** iOS ceremonies come from the site's origin, through the associated
  domain (D35's `webcredentials`). Android's come from `android:apk-key-hash:<signing cert hash>`,
  which `Passkeys:AppOrigins` lists. D35's `assetlinks.json` (`get_login_creds`) lets Android
  use them.
- **The API:**
  - `POST /auth/passkeys/options` and `POST /auth/passkeys` add a passkey.
  - `POST /auth/passkeys/assert/options` and `POST /auth/passkeys/assert` sign in for tokens, as
    the password grant does.
  - `GET /me/passkeys` lists them, and `DELETE /me/passkeys/{id}` revokes one.
  - With no cookies, a ceremony's options travel back as `state`: sealed by data protection,
    bound to their purpose (and for a registration, to the account), and good for 5 minutes.
  - **The API host's data protection keys are its default, per instance.** That works for one
    instance. Several need shared keys, or a ceremony started on one fails on another. *Shared
    since D39.*
  - Adding and removing a passkey need a sign-in in the last 15 minutes (T21's step-up), read
    from the token's `auth_time`, which a refresh keeps. An older session gets 403, and the app
    asks the person to sign in again.
  - Every failed sign-in gets the password grant's single refusal (`invalid-grant`) and is
    audited as on the web.
- **The app:**
  - "Sign in with a passkey" comes first on sign-in where the phone has passkeys.
  - The passkeys page lists, adds and removes them.
  - `IPasskeyAuthenticator` is the platform's part. On Android it is Credential Manager
    (`Xamarin.AndroidX.Credentials` 1.5.0.3, the newest that agrees with MAUI 10.0.110's AndroidX
    versions), which takes and returns WebAuthn JSON untouched.
- **Tested** with a software authenticator against the real API: adding, signing in, a tampered
  signature, a foreign origin, replayed state, revoking, and the step-up refusal. One test runs
  the app's own client end to end.
- **Not yet:**
  - **Android on a device:** Credential Manager needs a Google account on the phone, and a
    region whose `assetlinks.json` Android can fetch over HTTPS. Neither is possible on this
    emulator against `kettle.localhost`, so the Android path is compiled but not run.
  - **iOS:** passkeys need AuthenticationServices code, which can't be compiled here, so the
    buttons stay hidden on iOS.
  - **Several API instances** need shared data protection keys (above). *Done in D39.*

### D39 — A shared, encrypted key ring, the terms sweep, and passwords from the app (**accepted 2026-10-20**)

Three loose ends from D37 and D38.
- **The key ring** (ASP.NET Core data protection, which seals cookies, antiforgery tokens and
  passkey ceremonies) lives in `platform.data_protection_key`, read by every instance of the web
  and the API host.
  - Each key is encrypted before it is written: AES-256-GCM under a vault key
    (`Security:Keys:data-protection`, D32; `DataProtection:KeyRef` names another). The key
    reference is bound in as associated data, so the table holds nothing usable without the vault.
  - The table is append-only by grant (no update, delete or truncate) and holds no tenant data,
    so the isolation matrix lists it as global, as it does `platform.blind_index_key`.
  - Each host keeps its own application name, so one host can't open what the other sealed.
  - **Production needs `Security:Keys:data-protection`** in both hosts, or the first cookie fails.
    Development makes one up per process, as for the other keys, so restarting signs everyone
    out.
  - The web's sample mode, which has no database, keeps the framework's per-machine keys.
- **The terms sweep** (D37's missing step):
  - On the worker's start, each tenant's stale capability rows get a recompute. Stale means a row
    that allows self-enrolment with no agreement to the current terms' hash.
  - Each booking is keyed by the account and the terms' hash, so a restart books nothing twice.
  - After a deployment that changes nothing, the set is empty.
  - Tenants are listed from `platform.tenant_domain`, the one table the jobs role reads without
    a tenant.
- **Passwords from the app:**
  - `POST /api/v1/auth/password/forgot {email}` answers 202 for every well-formed address and
    sends the web's reset link after the response (T21).
  - `POST /api/v1/auth/password/reset {token, password}` sets the new password and ends every
    session, as the web's page does.
  - The app asks for the link itself and no longer opens the web's form.
  - The API now checks new passwords, from a reset or a claim, against Have I Been Pwned by hash
    prefix when `Auth:CheckBreachedPasswords` is on, as the web does (D34 and D38 noted the gap).

### D40 — Push through FCM, and the terms on the web (**accepted 2026-10-20**)

- **FCM, ready for the account:** `FcmPushSender` sends through Firebase Cloud Messaging's HTTP
  v1 API. It handles Android directly, and iOS through APNs once the app registers with Firebase
  there.
  - It is configured by `Push:Fcm:ProjectId` and `Push:Fcm:ServiceAccountJson` (the service
    account's key file, a secret from the deployment's store). While unset, pushes are only
    logged, as before.
  - The OAuth access token is minted from the service account (an RS256-signed JWT exchanged at
    Google's token endpoint, RFC 7523) and reused until 5 minutes before it runs out.
  - A message carries the words, already in the phone's language (D35), the kind and an in-app
    path, and nothing personal beyond that.
- **Forgotten tokens:** `IPushSender` now says what became of a push (sent, failed, or
  unregistered). A token FCM no longer knows (`UNREGISTERED`: the app was removed, or the token
  was replaced) revokes that device, so nothing is pushed to it again.
- **The app's side waits for the account:** registering for a token needs the Firebase project's
  `google-services.json` (and `GoogleService-Info.plist` on iOS). Until then the app's
  `IPushRegistrar` stays `NoPush`, so the inbox works and the phone gets no pushes.
- **The terms on the web:** `/terms` shows the current terms to anyone. A signed-in person agrees
  there as in the app, through the same `AccountTerms`, by the hash of the words shown. Every
  page's footer links to it, and the axe gate covers it.

### D41 — External sign-in from the app, through the web, by one-time code (**accepted 2026-10-20**)

docs/plan/05's `/auth/external` for the app, done the way RFC 8252 has native apps do it: the
provider's flow runs in the system browser, never in the app.
- **The flow:**
  - The app makes a PKCE verifier and its S256 challenge (RFC 7636), and a state.
  - It opens the system browser at the web's `GET /sign-in/external/app/{provider}?challenge&state`.
  - The web runs the provider's flow exactly as for itself (D17), then hands
    `org.brighttime.app://external#code&state` to the app's own scheme.
  - The app checks the state, then trades the code and verifier for tokens at
    `POST /api/v1/auth/external/token`.
- **The code** is 256 random bits, kept only as a hash in `app_user_token` with the challenge. It
  lasts two minutes and is spent on the first attempt, right or wrong.
  - Without the verifier it buys nothing, so another app that claims the scheme and catches the
    redirect gains nothing.
  - Starting a flow for someone else (a GET, so with no antiforgery token) gains nothing either:
    the code goes to the device that finishes the flow, bound to a verifier only the starter holds.
- **D17 holds:** only an account already connected to the provider gets a code. An unconnected
  one hands back `error=unconnected`, and the app says to connect it on the web. Nothing is
  created or matched by email.
- **Providers:**
  - `GET /api/v1/auth/external/providers` lists the web's `Auth:External`, so a deployment gives
    both hosts the same section.
  - `Auth:AppCallback` names the app's scheme, `org.brighttime.app://external` by default.
- **The app:**
  - Sign-in shows "Sign in with {provider}" for each provider.
  - MAUI's WebAuthenticator runs it: a Custom Tab on Android, an ephemeral authentication session
    on iOS, so a shared device doesn't stay signed in to the provider.
  - Android's `ExternalSignInCallbackActivity` claims the scheme, and iOS's `Info.plist` declares
    it.
- **Tested** with the web's fake OpenID provider through to the hand-back (connected,
  unconnected, malformed starts), the redemption (wrong verifier, replay), the API's exchange,
  and the app's state check and S256.
- **Not yet:** a run on a device against a real provider. That needs a configured provider and
  the region's real host.

### D42 — M3 is split in two, and built in slices (**accepted 2026-10-20**)

docs/plan/09's sequencing note, taken: M3 is the riskiest milestone, so it ships as two.
- **M3a, registration:** the family profile, forms, eligibility, applications, waivers,
  decisions and waitlists. No money, no offline.
- **M3b, operations:** attendance with offline sync, messaging, payments and reports.
- **M3a's slices, in order:**
  1. the family profile (D43);
  2. `profile_share`, per-organisation and revocable;
  3. form definitions and the listing's form;
  4. applications (draft, idempotent submit, withdraw) with eligibility;
  5. waivers with e-signature;
  6. decisions, seat claims under `FOR UPDATE`, waitlists and offers.
- **Why:** a usable registration flow reaches providers a month earlier, which is where the
  requirements feedback is. Money and offline sync each carry their own risk, and neither
  should hold up the other.
- **The new module** is `BrightTime.Modules.Enrollment`, with its own `.Contracts`. It may
  reference the Platform, Identity, Directory and Opportunities contracts, and the
  architecture tests hold it to that.

### D43 — The family profile: owned, encrypted, audited (**accepted 2026-10-20**)

M3a's first slice: a household entered once and reused for every application.
- **Ownership:** one profile per account, made by its owner and read or changed by that owner
  only. The check is in `FamilyProfiles`, row by row (D4), on top of RLS's tenant isolation
  and actor guard.
  - A child account can't hold one (`family.child_account`). A guardian's profile lists the
    child instead.
  - Organisations get nothing here. They see a profile only through `profile_share`, which is
    the next slice.
- **What it holds:**
  - The household: size, primary language, and whether it needs an interpreter.
  - Up to 15 members: role, names, date of birth, grade, pronouns, and relationship. A youth
    or child needs a date of birth (the table's own check).
  - Each member's support needs, up to 10. Each says whether programs may see it.
  - Up to 10 contacts, each marked as an emergency contact and/or allowed to pick up.
- **Encryption (D32):**
  - Encrypted under the tenant's data key: names, dates of birth, support details, and
    contacts' names, phones and emails.
  - In the clear: the birth month (for age checks without decrypting, as for accounts),
    preferred name, pronouns and relationship.
  - A contact's phone also gets a blind index. A provider can find a contact by number
    without decrypting every row.
- **Audit:** every read is one `enrollment.family.read` row, and every change is one
  `enrollment.family.changed` row naming the change. Both are written in the same transaction
  as the change.
  - Every endpoint declares `[YouthRecord]`, and the response types are `[YouthData]`, so the
    boot guard holds them to it.
  - A refusal is audited too, as a `deny` row whose reason is the error code.
- **API changes from docs/plan/05:**
  - A member is changed with `PUT`, not `PATCH`. The encrypted fields are rewritten whole, so
    a partial update would only hide that.
  - The members come back inside `GET /family-profile`, with no separate list.
  - Contacts get their own routes: `/family-profile/contacts`.
- **Not yet:**
  - linking a member to their own account (`family_member.user_id`), which comes with
    applications;
  - school and neighbourhood on a member;
  - the app's screens;
  - support needs being seen by an enrolling program.

### D44 — Profile shares name their members, and organisations read them only while live (**accepted 2026-10-20**)

M3a's second slice: "one application serves many programs" without "every provider sees
everything".
- **A schema change:** `profile_share.member_ids uuid[] not null`.
  - The table named the fields shared but not whose. So applying for one child would have
    shared that child's siblings too.
  - A member removed from the profile drops out of every share when it is read; the array
    is not rewritten.
  - Also new:
    - checks on the field vocabulary, on a non-empty member list, and that the expiry is
      after the grant;
    - `ix_profile_share_org_live` for an organisation's inbox.
- **Fields:**
  - `household`;
  - `member_names` (with the role);
  - `member_birth_dates`;
  - `member_grade`;
  - `member_pronouns`;
  - `contacts`;
  - `support_needs`.
- **The family's side** is `GET`, `POST /family-profile/shares` and
  `DELETE /family-profile/shares/{id}`.
  - A grant names an approved organisation, optionally one of its listings, one or more
    members, the fields, and optionally an end date.
  - A second grant to the same organisation and listing replaces the first. The old one is
    revoked, and the history keeps both.
  - At most 50 live shares.
  - The list shows ended shares too, so a family sees who had what.
- **The organisation's side** is `GET /org/{orgId}/family-shares` and
  `GET /org/{orgId}/family-shares/{id}`.
  - **Who may read:** a member of that organisation at staff or above, holding
    `youth_record.read`. `OrganisationScopeHandler` now runs in the API too.
  - **What they see:** only the shared members, and only the shared fields. Everything else
    is null.
  - **When:** a revoked or expired share is `family.share_ended` (403). Another
    organisation's share is `family.share_not_found`.
  - **Audit:** every read is one `enrollment.family_share.read` row, with the organisation as
    `actor_org_id` and the share and fields in the detail. Every refusal is a `deny` row.
- **Support needs are never shown through a share yet.** The table's rule is that only an
  organisation with an active enrolment reads them, and enrolments come in slice 6 (D42).
  - Until then, `support_needs` in a share only records the family's consent.
  - The enrolment will show the needs that are both shared and marked `share_with_providers`.
- **Not yet:**
  - shares made from an application, which come with applications;
  - the provider console's screen;
  - the app's screens.

### D45 — Registration forms: typed questions, fixed once published (**accepted 2026-10-20**)

M3a's third slice: an organisation writes the questions its registration asks, beyond what
the family profile already holds.
- **The schema** (`form_definition.schema_json`) is a typed model, `FormSchema`, checked whole
  before it is stored. Nothing a provider writes is ever run.
  - **Kinds:** `short_text`, `long_text`, `number`, `date`, `yes_no`, `single_choice`,
    `multi_choice`, and `consent` (a statement the family must tick).
  - **Each question:**
    - a key (`^[a-z][a-z0-9_]{0,39}$`, unique on the form), which is what
      `application_answer.question_key` will hold;
    - a label, in English plus any of the other five languages;
    - optional help text;
    - `required`, and `sensitive`.
  - **Limits:** 1 to 60 questions, 2 to 30 choices on a choice question, a length limit only
    on text, a range only on numbers. A consent question is always required.
  - **`sensitive`** marks answers kept out of every report, export and aggregate
    (`application_answer.is_sensitive`). The family is shown the flag too.
  - **Stored canonically** (trimmed, dictionaries in key order), with its SHA-256 in
    `schema_hash`, so equal forms hash equal.
- **Lifecycle:**
  - A form starts as a draft (version 1), which can be edited.
  - Publishing fixes it. An application will record the version it answered, so "what were
    we asked?" has one answer.
  - `revise` makes the next version as a draft holding the same questions, one draft at a
    time.
  - `retire` stops a published version being attached anywhere new, and is refused while a
    listing still uses it.
  - The name is set when the form is made, and stays with it through its versions.
- **Listings:** `PUT` and `DELETE /org/{orgId}/listings/{listingId}/form` attach a published
  form to one of the organisation's own listings, or take it off.
- **Who:** only an organisation's owners and admins (`organisations.edit` at admin role or
  above) manage its forms. Staff run programs; they don't decide what families are asked.
- **Families:** `GET /api/v1/public/listings/{slug}/form` gives the published form in the
  request's language, falling back to English per question, with a 60-second public cache.
  - It sits under `/public/listings/{slug}` (D30), not docs/plan/05's `/listings/{id}/form`,
    so the app reaches a listing and its form the same way.
- **Not audited:** a form definition holds no one's data. Answers will be audited, with
  applications.
- **Not yet:**
  - the console's form builder;
  - forms shared across organisations (`org_id` null, a tenant-wide intake form);
  - pre-filling answers from the family profile.

### D46 — Applications, judged by declarative rules, submitted once (**accepted 2026-10-20**)

M3a's fourth slice: a family applies for one young person to one listing.
- **Eligibility rules** (`eligibility_rule`): a kind with a typed config, hard or advisory.
  They are evaluated here, never by provider code.
  - **This build evaluates three kinds:**
    - `age_at_start` (`min`/`max`, on an optional date, today otherwise);
    - `grade_range`;
    - `neighbourhood_in`.
  - **The other kinds wait for their data:** `school_in` and `district_resident` need a school
    lookup, `prior_enrollment` needs enrolments, and the badge and playlist kinds need M4.
  - **Each outcome** is met, not met, or not known. The verdict is false when a hard rule is
    not met, null when none fails but one can't be decided, and true otherwise. Advisory
    rules never change it.
  - **Organisation side** (owners and admins, as for forms):
    - `GET` and `PUT /org/{orgId}/listings/{id}/eligibility`;
    - `POST …/eligibility/preview`, a dry run against a made-up young person, with the saved
      rules or with rules not yet saved.
  - **Family side:** `GET /public/listings/{slug}/eligibility` shows the rules before
    applying.
  - Family members gain an optional neighbourhood, which must be one of the tenant's. It is
    coarse, never an address.
- **Applications:**
  - **Create:** `POST /applications {listingId, memberId}` needs an `Idempotency-Key`, and
    the same key returns the same draft.
    - The listing must be published and take registrations here (`builtin` or
      `waitlist_only`), and the member must be a young person in the household.
    - One live application per member and listing (the table's own index).
  - **Draft:** pinned to the listing's published form at the time. `PATCH` saves some
    answers at a time, each checked against its question; null clears one.
  - **Submit:**
    - checks every required question is answered and every required consent is ticked;
    - evaluates the rules. A failed hard rule stops it (`application.ineligible`, naming the
      kinds); an undecided one doesn't, and the provider decides;
    - shares the applicant with the organisation for that listing, with the fields the family
      chose (D44). These must include the name, because an organisation can't consider an
      application from no one;
    - stores the verdict and writes the reporting rows. Submitting again returns the same
      application.
  - **Withdraw:** withdraws a submitted application. A draft, never sent, is thrown away.
    The share stays until the family revokes it.
  - **Audit:** every read, change and refusal is audited (`enrollment.application.*`).
- **Sensitive answers are sealed.** Under the tenant's data key, they are stored in the
  snapshot as `{"sealed": …}`.
  - Their `application_answer` rows say only that the question was answered.
  - The original schema stored them in the clear. Reports exclude them anyway, so sealing
    costs reporting nothing.
- **A schema fix:** `waiver_signature.application_id` and `enrollment_id` restrict deletes
  instead of setting null.
  - The table is append-only, and its statement-level trigger refused the cascaded update
    even when no row matched. So no application or enrolment could ever be deleted.
  - Now a signed waiver keeps pointing at what was signed, and an unsigned draft can go.
- **Found, not fixed:** `organisation_vetting_event`, `listing_revision` and
  `moderation_action` are append-only too. Their `on delete cascade` / `set null` references
  make deleting an organisation, a listing or a community report fail the same way. Nothing
  deletes those today; it needs deciding before anything does.
- **Times** the module returns are rounded to the microsecond PostgreSQL keeps, so a value
  returned on write equals the value read back.
- **Not yet:**
  - the organisation's queue and decisions, and seats and waitlists (slice 6);
  - waivers (slice 5);
  - a guardian applying for a child who has their own account;
  - expiring stale drafts.

### D47 — Waivers: signed for the exact text, by age (**accepted 2026-10-21**)

M3a's fifth slice: e-signature for the releases a program needs before a young person joins.
- **The organisation's side** works as forms do (D45). Owners and admins create, edit a
  draft, publish (the text is then fixed), revise into a new version, and retire (refused
  while a listing uses it).
  - The text is Markdown, up to 20,000 characters, stored with `\n` line endings and no
    surrounding space. Its SHA-256 is `body_hash`.
  - A listing can ask for several waivers, each required or optional:
    `PUT` and `DELETE /org/{orgId}/listings/{id}/waivers/{waiverId}`.
- **The family's side:**
  - `GET /applications/{id}/waivers` gives each waiver the listing asks for: its text, its
    hash, and whether this young person has signed that text.
  - `POST /applications/{id}/waivers/{waiverId}/sign {typedName, hash}` signs it.
- **A signature is evidence.** It records:
  - the signer, and their role;
  - the young person;
  - the typed name;
  - the SHA-256 of the text, which the signer sends back so they can sign only the words that
    were published (`waiver.changed` otherwise);
  - when, and hashes of the address and browser it came from (the audit trail's keyed hashes).

  The table is append-only for every role, superuser included. Signing the same text twice
  returns the first signature, and a new version needs a new one.
- **Who signs is decided by age.**
  - For someone under 18, an adult account holding them on its family profile signs, as
    guardian. A youth account can't sign (`waiver.guardian_signs`).
  - Someone 18 or over signs for themselves (`youth_18_plus`). That waits on linking a member
    to their own account, so for now it is refused (`waiver.adult_signs`).
  - `requires_guardian` is kept and shown, and doesn't override age.
  - The guardianship is the family's own statement, as the profile is. It isn't a verified
    guardian link (D31); that comes if the county asks for it.
- **Submitting needs every required waiver signed** in the text it has at that moment
  (`application.waivers_unsigned`, naming them). Optional waivers never block.
- **Not yet:**
  - a drawn signature (`signature_media_id`; media storage is still open);
  - waivers in more than one language: the family signs the text the provider wrote;
  - the organisation's view of who signed (with decisions);
  - re-signing on enrolment.

### D48 — Decisions, seats and waitlists, under a row lock (**accepted 2026-10-21**)

M3a's last slice: an organisation decides its applications, and seats are counted right.
- **Seats:** one `seat_pool` per listing, `default`.
  - Only owners and admins set it: `PUT /org/{orgId}/listings/{id}/seats {capacity,
    waitlistCapacity}`. It can never go below what is already taken (`seats.below_taken`).
  - **Every change takes the pool's row `FOR UPDATE` first,** then moves the enrolment and
    the counters together. Two staff accepting different applicants for the last seat at
    once give it to exactly one; the other gets `seats.full`. The test races them.
  - `ck_seat_pool_taken` turns anything that slips past into a violation, never an oversell.
- **Decisions:** `POST /org/{orgId}/applications/{id}/decide {decision, note}`, and
  `bulk-decide` for up to 100, each reported on its own.
  - `review` moves a submitted application to under review.
  - `accept` takes a seat and makes an active enrolment.
  - `waitlist` takes the next position.
  - `decline` gives back a waitlist place if one is held.

  A decision that doesn't fit the application's state is `decision.not_allowed`.
- **Offers:** `POST /org/{orgId}/listings/{id}/waitlist/offer {count}` offers free seats to
  the front of the waitlist, holding a seat for each.
  - The family answers with `POST /applications/{id}/offer/accept`, which enrols, or
    `/offer/decline`, which gives the seat back.
  - Offers don't expire yet; that needs a job and a deadline the schema doesn't have.
- **Releasing:** a family withdrawing an accepted, offered or waitlisted application gives back
  what it held. Its enrolment row ends with the reason.
- **Statuses:** `declined` is the organisation's no. A family turning down an offer is
  `withdrawn`. `rejected` is left unused.
- **Who:** two permissions are new in code, `applications.view` and `applications.decide`.
  Program staff and provider admins hold them at their own organisation, as docs/plan/04
  has it.
- **What the organisation sees:**
  - submitted applications only, never drafts, oldest first;
  - the eligibility verdict;
  - the answers, sensitive ones unsealed, since the family gave them to this organisation;
  - the applicant's name and birth date only through the family's live share (D44). Revoke
    the share, and the application stays but who it's from goes.

  Every read and decision is audited with the organisation as `actor_org_id`, and refusals
  too, bulk items included.
- **A fix to D46:** a second child's submission to the same listing used to replace the
  family's share, cutting the organisation off from the first child. It now joins the share:
  the members and the fields are the union, which the family can see and narrow.
- **Not yet:**
  - a youth access grant on enrolment, which needs the member linked to an account;
  - offer deadlines;
  - several seat pools per listing (cohorts);
  - notifications to the family on a decision;
  - the console's queue screens.

### D49 — Attendance: rosters, records, offline sync and supersede (**accepted 2026-10-21**)

M3b starts with attendance, the platform's highest-risk dataset (docs/plan/07, T4). It comes
in slices:
1. rosters, records, offline batch sync and corrections, and a family's view (this decision);
2. rotating QR check-in and kiosk mode (`checkin_token`);
3. kiosk devices: enrolment, revocation and remote wipe (`kiosk_device`);
4. the app's offline roster (an encrypted store with a sync queue), and the 72-hour rule.

- **A new module,** `BrightTime.Modules.Attendance`, with its own contracts. It may reference
  the Platform, Identity, Directory, Opportunities and Enrollment contracts.
  - **Two new contracts feed it:**
    - `IListingOccurrences` (Opportunities): the meetings that exist and aren't cancelled;
    - `IEnrolmentQueries` (Enrollment): enrolments, rosters and a family's enrolments.
  - Attendance never reads another module's tables.
- **The roster:** `GET /org/{orgId}/listings/{id}/roster?occurrence=` lists every enrolled
  young person, with that meeting's record if there is one.
  - Each line shows only a display name (first name and last initial), and only where the
    family's live share names the young person.
- **Records:** `POST /org/{orgId}/attendance`. A record is taken for:
  - an active, seated enrolment at the organisation;
  - a meeting that exists and isn't cancelled, starts at most an hour from now, and started at
    most 30 days ago.

  A second record for the same meeting is `attendance.exists`; correct the first instead. The
  staff note is encrypted (`note_enc`).
- **Offline sync:** `POST /org/{orgId}/attendance/batch {deviceId, items}`, up to 500 items.
  Each item gets its own outcome:
  - `applied`;
  - `duplicate`, when `(device_id, client_record_id)` has been seen before. A replay is a
    success and writes nothing;
  - `conflict`, when someone recorded that meeting first. Theirs stands, and the server id is
    returned;
  - `rejected`, with the error code.

  Each batch leaves an `attendance_sync_batch` row with its counts.
- **Concurrency:** an organisation's attendance writes are serialised by a transaction
  advisory lock. Two phones syncing the same meeting can't race past `ux_attendance_live`
  into a 500.
- **Corrections supersede:** `PATCH /org/{orgId}/attendance/{id}` with a reason makes a new
  record, and the old one points at it.
  - The old record steps out of the live index (pointing at itself) before the new one goes
    in, so the immediate foreign key holds.
  - A superseded record can't be corrected again.
  - The reason is in the audit row, since the schema has no column for it.
- **Reading:** `GET /org/{orgId}/attendance?from&to&listingId&history` covers a window of up
  to 31 days, current records only unless history is asked for.
  - Records of an enrolment that ended more than 180 days ago are left out. That is the
    youth-access grace (T4); the grant itself waits on members having accounts.
- **Families:** `GET /me/attendance` shows the current records of everyone on the family's
  profile, never the staff's notes.
- **Who:** three new permissions, held by program staff and provider admins at their own
  organisation: `attendance.record`, `attendance.view_roster` and `attendance.offline_sync`.
  Mentors (assigned) come with M5.
- **Audit:** every read and write is audited with the organisation as `actor_org_id`:
  - `attendance.roster.read`;
  - `attendance.read`;
  - `attendance.recorded`;
  - `attendance.corrected`;
  - `attendance.synced`;
  - `attendance.family_read`.

  Refusals are audited too.
- `StoredNow()` moved to SharedKernel, since both modules round times to PostgreSQL's
  microsecond.
- **Tests:** the seeded staff accounts ran out. `ApiFixture.NewAdultAsync` registers a fresh
  adult through the API, so new tests stop competing for seeded accounts.
- **Not yet:**
  - retention (400 days, then aggregate-and-delete);
  - minutes derived from check-in and check-out;
  - the console's attendance screens.

### D50 — Check-in by QR: badges and kiosks, codes that name nobody (**accepted 2026-10-21**)

M3b's second attendance slice: checking in without anyone typing.
- **A code is 256 random bits,** shown as a QR and stored only as its SHA-256
  (`checkin_token`). It carries no identifier (docs/plan/07): a photographed code names
  nobody, and is spent or stale within minutes.
- **A badge** goes from the family to staff.
  - `POST /me/attendance/badges {enrollmentId}` gives the family's app a code for one of its
    own current enrolments. It lasts two minutes and works once (`youth_badge`).
  - Staff scan it with `POST /org/{orgId}/attendance/scan {token, occurrenceStartsAt}`, which
    records the young person present (method `qr`, checked in now).
  - The code is spent as it is scanned, even if the record is then refused, so a code is
    never tried twice.
- **A kiosk** goes from staff to the family.
  - `POST /org/{orgId}/checkin-tokens {listingId}` gives a staff screen a code for the
    listing. It lasts a minute and serves everyone who scans it in that time
    (`session_kiosk`); the screen asks for a fresh one each minute.
  - A family scans it with `POST /attendance/checkin {token, enrollmentId}`, which checks in
    one of their own young people (method `kiosk`).
  - The meeting is the one under way now, or starting within the hour (`checkin.no_meeting`
    otherwise).
- **Both paths write through D49's checks:** an active, seated enrolment at the organisation, a
  real meeting inside the window, and one live record per meeting. They are audited the same
  way, refusals included.
- **Who:**
  - issuing a kiosk code and scanning a badge need `attendance.record` at the organisation;
  - a family asks for badges and checks in only for its own enrolments.
- **Not yet:**
  - sweeping expired codes (`ix_checkin_token_sweep` is ready for a job);
  - binding kiosk codes to an enrolled kiosk device (`staff_scanner`), which is the next
    slice;
  - check-out by code.

### D51 — Devices: registered to sync, revoked to wipe (**accepted 2026-10-21**)

M3b's third attendance slice: the server side of docs/plan/07's T12, for offline data on staff
phones and kiosks.
- **Registering:** `POST /org/{orgId}/kiosk-devices {deviceId, label, siteId, appVersion}`, by
  anyone holding `attendance.offline_sync` at the organisation.
  - The device id is the app's own random id. Registering again refreshes the label and
    version.
  - An id belongs to one organisation (`device.taken`). A revoked id is never registered
    again (`device.revoked`): a wiped device makes a fresh one.
- **Offline sync needs a registered, unrevoked device.** D49's batch now refuses others with
  `device.unknown` or `device.revoked`, which refuses the whole batch. Each accepted batch
  refreshes the device's `last_seen_at`.
  - So a lost phone, once revoked, can't add records. Idempotent replay already meant it
    couldn't change any.
- **Revoking:** `POST /org/{orgId}/kiosk-devices/{id}/revoke {reason}` sets `revoked_at` and
  `wipe_requested_at`.
  - An admin revokes any of the organisation's devices. A staff member revokes those they
    registered, since a lost phone is reported by whoever lost it.
  - It is audited (`attendance.device_registered` and `attendance.device_revoked`).
- **Contact:** `POST /attendance/devices/contact {deviceId}` says whether to wipe now, and the
  most hours the app may stay offline before refusing to open (72).
  - It needs no sign-in, because a phone whose user has left must still learn to purge. It
    reveals only whether that id is registered and whether to wipe. It is rate-limited like
    the public API.
  - A signed-in member of the device's organisation also refreshes its last-seen time.
- **Listing:** `GET /org/{orgId}/kiosk-devices` shows the organisation's devices to its owners
  and admins.
- **Not yet:**
  - a device signing in as itself, without a staff account (kiosk mode unattended). It needs
    an authentication scheme and a credential the table doesn't hold. Until then a kiosk
    runs under a signed-in staff member;
  - the app's purge and its 72-hour refusal, which come with the offline roster (slice 4).

### D52 — The app's offline roster: sealed on the phone, synced once, wiped on word (**accepted 2026-10-21**)

M3b's fourth attendance slice, and the last: the staff roster in the app, working without a
signal.
- **The screen** (`/attendance`, linked from Account for anyone with `attendance.view_roster`):
  - lists today's meetings at every organisation the person works for. They come from a new
    `GET /org/{orgId}/attendance/meetings`: published listings' meetings, by default from six
    hours ago to eighteen hours ahead;
  - "take roster" brings a meeting onto the phone;
  - marks (present, late, absent, excused) are kept on the phone, with or without a signal;
  - "send now" syncs them.
- **What the phone holds** is docs/plan/06's minimum: the enrolment, the display name (only if
  the family shared it), and the meeting. It never holds a date of birth, support needs or
  contacts.
- **Sealed at rest:** packs, the queue of marks and the problems are AES-256-GCM documents.
  - The key is in the keychain or Keystore (`ISecretStore`); only ciphertext is in the app's
    storage (`IBlobStore`).
  - Each document's name is its associated data. A document that won't open counts as absent.
  - The sealed folder is out of backups: Android's backups are off, and iOS marks the folder
    excluded.
  - **A deviation from docs/plan/06, which named SQLCipher.** A pack and a queue are a few
    kilobytes read and written whole. Sealed documents protect them the same way without a
    native database, and the encryption is tested in the shared library rather than trusted
    to a binding.
- **Sync** is D49's batch under a device id of the roster's own, not the sign-in one, registered
  with each organisation (D51).
  - Every mark has a fresh client id. A batch whose answer was lost is resent safely, since the
    server says `duplicate`. A mark changed before sending is replaced under a new id, so an id
    once sent never carries different words.
  - Applied and duplicate marks leave the queue. Conflicts and refusals become problems, shown
    by name until dismissed.
  - Anything unsent stays. An unregistered organisation prompts the person to set up the phone
    with a label, then sends.
- **Wipe and lock (T12):**
  - **Wipe:** the server can say wipe, on contact or by refusing a batch as revoked. Then the
    key goes first, then every document, and the device takes a new id.
  - **Lock:** without contact for longer than the server's limit (72 hours, as it reports),
    the roster refuses to open. The marks wait; they aren't wiped.
  - **Expiry:** a pack is let go a day after its meeting, unless marks for it still wait.
- **Not yet:**
  - a run on a phone, in airplane mode, against the compose stack. The Android build compiles;
    the iOS build needs the Mac;
  - correcting a conflict from the phone (it's shown; staff correct it on the web or online);
  - the kiosk screens (badge and kiosk codes, D50), which come with the app's QR scanning.

### D53 — Messaging: organisations and families, never a pair with a minor (**accepted 2026-10-21**)

M3b's messaging, first slice: conversations between an organisation and a family, with
docs/plan/07's T1 enforced at every layer. Broadcasts come next (D54); SMS waits on Q9.
- **A new module,** `BrightTime.Modules.Community`, for the `community` schema, with its own
  contracts. It may reference the Platform, Identity, Directory, Opportunities and Enrollment
  contracts.
  - **New contract methods:**
    - `IDirectoryQueries.GetOrganisationMembersAsync`, to find a second adult;
    - `IEnrolmentQueries.FamilyOfAsync`, for the account behind an enrolment or submitted
      application;
    - `IEnrolmentQueries.FamilyOwnersAsync`, for D54.
- **Starting a conversation:** `POST /org/{orgId}/conversations {enrollmentId | applicationId,
  subject, body}`, by holders of the new `messages.send_to_family` (program staff and provider
  admins at their own organisation).
  - It opens a conversation with the account that owns that family's profile.
  - There is still no permission to message a young person alone; docs/plan/04's
    `messages.send_to_youth_1to1` stays a permanent never, with no row to grant.
- **When the family's account is a young person's:**
  - their consent must allow messages from organisations (`messaging.not_messageable`);
  - no contact restriction may keep the staff member away (`messaging.restricted`);
  - an admin of the organisation joins as `org_admin_observer`. With no second adult to add,
    it is refused: `messaging.unsafe_shape` (409; docs/plan/05 said 422, which `ApiProblems`
    has no kind for). The remedy is to ask the programme coordinator to join.
  - The thread tells everyone in it that the organisation reads it (`readByOrganisation`).
- **The database is the guarantee.** `enforce_safe_conversation()` checks every participant
  change at commit. New in this slice, `set_participant_minor()` makes `is_minor` the database's
  answer from the account (youth or child), whatever the write says. Before it, a lying update
  could pass a minor off as an adult and make a pair look like a group.
  - **Integration tests try every route to a pair, and each fails at the database:**
    - the direct insert;
    - removing adults one by one;
    - deleting participants;
    - the guardian and the observer leaving together;
    - declaring the minor an adult;
    - adding a second minor as staff.
  - The fourth route T1 names, a mentor added to a two-person space, waits for spaces.
- **Screening:** an adult's message into a conversation with a minor is checked for an attempt
  to move it off the platform. That means a phone number, an email address, a link, a social
  handle, another messaging app's name, or a request to be contacted privately.
  - A flagged message is held (`state = held`, with the reasons in `screen_result`), never
    silently dropped. Only its sender sees it, marked held, until a moderator decides; the
    moderation queue is a later slice. It errs towards holding.
- **Reading and writing:** `GET /conversations` (with unread counts), `GET /conversations/{id}`
  (which marks it read), and `POST /conversations/{id}/messages`, for participants only.
  - An announcement (`org_broadcast`, D54) takes no replies from families.
  - Every read, send and refusal is audited.
- **Notifications:** a sent message requests a `new_message` notification for every other
  participant except observers, and families can switch these off.
  - The push says only who wrote: "{org} sent you a message", with a link into the app. Never
    what the message says (T13).
- **Not yet:**
  - broadcasts (D54);
  - the moderation queue and releasing held messages;
  - closing a conversation;
  - the app's and the console's message screens;
  - SMS (Q9).

### D54 — Broadcasts: one announcement, no replies, no family named to another (**accepted 2026-10-21**)

M3b's messaging, second slice: telling every family on a listing at once.
- **Sending:** `POST /org/{orgId}/broadcasts {listingId, subject, body}`, by holders of
  `messages.send_to_family` at the listing's organisation.
  - It reaches the owners of the family profiles of the listing's active, enrolled young
    people (`IEnrolmentQueries.FamilyOwnersAsync`). Waitlisted families and applicants aren't
    included.
  - It is one `org_broadcast` conversation. Families read it and can't answer it
    (`messaging.broadcast`).
  - No family sees another: a participant sees the roles in it, never who.
- **Young people are treated as in D53:**
  - one whose consent doesn't allow organisation messages is left out;
  - so is anyone a contact restriction keeps from the sender;
  - with any young person among the recipients, an admin of the organisation observes it.
    Without one, the young people are left out rather than sent to without a second adult of
    the organisation's.

  The answer says how many families it reached and how many young people it left out. With
  nobody left to tell, it is `messaging.no_recipients` (409).
- **It is screened and notified as any message.** With a young person in it, the text is
  screened for contact exchange and held if flagged; then no one but the sender sees it. Each
  recipient gets the same push as for a message, "{org} sent you a message".
- **Not yet:**
  - broadcasts to waitlisted families or applicants;
  - scheduling a broadcast;
  - email as well as push for announcements;
  - SMS (Q9).

### D55 — Fees, sliding scales and payments, with no card and no income kept (**accepted 2026-10-21**)

M3b's payments, first slice: everything that doesn't depend on which provider Q6 picks. The
provider gateway and its webhooks come in D56.
- **Fees** (`fee_schedule`): `GET` and `PUT /org/{orgId}/listings/{id}/fees`, by the
  organisation's owners and admins.
  - Up to 10 fees per listing, exactly one the default. Each has an amount up to $100,000 and a
    cadence (`one_time`, `weekly`, `monthly`, `per_session`, `seasonal`).
  - A fee has up to 10 sliding-scale tiers, none dearer than the fee, each by household size
    (1 to 30) and an income band label.
  - A fee that a payment refers to can be changed in place (by its id) but not dropped
    (`fees.in_use`). The payment keeps its own amount.
- **No income is kept.** A tier names a band; the family picks the tier it fits when it pays,
  and only the amount is recorded. Household size, which the profile already holds, decides
  which tiers are offered: `GET /applications/{id}/fees` gives the listing's fees with only the
  tiers that household fits.
- **Paying:** `POST /payments/intents {applicationId | enrollmentId, feeScheduleId, tierId}`,
  with an `Idempotency-Key`.
  - Only the adult who owns the family profile pays (docs/plan/04: `payments.initiate` is
    18+), for an accepted or offered application or an active enrolment.
  - The tier must fit the household. While a payment for the same place is open, asking again
    returns it rather than a second one.
  - It goes through `IPaymentGateway`. The provider's client secret or hosted page comes back
    once, for the provider's own element, and isn't kept. No card data is ever held (T20).
- **The manual gateway** is the default, and the only one until Q6: cash, a cheque, a transfer
  the organisation takes itself. The intent waits as `requires_action` until an admin records
  it received (`POST /org/{orgId}/payments/{id}/received`). That works only for manual
  payments; a provider reports its own.
- **Waiving:** `POST /org/{orgId}/payments/{id}/waive {reason}`, with the reason required (the
  schema's own check). Recording and waiving are audited.
  - Both need the new `payments.waive`, which provider admins hold at their own organisation.
    The routes are under `/org/{orgId}`, not docs/plan/05's `/payments/intents/{id}/waive`, so
    the organisation is in the route.
- `GET /org/{orgId}/listings/{id}/payments` lists a listing's payments for its admins.
- **Not yet:**
  - the provider gateway (Stripe, if Q6 confirms) and signature-verified, idempotent webhooks
    (D56);
  - refunds;
  - fees by cadence over time (each payment is one charge);
  - the app's and the console's payment screens.

### D56 — Stripe, believed only by signature and applied by the worker (**accepted 2026-10-21**)

Q6 is answered: Stripe. This is the provider gateway D55 left out.
- **The gateway** (`StripePaymentGateway`) calls Stripe's HTTP API directly, with no SDK.
  - It makes a payment intent in cents with `automatic_payment_methods`, and pins the API
    version (`2024-06-20`), so Stripe changing its default changes nothing here.
  - The family's `Idempotency-Key` goes to Stripe, scoped to the tenant and the adult, because
    Stripe's keys span the whole account. A retried request makes no second charge.
  - The intent's client secret comes back for Stripe's own card element, so the card never
    reaches us (T20, SAQ-A). It isn't kept. When the family asks again while the payment is
    open, the secret is fetched from Stripe again.
  - Stripe's statuses map to ours. `requires_payment_method`, `requires_confirmation` and
    `requires_action` become `requires_action`; `processing` and `requires_capture` become
    `processing`; `succeeded` and `canceled` map to themselves.
- **Configuration:** `Payments:Stripe:SecretKey` and `Payments:Stripe:WebhookSecret`, both from
  the secret store. Stripe is the gateway only with both; otherwise it stays manual, because
  without the webhook secret nothing could confirm a payment.
- **Failures:** a refusal, or no answer within 30 seconds, is `payments.provider` (503), and
  no payment is kept.
  - Logs carry only Stripe's error code (for example `card_declined`), never its message.
  - Payments made earlier through another provider keep that provider. Only the manual gateway
    can mark one received.
- **Webhooks:** `POST /api/v1/webhooks/payments/stripe`, anonymous, on the tenant's own host.
  - It is believed only with a valid `Stripe-Signature`: an HMAC-SHA256 of
    `{timestamp}.{body}`, compared in fixed time, at most 5 minutes old so a captured callback
    can't be replayed.
  - A second `v1` signature is accepted while a secret is rolled.
  - Another provider's path is a 404 (`payments.webhook_provider`). A bad, missing or stale
    signature is a 400 (`payments.webhook_signature`). Bodies over 256 KB are refused.
  - A genuine event about nothing a payment changes gets a 200 and is ignored.
  - The route isn't rate-limited by address. Every callback comes from Stripe's few addresses,
    and a forged one costs only an HMAC.
- **Applied by the worker, not the request.** The actor guard on `payment_intent` refuses a
  write with no one signed in, and a callback has no one. So the verified event is queued as an
  `enrollment.payment_event` job carrying only the provider's reference and the status. The
  jobs host applies it under the tenant policy.
  - The job's key is the event id, so a redelivery that arrives while one is waiting
    collapses into it.
  - The status only moves forward, so redelivery and Stripe's arrival order don't matter:
    - `succeeded` applies from any open status, and from `failed`;
    - `processing` applies from `created` or `requires_action`;
    - `requires_action` applies from `created` or `processing` (a debit that bounced asks
      for another way to pay);
    - `failed` and `cancelled` apply from any open status;
    - `refunded` applies only from `succeeded`.
  - A late event never undoes a payment. A waived or refunded payment is left as it is.
  - A reference no payment in the tenant has is ignored.
- **Events read:**
  - `payment_intent.succeeded`, `.processing`, `.requires_action` and `.canceled`;
  - `.payment_failed`, which stays `requires_action`, because Stripe keeps the intent for
    another card;
  - `charge.refunded` when the charge is fully refunded.
- **For you to look at:**
  - A payment that succeeds after an admin waived it is logged as a warning (event 5602), not
    changed: money was taken, and someone has to refund it or correct the record.
  - Stripe Connect is not used. One Stripe account takes every organisation's fees. If
    organisations must be paid out directly, that is Connect, and a decision of its own.
- **Not yet:**
  - refunds started here (the gateway can, but no route asks it to; a refund made in Stripe's
    dashboard is reported back);
  - partial refunds;
  - the app's and the console's card screens (Stripe's element with the client secret).

### D57 — Provider reports, made on request and never stored (**accepted 2026-10-21**)

M3b's reports, first slice. docs/plan/09 names the provider reports (roster, attendance,
participation), so they are built now. The funder packet waits on Q10.
- **Three reports**, as PDF (QuestPDF), Excel (ClosedXML) or CSV:
  - **Roster**, for one listing: each young person enrolled now, the date they enrolled, and how
    many meetings they attended out of those recorded.
  - **Attendance**, for one listing over up to 31 days: each young person against each meeting
    (P, A, L, E, LE, ?), with a legend. It includes anyone whose enrolment ended within the
    180-day grace period (D49).
  - **Participation**, for the organisation over up to a year. It shows meetings, young people,
    attendances, records and the attendance rate by activity, plus young people by age band.
    It only counts.
- **Names follow the share.** A name appears only where the family's live share gives it;
  otherwise the row says "Name not shared". Staff notes are never included.
- **Small counts are hidden in participation**, the report an organisation hands to a funder.
  - `SmallCells` applies `analytics.suppress()`'s rule: zero is shown, and 1 to k−1 is hidden.
  - k is the larger of the tenant's participation and attendance thresholds
    (`analytics.min_cell`, at least 5, default 10).
  - Complementary suppression is on: a line with a shown total and one hidden figure loses its
    smallest other figure too.
  - Hidden figures show as "<10", and a note says how many were hidden and why (docs/plan/05's
    envelope).
  - A young person in two activities counts once in the totals. Age bands come from the month of
    birth, through a new `IEnrolmentQueries.FactsAsync` that carries no name or date of birth.
- **Made on request, never stored.** There is no object storage yet, and a stored roster is one
  more copy of children's names.
  - `POST /api/v1/org/{orgId}/reports/runs {reportKey, listingId?, from?, to?, format}` renders
    the report in the request and returns the file with `Cache-Control: no-store`.
  - Every run is a row in `analytics.report_run` (state `available`, no `media_id`, its row count
    and hidden-figure count).
  - Every run is audited (`reports.provider.*`) with the enrolments a named report covered.
    Refusals are audited too.
  - `GET /org/{orgId}/reports/catalogue` lists what the caller may run.
  - docs/plan/05's asynchronous `GET /reports/runs/{id}` waits for object storage and the funder
    packet.
- **Who:** a new `reports.run_provider` permission, which program staff and provider admins hold
  at their own organisation (docs/plan/04). Roster and attendance also need
  `attendance.view_roster`, so a role given only reports would see only counts.
- **Rendering** lives in a new `BrightTime.Reporting` project. It works in memory and writes
  nothing to disk.
  - Wording comes from the catalogues in the reader's language, and Arabic reads right to left.
  - CSV is UTF-8 with a byte-order mark, and a cell that would run as a formula is defused with
    an apostrophe.
  - An Excel cell is a number only in a numeric column; anything else is text.
- **For you to look at:**
  - QuestPDF's Community licence is free only under US$1M annual revenue. `Reports:QuestPdfLicence`
    sets the deployment's licence (`Community` by default). A county deployment may need
    Professional, or a different renderer.
  - Fonts: names in Bengali, Chinese or Arabic need fonts in the container image. Until fonts
    are bundled, a missing glyph falls back rather than failing the report.
- **Not yet:**
  - the funder packet (Q10);
  - demographics beyond age band;
  - the console's report screen;
  - scheduled or emailed reports.

### D58 — The provider console runs M3 on the same modules, starting with Reports (**accepted 2026-10-22**)

Every M3 provider feature so far is API-only: applications, rosters, attendance, fees, payments
and reports. docs/plan/06 puts them in the provider console. This starts that work.
- **The console runs the same modules the API does.** The web host now registers Enrollment and
  Attendance (`AddBrightTimeRegistration`).
  - It uses the same login (`brighttime_app`), the tenant's RLS, the actor guard, and family data
    decrypted under the tenant's data key (D32).
  - A console page is one more caller of the same services, not a second implementation. Only
    with a database, as every console page is.
- **One report runner for both hosts.** The checks, wording and rendering moved out of the API
  into `ProviderReportRunner` (`BrightTime.Reporting`), which the API and the console both call.
  - Each host still does its own authorisation and audits its own refusals.
  - Periods are normalised to UTC in the module. A period sent with a local offset (the console's
    days, or an API client's) used to fail in Npgsql.
- **The Reports page:** `/provider/orgs/{orgId}/reports`, a new Reports tab for those holding
  `reports.run_provider`.
  - Each report the caller may run is a form: an activity where one is needed, a period as days
    in the tenant's zone, and a file type.
  - It posts to `POST /provider/orgs/{orgId}/reports/download`, an endpoint, because a page can't
    answer with a file.
  - The endpoint checks antiforgery and the same permissions as the API, then returns the file
    with `Cache-Control: no-store`. A bad request goes back to the page with the reason.
  - The page reminds staff that the file isn't kept here, and that some reports name young
    people.
- **Next, in this order:**
  1. applications (queue, decide, bulk decide, waitlist offers);
  2. rosters and attendance with correction history;
  3. fees and payments (waive, mark received);
  4. registration forms, eligibility and waivers;
  5. messaging.

### D59 — Applications in the provider console (**accepted 2026-10-22**)

The first screen on D58's list. It calls D48's `Decisions` service unchanged.
- **Three pages** under a new Applications tab, shown to holders of `applications.view`:
  - `/provider/orgs/{orgId}/applications` lists the organisation's activities, drafts left out.
    It reads no application, so it audits nothing.
  - `/provider/orgs/{orgId}/listings/{listingId}/applications` shows an activity's queue,
    filterable by status.
    - Each row shows the applicant's name only where the family's live share gives it (otherwise
      "Name not shared"), the status, the date applied, the eligibility verdict and the waitlist
      place.
    - Places taken and the waitlist sit above the queue. Owners and admins set places there
      (`orgs.edit`, as the API's seats route).
    - With `applications.decide`, staff tick applications and decide them together, and offer
      freed places to the waitlist.
  - `/provider/orgs/{orgId}/applications/{id}` shows one application:
    - what the share allows (name, and birth date only if shared);
    - each eligibility rule (must be met or advice only) and whether it is met;
    - the answers, worded with the form's own labels and choices, sensitive ones marked;
    - the decision and its note.
    - With `applications.decide`, the page has a form to accept, waitlist, decline or mark as being
      reviewed, with a note.
- **Bulk decisions say what they left.** Each application is decided on its own merits (D48). The
  page reports how many were decided, and names each one left as it was with the reason (no
  place left, already decided). Each refusal is audited, as the API's bulk route does.
- **Audit:** the queue and application pages declare `[YouthRecord]`. The `Decisions` service
  writes the reads and decisions; the pages audit their own refusals (another organisation's staff,
  a decision refused).
- **Found while building:** a waitlisting keeps its note but sets no decided date, so the note
  has its own row rather than hanging off the date.
- **Not yet:** paging past 500 applications, sorting, and the family's side in the console.
  Families use the app.

### D60 — Rosters and attendance in the provider console (**accepted 2026-10-22**)

The second screen on D58's list. It calls D49's `AttendanceRecords` service unchanged.
- **The week:** `/provider/orgs/{orgId}/attendance` sits under a new Attendance tab for holders of
  `attendance.view_roster`.
  - It shows a week of the organisation's meetings by day, in the tenant's zone, with previous and
    next links. Each meeting links to its roster.
  - It names nobody, so it audits nothing.
- **The roster:** `/provider/orgs/{orgId}/listings/{listingId}/roster?at=…` shows each enrolled
  young person: a name only where the family's share gives it, the current mark and the check-in
  time.
  - With no meeting named, it opens the latest one that has started (or starts within the hour)
    this past week, else the next, else says there's none.
- **Marking and correcting,** with `attendance.record`, in one form for the whole roster:
  - an unmarked young person given a mark gets a new record;
  - a changed mark becomes a correction, which supersedes the old record and keeps it (D49);
  - a correction needs a reason, kept in the audit row, and carries over the old record's times,
    minutes and note, so only the mark changes;
  - rows stand on their own: a refused row (a meeting not started, more than 30 days old, an
    enrolment ended) says why next to the name, and the rest are saved.
- **Correction history:** the roster lists each corrected mark with what it was and when.
- **Audit:** the service audits reads, marks and corrections; the roster page declares
  `[YouthRecord]` and audits its own refusals.
- **Not yet:**
  - the QR scanner and kiosk mode in the console (D50's codes work from the app);
  - minutes, check-out and notes in the form;
  - showing a correction's reason, which only the audit trail holds.

### D61 — Fees and payments in the provider console (**accepted 2026-10-22**)

The third screen on D58's list. It calls D55's `FeeSchedules` and `PaymentIntents`.
- **Who:** a new Fees and payments tab for owners and admins, the same people the API lets manage
  them.
  - `/provider/orgs/{orgId}/payments` lists the activities, each with links to its fees and its
    payments.
  - The fees page needs `orgs.edit` as admin, as the API's fees route does. The payments page
    needs `payments.waive` as admin.
- **Fees:** `/provider/orgs/{orgId}/listings/{listingId}/fees`.
  - Each change is its own small form: add a fee, edit one, remove one, add a price level, remove
    one. The page sends the whole set to `FeeSchedules`, which checks it as before.
  - Amounts are typed as dollars ("1,200", "$12.50"). Exactly one fee stays the default: the one
    just made default, else the one already default, else the first.
  - Price levels name a household size and an optional income band. The page says plainly that
    families choose their own level and nobody is asked their income.
  - A fee a payment uses can't be removed (`fees.in_use`); the page says so.
- **Payments:** `/provider/orgs/{orgId}/listings/{listingId}/payments` shows who each payment is
  for, the amount, the status, in person or online, and when it started.
  - Names come from the applications queue, so only as the family shares them, and audited as
    that read is.
  - An open payment can be waived with a reason. One made in person can be marked received.
  - The page reminds admins that card details never pass through the platform.
- **A bug found here, fixed in the module:** changing a fee in place dropped its default flag.
  - `SetAsync` cleared every kept fee's default flag in bulk, but the fees were loaded with change
    tracking. EF then saw no change when the default was set back, and wrote nothing.
  - They now load untracked. The API test checks the flag survives.
- **Not yet:** refunds (D56), payments by date or status across activities, and editing a price
  level in place (remove it and add it again).

### D62 — The form builder in the provider console (**accepted 2026-10-22**)

The first part of D58's fourth item; eligibility rules and waivers follow. It calls D45's
`FormDefinitions` unchanged.
- **Who:** owners and admins (`orgs.edit` as admin, as the API's form routes), under a new Forms
  tab.
- **The forms page:** `/provider/orgs/{orgId}/forms` lists every version with its status and
  question count. A new form starts with a name and its first question, since a form needs one.
- **The editor:** `/provider/orgs/{orgId}/forms/{id}` shows one version.
  - A draft's questions change one small form at a time: add, edit, move up, remove.
  - A published version shows its questions read-only. It can be revised (the next version opens
    as a draft holding the same questions) or retired, which is refused while a listing uses it.
  - It can be attached to any of the organisation's listings, replacing whatever form that listing
    asked for, and detached again.
- **Providers write words, not keys.**
  - A question's key comes from its English label: lower-case ASCII, accents dropped, at most 40,
    numbered if taken. A label with no Latin letters, or one starting with a digit, gets `q`.
  - Choices are one per line, and each gets a key the same way.
  - Editing keeps the question's key, and the key of every choice whose English is unchanged, so
    answers already given keep their meaning. FormSchema still checks everything.
- **Other languages:** a question's label can be written in each of the other five languages,
  under a collapsed section. Help and choices are English only here; the API takes them all.
- **Sensitive questions** are marked in the builder. The page says what that means: never in
  reports, exports or ranking (T16).
- **Not yet:**
  - translating help text and choices in the console;
  - a preview of the form as a family sees it;
  - eligibility rules and waivers (next).

### D63 — Eligibility rules and waivers in the provider console (**accepted 2026-10-22**)

The rest of D58's fourth item. It calls D46's `EligibilityRules` and D47's `Waivers` unchanged.
Both are under the Forms tab, for owners and admins (`orgs.edit` as admin, as the API's routes).
- **Eligibility:** `/provider/orgs/{orgId}/listings/{listingId}/eligibility`, linked for each
  activity from the forms page.
  - The rules are written out in words: "Age at the start: 9 to 12 (on 1 Jul 2027)", or a list of
    neighbourhoods. Each is marked must be met or advice only, and can be removed.
  - A rule is added by kind: an age or grade range (with the date an age is taken on), or
    neighbourhoods chosen from the tenant's own. The service checks it; a backwards range comes
    back as "Rule 3: …".
  - **Try the rules:** a made-up date of birth, grade and neighbourhood run through the current
    rules (`PreviewAsync`). It shows the verdict and each rule's outcome, saves nothing and reads
    nobody real.
- **Waivers:** `/provider/orgs/{orgId}/waivers` lists every version, and a new waiver is written
  as a draft: a title, Markdown text, and whether a parent or guardian signs for anyone under 18.
  - `/provider/orgs/{orgId}/waivers/{id}` edits a draft's text.
  - A published version shows its text rendered and locked, because families sign that exact
    text and its hash.
  - A version can be published, revised into a new draft, or retired (refused while a listing asks
    for it). It can be asked for on any of the organisation's listings, as required or optional,
    and taken off again.
  - The page counts signatures but shows nobody's.
- **Not yet:** editing a rule in place (remove it and add it again), and who signed a waiver,
  which the organisation sees on each application.

### D64 — Messaging in the provider console (**accepted 2026-10-22**)

The last of D58's list. It calls D53 and D54's `Conversations` unchanged, so every safety rule is
the module's:
- no adult alone with a minor, so an admin observer is added or the conversation is refused;
- consent and contact restrictions are respected;
- an adult's message to a minor is screened, and held if it tries to move the conversation
  elsewhere.

The console host now registers the Community module and `IIdentityQueries`, which decides who may
be messaged.
- **Who:** holders of `messages.send_to_family` (program staff and provider admins), under a new
  Messages tab.
- **Messages:** `/provider/orgs/{orgId}/messages` lists the conversations this person is in for the
  organisation, newest first.
  - Each shows its subject, whether it is a conversation or an announcement, unread messages, and
    whether a young person is in it.
  - A conversation is opened from an application's page or a roster row ("Message the family"),
    which bring the application or enrolment along.
  - An announcement goes to every family with a child enrolled in a published activity. The page
    then says how many families it reached and how many young people it left out, and why (no
    consent, or no admin to read along).
- **A conversation:** `/provider/orgs/{orgId}/messages/{id}`, only for someone in it and only the
  organisation's own.
  - It names who is in it. When a young person is, it says an admin of the organisation reads it
    too, as everyone in it is told.
  - A message held for a moderator shows only to its sender, marked so.
  - Staff reply, announcements included.
- **Audit:** the module audits every read and send; the pages declare `[YouthRecord]`.
- **Not yet:** an organisation-wide inbox for admins of conversations they aren't in, closing a
  conversation, and SMS (Q9).

### D65 — M4 begins: participation from attendance, and the young person's portfolio (**accepted 2026-10-22**)

M4's first slice, in a new Learning module. It may reference the contracts of Platform,
Identity, Directory, Opportunities, Enrollment and Attendance (docs/plan/01's DAG), and the
architecture test now holds it to that.
- **A family member linked to their own account.** Until now nothing set
  `family_member.user_id`, so no enrolment ever belonged to a young person's account, and a
  portfolio would have stayed empty.
  - `PUT /family-profile/members/{id}/account {userId}` links a youth or child member to the
    owner's own account or to one they are a verified guardian of. `null` unlinks.
  - Nobody else's child can be claimed (`family.link_forbidden`), and an adult member can't be
    linked (`family.link_role`).
  - The member's enrolments follow (`enrollment.youth_user_id`), and each publishes
    `EnrolmentAccountChanged`.
- **Participation from attendance.**
  - Attendance publishes `AttendanceChanged(enrollmentId)` on every write: a record, a check-in,
    a sync and a correction.
  - The worker's `ParticipationProjector` rebuilds that enrolment's `participation_record` whole
    from its current records, so a correction, a replayed sync or a redelivered message leaves the
    same row.
  - Sessions are those marked present, late or left early. Hours are the minutes recorded where
    staff recorded them, and the meeting's length otherwise.
  - The title and organisation are copied, so the record outlives the listing.
  - No linked account, or no session attended, means no record, and unlinking takes it away.
  - New contracts: `IAttendanceQueries` (current records only: no notes, devices or recorders);
    `EnrolmentFacts.YouthUserId`; `IEnrolmentQueries.SurnamesOfAsync`.
- **The portfolio is the young person's.**
  - `GET` and `PUT /me/portfolio`; `POST /me/portfolio/participation/{id}/hide` and `/show`.
  - Private until they choose otherwise. They can hide any record, which leaves their total and
    any shown page. Nothing is deleted.
  - Only `private`, `link_only` and `public` are offered. The schema's `mentors` and `org` wait
    for M5 and M6 to give them meaning.
- **Showing it.** `link_only` or `public` needs:
  - the showcase capability, so nobody under 13 (`portfolio.showcase`);
  - a link name of 3 to 40 lower-case letters, digits and hyphens, unique in the tenant;
  - a display name without the young person's family name, read from the household members
    linked to the account. The schema leaves this rule to the application.
- **The page anyone with the link sees.** `GET /public/portfolios/{slug}` is anonymous and
  rate-limited, and returns the display name, headline, bio, hours and unhidden records. It never
  returns an account, an enrolment or a legal name.
  - A `link_only` page is sent with `X-Robots-Tag: noindex`.
  - Participation sits behind the actor guard, so the page reads it through
    `learning.public_participation(tenant, slug)`. That is a security-definer function owned by
    the migrator, which itself checks the tenant, the link name and that the owner chose to show
    the portfolio, and returns only unhidden records. The app role has execute on it and nothing
    more.
  - Every read and change is audited, public reads included.
- **Not yet:**
  - goals, skills and projects with staff approval;
  - self-reported and provider-entered hours;
  - a guardian's view of a child's portfolio;
  - the portfolio in the app;
  - exports, which come with badges.

### D66 — Open Badges: OB 3.0 credentials and OB 2.0 hosted assertions (**accepted 2026-10-22**)

M4's second slice, and D3 as confirmed: every badge is both an OB 3.0 credential and an OB 2.0
hosted assertion. Two departures from D3's recommendation, both forced by the specification or
the data:
- **RS256, not Ed25519.** OB 3.0's VC-JWT proof requires RS256 as the algorithm every verifier
  must accept; EdDSA is optional and several verifiers don't take it. Keys are RSA (2048 bits or
  more) and the schema now allows `RS256` (`ck_issuer_key_alg`).
- **One DID per organisation, not per tenant host.** The issuer is the organisation that ran the
  programme, not the county's platform, so a badge says who vouched for it. The DID is
  `did:web:{host}:api:v1:public:issuers:{org}`, which resolves to
  `/api/v1/public/issuers/{org}/did.json` on the tenant's own host. No `/.well-known` rule in the
  proxy, and an organisation's DID never changes when it is renamed.

What is built:
- **Keys in the vault.** `IKeyVault` gains `SignAsync` as RS256 and `GetPublicJwkAsync`.
  `ConfiguredKeyVault` reads a PEM from `Security:SigningKeys:{ref}`, or
  `Security:SigningKeys:default` for a small install that wants one key; in Development it makes
  one up per process, and anywhere else a missing key is an error. Each organisation's reference
  is `badge-issuer-{org}`. Only the public JWK and the reference are stored.
- **Rotation is the vault's.** Each award checks the vault's key against the active
  `issuer_key` by its RFC 7638 thumbprint (which is also its key id). A different key retires the
  old one and becomes active; a key seen before is reactivated. Every key not marked compromised
  stays in the DID document, so credentials signed before a rotation still verify.
- **Badges an organisation defines.** `GET`, `POST /org/{org}/badge-classes`,
  `PUT .../{id}` while a draft, `POST .../{id}/publish` and `/retire`. Criteria must say what
  earns it (more than 20 characters). A published badge never changes: what was awarded is what
  it says. The organisation becomes an issuer the first time it defines one.
- **Awarding.** `POST /org/{org}/badge-classes/{id}/awards {enrollmentId, narrative}` to a young
  person enrolled with the organisation whose family has linked them to their own account (D65).
  - Once: a second award of the same badge waits until the first is revoked
    (`badges.already_awarded`). That also makes a retried request safe, so there is no
    Idempotency-Key, unlike the plan's route.
  - The credential's recipient is a salted SHA-256 of `urn:uuid:{account}` (`identityType`
    `identifier`), never a name or an address. The verification name is 128 random bits.
  - The OB 3.0 `OpenBadgeCredential` (VC 2.0 contexts, `validFrom`, `validUntil` when the badge
    expires, `1EdTechRevocationList` status, `1EdTechJsonSchemaValidator2019` schema) is signed
    as a compact JWT, `kid` naming the DID's key; the JSON and the JWT are both stored.
  - `badge_assertion.enrollment_id` (new) records the enrolment, so the organisation's list of
    awards names a young person only as the family's share does.
- **Revoking.** `POST /org/{org}/badge-assertions/{id}/revoke {reason}`, by an admin. Verifiers
  see it at once (`no-store`). The young person keeps the record, marked revoked.
- **Who may.** `badges.define` and `badges.revoke` need an organisation admin; `badges.issue`
  (programme staff have it) needs staff. Reading a badge's awards is a youth-record read and
  audited, as are every award, revocation and change.
- **The young person's.** `GET /me/badges`: each badge with its JWT, to take anywhere.
- **For anyone, anonymous and rate-limited.** None of it names the young person.
  - `/public/issuers/{org}/did.json` (the DID document, `JsonWebKey2020`), `/ob2` (the OB 2.0
    Issuer) and `/revocations`.
  - `/public/badges/classes/{id}` (the Achievement), `/ob2` (the BadgeClass) and `/image.svg`
    (a generated image: the badge's initials on a ring). Drafts aren't public.
  - `/public/badges/{slug}`: valid, expired or revoked, with the credential and its JWT, sent with
    `noindex`. `/public/badges/{slug}/ob2`: the hosted assertion, or `410 Gone` with
    `revoked: true` and the reason, as OB 2.0 asks.
  - `badge_assertion` is outside the actor guard, as its schema comment intends: the public
    routes read it in the tenant without an actor, and return only what the credential carries.
- **Not yet:**
  - the console screens for badges, and badges in the app;
  - images an organisation uploads (media storage is still open);
  - the plan's `issuer-keys` routes: rotation happens in the vault, and marking a key
    compromised is a database change for now;
  - checking a credential with 1EdTech's validator by hand, which can't run in CI;
  - badges from playlists, and portfolio exports (`json_ob3`, CLR 2.0).

### D67 — Playlists: steps, progress, review, a completion badge, and listings it unlocks (**accepted 2026-10-25**)

M4's third slice, and the rest of its acceptance criterion: *completing a playlist issues the
badge and unlocks a gated listing*.
- **An organisation writes a playlist** (`playlists.author`: programme staff and provider admins,
  staff role or above).
  - A draft has a title, a description, whether its steps go in order, an age range and estimated
    hours (both shown, not enforced), an optional **completion badge** (one of the organisation's
    own published badges), and an optional **badge needed to start it**.
  - `PUT …/steps` replaces the whole ordered list while it's a draft.
  - **Publishing** needs at least one required step. A published playlist never changes, because
    the progress of everyone on it refers to its steps; **archiving** stops new starts, and anyone
    already on it carries on.
- **Steps, four kinds of the schema's six:**
  - *attend a listing*: done once the young person has a participation record for that listing
    (D65);
  - *an activity elsewhere*: a link;
  - *a reflection*: written in 20 to 2,000 characters;
  - *a check-in with staff*: always reviewed.

  Any step can be marked for review. `upload_artifact` waits on media storage, and `quiz` on a
  design for quizzes; both are refused.
- **The young person's playlist.**
  - `POST /playlists/{id}/enroll` starts it. It needs the account's own sign-up capability, so
    nobody under 13, and the badge the playlist asks for, if any (`learning.unlock_rule`, kind
    `playlist`).
  - `PUT /me/playlists/{id}/steps/{stepId}` marks a step done. A step needing review is
    *submitted*; any other is *completed*.
  - In an ordered playlist, a step waits until every required step before it is completed.
  - Steps can't be undone; a reviewer's "needs rework" reopens one.
- **Review.** Staff with `playlists.review_steps` see the steps waiting for review, named by the
  young person's portfolio display name (D65) and nothing else. They approve a step, or send it
  back with a note. Every read and decision is audited.
- **Completion.** When every required step is completed (and at least `required_step_count`
  steps, where set), the playlist is complete. The completion badge is then awarded, signed and
  verifiable as any other (D66), with `source_playlist_enrollment_id` set and the organisation as
  issuer. A young person who already holds that badge isn't given a second.
- **Gating a listing.** Eligibility gains two of its reserved kinds: `badge_required` (holds an
  unrevoked badge of a class) and `playlist_completed`. Enrollment sits below Learning in the module
  order, so it can't ask Learning. Instead it defines the question as `IAchievementQueries` in its
  contracts, and Learning answers it; the Web and Api hosts register Learning's answer.
  - An applicant is judged by the account their household member is linked to (D65). A member with
    no linked account holds nothing, so a hard badge rule isn't met.
  - `learning.unlock_rule` is used only for playlists that need a badge. A listing is gated by its
    eligibility rules, which families already see before applying, and which submission already
    enforces.
- **Not yet:**
  - the console screens for playlists, and adding the new rule kinds from the console's
    eligibility page (the API takes them; the console shows them);
  - playlists in the app;
  - evidence uploads and quizzes;
  - completing an *attend a listing* step automatically when attendance arrives;
  - mentors as reviewers (M6).

### D68 — Portfolio exports: a printable PDF, the badges as OB 3.0, and a CLR 2.0 signed by the county (**accepted 2026-10-25**)

M4's last item. `POST /me/portfolio/export {format}` gives the young person a file, made when
asked and not kept, as reports are (D57). Media storage is still open, so nothing waits in a
queue. Each export is recorded in `learning.portfolio_export` (format and time, no file) and
audited.
- **What goes in.** The young person's own records:
  - participation they haven't hidden, with the display name, headline and bio they chose
    (D65);
  - every badge they hold that hasn't been revoked.
  Hidden records stay out, as they do from a shown portfolio. Their legal name never appears.
- **`pdf`**: a printable portfolio in their language, laid out by the report renderer (D57). It
  lists the activities (organisation, dates, sessions, hours) and the badges (issuer, date, and
  the link where anyone can check each one).
- **`json_ob3`**: their badges as OB 3.0 credentials. For each: the name, issuer and verification
  link, the credential, and its signed JWT, the form wallets and other platforms import.
- **`clr2`**: a Comprehensive Learner Record 2.0, a `ClrCredential` signed RS256 as a VC-JWT.
  - **Inside it:** the CLR, VC 2.0 and OB 3.0 contexts, and a `ClrSubject` identified only by
    the salted hash its badges use. Its `verifiableCredential` list holds the badges' own JWTs,
    which CLR 2.0 nests as compact JWS strings. Each activity becomes an `Achievement` of type
    `CoCurricular`, carrying its sessions and hours.
  - **Partial.** `partial` is true when they have hidden any record.
  - **At least one badge.** CLR 2.0 requires one verifiable credential, so a young person with
    none is told so (`portfolio.nothing_to_export`).
- **The CLR's issuer is the county's site, not an organisation.** It vouches for the record as a
  whole; each badge inside still carries its own organisation's signature.
  - It is an issuer profile with no organisation, under
    `did:web:{host}:api:v1:public:issuers:{tenant}`, so its DID document is served by the same
    route as the organisations' (D66).
  - Its key reference is `clr-issuer-{tenant}`, which `Security:SigningKeys:default` serves
    unless a key of its own is set.
- **Not yet:** a guardian's export of a child's portfolio; the `zip` format; projects, skills and
  goals, which aren't built.

### D69 — Goals, skills and projects with staff approval (**accepted 2026-10-25**)

The rest of M4's portfolio item (plan/09): goals, skills, and projects with staff approval. It all
belongs to the young person: they can see, change or remove anything of theirs.
- **Goals** (`learner_goal`): their own aims, each with a title, detail, an optional target date
  and an optional interest or skill it's about. Active, achieved, paused or abandoned. Goals are
  private. They never appear on a shown portfolio or in an export.
- **Skills** (`learner_skill`), from the tenant's `skill` vocabulary, which network organisers keep
  in Taxonomy. A level from 1 to 4 (beginning, developing, proficient, advanced) is optional.
  - **Self-assessed:** the young person adds a skill, one per term, and changes its level.
  - **Endorsed:** staff of an organisation endorse a skill for a young person enrolled with it
    (`skills.endorse`). The endorsement records the enrolment as its evidence, so it says which
    organisation vouched. A family's share decides whether staff see the young person's name;
    endorsing needs only the enrolment.
  - The young person can remove any skill, endorsed ones included: the portfolio is theirs.
- **Projects** (`project`): something the young person made, described in words. Images wait on
  media storage, as playlist evidence does.
  - **Drafted, then submitted** to the organisation of an activity they took part in (a
    participation record for that listing). Staff with `projects.review` approve it, or send it
    back with a note. The note is a new column, `project.review_note`.
  - **Published** by the young person once approved, `public` or `link_only`. That needs the
    showcase capability: nobody under 13, and a guardian's showcase consent where the account needs
    one. The schema's own check holds that a public project is approved and published.
  - **Changing an approved project** returns it to a draft, private and unapproved, so what is
    public is always what staff approved. Unpublishing makes it private again. Removing marks it
    removed.
  - Staff reviewing see the title, the description and the young person's portfolio display name,
    nothing more.
- **On a shown portfolio** (D65): published projects, and the young person's skills, each marked
  as endorsed or not. Skills sit behind the actor guard, so a second security-definer function,
  `learning.public_skills(tenant, slug)`, returns exactly those of a shown portfolio: the term,
  the level, and whether an organisation endorsed it.
- **In the PDF export** (D68): skills, with who endorsed them, and projects that are approved or
  published. The CLR and OB exports are unchanged.
- **Not yet:**
  - project images;
  - visibility `mentors` and `org`, waiting for M5 and M6;
  - skills a badge demonstrates;
  - mentor endorsements (M6);
  - screens in the app and the console.

### D70 — CI runs the Web and Api suites; cross-schema keys follow the module order (**accepted 2026-10-25**)

Two gaps that writing the technical documentation found.
- **CI skipped the Web and Api suites.** They need a PostgreSQL superuser connection
  (`BRIGHTTIME_TEST_CONNECTION`) and skip without one, and the build job sets none. So about 300
  test methods, including every end-to-end API flow, ran only on a developer's machine.
  - A new CI job, `database-suites`, runs both suites against a PostGIS 18-3.6 service. It uses the
    collation the DDL is written for (`C.UTF-8`) and 300 connections, the same as the scratch
    cluster. A service container takes no server flags, so the job sets `max_connections` and
    restarts the container.
- **Nothing held plan/01's cross-schema foreign key rule.** plan/01 allows cross-schema keys only
  to nine shared reference tables, and promises a test. There was no test, and the approved DDL
  itself has 34 other cross-schema keys.
  - 33 of them point down the module order: `enrollment.application` → `opportunity.listing`, for
    example, where Enrollment may already depend on Opportunities. Removing them would trade real
    integrity for a rule with no benefit, so they stay.
  - The rule the code now holds: a cross-schema key goes to a shared reference table, or into a
    module the owning module may reference. `CrossSchemaForeignKeyTests` reads the catalogue and
    fails on any other.
  - The one key that broke it, `notify.broadcast.listing_id` → `opportunity.listing`, pointed
    up the order: Notifications may reference only Platform and Identity. Nothing uses that table
    (D54's broadcasts are Community's), so the key is dropped and the column kept: Notifications
    refers to a listing by id, as plan/01 says modules should.
- **What its first run found.** The Web suite passed in CI and the Api suite didn't: two tests failed
  that had always passed locally.
  - In both, two tests of one class shared a listing and wrote to it: an application in
    `DecisionApiTests`, a required waiver in `WaiverApiTests`. xUnit v3 runs tests in a random
    order, so whenever the second ran first, the first saw rows it hadn't made.
  - The decision test now counts only its own applications. The waiver test that attaches a required
    waiver uses an organisation of its own.
  - Reproduced on a fresh `C.UTF-8` cluster in Release, as CI runs it, and then three clean runs of
    the whole Api suite in different orders.

### D71 — The family's screens begin: the household, in the app (**accepted 2026-10-29**)

Families can't yet apply, pay or read messages anywhere but the API. The server for all of it is
built (M3), so the family screens are the largest gap in what people can use. They go into the
app first, as plan/06 lays out: the guardian's screens are interactive, and the app is where
families already search, save and manage their children's consent. The web's family pages follow
once the app's are settled.

This first slice is the household, because applying needs it. In the app, under **Account**:
- **Your household:** its size, the language it speaks at home, and whether it needs an
  interpreter. A household not yet saved starts here.
- **The people in it:** each member's role (young person, child, parent or guardian, emergency
  contact), names, date of birth (needed for a young person), school grade, pronouns,
  and relationship. A neighbourhood already recorded is kept; choosing one waits until the public
  neighbourhood list carries the ids a member record stores.
  - **Support needs** per young person, each marked for providers or not.
  - **Their own account** (D65): link a young member to the signed-in person's own account, or to
    a child's account they are guardian of, so attendance becomes that young person's portfolio.
- **Contacts:** emergency and pick-up contacts.
- **Who can see it:** every share the household has made, with the organisation, the people and
  details it covers, and until when. **Stop sharing** ends one at once. Shares are made when the
  family applies (next slice), not here.

The screens add nothing on the server: they call the routes D43, D44 and D65 built, and show the
errors those routes already word in all six languages.

**Not yet:** applying, waivers and paying; messages; the child's activity; the web's family pages.

### D72 — Applying, in the app (**accepted 2026-10-31**)

The second family slice, after the household (D71). A family applies to an activity from the app,
as the server built it in M3a (D44 to D47):
- **Apply** on an activity that takes registrations here (`builtin` or `waitlist_only`), for an
  adult or young person signed in. The family first sees who the activity is for (its eligibility
  rules, worded), then chooses a child or young person from the household. A household not yet
  saved, or one with no young member, is sent to the household screens first. An application
  already started for that person opens instead of a second one.
- **The application:** the activity's questions in the family's language where the organisation
  wrote one, saved as they go; the waivers it asks for, read and signed by typing a full name;
  which details the organisation may see (names always, the rest chosen, nothing ticked by
  default but names) and until when; then **Send**. Each rule the young person doesn't meet, or
  can't be judged on yet, is said before sending.
- **Your applications:** each one with its status. A sent one can be withdrawn; a place offered
  from the waitlist can be taken or turned down.

**One server addition:** `GET /applications/{id}/form` returns the form version the draft was
started on, worded for the family. The public `/listings/{slug}/form` returns the listing's
current version, and a draft is held to the version it began with (D45); the app needs that one.

**Not yet:** fees and paying (next), messages, attendance and the check-in code, the young
person's portfolio screens, and the web's family pages.

### D73 — Fees and paying, in the app (**accepted 2026-10-31**)

The third family slice, after the household (D71) and applying (D72). On an accepted or offered
application, the app shows what there is to pay:
- **The fees:** each one with how often it's charged, and the price levels that fit the household
  (D55). The family picks a level; nobody asks its income. A household with no size saved sees
  only the levels with no size rule, and is told adding its size may show more.
- **Paying:** the manual gateway says to pay the organisation directly, which records it received.
  A provider's hosted page, when the gateway gives one, opens in the phone's own browser.
- **What's been paid:** each payment for the application with its amount, date and status. The
  reason for a waiver is the organisation's note and isn't shown.

**Two server changes**, both found building this:
- **A fee can't be charged twice by accident.** `POST /payments/intents` only returned *open*
  payments, so asking again after a one-time or seasonal fee was paid started a second charge. Now
  it's `payments.already_paid` (409) when that fee has a `succeeded` or `waived` payment for this
  application. Weekly, monthly and per-session fees can still be paid again, since each payment is
  one charge (D55). A refunded, failed or cancelled payment doesn't count.
- **`GET /applications/{id}/payments`:** the family's payments for one application, newest first.
  There was no way to list them; a family could only read a payment by an id it had kept.

**Cards in the app** are D74.

**Not yet:** changing a price level while a payment is open, refunds,
messages, attendance and the check-in code, the young person's portfolio screens, and the web's
family pages.

### D74 — Cards through Stripe Checkout's hosted page (**accepted 2026-10-31**)

D73 asked how the app takes cards, and the answer is Stripe Checkout. This replaces D56's payment
intents and client secret; D56's signature checks, worker and forward-only statuses stay.
- **A payment is a Checkout session.** `POST /payments/intents` makes one and returns its
  `hostedPaymentUrl`. The app opens that page in the phone's own browser, so the card is entered on
  Stripe's page and never in the app or its WebView (T20, SAQ-A). No publishable key is needed.
- **The client secret is gone** from the gateway and the API. There is nothing left to keep or leak.
- **Returning:** Stripe sends the family to the site's `/payment/done`, which says to go back to the
  app and settles nothing. Only a signed callback settles a payment (D56); the app's **Check again**
  reloads the page.
- **References:** Stripe makes the payment intent only when the family confirms, so `provider_ref`
  starts as the session's id (`cs_…`). A session event that names the intent moves the payment to
  the intent's id (`pi_…`), and the job matches either, so a later session event still finds it.
  `charge.refunded` and `payment_intent.*` keep working from then on.
- **Events read, added to D56's:**
  - `checkout.session.completed`: `succeeded` when `payment_status` is `paid`, otherwise `processing`
    (a delayed method such as a bank debit);
  - `checkout.session.async_payment_succeeded` and `.async_payment_failed`;
  - `checkout.session.expired`, which is `cancelled`, so the family can start again. A session lasts
    Stripe's default of 24 hours.

**For you to do before cards go live:**
- Add the four `checkout.session.*` events to the webhook endpoint in Stripe.
- Try it with test keys. This is checked against Stripe's documentation and a stand-in only; nothing
  here has talked to Stripe itself. The API version stays pinned at `2024-06-20`.

**Worth knowing:**
- Stripe's page comes in Stripe's languages. Spanish and Chinese are among them; Bengali, Haitian
  Creole and Arabic aren't, so those families see the browser's nearest language, usually English.
- Stripe asks for the payer's email on its page. BrightTime sends Stripe no name or email.

**Not yet:** refunds started here (the gateway needs a payment's `pi_…` reference, which only a
payment confirmed has), and cards in the provider console, which has no reason to take one yet.

### D75 — Messages, in the app (**accepted 2026-11-04**)

The fourth family slice, after the household, applying and paying (D71 to D74). Families read and
answer what programs send them, as the server built it in M3b (D53, D54):
- **Messages**, under **Account** and at the top of the **Inbox**: each conversation with its
  subject, who it's from (by organisation), when it last moved, and how many messages are new.
  An announcement says so. A young person whose consent doesn't yet allow messages from programs
  is told that's why there are none.
- **A conversation:** who is in it, always, as plan/06 asks: *you*, *staff of {organisation}*, and
  *an admin of {organisation}, reading along* when there is one. With a young person in it, it says
  the organisation's admin reads it too (T1). Staff are named by their organisation, never by
  person, as the server sends no names. A message held for a moderator shows only to its sender,
  marked so. **Your reply** and **Send**, with the result beside the button; **Check for new
  messages** reloads, since the thread doesn't poll.
- **An announcement** says every family in the activity got it, that families can't reply and
  nobody sees who else got it. It has no reply box.
- The push for a new message (`notify.message.new`) already links to `/messages/{id}`, which is
  this screen; until now that link led nowhere in the app.

**One server change:** `ConversationSummary` and `ConversationView` carry `orgName`. They carried
only the organisation's id, which a family can't read. The list looks each name up once per
request.

**Not yet:** a count of new messages on the tab bar or the Account menu (the inbox's push already
says there is one); attendance and the check-in code; the young person's portfolio screens; and
the web's family pages.

### D76 — Check-in and attendance, in the app (**accepted 2026-11-04**)

The fifth family slice, after the household, applying, paying and messages (D71 to D75). A family
shows staff a check-in code and sees the attendance recorded, as the server built it in M3b (D49,
D50):
- **Check-in**, under **Account** beside the household and applications, lists the family's
  current activities. Each card shows the young person, the activity's title, and its meeting:
  *on now, until 5:30 PM* from an hour before it starts until it ends (the window in which staff
  can record it), else the next one in the fortnight ahead, else none. **Show check-in code** is
  the primary button on the card whose meeting is on now. Once staff have recorded that meeting,
  the card says so (*This meeting: Present*) and the button is no longer the primary one: a
  second scan would only be refused as `attendance.exists`.
- **The code** (`/check-in/{enrollmentId}`) is D50's badge: two minutes, single use, 256 random
  bits that name nobody. It is drawn as a QR, black on white in either theme, with the quiet zone
  a scanner needs. Its value is never shown or read aloud; a screen reader hears *Check-in code
  for Kofi*. A countdown runs beside it. When it runs out, the QR goes, so nobody scans a dead
  code, and **Show a new code** asks for another.
  - The countdown runs on the phone's monotonic clock from the lifetime the server gives, less
    five seconds for the trip, not to the server's `expiresAt`. A phone whose clock is wrong
    still shows the code for exactly as long as it works.
- **Attendance**, below: the newest 30 records, each with its state (present, late, absent,
  excused), the young person and the activity. Staff notes are never sent (D49).
- **QR encoding is QRCoder** (MIT, pure managed, chosen over a hand-written encoder), at error
  correction level M. A 43-character code is a version 4 symbol. The app draws its module matrix
  as one SVG path, so no image library or native code is involved.

**Three server changes:**
- `GET /me/attendance/activities`: the family's current enrolments, each with its listing's title
  and its meeting now or next (`meetingStartsAt`, `meetingEndsAt`, `meetingNow`). Audited as
  `attendance.family_read`, like the records.
- `GET /me/attendance` records carry `listingTitle`, which a family couldn't otherwise read.
- A check-in code carries `validForSeconds` beside `expiresAt`, for the countdown.

**Found on the emulator:** a staff record, scan or sync that left out `occurrenceStartsAt` failed
with a 500. The missing value binds as `DateTimeOffset.MinValue`, and widening it by a second to
find the meeting threw. It is now refused as `attendance.occurrence`, like any time that isn't a
meeting.

**Nothing scans the badge yet** except the API (`POST /org/{orgId}/attendance/scan`). Staff need
a scanner, in the app or the console, which means the camera and a barcode reader: a package to
choose, and a native permission. That is the next attendance slice, together with the family
scanning a kiosk's code (`POST /attendance/checkin`), which needs the same camera.

**Not yet:** the scanners above; keeping the screen awake and bright while a code shows; check-in
by a young person's own account (the server ties badges to the family profile's owner); check-out;
and the web's family pages.

### D77 — A young person's portfolio and badges, in the app, and the pages their links open (**accepted 2026-11-05**)

The sixth app slice, and the first for a young person's own account: the portfolio (D65) and the
badges (D66) the server has held since M4. The links a young person shares had nowhere to land
but the API's JSON, so this slice also gives the website the two pages they open.
- **Your portfolio**, under **Account** for a young person's own account (`youth`, and `child`
  under 13), shows:
  - **who can see it**: only you, anyone with the link (kept from search engines), or anyone. A
    shown portfolio's link is spelt out, with **Share** (the phone's share sheet) and **Open the
    page**. Under 13 it says showing it isn't open to them yet, as the server's `canShow` says;
  - **the hours and activities** from attendance, newest first. **Hide** takes one out of the total
    and anything shown. A hidden record stays in view, set apart and marked, with **Show again**.
    Nothing is deleted;
  - **the badges** held: who awarded each and when, and whether it expires, has expired or was
    revoked. **Check it** opens its check page, and **Share** sends that page. The credential
    itself is for other software and isn't shown.
- **Who sees your portfolio** (`/portfolio/settings`) sets the display name, headline, bio, who
  can see it and the link name, with the link previewed as it's typed. The server makes every
  call: the showcase capability, the link name's form and uniqueness, and no family name in the
  display name. The screen explains, and shows the server's reason when it refuses. Under 13 the
  two shown choices are disabled, with the reason beside them. A private portfolio keeps its link
  name, so showing it again later gives the same link.
- **On the website**, without signing in:
  - **`/portfolios/{link name}`** shows a portfolio its owner chose to show: the display name,
    headline, bio, hours, unhidden activities, skills (with level, and *Endorsed by an
    organisation*, never which) and published projects. It is read only through
    `Portfolios.PublicAsync` and its definer functions (D65, D69), and audited.
    - A link-only portfolio has `noindex, nofollow` in both the page and `X-Robots-Tag`.
    - Every answer is `no-store`, because what it shows is the owner's to take back at once.
    - A private portfolio, a hidden one and a name never used are all the same 404.
  - **`/badges/{verification name}`** says in words whether a badge is genuine and still stands,
    has expired, or was revoked (with the reason), who awarded it and when. It never names the
    holder: they prove it's theirs by sharing the link. It links to the credential at the API's
    address for software, and is `noindex` and `no-store`, so a revocation shows at once.
  - The pages carry `[YouthRecord]` like the console's, and the web host now registers Learning's
    request side (`AddLearning`) in place of only its eligibility answers.
- **One server change:** `GET /me/badges` gives each badge a `page`, the check page above, beside
  `verify`, the credential's own address, which stays its id.

**Found on the emulator:**
- **Sign-in blamed the password for any failure.** A gateway that had lost the API (502) told a
  young person their email and password didn't match. Only the server's 400 refusal, which covers
  a wrong password, an unknown address and a locked account alike (T21), says that now. Anything
  else is worded as what it is (`Words.SignInFailed`).
- **The family-name rule only knows linked household members.** `SurnamesOfAsync` reads the
  members linked to the young person's account. A teenager who made their own household and isn't
  linked to the member that is them has no surname on file, so any display name passes. That is
  D65's rule, unchanged here; widening it to the households they own is a question for Sam.
  D80 answers it: the households they own count, and a name that arrives later closes the page.

**Not yet:** goals, skills and projects in the app (D69's routes); playlists (D67); downloading
the portfolio as a PDF, OB 3.0 or a CLR (D68), which needs saving a file on the phone; and a
guardian's view of a child's portfolio, which D65 left for later.

### D78 — A young person's skills, projects and goals, in the app (**accepted 2026-11-05**)

The seventh app slice: the rest of a young person's portfolio, on D69's routes. **Your portfolio**
now leads to three screens, under *More of your portfolio*. Each offers only the next step the
server allows from where a record stands; the server still makes every call.
- **Your skills** (`/portfolio/skills`) lists each skill with its level, and *Endorsed by
  {organisation}* for one an organisation vouched for.
  - The young person's own skill has its level in a drop-down, which saves as it changes. An
    endorsed one's level is the organisation's, so it's said, not offered.
  - **Add a skill** offers the county's skills they haven't listed themselves. One an organisation
    endorsed can still be listed as their own: the two say different things.
  - **Remove** asks first; for an endorsed skill it says only the organisation can add it back.
  - With no skills on the county's list, it says so instead of offering an empty choice.
- **Your projects** (`/portfolio/projects`) lists each project with the activity it came from and
  where it stands:
  - a **draft** has **Send for approval**, once it names an activity; without one it says to choose
    it. A note from staff who sent it back shows as *Sent back to you: …* until it's sent again;
  - **sent for approval**: only they and the organisation can see it;
  - **approved**: **Show with your link** or **Show to everyone**. Under 13 it says showing isn't
    open to them yet, from the portfolio's `canShow`;
  - **shown**: to whom, with the other choice and **Stop showing it**. While the portfolio itself is
    private, a hint says nobody else sees shown projects yet.
  - **Change** opens the project. For one that was sent, approved or shown, it says first that
    saving makes it a draft again, to be sent and approved anew (D69's rule). **Remove** asks first.
  - The activity is chosen from the portfolio's records that came through the platform, once each.
    A record imported from elsewhere has no organisation here to approve it.
- **Your goals** (`/portfolio/goals`) says goals are theirs alone and never shown. Each shows
  where it stands (working on it, done, on hold, set aside), the skill or interest it's about and
  the date aimed for, or the day it was done.
  - The buttons move it on: **I did it**, **Put it on hold** or **Set it aside**, and
    **Work on it again**. A move sends the goal whole, since the server replaces it.
  - **Add a goal** and **Change** take a title, more about it, a skill or interest (grouped as
    skills, then interests) and a date. A change keeps where it stands.
- **Server changes:**
  - `GET /me/learning/terms`, signed in: the county's skills and interests with their ids, in the
    request's language. The skill and goal routes take term ids; the public taxonomy names terms
    by code and leaves out skills, which label no listing (a test holds that).
  - A portfolio record (`/me/portfolio`) carries its `listingId`, the activity a project names.

**Found on the emulator:**
- **A project waiting for approval was listed twice.** `Projects.SubmittedAsync` joined projects to
  participation records, so a young person with two records for one activity (a second season, a
  re-enrolment) appeared once per record in the organisation's list. It tests for a record now
  instead of joining, and names the activity from the latest. `LearnerRecordApiTests` gives its
  young person two seasons, and failed before the change.
- **An own skill's level was said twice**, as text and in its drop-down. The drop-down alone says it.

**Not yet:** playlists (D67); downloading the portfolio (D68); the console's screens for staff to
review projects and endorse skills (the API has them); and evidence images, waiting on media
storage.

### D79 — Playlists, in the app (**accepted 2026-11-05**)

The eighth app slice: a young person's playlists, on D67's routes. **Playlists** joins the Account
menu for a young person's own account, next to **Your portfolio**.
- **Playlists** (`/playlists`) lists theirs first, newest first, each with *{n} of {m} steps done*
  or the day they finished it. Then *Playlists to try*: the county's published playlists they
  haven't started, each with what it says of itself before starting: about how many hours, the
  ages it's for, the badge it gives, and the badge it asks for.
- **A playlist** (`/playlists/{slug}`) says what it is, and whether the steps go in order.
  - **Before starting**: its steps, and **Start this playlist**. An account that can't sign up for
    itself (under 13) is told so instead, from the account's capabilities; a playlist that asks
    for a badge they don't hold is refused by the server, and the screen says why.
  - **Once started**: how far along, then each step with its kind, whether it's optional, the
    minutes it takes and whether staff check it, its instructions, and where it stands: *Done on
    {date}*, *Sent to staff to check*, or *Sent back to you: {note}*.
  - **A step open to them** has its form. A step to attend links to its activity and is done once
    attendance is recorded (the server says so if it isn't yet). A reflection takes 20 to 2,000
    characters. A check-in or an activity elsewhere takes a note if they like; the activity's link
    opens in the phone's browser, and only an https link is offered. A step staff check says
    **Send to staff**; any other, **Mark it done**. A step sent back keeps what they wrote, to
    change.
  - **A step not open yet** (an ordered playlist, with a required step before it not done) says
    to finish the steps before it, and has no form.
  - **Finished**: the day, and the badge they earned, with a link to the portfolio where it is.
  - An **archived** playlist is gone from the public list, but stays on the screen of those who
    started it, who carry on (D67).
- **Server changes:**
  - A step to attend names its activity, wherever steps are read: `listingTitle`, in the request's
    language, and `listingSlug` while the listing is published, for the link. Before, a step gave
    only the listing's id, which the app can't open.
  - `GET /me/playlists` gives each playlist its `description` and `completionBadge`, so a playlist
    archived since it was started can still be shown in full.

**Found on the emulator:** a refused **Start** (a badge they don't hold) came with **Try again**,
which only reloads the page. The refusal is now said beside **Start**, with nothing to retry. The
walk took a playlist from start to its badge, with a step sent back by staff and sent again, and
the badge then opening the playlist that asks for it.

**Not yet:** the console's screens for playlists and for reviewing steps (the API has them);
completing a step to attend when attendance arrives (D67); downloading the portfolio (D68).

### D80 — A family name a shown portfolio must not carry: the households a teenager owns, and names that arrive later (**accepted 2026-11-05**)

Answers D77's question. D65's rule, *a shown portfolio's display name doesn't carry the young
person's family name*, had two gaps.
- **The names it knows.** `SurnamesOfAsync` read only the household members linked to the young
  person's account. A teenager who made their own household (D71), and never linked the member
  that is them, had no family name on file, so any display name passed, their full legal name
  included. It now also reads every member of a household the account owns.
  - A sibling with another family name, or a family name that is also a word, can now refuse a
    display name. The young person chooses another; the error says why. That cost is small beside
    a minor's family name on a page anyone with the link can open, and it can't be taken back
    once copied. So there is no override.
  - A parent's household that lists the teenager, but isn't linked to their account, still can't
    be read: nothing ties that member to the account. The link stays the only way to know.
  - The matching is unchanged: a whole word, any case, two letters or more.
- **When it's checked.** The check ran only when the portfolio was saved, so a name that arrived
  after showing never closed the page. Enrollment now publishes `FamilyNamesChanged(userId)`
  through the outbox:
  - for the household's owner, when a member is added or changed;
  - for the account a member is linked to, when that member is changed or linked.

  The message carries the account and nothing else. On the worker, Learning's
  `PortfolioNameCheck` reads the shown portfolio, if there is one, and the account's family
  names. If the display name now carries one, the portfolio goes back to **private**, keeping its
  link name. The change is audited (`learning.portfolio.changed`, `hidden_family_name`), and the
  young person is told in their inbox, opening **Who sees your portfolio** (`notify.portfolio.hidden`,
  kind `system`). A redelivered message finds it private and does nothing.
  - Checked on every page view instead, each anonymous read of a shown page would decrypt
    household names; checking on change does it once per change, on the worker.
  - Most messages find no shown portfolio (an adult's household, a private portfolio) and stop
    after one read.

**Tested:** `PortfolioApiTests` refuses a family name from an owned household with nothing
linked, then shows a portfolio under a name the household doesn't yet carry. A member added with
that name takes the page down once, on the worker's login, and asks for the notification. Linking
the member that is them asks for the check too.

### D81 — Downloading a portfolio, in the app (**accepted 2026-11-05**)

The last of a young person's portfolio in the app, on D68's route. **Your portfolio** ends with
*Take it with you*:
- **Printable portfolio (PDF)**, always;
- **Your badges (Open Badges)** and **Learner record (CLR)**, once they hold a badge that isn't
  revoked. Without one, it says that these come with a badge. CLR 2.0 needs a credential to hold,
  and the server refuses one with none (`portfolio.nothing_to_export`), so the screen doesn't offer
  it.

Each button asks the server for the file, made then and kept nowhere there (D68), and hands it to
the phone's share sheet to save or send.
- **The client** reads a file answer as bytes, its type, and the name in `Content-Disposition`,
  with any path in that name dropped. A refusal is a problem, said above the buttons.
- **The phone** (`IFileShare`, MAUI's own `ShareFileRequest`, so no new package) writes the file
  to a folder of its own in the app's cache and opens the sheet. The receiving app reads it after
  the sheet closes, so it can't be deleted then. Instead the folder is emptied:
  - before each new export, so the device keeps at most the last one;
  - when nobody is signed in any more: on signing out, and when a refresh is refused;
  - at a start with nobody signed in. A young person's session isn't kept on the device (M2), so
    a closed app's export doesn't outlive the next start.

  The cache isn't backed up (Android's backups are off), and the system may clear it sooner.
- **One server change, found on the emulator.** Export files were named by the UTC day, so a
  portfolio made on a New York evening was named for tomorrow, though its *Made on* line said
  today. The PDF, badge and learner-record files, and provider reports too, are now named by the
  region's day (`Text.FileDay`). `PortfolioExportApiTests` holds it.
- `AppClientContractTests` reads the real API's PDF and badge files through the app's client, and
  the refused learner record.
- **The walk** downloaded the PDF and the learner record to Android's share sheet, and saw the
  export folder emptied on signing out and at the next start.

**Not yet:** a guardian's download of a child's portfolio (D68 left it for later), and the `zip`
format.

### D82 — Young people's work, in the provider console (**accepted 2026-11-06**)

The staff side of D69's projects and D67's playlist steps, which until now were reviewed only
through the API, so a young person's project or check-in sent from the app waited on someone calling
it. A new tab, **Young people's work** (`/provider/orgs/{id}/work`), shows to staff and above with
`projects.review` or `playlists.review_steps`.
- **Projects** about the organisation's activities, sent for approval: the title, the activity,
  when it was sent, and the description as written.
- **Playlist steps** its staff check, across every playlist it published (archived ones too, since
  those on them carry on): the step, the playlist, and what the young person wrote, or that they
  wrote nothing.
- **Each** has a note box and **Approve** or **Send back**. Sending back needs a note, saying what
  to change, which the young person sees in the app (D78, D79). Approving a playlist's last
  required step completes it and awards its badge, signed by the organisation, from the web host as
  from the API.
- **Who they are:** a young person is named only by their portfolio's display name ("By a young
  person with no display name" without one). Nothing else of the account is on the page. Reading
  the lists and every decision are audited, as through the API.
- **Who can't:** someone without either permission is refused; with one, they see only that
  section. Another organisation's staff are refused.
- **No server change.** The page uses the module's own queries. `WorkReviewPageTests` runs it end
  to end: two projects, one approved and one sent back (refused first without a note), and a
  check-in approved into a completed playlist and an awarded badge.
- **Found in the browser, on the compose stack:** every console form's redirect after saving went
  to `http://kettle.localhost/`, without the port, where nothing listens. The page had saved, but
  the browser never came back to it. The development proxy passed `$host`, which drops the port,
  and the apps build their redirects from the request's host. It passes `$http_host` now; the apps
  strip the port before telling tenants apart, so nothing else changes. Production sits on 443.

**Not yet:** endorsing a skill from the console (D69's `POST /org/{id}/skills/endorse`), the
console's screens for writing playlists and badges, and telling a young person in their inbox
when their work is reviewed.

### D83 — Telling a young person when their work is checked, and when they earn a badge (**accepted 2026-11-06**)

D82's last gap. A project or playlist step sent to staff waited in silence: the young person
learned it was approved, or sent back with a note, only by opening the app to look. Now Learning
asks Notifications to tell them, with the change, through the outbox (so a review that fails tells
nobody):
- **A project** approved ("{org} approved your project…") or sent back with a note, opening the
  project (`/portfolio/projects/{id}`).
- **A playlist step** approved or sent back with a note, opening the playlist
  (`/playlists/{slug}`). The step that finishes the playlist says so instead ("{org} checked your
  last step in {playlist}").
- **A badge**, however it was awarded: by staff (D66) or for finishing a playlist (D67), opening
  the portfolio. Finishing a playlist with a badge sends both: the playlist, and the badge.

**What it says.** The organisation's name, and the playlist's and badge's names, which are the
organisation's own and public. Never the project's title or what the young person wrote: a push
shows on a locked phone. Each review has its own notice, so work sent back, sent again and checked
again is told twice.

**Two new kinds** a person can switch off for the inbox or the phone under **Account →
Notifications**, like the others: `work_reviewed` (*When your work is checked*) and the reserved
`badge_awarded` (*Badges you earn*). `playlist_progress` stays unused: one switch for all checked
work is simpler for a young person than one per kind of work. Push follows the account's
capabilities as before, so an account without consent to be messaged has the inbox only.

**Schema.** `ck_notification_kind` gains `work_reviewed`. An existing database needs the constraint
replaced (or the compose volume rebuilt); the change is in `db/schema/96-notify.sql`.

**Not yet:** endorsing a skill from the console, and the console's screens for writing playlists
and badges. Self-checked steps the young person marks done tell them nothing, since they did it.

### D84 — Endorsing young people's skills, in the provider console (**accepted 2026-11-21**)

The staff side of D69's endorsements, which until now went only through the API. An activity's
roster links to **Endorse skills** (`/provider/orgs/{id}/listings/{listing}/skills`) for staff and
above with `skills.endorse`.
- **Everyone enrolled** in the activity, named as the roster names them (the family's share, D44).
  Someone without an account of their own can't hold a skill, and the page says so.
- **For each young person with an account:** the skills the organisation endorsed through that
  enrolment, at their level, each with **Withdraw**; and a skill from the county's list to
  **Endorse**, at a level or none. Endorsing a skill again changes its level, as before.
- **Withdrawing** is new, in the module and the API (`POST /org/{id}/skills/withdraw`, with the
  enrolment and the skill). It takes back only what the organisation endorsed through its own
  enrolment; the young person's own listing of the same skill stays. It's audited as an
  endorsement, `what: withdrawn`.
- **The young person is told** (D83): "{org} endorsed your {skill} skill", opening their skills.
  It's under the `work_reviewed` kind, whose label is now *Your projects, steps and skills*.
  Withdrawing tells nobody: the skill is simply no longer endorsed.
- **Reading** the endorsements is audited (`learning.skill.endorsements_read`), with the young
  people's accounts as subjects.

`SkillsPageTests` runs it end to end: endorsed at one level and then another (one endorsement),
the notice, withdrawn, and someone without their own account given no form.

**Found in the browser.** On the compose stack every roster with a name on it failed (500): each
host ran Development without `Security:Keys`, so each made up its own data key, and the web
console couldn't decrypt names the API had encrypted. The data-protection key ring was lost on
every restart the same way. `deploy/compose.yml` now gives the api, web and jobs the same two
local-only keys (`development-data-key-1`, `data-protection`). A volume made before holds data
under keys nobody has any more: rebuild it (`down -v`).

**Not yet:** the console's screens for writing playlists and badges.

### D85 — The organisation's badges, in the provider console (**accepted 2026-11-21**)

The staff side of D66, which until now went only through the API. A **Badges** tab
(`/provider/orgs/{id}/badges`) shows to anyone in the organisation who can define, award or
revoke badges: owners and admins hold all three (D66), staff can award.
- **The list:** each badge with where it stands (draft, published, retired) and how many young
  people hold it now, and for owners and admins a form for **a new badge**: name, what it is, what
  someone does to earn it (more than 20 characters, as D66 checks), and how many months it lasts,
  if it expires. It's saved as a draft.
- **A badge's page** (`/provider/orgs/{id}/badges/{badge}`):
  - A **draft** can be changed, then **published**. Published, it shows as read-only text: it
    never changes, because what was awarded is what it says.
  - **Award it** (published only): to someone enrolled in one of the organisation's published
    activities who has their own account, chosen from a list grouped by activity and named as the
    roster names them, with an optional note that goes into the badge. Someone who holds it now is
    refused, as D66 refuses.
  - **Who holds it:** every award, named by the family's share, when it was awarded and when it
    expires, and revoked ones with the date and reason. Each standing award has **Revoke**, with a
    reason, for owners and admins. Reading the awards is audited (`learning.badge.read`).
  - **Retire it** stops new awards; those who hold it keep it.
- **The young person is told** (D83's `badge_awarded` kind) when it's awarded, as before, and now
  when it's revoked: "{org} revoked your {badge} badge", without the reason, which a locked phone
  would show. The public verification page already says it no longer stands.

No server change beyond the revocation notice: the pages use D66's own methods.
`BadgePagesTests` runs it end to end, and the console's route matrix now covers both pages.
`YouthEnrolment` (tests) enrols a young person with their own account for D84's and D85's tests.

**Not yet:** the console's screens for writing playlists; a badge's image (the generated one
stays); and the app showing a revoked badge's reason on the portfolio.

### D86 — Writing playlists, in the provider console (**accepted 2026-11-21**)

The staff side of D67's playlists, which until now were written only through the API. A
**Playlists** tab (`/provider/orgs/{id}/playlists`) shows to staff and above with
`playlists.author`.
- **The list:** each playlist with where it stands (draft, published, archived), its steps, and
  once it's open how many started and finished it; and **a new playlist** from a title and what it
  is, saved as a draft.
- **A draft's page** (`/provider/orgs/{id}/playlists/{playlist}`):
  - **About it:** title, what it is, whether the steps go in order, an age range, about how many
    hours, the badge at the end (one of the organisation's published badges), a badge someone
    must hold first (any published or retired badge in the county, from a new `Badges.CountyAsync`),
    and how many steps finish it (empty: every required step). A word for a number is refused
    before the module sees it, and what was typed stays.
  - **Steps:** listed with their kind, what they point at, minutes, and whether they're optional
    or checked by staff; each can be **changed**, **moved** up or down, or **removed**. **Add a
    step** takes its kind, title, what to do, the activity to attend (one of the organisation's
    published activities) or the link, minutes, whether it's required, and whether staff check
    it (a check-in always is). Each change saves the whole list through `SetStepsAsync`, as the
    module keeps it, so a refused change leaves the steps as they were and says which step.
  - **Publish it**, after which it shows read-only: it never changes, because everyone's progress
    refers to its steps.
- **A published playlist** links to *Young people's work* for its steps waiting, and can be
  **archived**: nobody new starts it, those on it carry on.

Counts only, no young person's progress, so the pages audit nothing. `PlaylistPagesTests` runs it
end to end; the console's route matrix covers both pages.

**Found in the browser:** a console form's checkbox sat on its own line above its label. The
`field checkbox` pattern, used by the forms and waiver pages too, had no style; it does now.

### D87 — A badge's own image (**accepted 2026-11-21**)

A badge had only the generated picture (its initials on a ring, D66). An organisation can now give
a draft its own, which stays when it's published; without one, the generated picture stays.
- **What's taken:** a PNG or JPEG, up to 512 KB, 64 to 2,048 pixels on each side. It's read by
  hand, with no imaging package: the size comes from the PNG header or the JPEG frame header,
  and everything that isn't the picture is dropped (PNG text, time, EXIF and animation chunks;
  JPEG EXIF, XMP, ICC and other application segments, and comments), so nothing a camera or editor
  wrote, such as where a photo was taken, reaches the badge. Anything else is refused.
- **Where it's kept:** media storage is still open (no bucket, no virus scanning), so the image
  isn't a `media_object`. It's a row of its own, `learning.badge_image` (bytes, type, size,
  hash, who and when), capped by the schema. When media storage is decided it can move there;
  `badge_class.image_media_id` is waiting for it.
- **When it changes:** only while the badge is a draft, like the rest of it.
- **Where it's served:** `GET /public/badges/classes/{id}/image`, the badge's own picture or the
  generated one, with its type and `nosniff`; credentials and badge documents name it from now on.
  `…/image.svg` still answers with the generated picture, for credentials issued before.
- **API:** `PUT /org/{id}/badge-classes/{badge}/image` (the file as the body; longer than 512 KB
  is refused unread) and `DELETE` to go back to the generated picture, for owners and admins.
- **Console:** a draft badge's page shows its picture (as a `data:` URI, since a draft's isn't
  public) and has **Its image**: choose a file, or **use the plain image** again.

**Not checked:** the picture itself is copied as it came. This isn't a decoder, so a file that
claims to be a PNG but holds nonsense is stored, and shows as nothing. With no scanning, the type
and `nosniff` are what keep it from being read as anything else.

### D88 — A revoked badge's date and reason, in the app (**accepted 2026-11-21**)

The app's portfolio said only that a badge was revoked. `/me/badges` now carries `revokedAt` and
`revocationReason`, the same reason anyone checking the badge already reads, and the portfolio
shows "Revoked on {date}: the organisation took this badge back." and "Their reason:" with it. The
revocation notice (D85) goes back to "Your portfolio says why", which is true now; it still never
carries the reason, which a locked phone would show.

### D89 — Badge and playlist rules, on the console's eligibility page (**accepted 2026-11-21**)

D67 made "holds a badge" and "has finished a playlist" eligibility rules, and D63's console page
listed them, but only the API could add them. The page's **Add a rule** now offers both kinds:
- **The badge** comes from any published or retired badge in the county (`Badges.CountyAsync`,
  D86), named with its organisation; **the playlist** from any published playlist in the county.
  A rule can ask for another organisation's badge, as the API already allowed.
- A rule of either kind without its badge or playlist is refused as before ("Rule n: …"), and
  each can be a rule that must be met or advice only.
- **Try the rules** gains *Holds the badges and has finished the playlists these rules ask for*,
  shown only when a rule asks for one: ticked, the made-up applicant holds every badge and
  playlist the rules name; left, none. Nobody real is read.

No server change. `EligibilityWaiverPagesTests` adds a test that asks for both, tries an
applicant without and with them, and removes its rules.

### D90 — System.Formats.Cbor pinned to 10.0.15 (**accepted 2026-11-21**)

GHSA-vmv3-wvjp-wqpj (CVE-2026-118747, published 2026-11-10): CBOR maps with colliding keys
hash-flood `System.Formats.Cbor`'s uniqueness checks, a denial of service. Fido2 4.2.0, under
`Fido2.AspNet` (passkeys, D38), depends on 9.0.0, and passkey sign-up and sign-in read
authenticator CBOR from anyone. With NuGet audit and warnings as errors, every fresh restore
failed (NU1902): the compose images, CI, a clean clone.
- `Directory.Packages.props` lists `System.Formats.Cbor` 10.0.15, the fix on the 10.0 line, and
  turns on `CentralPackageTransitivePinningEnabled`, so the version holds where the package only
  arrives through Fido2. A direct reference in Identity isn't possible: that project builds on the
  ASP.NET Core shared framework, which provides the package itself (NU1510).
- Every project's resolved packages were compared before and after: the only change is this
  package, 9.0.0 to 10.0.15, in the nine projects that had it (Jobs, Seed and the test projects).
- Remove the pin once Fido2 depends on a fixed version. Transitive pinning stays: it's how the
  next transitive fix lands in one line.

Approved by Sam in the session ("Pin System.Formats.Cbor to 10.0.15").

### D91 — Attendance counts towards playlists (**accepted 2026-11-21**)

D67 left it: a step to attend an activity said it was "done once your attendance is recorded",
but it was only done when the young person came back and tapped **Mark it done**. Now the worker
does it, so M4's acceptance path (attend, finish the playlist, get the badge, open a gated
listing) runs without anyone pressing anything.
- **When:** `AttendanceChanged` and `EnrolmentAccountChanged` already rebuild the enrolment's
  participation record (D65). After that, in a transaction of its own, `CountAttendanceAsync`
  looks at the young person's open playlists: every step to attend an activity they have
  attended (a participation record with a session) is done, as **Mark it done** would do it. A
  step staff check goes to them for review instead. Attendance from before the account was
  linked counts once it is.
- **Order:** steps are taken in order, so an ordered playlist moves on only past steps already
  completed. A step waiting behind another is done the moment that one is: the same check runs
  after **Mark it done** and after staff approve a step.
- **Left alone:** a step done, waiting for review, or sent back (the young person sends it again
  themselves). Attendance corrected away never undoes a step; only a reviewer reopens one.
  A redelivered message finds everything done and changes nothing.
- **Finishing:** a playlist finished this way completes and awards its badge on the worker, as
  approving a step does in a request; the young person is told of the badge (D83).
- **The site's address on the worker:** a badge names the site. `ISiteAddress` (Infrastructure)
  gives the current tenant's address, built by `TenantSiteAddress` (Hosting) exactly as the
  request hosts build it: the primary domain with `Tenancy:PublicScheme` and `:PublicPort`, or
  `Auth:PublicBaseUrl`. The jobs host now reads those settings (https outside Development, or it
  doesn't start), and needs `Security:SigningKeys` like the API and web.

`AttendedStepApiTests` runs the worker's handler: an any-order playlist finished and its badge
awarded once (delivered twice), and an ordered one whose attended step waits for the reflection
before it, then is done with it.

### D92 — Quiz steps (**accepted 2026-11-21**)

D67 refused the `quiz` step kind for want of a design; M4's scope has it. This is the smallest that
serves a playlist: a check that someone read or understood something, marked at once.
- **What a quiz is:** 1 to 20 multiple-choice questions, each with a prompt and 2 to 6 different
  answers, one of them right, and a pass mark from 1 to 100 per cent of the questions (rounded
  up: 60 per cent of 3 questions is 2). Kept on the step (`playlist_step.quiz`, jsonb, and
  `quiz_pass_percent`); a published playlist never changes, so it needs no table of its own.
  Anything else (open answers, several right answers, timing) is left out.
- **The right answers** are in the organisation's own views only. The app, the public playlist
  and the young person's own playlist read the questions and answers to choose from, and
  `correct` is always null there.
- **Trying it:** `PUT /me/playlists/{id}/steps/{step}` takes `answers`, the option chosen for each
  question, in order. Every question must be answered (`playlists.quiz_answers`). Enough right
  and the step is done (or sent for review, if staff check it); short of it, the step is
  `in_progress` with how many were right, open for another try. Tries aren't limited.
- **Kept:** only the last try's number right (`quiz_correct`) and the number of tries
  (`quiz_attempts`). Never which answers they chose.
- **Writing it in the console:** the step form's *Questions* box takes each question on a line
  with its answers on the lines below, `*` before the right one, and a blank line between
  questions; and a pass mark, 100 unless changed. A question with no answer marked, or more than
  one, is refused with the step's number. Changing the step shows the quiz back in the same form.
- **In the app:** each question with a choice per answer, the pass mark ("Get 2 of 3 right to
  pass"), and after a short try how it went. **Check my answers** sends them.

`QuizStepApiTests` covers writing (bad quizzes refused), the answers hidden, a short try and a pass
finishing the playlist, and nothing chosen kept; the app's and the console's tests cover the screens.

### D93 — A guardian's view of a child's portfolio (**accepted 2026-11-21**)

D65 left a guardian's view for later, and D68 and D81 left a guardian's download. Until now nobody
could see a child profile's portfolio: a child profile has no sign-in of its own, so the hours,
badges and skills organisations recorded for an under-13 went nowhere. docs/plan/04 already gives
guardians `portfolio.view_own` and `portfolio.export` for their children; this builds them.
- **Whose:** a child profile's only (`account_kind = 'child'`). Once the young person claims the
  account (D35), the portfolio is theirs, as a youth account's always is, and the guardian no
  longer sees it, though they still manage consents. Widening this to managed teens would take the
  portfolio away from the young person who owns it, so it isn't done.
- **Who:** a guardian whose link is verified, not revoked, and allows seeing the child's activity
  (`guardian_link.can_view_activity`, true unless changed; nothing changes it yet).
  `GuardianRelationship` gains `IsChildProfile` for this.
- **What:** `GET /children/{id}/portfolio` returns the hours, every participation record, the
  badges held (revoked ones marked) and the skills (with who endorsed them). It's read only: hiding
  records and showing the portfolio stay the young person's, and a child can't show one anyway.
- **Downloads:** `POST /children/{id}/portfolio/export` takes D68's formats and makes the child's
  own files; nothing is stored, and the export is recorded against the child.
- **Refused:** not their verified guardian, `portfolio.child_not_found` (404, so nobody learns
  whether the profile exists); a link without activity, `portfolio.guardian_view` (403); claimed,
  `portfolio.child_claimed` (403).
- **Audit:** the read is `learning.portfolio.guardian_read`, with the guardian as actor and the
  child as subject; a download is `learning.portfolio.exported` the same way. These are what
  docs/plan/04's transparency right (`audit.read`, own) would show the young person later.
- **In the app:** a child's page (**Your family**, then the child) offers **See their portfolio**
  once the link is verified and while the profile is unclaimed. The screen shows what they took part
  in, their badges (with **Check it**) and skills, and *Take it with you*'s three files.

No schema change: the actor guard on `participation_record` asks only that someone is signed in,
and the module decides who. `ChildPortfolioApiTests` covers the flow end to end (unverified,
verified, the three files, a stranger, the activity flag, a claim); `ChildPortfolioScreenTests`
covers the screens.

### D94 — Collections in the organiser console (**accepted 2026-11-22**)

The schema, the seed and the public pages have had collections since M1 (`/collections`, a
collection's page, and the featured ones on the home page), but nothing wrote them: the seed's
were the only ones. docs/plan/06 lists *Collections & featured* in the organiser console, and
docs/plan/04 gives `collections.manage` to network organisers alone. This builds it, in the
Opportunities module (`CollectionEditor`) and two console pages.
- **The list:** `/organiser/collections`, every collection with its state, when it shows, how
  many activities and its place; a new one begins as a draft from a title and a link name.
- **A collection:** `/organiser/collections/{id}`:
  - its title, description, first and last day shown (both optional), place in the list
    (0 to 999, lower first) and whether the home page features it;
  - its wording in each of the site's other languages, one form each; an empty title takes a
    language away, and the public pages then show the English;
  - its activities in order, each with an optional note on why it's there (up to 300
    characters), moved up or down, or removed; up to 60;
  - activities found by title and added. Only published ones are offered and taken. One that
    leaves the site afterwards is marked here, and the public page already leaves it out, as the
    finder shows only published listings;
  - **Publish** (it needs an activity) and **Archive**. An archived collection can be published
    again; nothing takes one back to draft, so a draft has never been published.
- **The link name** is 3 to 60 lower-case letters, digits and hyphens, unique in the tenant, and
  changes only while the collection is a draft. Once published it stays, because people share it
  (`collections.slug_fixed`).
- **Audit:** `curation.collection_created`, `_changed`, `_published` and `_archived`, the
  organiser as actor. Nothing in a collection is about a person.
- **Not yet:** a hero image (media storage), and scheduling beyond the first and last day.

No schema change. The new console words are machine drafts outside English, flagged in
`@@drafts` (`curation.`, `error.collections.`). `CurationPagesTests` covers the flow, the public
page and the home page; the route matrix covers who gets in.

### D95 — Neighbourhood pages in the organiser console (**accepted 2026-11-22**)

Every neighbourhood has had a public page since M1 (`/neighbourhoods/{code}`: the map, what's on
there by kind, and what's coming up), and above that the sections of the neighbourhood's
organiser page, if it has a published one. Nothing wrote those pages: the seed's three were the only
ones. docs/plan/06 lists neighbourhood pages among the organiser's curation screens, and
docs/plan/04 gives `neighbourhood_pages.manage` to network organisers alone. This builds it, in the
Opportunities module (`NeighbourhoodPageEditor`) and two console pages, with no schema change. The
plan's "block editor" is server-rendered forms, one per section, as D16 settled for the consoles.
- **The list:** `/organiser/neighbourhoods`, every neighbourhood with its page's state (none,
  draft, published or archived) and the languages it's written in.
- **A neighbourhood:** `/organiser/neighbourhoods/{code}`. A page is begun as a draft, then its
  sections are written one language at a time (`?in=es`), up to 20 in each:
  - **Text** and **Getting around**: a heading and text, in the same small Markdown the public
    page already reads (paragraphs, bold, italic, lists, links);
  - **Questions**: up to 20, each needing an answer;
  - **People to ask**: up to 12, each a name, and if wanted a role, phone, email and web address
    (http or https only);
  - **Activities here**: the soonest published activities in the neighbourhood, of one kind or
    any, 1 to 24 of them (the finder's, so never a draft);
  - **A collection**: one that's published. If it later leaves the site, the public page already
    leaves the section out, and the editor marks it.

  Sections are moved up or down, rewritten and removed. Their kind stays; a kind the site doesn't
  draw (`map`, in the schema) can only be moved or removed, and none is offered.
- **Languages:** the public page has always shown a page in the reader's language if it has *any*
  section in it, and in English otherwise, never mixed. So a language here is a whole version of
  the page, and the editor says so. A translation of single sections would need the public page to
  change; nothing asked for it.
- **Publish** needs a section in English, which every reader can fall back to. **Archive** takes
  the sections off; the neighbourhood's page still shows what's on there. An archived page is
  published again; nothing returns a page to draft (as D94).
- **The neighbourhood must be the tenant's.** The page is begun from the tenant's neighbourhoods
  (`IGeographyQueries`), since a foreign key check doesn't see row security.
- **Audit:** `curation.neighbourhood_page_created`, `_changed`, `_published` and `_archived`, the
  organiser as actor, with the language and the kind added or removed. The page records the last
  organiser to change it (`organiser_user_id`).
- **Not yet:** a hero image (media storage), and starting a language's version from a copy of the
  English.

The payloads are written in the shape the public page already reads, so the seed's pages edit the
same way. The new console words are machine drafts outside English, flagged in `@@drafts`
(`hoodpages.`, `error.hood_pages.`). `HoodPagesTests` covers the flow, refusals, both languages on
the public page and archiving; the route matrix covers who gets in.

### D96 — Who has seen my record (**accepted 2026-11-22**)

docs/plan/06 lists *Who has seen my record* among the youth screens ("every read, by whom, with
what basis and when"), and docs/plan/04 gives `audit.read` for one's own record and one's
children's: "a feature, not a side effect of having an audit log". The audit trail has recorded
every youth-record read and change since M1, and `YouthRecordHandler` records refusals so that
this screen can show them. Nothing showed them to the person. Sam chose the scope on 2026-11-22:
reads and changes, refusals shown, child profiles only for guardians, and naming who did it.
- **What's listed:** every time someone *else* read or changed the person's records, newest first,
  50 at a time. Their own actions aren't, and in a guardian's view neither are the guardian's.
  Each entry says what was done (one of about 40 short codes the app words, such as `record_read`,
  `attendance_recorded`, `application_decided`, `badge_awarded`; `other` for anything unnamed),
  whether it was **turned away**, the **basis** an organisation's access had when one was checked
  (an application, an enrolment, a guardian's share, ...), and when.
- **Who:** staff are named by **their organisation, their role there, and the job title they were
  invited with** if they have one ("Youth Coordinator at Kettle Parks (staff)"), or "no longer
  there" once they've left. *Deviation from Sam's choice of a name:* the system keeps no names for
  staff, only their email addresses, and showing a young person a staff member's address would be
  a way to reach them off the platform, which the messaging rules (D53) are built to prevent.
  Sam agreed to this on 2026-11-22. Otherwise: a guardian, the site's organisers (by role), someone viewing the public portfolio,
  BrightTime itself (the worker), or someone else with an account.
- **Finding a person's records:** the trail names records by whatever each module audits with,
  often a record's id rather than the person's. So each module that keeps records about people says
  which ids are theirs (`IAuditSubjects`): Learning (participation, goals, skills, projects,
  badges, playlists) and Enrollment (the household profiles they own or are in, their applications
  and enrolments, which attendance is recorded against). The log reads any row naming one of those
  or the person (`subject_ids &&`, served by each audit partition's GIN index). Fee payments are
  the payer's and aren't listed; conversations aren't either: the people in them see each other.
- **Routes:** `GET /me/record-log` for the signed-in person, and `GET /children/{id}/record-log`
  for a verified guardian of a child profile, as D93 has it (`record_log.child_not_found` 404,
  `record_log.guardian_view` 403, `record_log.child_claimed` 403). `older` is the next page's
  cursor. Reading either is itself audited (`identity.record_log.read`), refusals too, so a
  guardian's look shows in the young person's log once it's theirs.
- **Who may:** the check is whose record it is, not a role. A family's adult holds no role until
  they work for an organisation (as D93's guardian routes assume), so `audit.read` as a
  permission would have shut guardians out. Anyone signed in sees their own.
- **In the app:** *Who has seen your record* in the Account menu, and *Who has seen their record*
  on a verified child's page, next to their portfolio. Wording avoids "you", so an entry reads the
  same to the young person and their guardian.

No schema change. `RecordLogApiTests` covers the guardian's view (an organisation's decision,
badge and endorsement by organisation, role and title, the organiser's verification, another
organisation turned away, none of the guardian's own), nobody else, the link without activity,
and the claimed young person's own log with their guardian's actions in it.
`RecordLogScreenTests` covers the screens.

### D97 — My schedule (**accepted 2026-11-22**)

docs/plan/06 lists *My schedule* among the youth screens ("enrollments, upcoming sessions,
deadlines; .ics subscribe") and the app's screens, and M2 named it; D36 left it waiting on
enrolments, which M3 built. Sam chose the scope on 2026-11-22: the person's own and their
household's, meetings and deadlines, a one-off calendar file, and no phone notifications yet.
- **Whose:** every current enrolment on the family profiles the person owns, as check-in has it,
  and also the young person's own when someone else owns the profile: the member linked to their
  account, or an enrolment naming it (D65). Check-in still lists only the owner's
  (`IEnrolmentQueries.ForPersonAsync` is new; `ForOwnerAsync` is unchanged).
- **What:** the next four weeks. Each meeting of each enrolled activity (cancelled ones left out,
  one still under way included) with its time, the first place its page names, and whom it's
  for; the deadlines due in that time of what the person saved or began applying for (a draft's
  named by whom it's for, with a way to finish it); and offers from a waitlist waiting for an
  answer. Deadlines count only for published, live activities
  (`IListingOccurrences.DeadlinesAsync`). Offers have no expiry date in the system, so they're
  listed without one.
- **The calendar file:** `GET /me/schedule/calendar` makes an .ics of the same meetings and
  deadlines, with an alarm an hour before each meeting and a day before each deadline, worded in
  the request's language (`ReminderCalendar`, which the web's saved-list calendar uses). Each
  activity's meetings are in it once however many in the household go, and **no one's name is
  in it**: a phone's calendar may be synced anywhere. It is made on request and never kept, and
  there is no subscription address: *deviation from docs/plan/06's ".ics subscribe"*, since a
  standing link that leaked would show a stranger where and when a child will be. Adding it again
  brings it up to date (each event's UID is stable).
- **Audit:** both routes are audited as `enrollment.schedule.read` against the enrolments read,
  so a guardian's look shows in the young person's log once it's theirs (D96, `schedule_read`).
- **In the app:** *My schedule* first in the Account menu, for everyone signed in. Meetings are
  grouped by day; whom each is for is shown only when more than one person goes. *Add to your
  calendar* hands the file to the share sheet, as portfolio downloads do (D81).
- **Not yet:** reminders on the phone itself (local notifications) need a MAUI package and Sam's
  approval; the server's reminders (`/me/reminders`) already push once push is set up.

No schema change. `ScheduleApiTests` covers a household of four (two enrolled, one a young
person with their own sign-in, a draft, an offer): their meetings, a saved deadline and then the
draft's, the deadline past four weeks left out, the offer, the audit, the calendar (the shared
meeting once, no names, not stored), the young person's own schedule, and a stranger's empty one.
`ScheduleScreenTests` covers the screen.

### D98 — Staff clearances in the console (**accepted 2026-11-22**)

docs/plan/04 gives `clearances.record` to an organisation's admins (their own staff) and the
site's organisers, docs/plan/05 a status-and-expiry-only record, and docs/plan/06 the staff
page "clearance status and expiry (status only)". The table, the kinds and the currency rule
(`ClearanceCurrency`) existed from M1, but nothing recorded a clearance, so every staff member
showed none and the organiser's checklist counted everyone as unchecked. Sam chose the scope on
2026-11-22: record and warn now, enforcement later; owners and admins plus organisers; county-wide
records by organisers; notices before and at a lapse.
- **Recording:** a staff member's **Clearances** page (`/provider/orgs/{id}/staff/{membership}/clearances`),
  linked from the Staff page for owners and admins and from the organiser's review of the
  organisation. Each record is a kind, a status (not started, pending, cleared, conditional, not
  cleared, withdrawn), and for one that passed, the date it was completed and any expiry. Never a
  report, a finding or a reference: the schema has nowhere to put one. Recording the same kind
  again replaces it. A cleared record needs its completion date, which can't be in the future;
  an expiry must follow it and not have passed (`clearances.*` errors). `expired` is the sweep's
  to set. Every record is audited (`directory.clearance.recorded`, with the kind, status and reach).
- **Reach:** an organisation's record counts at that organisation only. An organiser may also
  record one for **the whole county** (`org_id` null, as the schema allows), for a check the
  county ran itself; it counts wherever the person works. Where both exist, a current one counts.
- **Readiness, shown and not enforced:** against the platform's minimum
  (`YouthFacingMinimum`: background check and mandated reporter training), each person is
  *cleared to work with young people* or not, with what's missing or expired and what expires
  within 45 days. It shows on the Staff page, the clearances page and, for organisers, a new
  **Staff clearances** section on the organisation's review. Nobody loses access: refusing
  rosters, attendance and decisions to uncleared staff waits for a county setting, so no one is
  locked out without warning.
- **The nightly sweep:** each tenant's sweep runs at 06:00 in the county's zone, booked by the
  worker at start (a waiting one absorbs the booking) and rebooking itself after each run. A
  passed clearance whose expiry has gone becomes `expired` (audited
  `directory.clearance.lapsed`); one expiring within 45 days is noticed once per expiry date
  (`staff_clearance.expiry_notice_for`). For each, the owners and admins of every organisation it
  counts at get an inbox notice (`clearance_expiring`, already in `ck_notification_kind`; it names
  the organisation, not the person, since a phone may show it locked) and an **email** naming the
  staff member by address, with a link to their clearances page. The email is a job on the worker
  (`ClearanceMailHandler`), which now sends mail through `Email:*` as the web does.
- **Not yet:** enforcement (`ClearanceCurrentRequirement`) behind a county setting, which kinds a
  county requires beyond the minimum, a staff member seeing their own, and approval of an
  organisation needing its staff cleared. *Enforcement and the county's kinds are D99.*

Schema: `directory.staff_clearance.expiry_notice_for date` (applied by hand to `brighttime_main`;
the compose volume needs it too). `ClearancePagesTests` covers the owner's and the organiser's
recording, the refusals and the staff page; `ClearanceSweepTests` the sweep, the notices, the
emails and the booking; `StaffClearancesTests` the rules and the sweep's hour.

### D99 — Clearance rules: enforcing clearances (**accepted 2026-11-22**)

D98 recorded clearances and showed readiness; this is the enforcement it left for later
(docs/plan/04 `ClearanceCurrentRequirement`). Sam chose on 2026-11-22: everyone at an
organisation, owners included; anything on a named young person's record; an organiser settings
page; off until turned on.
- **The setting:** *Clearance rules* in the organiser console (`/organiser/settings/clearances`,
  `tenant.settings`): one switch, and any kinds the county requires beyond the platform's minimum
  (background check, mandated reporter training), which are always required. Kept as feature
  flags (`clearances.required`, `clearances.also.<kind>`), so no schema change; each change is
  audited (`platform.feature_flag.changed`, `FeatureFlagSettings`). Before turning it on, the page
  says how many people at approved organisations would be refused.
- **The gate:** `ClearanceGateHandler`, a second handler on every organisation-scoped permission
  check in the console and the API, so no endpoint can forget it. It only ever fails a check.
  When the rules are on, a gated permission is refused to anyone at the organisation, whatever
  their role, without a current clearance of each required kind (theirs at that organisation or a
  county-wide one). Gated: reading a young person's record and support needs, viewing and deciding
  applications, rosters, recording attendance and offline sync, messages to families, waiving
  fees, issuing and revoking badges, endorsing skills, reviewing projects and playlist steps. A
  report that names people needs the roster permission, so it's gated too; aggregate reports,
  listings, the profile, sites, staff and recording clearances aren't, so nobody is locked out of
  putting it right. `ClearanceRules` reads the rules and each answer once per request.
- **Telling people:** each refusal is audited once per organisation and request
  (`directory.clearance.refused`, with the permission and what was missing). The organisation's
  tabs in the console say *You aren't cleared to work with young people here*, what's missing or
  expired, and that an owner or admin can record it. Readiness on the Staff page, the clearances
  page and the organiser's review is judged against the county's kinds, and says whether they're
  enforced.
- **No one records their own:** with enforcement, recording one's own clearance would open one's
  own access, so it's refused (`clearances.own`): another owner or admin records it, or an
  organiser (who may also record for an organisation's only owner).
- **Not yet:** the app shows an uncleared staff member the API's usual refusal for each screen,
  not the reason; approval of an organisation doesn't yet need its staff cleared; mentors' gig
  assignments (M6) will use the same gate. *The first two are D100.*

No schema change. `ClearanceRulesTests` covers the organiser's page, refusals for staff and owner,
the notice, the audit, the owner unable to record their own, and recovery; `ClearanceGateApiTests`
the API; the route matrix covers the new page.

### D100 — Clearance rules: saying why, and approval (**accepted 2026-11-22**)

D99 left two gaps: the app showed an uncleared staff member each screen's usual refusal (or, on the
attendance screen, nothing at all), and an organisation could be approved with nobody cleared.
Sam chose on 2026-11-22 to close both.
- **The gate acts only where it's the reason:** `ClearanceGateHandler` now refuses only where the
  permission and role would otherwise pass. Someone refused for their role is told about their
  role, and isn't audited as uncleared.
- **The API says why:** an endpoint filter on `/api/v1` (`ClearanceProblems`) replaces a 403 that
  the gate caused with `urn:brighttime:problem:clearances.not_current`, carrying `missing` and
  `expired` as arrays of kind codes. It looks up the organisation in the route (or the only one the
  request met), and only rewrites a 403, so a 404 that hides a record stays one. No endpoint
  changes.
- **The app shows it:** `ApiProblem` now keeps a problem's other text members as `Arguments`, and
  `Words.Problem` words this problem as the console's notice does: not cleared here, the kinds not
  on file and expired, and that an owner or admin can record them. A kind this build doesn't know
  is left out. The attendance screen shows it for an organisation that refused, and still lists the
  others' meetings, where before it showed *No meetings today*. A sync refused for this reason keeps
  the marks on the phone and says why (`SyncSummary.Uncleared`); they go once the clearances are
  recorded.
- **Approval:** with the rules on, an organiser can't approve or reinstate an organisation until
  every active owner holds a current clearance of each kind the county requires
  (`organisation.owners_not_cleared`, replacing D98's unused `staff_not_cleared`). The vetting
  checklist says how many owners aren't cleared. Owners, not everyone: staff are kept from young
  people's records by the gate anyway, and an organisation needs someone accountable cleared to
  run at all. The owner can't record their own (D99), so the organiser records it from the
  review's staff list.

No schema change. `ClearanceGateApiTests` covers the problem's kinds and a role refusal left
alone; `OrganiserReviewTests` the approval; `UiTests` and `OfflineRosterTests` the app.

### D101 — Pending edits to published listings (**accepted 2026-11-23**)

D15 let an edit to a published listing go live and be reviewed after, with stored revisions as
the long-term direction. This is that step. Sam chose on 2026-11-22: what the listing says waits
and its schedule goes live; an organiser approves or sends back; imports are held the same way;
always on, no setting.
- **What waits:** everything but the schedule: the kind, title, summary and description, ages
  and grades, topics, where (modality, sites, online link), cost, registration, access, languages
  and contacts. **What goes live at once** (`ListingRevisions.LiveFields`): repeats, days,
  interval, dates and times, skipped days, when it shows and is taken down, places and the
  deadline, so a corrected time is never held up (D15's reason). Those still put the listing in
  the *changed since review* lane.
- **The pending edit:** `opportunity.listing_pending_edit`, one per listing, holding the whole form
  as the provider last saved it (the revision snapshot's shape). A save to a published listing
  that changes its wording applies only the new schedule, with the approved wording, to the
  listing, and stores the form as the pending edit; families and search see the approved version.
  If the new schedule doesn't make a valid listing with the approved wording (a new kind that
  needs it, say), the schedule waits too (`holds_schedule`). A save that puts the wording back to
  what's approved drops the pending edit. The editor opens on the pending edit's wording, with the
  live schedule, and its version carries both row versions, so either moving on refuses the save.
- **The organiser:** a new lane, *Edits waiting for approval*, oldest first. A listing with an
  edit waiting is shown there and not in *changed since review*, because approving it marks the
  whole listing reviewed. The review page shows the edit field by field against what families see
  now (`ListingChanges`, split out of the D15 diff view) above the diff since the last review.
  **Approve** applies it as a save would, after checking its sites and topics are still the
  organisation's and the tenant's, and records a reviewed revision. **Send back** needs a note;
  the edit stays with the provider, who changes and saves it again or **discards** it.
- **Imports** of a published listing go through the same save, so a file can't bypass review; the
  import says how many updates wait.
- **Leaving publication:** a pending edit exists only while the listing is published. Taken
  down, the listing takes the edit's wording (nobody sees it, and it's reviewed before it's
  published again); archived, the edit goes with it.
- **Audit:** `listing.edit_held`, `listing.edit_returned`, `listing.edit_approved`,
  `listing.edit_discarded`; a move off publication notes whether a pending edit was kept or dropped.
- **Not yet:** the provider isn't notified when an edit is approved or sent back (it shows in the
  console; *D102 emails them*); translations aren't edited in the console, so they aren't held.

Schema: `opportunity.listing_pending_edit` (applied by hand to `brighttime_main` and `brighttime`;
the compose volume needs it too, from `db/schema/40-opportunity.sql` with its RLS policy and grants).
`ConsoleTests` covers held, sent back, resaved, approved, discarded and taken down, and the
concurrency refusal against a pending edit; `ProviderManagementTests` a held import;
`ListingRevisionsTests` the merge.

### D102 — Telling providers what an organiser decided (**accepted 2026-11-23**)

Nothing told an organisation when a network organiser decided on one of its listings: the
decision showed only in the console. The schema's `listing_approved` and
`listing_changes_requested` notification kinds were never sent. Sam chose on 2026-11-23: every
decision; whoever sent it in plus the owners and admins; email only, always; the organiser's note
included.
- **Which decisions:** an organiser publishing a listing (first review, or putting a taken-down
  one back), asking for changes, rejecting it, taking it down, and approving or sending back a
  pending edit (D101). A provider's own moves (submitting, withdrawing, taking it down) send
  nothing.
- **Who:** whoever submitted the listing, or saved the edit it concerns, while they're still an
  active member, and every active owner and admin; each once (`ListingDecisions.Recipients`).
- **How:** an email, booked as one job per person (`opportunity.listing_decision_email`,
  `ListingDecisionNotice` in Opportunities.Contracts) in the decision's own transaction, so it goes
  only if the decision is kept. The jobs host's `ListingDecisionMailHandler` words it in the
  county's language, as the clearance emails do (D98), and links to the listing in the console.
  No inbox notice: staff work in the web console, which has no inbox, and the app can't open a
  console page. No setting turns it off.
- **The note:** the reason for changes, a rejection or a take-down, or what to change in a
  sent-back edit, quoted in the email in its own direction with its line breaks. The job carries
  identifiers and codes only (the job table is read across tenants), so the title and the note
  are read when it's sent (`IListingDecisions`); a note that no longer stands (the listing has
  moved on, or the edit was saved again) is left out, and the email still says what was decided.
- **Not yet:** a staff member's own language isn't kept, so every email is in the county's.

No schema change. `ListingDecisionsTests` covers who's told; `ListingDecisionMailTests` the emails
as the worker sends them (the note encoded, a stale note left out); `ConsoleTests` the jobs a
published, sent-back, approved and returned listing books, and none for a refused decision or a
provider's own take-down.

### D103 — Media storage, and pictures on curation pages (**accepted 2026-11-23**)

Where media is stored was an open question, so evidence uploads, project and listing images and
curation's hero images all waited; `platform.media_object` and an `IObjectStore` shaped for S3
presigned URLs existed with nothing behind them. Sam chose on 2026-11-23: bytes in PostgreSQL;
curation hero images first; PNG and JPEG, checked; badge images (D87) left where they are for now.
- **Where the bytes live:** `platform.media_blob`, keyed by tenant and object key, beside
  `media_object`. The bytes and their metadata are written in one transaction on the Platform
  context, under the same tenant policy, and are in the same backups; nothing is orphaned by a
  failed write. The column is `STORAGE EXTERNAL`: images arrive compressed, so TOAST doesn't try
  again. `IObjectStore` (now put, read, delete) hides all of this, so an S3-compatible store can
  take over without the modules noticing; it would need a sweep for bytes whose row never commits.
- **Serving:** the application streams the bytes itself, at the website's `/media/{id}`, only for
  a media object that's `clean` and `public`; anything else, an unknown id included, is a 404. A
  media object's bytes never change (a new picture is a new object), so the response is cacheable
  for a year (`immutable`), tagged with the bytes' SHA-256, and sent with `nosniff` and a sandboxing
  content security policy. There are no presigned URLs.
- **What's accepted:** `ImageCleaner` (SharedKernel, moved out of D87's `BadgeImageFile`) reads a
  PNG or JPEG without an imaging package and drops everything that isn't the picture. A JPEG's
  orientation is the one thing it writes back, alone, so a phone photo isn't shown on its side; the
  size it reports is as shown. SVG and anything else is refused. Passing these checks is what makes
  an image `clean` for now (`scan_detail` says so): virus scanning and re-encoding stay with M5's
  media safety, and until then only adults' uploads use the library.
- **The library:** `IMediaLibrary` (Platform.Contracts) adds an image against a feature's
  `ImageRules`, hands out a public one, and removes one; adding and removing are audited
  (`media.added`, `media.removed`).
- **Hero images:** an organiser puts one picture across the top of a collection or a neighbourhood
  page, with what it shows. A collection's description is in English with one per language in its
  wording (`collection.hero_alt`, `collection_translation.hero_alt`); a page's is by locale
  (`neighbourhood_page.hero_alt`, a JSON object), English required, as a page's English sections are.
  The public page shows the description in the page's own language, or the English. A PNG or JPEG of
  up to 3 MB, at least 960 by 320 pixels and no side over 6,000, shown at 5:2 and cropped to fit;
  there's no resizing without an imaging package, so the hint asks for a modest file. A new picture
  replaces the old one, whose bytes and descriptions in other languages go with it; removing it
  takes its bytes away.
- **Not yet:** the API's collection and neighbourhood responses don't carry the picture (the app
  doesn't show curation); a public media object is fetchable by id as soon as it's added, before
  the page showing it is published (ids are UUIDv7, so not guessable from one another); badge
  images stay in `learning.badge_image`; evidence uploads, project and listing images are the next
  users.

Schema: `platform.media_blob` (with its tenant policy and grants), `collection.hero_alt` with
`ck_collection_hero_alt`, `collection_translation.hero_alt`, and `neighbourhood_page.hero_alt` with
`ck_neighbourhood_page_hero_alt`; applied by hand to `brighttime_main` and `brighttime`, and the
compose volume needs them too. `ImageCleanerTests` covers the cleaning and orientation;
`HeroImageTests` refusals, the stored and served picture, descriptions in another language,
replacing, visibility and removing, on a collection and a neighbourhood page.

### D104 — Pictures of young people's work, and upload steps (**accepted 2026-11-24**)

D103 built the media store, and left a young person's pictures for later: projects had a
`project_media` table and playlist steps an `upload_artifact` kind and an `evidence_project_id`,
with nothing behind them, so M4's evidence uploads were the one item of its scope not built. Sam
chose on 2026-11-23: project pictures and upload steps together; a picture is seen as its project
is; staff approval is what keeps a bad picture from being shown until M5's media safety; six
pictures of up to 5 MB.
- **On a project:** up to six PNG or JPEG photos, each up to 5 MB and at least 320 pixels on each
  side (no side over 8,000), each saying what it shows (up to 250 characters) with an optional
  caption (up to 300). Cleaned as D103 cleans an image, so where a photo was taken goes. Adding a
  picture, or changing what one says, makes the project a private draft again, as any change does
  (D69). Taking one away doesn't: it can only take something away from what staff approved, and a
  young person who wants a picture gone shouldn't have to wait for anyone. Removing a project
  takes its pictures' bytes with it.
- **Who sees a picture:** its media object is `private` and is never served at `/media`. The young
  person sees their own, over the signed-in API. Staff of an organisation see one while it waits
  for their review: on a project about one of their activities that's been sent to them, or on the
  project sent as the evidence for a step of one of their playlists; never before it's sent, never
  once they've decided. Anyone else sees one only on a published project of a portfolio that's
  shown, by that portfolio's link name and the project. Every one of these answers is
  `private, no-store`, `nosniff`, under a sandboxing content security policy; anything else, an
  unknown id included, is a 404. `IMediaLibrary.GetAsync` hands out a clean object's bytes
  whatever its visibility, for a caller that has decided who may see it.
- **Safety until M5:** what's checked is D103's (the type read from the bytes, the sizes, the
  metadata stripped, SVG refused); there's no virus scan or picture moderation yet. What stands in
  for them is staff approval: beyond the young person, only the staff reviewing it see a picture
  before it's approved. The app asks them to leave out other people's faces unless they say yes.
- **Upload steps:** an organisation can add a step for pictures of their work. Staff always check
  it, whatever the form says, as with a check-in. The young person sends one of their own projects
  with at least one picture (`playlists.evidence` otherwise), with a note if they like; the project
  needn't be sent for approval itself. Staff see its title, description and pictures with the step,
  and approving or sending back works as for any step. A step sent back can be sent again with the
  same project or another.
- **Where it shows:** the app's project screen adds, shows and removes pictures, drawn from memory
  (data addresses) since a page can't carry the sign-in; the playlist screen offers the projects
  with a picture for an upload step. The console's *Young people's work* shows a project's pictures
  and a step's evidence; a shown portfolio's page shows a published project's pictures.
- **Not yet:** pictures aren't in the portfolio's PDF or other downloads; the app adds and removes
  pictures but doesn't yet change what one says (the API does) or reorder them; a guardian's view
  of a child's portfolio (D93) shows no pictures; no resizing, so a large photo is sent whole.

No schema change: `project_media`, the `upload_artifact` kind and `evidence_project_id` were in the
approved schema. `ProjectPictureApiTests` covers refusals, cleaning, who sees a picture and when,
approval on adding and not on removing, the limit, removal, and an upload step from sending to
approval; `WorkReviewPageTests` and `PortfolioPageTests` the console's and the portfolio page's
pictures; the app's screen tests the pictures, the form sent, and the upload step.

### D105 — Pictures of listings (**accepted 2026-11-24**)

D103 built the media store and D104 put young people's pictures on it; a listing still had
none, though `listing.hero_media_id` and `listing_media` were in the schema with nothing behind
them. Sam chose on 2026-11-24: listing pictures next; a new picture on a published listing waits
for an organiser as D101's wording does; a main picture and up to four more; the organisation's
logo left for later.
- **On a listing:** up to five PNG or JPEG photos, each up to 3 MB and at least 640 by 360 pixels
  (no side over 6,000), each saying what it shows (up to 250 characters), cleaned as D103 cleans
  an image. The main one is `hero_media_id`, always one of its live pictures: the first added,
  until the provider chooses another, and the next one when it's removed. The console has a page
  of its own for them (*Pictures*, linked from the listing editor), so the editor's form stays as
  it was.
- **Waiting for an organiser:** on a draft, a listing sent back or one taken down, a picture is
  part of the listing, reviewed when it's sent in. On a published listing a new one is `waiting`
  (`listing_media.state`, new) with the listing's pending edit, which one is made for it if
  there's none: approved, it's live (and the main one if there was none); sent back, it waits
  still; discarded, it goes, bytes and all; with the listing taken down it's live, to be reviewed
  before it's published again; archived, it goes. A save that puts the wording back keeps a
  pending edit that still holds pictures. Removing a picture, saying what one shows, and choosing
  the main one act at once: the first only takes something away from what was approved, and the
  other two put the listing among those changed since review (D15). A pending edit that held
  nothing but a picture that's then removed goes too.
- **Who sees it:** a listing's picture is a `public` media object, served at `/media/{id}` as
  D103's are, from the moment it's added; nothing shows it to families until it's live on a
  published listing, and its id is in the console only. That's what stands in for moderation
  until M5, as staff approval does for D104's.
- **Where it shows:** the main picture across the top of the listing's page and beside its card
  wherever cards are (search, collections, organisation and neighbourhood pages, saved), and the
  others on its page under *Pictures*; what a picture shows is marked in the listing's own
  language. The organiser's review shows the waiting pictures with the edit. The public API's
  listing has `pictures` (the main one first) and `primaryLanguage`, and its search results a
  `picture`; the app shows them, from the website's `/media`.
- **The finder:** `listing_search` carries `hero_media_id` and `hero_alt` (new), copied by the
  projection, because the finder's role reads nothing else (D13). Its query only selects the two
  columns more.
- **A seasonal clone** shares its original's live pictures, so a picture's bytes are removed only
  once no listing points to it.
- **Not yet:** the organisation's logo; reordering beyond choosing the main picture; resizing, so
  a card fetches the whole photo; listing pictures in imports; the changes-since-review diff
  doesn't list a described picture or a new main one, though they put the listing in that lane.

Schema: `listing_media.state` (`live` or `waiting`) and `listing_search.hero_media_id`/`hero_alt`;
applied by hand to `brighttime_main` and `brighttime`, and the compose volume needs rebuilding.
`ListingPicturesTests` covers the refusals, waiting and approval, the page and the card, describing,
removing, discarding, the limit, the main picture, another organisation, a clone sharing pictures
and a listing taken down; `ListingPictureApiTests` the API and the app's client; the app's screen
test the listing and its card.

### D106 — Smaller copies of public pictures (**accepted 2026-11-26**)

D105 put a listing's main picture beside its card, and every card fetched the whole photo, up to
3 MB; ImageCleaner (D103) reads only an image's headers, so it couldn't make a smaller one. Sam
chose on 2026-11-25: smaller copies next; SkiaSharp to make them; made as a picture is added, and
by the jobs worker for those added before; 480 and 1,280 pixels wide, as WebP.
- **The package:** SkiaSharp 4.155.0 (MIT) and its Linux build without dependencies, for the
  containers, in `Modules.Platform` alone: the app takes none. It was the newest release more than
  two weeks old.
- **A real decode:** every image `MediaLibrary` keeps, private ones too, is now decoded after it's
  cleaned, and one that doesn't decode whole, or decodes to another size than its header says,
  isn't kept: the feature refuses it as it refuses any file that isn't a picture. A file of JPEG
  headers around nonsense got in before. A JPEG is decoded only as large as the largest copy needs
  (an eighth at the least, for a private one); a PNG whole. At most two decodes run at once in a
  process, since a 6,000-pixel PNG takes 144 MB.
- **The copies:** a public image gets one at each of 480 and 1,280 it's wider than, as wide as
  that and as tall as the original makes it, turned as the image is shown (WebP carries no
  orientation), lossy WebP at quality 80: halved, then one cubic step. They're in
  `platform.media_variant` (new), their bytes blobs of their own (`images/{id}-480.webp`), written
  in the same transaction as the image; `media_object.sized_at` (new) says they're made. Removing
  an image removes its copies' bytes. A private image gets none.
- **Served:** `/media/{id}/480` and `/media/{id}/1280`, as `/media/{id}` is: public and clean
  only, a year, `nosniff`, sandboxed. Where there's no copy, a redirect to the original: kept a
  year when the image isn't wider than that size, and `no-store` while the worker hasn't made it
  yet. Any other size is a 404.
- **Where:** a card takes the 480 copy; a listing's, collection's or neighbourhood page's main
  picture takes the 1,280 one with a `srcset` of both, sized to the 44rem column; a listing's other
  pictures the 480 one with the same `srcset`. The app does the same from the website. The console
  still shows originals, since that's what an organiser reviews.
- **Pictures added before:** at its start the jobs worker books a run per tenant
  (`platform.media_sizes`), which sizes 20 at a time, each in its own transaction, and books the
  next run while a batch comes back full. One that doesn't decode is marked sized with no copies,
  logged, and not tried again; the original stands in.
- **Tests' JPEGs** are now real ones, encoded by Skia, so the test projects that make them
  reference SkiaSharp too.
- **Not yet:** copies of private pictures (a young person's, D104), `width` and `height` on the
  page's images, and a copy for an organisation's logo, which isn't built.

Schema: `media_object.sized_at`, the `media_variant` table and a partial index on the images
still to size; applied by hand to `brighttime_main` and `brighttime`, with the table's tenant
policy and grants, and the compose volume needs rebuilding. `ImageSizerTests` covers the copies,
PNGs, the sizes an image isn't wider than, all eight orientations and the refusals;
`MediaSizesTests` the copies made on adding, serving, the redirects, private pictures, a file that
doesn't decode, removing, and the jobs worker's run.

### D107 — Project pictures in the printable portfolio (**accepted 2026-11-26**)

D104 left a project's pictures out of the portfolio's downloads. Sam chose on 2026-11-26: the
printable portfolio next; every picture of each approved project, with its caption; made small as
the PDF is made, with no stored copies; a section per project in place of the projects table.
- **Which:** each project staff approved (approved or published), as the projects table took, with
  every picture in the project's order. A project still a draft or waiting for review, and its
  pictures, stay out. A picture that's gone or doesn't decode is left out; the rest still print.
- **Made small:** `IMediaLibrary.GetPrintCopyAsync` (new) reads a clean picture of any visibility
  and makes a JPEG of it with D106's `ImageSizer`: its longest side at most 1,000 pixels, turned
  as it's shown, on white where it's see-through, at quality 85. Made when asked and never kept,
  one picture at a time under D106's limit of two decodes a process, so an export holds only small
  copies, not up to six 5 MB originals a project, each decoded whole (an 8,000-pixel PNG is
  256 MB). QuestPDF then takes each down again to the size it's printed at, at its 288 per inch.
  That's two layers where Sam's choice named QuestPDF's alone: on its own it would hold every
  original, decoded, while it lays the PDF out.
- **Laid out:** a report can now have groups after its tables (`ReportGroup`, `ReportEntry`,
  `ReportPicture`). In the portfolio, "Projects" comes after badges, each project with its title,
  then its activity and organisation, then its pictures two to a row, each at most 210 points tall
  and kept whole with its caption: the young person's caption, or what it shows when there's none.
  A project's title isn't left alone at the foot of a page. With no approved projects the section
  isn't there (the empty table was). A spreadsheet or CSV of a report with groups lists each entry
  as a row of its title and lines, with no pictures; no portfolio is downloaded as one.
- **Who:** the young person's own download, and a guardian's of a child profile (D93), which
  already took the same facts: a guardian now sees the pictures of their child's approved projects
  in it.
- **Not yet:** what a picture shows is marked for screen readers (`SemanticImage`), but QuestPDF
  writes that only in a tagged PDF (PDF/UA), which the reports aren't yet; until then a picture
  with its own caption prints that, and what it shows isn't in the file. Pictures aren't in the
  Open Badges or CLR files, which carry credentials, not work.

No schema change. The projects table's column heading `portfolio.export.col.project` is gone from
the catalogues. `ImageSizerTests` covers the print copy (its size, a phone photo turned, a small
one left as it is, a see-through PNG on white, the refusals); `ReportRenderingTests` the PDF's
pictures in either direction and the spreadsheet and CSV rows; `ProjectPictureApiTests` an export
with an approved project's two pictures and not a draft's.

### D108 — Tagged PDFs for screen readers (**accepted 2026-11-26**)

D107 marked what each picture shows, but QuestPDF writes that only into a tagged PDF, and no
report was tagged. A county platform's documents fall under the ADA Title II web rule (WCAG 2.1
AA), PDFs it hands out included. Sam chose on 2026-11-26: every PDF, through the one renderer;
tests that read the PDF's structure, with a hand check in veraPDF or PAC; a picture's description
read out and its caption shown.
- **Which:** every PDF `ReportRenderer` makes: the provider reports (roster, attendance,
  participation) and the portfolio, a young person's and a guardian's of a child profile. They're
  PDF/UA-1 (QuestPDF's `PDFUA_Conformance`; no new package).
- **Tagged:** the report's language (`ReportDocument.Language`, new, from the catalogue's culture:
  `en`, `es`, `ar`, `zh-Hans` and so on) and its title, shown as the window's title. The title is
  a first heading, a table's or group's heading a second, an entry's title a third, each table or
  group a section; a table's header cells are headers of their columns; lines and notes are
  paragraphs.
- **Pictures:** each is a figure read as what it shows (the young person's description). A
  caption of their own is tagged as its caption, so it's read after. A caption that only repeats
  the description (there's none of their own) is printed but left out of what's read, so it
  isn't read twice.
- **Pages:** the title and what it covers are now at the top of the first page, in the body, and
  read once. From the second page they're a small running head, as page numbers are, left out of
  what's read. Before, every page repeated them in full.
- **Not yet:** a name in a script no installed font covers is still drawn with a fallback (D57's
  open font question), and such a glyph fails a PDF/UA check; the hand check should try an
  Arabic, Bengali and Chinese name. A name in another language than the report's isn't marked as
  such. Total rows are body rows, not a table foot.

QuestPDF warns that a PDF/UA document isn't byte-for-byte reproducible (it carries a fresh id and
time). Nothing relies on that: files are made when asked and never kept or compared. No schema
change. `ReportRenderingTests` reads the structure (the PDF/UA identifier, language, headings,
figures with their descriptions, one caption, table headers, a long table in Arabic over pages
with one first heading); `ProjectPictureApiTests` a real export's descriptions and language.

### D109 — An organisation's logo (**accepted 2026-11-26**)

`directory.organisation.logo_media_id` was in the schema from the start, unused. Sam chose on
2026-11-26: the logo next; on the organisation's page, its listings' pages (web and app) and in the
console, with search cards keeping the listing's own picture; live at once, like the rest of the
profile; PNG or JPEG of up to 2 MB, at least 200 pixels each way, at most four to one.
- **Adding:** owners and admins (`orgs.edit`) add, replace or remove it on the organisation's
  profile page (`OrganisationLogos` in Directory). It's a public media object (D103), checked,
  cleaned and given its smaller copies (D106) like any picture; `ImageRules` gains `MaxAspect`,
  so a banner more than four times as wide as it's tall, or tall as it's wide, is refused. A new
  logo replaces the old, whose bytes are removed once nothing points to them; two changes at once
  can't both let go of the same one (the organisation's row version), and the loser is told to
  look again.
- **Live at once:** as with every other profile edit, an approved organisation's new logo is on
  its pages straight away, and `organisation.logo_set` is in the audit log. It's shown only where
  the organisation is: its public page and listing bylines exist only once it's approved, though
  the bytes, like a listing's waiting picture (D105), are at `/media/{id}` for anyone with the id.
- **Taken down:** an organiser sees it on the organisation's review page and can take it down
  (`organisation.logo_removed`, `by: organiser`, with no organisation as actor). The organisation
  isn't told beyond seeing it gone; it can add another.
- **Shown:** on the organisation's page beside its name, in a listing's byline beside the linked
  name (web, and the app's listing screen), and on the console's profile and review pages. It's
  fitted whole inside a square on white, so a see-through logo shows on a dark page, from the
  480-wide copy. It has no description: always beside the name it stands for, it's decoration
  (`alt=""`, which Blazor writes as a bare `alt`); in the console, where it stands alone, it's
  "Your organisation's logo".
- **API:** `logo` (a media id, or null) on the public organisation and on `organisation` in a
  listing's detail and each search result; the app's `OrganisationRef` has it too.
- **Not yet:** the logo isn't the issuer image in Open Badges or CLR files, nor on search cards
  or the printable reports. SVG isn't taken (it would need a sanitiser).

No schema change. Tests: `OrganisationLogoTests` (refused files, added with its copy and audit,
shown on both pages, replaced, taken down by an organiser), `OrganisationLogoApiTests` (profile,
listing and result, through the app's client), and an app screen test for the byline.

### D110 — The organisation's logo as its badges' issuer image (**accepted 2026-11-26**)

D109 gave organisations a logo; Open Badges lets an issuer's profile carry an image, which wallets
and backpacks show beside its name. Sam chose on 2026-11-26: this next; at one stable address
rather than the logo's media id; on the OB 3.0 issuer and achievement creator and the OB 2.0
issuer, not in the CLR.
- **The address:** `GET /api/v1/public/issuers/{org}/image` serves the organisation's logo as it
  is now, as it was added (PNG or JPEG: what every wallet reads, where the smaller copies are
  WebP), `public, max-age=3600` with its tag, `nosniff` and a sandbox policy. A signed credential
  can't change, and D109 removes a replaced logo's bytes, so a credential naming the media id would
  point at nothing after the first change; this address keeps working, and shows the new logo
  within the hour. It answers 404 when the organisation has no logo, hasn't defined a badge (so
  isn't an issuer), or is the county's own issuer (D68), which has none. It serves the logo
  whatever the organisation's status, as its badges stand when it's suspended; an organiser's
  take-down (D109) removes it here too.
- **OB 3.0:** a credential signed while the organisation has a logo carries
  `issuer.image` and `achievement.creator.image` as `{ "id": <the address>, "type": "Image" }`;
  one signed without, neither. The hosted achievement names it while there's a logo.
- **OB 2.0:** the hosted Issuer document has `image` (the address) while there's a logo.
- **The CLR** (D68) is left alone: its issuer is the county's site, and each activity's
  achievement doesn't name an organisation as creator.
- `IDirectoryQueries.GetOrganisationLogoAsync` is how Learning learns of the logo; it reads no
  Directory table.
- **Not yet:** the logo on the badge's own check page (D77), and a caption on the image.

No schema change (`learning.issuer_profile.image_media_id` stays unused: the logo is the
organisation's, so it's read where it lives). Tests: `BadgeApiTests` (none named and 404 before a
logo; named on the credential, achievement and OB 2.0 issuer after; served, replaced through the
same address, then 404 and no longer named once removed; the county's issuer and a stranger 404).

### D111 — Pictures on the badge check page (**accepted 2026-11-26**)

The page anyone opens to check a badge (`/badges/{slug}`, D77) said everything in words and
showed no picture. Sam chose on 2026-11-26: the badge's picture and the issuer's logo; the
picture described and the logo not read out; both kept, greyed, once the badge no longer stands.
- **The badge's picture:** beside its name at the top, its own (D87) or the generated one, from
  the address its credentials name (`/api/v1/public/badges/classes/{id}/image`), on the same host
  since the proxy sends `/api/` to the API (as the page's link to the credential already is).
  It's described as "The {badge} badge", the console's words for it.
- **The issuer's logo:** beside the issuer's name, the organisation's logo as it is now (D109),
  from the website's card copy (`/media/{id}/480`), with an empty `alt`, as on the D109 pages.
  It's shown whatever the organisation's status, as with its issuer image (D110). An issuer that
  isn't an organisation, or one without a logo, shows only its name.
- **Revoked or expired:** the page keeps both pictures, greyed and faded (`.badge-check.revoked`,
  `.badge-check.expired`), beside the notice that says it no longer stands. Expired is greyed
  too, as it no longer stands either.
- `Verification` gains `BadgeClassId` and `IssuerLogo`, which the API's answer at
  `/public/badges/{slug}` leaves out (`[JsonIgnore]`): software reads both from the credential.
- **Not yet:** a caption on the issuer image in the credential.

No schema change. Tests: `PortfolioPageTests` (the picture and its description, the logo's empty
`alt`, the revoked state, an issuer with no organisation or no logo).

### D112 — Badge pictures in the media store (**accepted 2026-11-26**)

D87 kept a badge's own picture in `learning.badge_image` "until media storage is decided"; D103
decided it, and `badge_class.image_media_id` was in the schema from the start, unused. Sam chose
on 2026-11-26: move them now; public at once, as D105's waiting pictures and D109's logos; D87's
limits kept.
- **Kept:** a draft's picture is a public media object (`IMediaLibrary.AddImageAsync` with
  `BadgeImageRules.Image`: PNG or JPEG of up to 512 KB, 64 to 2,048 pixels each side), cleaned,
  decoded and given its smaller copies (D106) like any picture, and `badge_class.image_media_id`
  points at it. `BadgeImageFile` is gone: one cleaning path, not two. The messages are D87's.
- **Replaced or removed:** the update names the picture it replaces, so two changes at once can't
  both let go of one and leave the other's bytes with nothing pointing at them; the later one
  looks again. The picture let go is removed, bytes and all. A picture the badge refuses (it was
  published meanwhile) is removed again.
- **Shown:** nothing changes where a badge's picture is fetched by badge
  (`/api/v1/public/badges/classes/{id}/image` serves the original, PNG or JPEG, only once it's
  published; credentials name that). The console's badge page and the badge check page (D111)
  now show the 480-wide copy from `/media/{id}/480`, where they had the bytes inline or the
  original; the generated picture is as before. A draft's picture, like a listing's waiting one,
  is at `/media/{id}` for anyone with the id, which only its organisation's staff see.
- **API:** `BadgeClassView` gains `image` (the media id, or null) beside `hasImage`.
- **Schema:** `learning.badge_image` is dropped. Nothing is deployed, so there's no data to move;
  rebuild the compose volume. The worker registers `IMediaLibrary` too, as it awards playlists'
  badges through `Badges`.

Tests: `BadgeApiTests` (kept public, a refused picture leaves the one it had, a new one replaces
it and the old is gone, served without its text chunk), `BadgePagesTests` (the console shows the
copy; removed, bytes and all), `PortfolioPageTests` (the check page shows the copy).
`BadgeImageFileTests` is gone (`ImageCleanerTests` covers the cleaning); its PNG maker is
`BadgeTestImages`.

### D113 — Typo tolerance as a fallback (**accepted 2026-11-27**)

plan/03 named the next step after D6's typo tolerance: run the trigram arm only when full text
finds too little. Sam chose on 2026-11-26: this next; typo tolerance only when the words, as
written, match nothing (pushing back on plan/03's "less than a page", under which the result set
would depend on the page size); verified by tests and a re-measure of the plans.
- **How:** every text search first asks whether its words match any listing with its filters
  (`SearchQueryBuilder.BuildWordProbe`: `select exists (…)`, every listing, not a page), in the
  finder's own transaction. If so, the search, its pages and its map counts are by full text
  alone; if not, by `<<%` alone (`TextMatch.Words` or `.Typos`). Never an OR. A typo match has no
  full-text rank, as before (it was 0 for those rows then too).
- **Measured** (synthetic load v4, medians): "robotics" 30 → 23 ms; "robtics" 45 → 47 ms, the
  same, as the operator's cost is on the candidates, not the OR; the probe under 0.1 ms. plan/03
  has the plans and why the misspelt query didn't gain.
- **Precision:** a correctly spelt word no longer gathers near misses ("readiness" found 54
  listings, 48 of them "reading"; now its 6).
- **Pages:** each page asks again. A listing published or withdrawn between pages could, in
  principle, switch a search between the two; the cursor doesn't carry the choice.
- The reference query (`db/queries/search-listings.sql`) gains `$17 text_match`. The sample
  finder (no database) never had a typo arm, and is unchanged.

No schema change. Tests: `QueryBuilderTests` (each arm alone, the probe, the map counts),
`KettleSeedDatabaseTests` (a word spelt right finds only what its words find; the typo cases
as before), `FinderPlanTests` (05 is chosen as typos, the probe uses an index; the recorded
plans for 02, 05, 06 and the new 08 refreshed).

### D114 — Held messages: the county's moderation queue (**accepted 2026-11-27**)

D53 holds an adult's message to a young person when it looks like an attempt to take the
conversation off the platform, and nothing let a held message out or took it away: it stayed held
for good. Sam chose on 2026-11-27: this as M5's first piece of moderation; county moderators only,
nobody of the sender's organisation; release or remove, each with a reason, recorded in
`moderation_action`, and the sender sees the outcome.
- **Who:** docs/plan/04's `moderation.triage` and `moderation.remove`, now defined and given to
  network organisers and moderators (●), and to nobody else. **Not the platform admin**, against
  what the question put to Sam said: plan/04 gives them neither, and a message to a young person
  is youth data, which the platform admin never has (`RolePermissionTests`). plan/04's "◐ org" for
  a provider admin's `moderation.remove` is for content in its own spaces (M5) and isn't granted
  here. The seed gains `moderator@kettle.example.org`, with the moderator role alone.
- **Never the sender's organisation:** the sender, or any member of the organisation the
  conversation belongs to (its admin reading along among them), is refused
  (`moderation.own_organisation`), and the queue says another moderator decides that one.
- **The queue** (`/organiser/moderation`, `HeldMessages`): held messages oldest first, at most
  100, each with its organisation, conversation subject, the sender's role (never a name), the
  screen's reasons in words, and the three messages before it, so a moderator can tell "add me"
  from "add me to the carpool list". Reading it is audited (`moderation.held_read`, the page is a
  `[YouthRecord]`).
- **Release:** the message is sent, with its time set to the release, so it lands where the young
  person will read it and counts as unread; the other participants are told as for any message
  (`Conversations.NotifyAsync`, factored out of sending). Refused into a closed conversation
  (`moderation.closed`), and when a contact restriction now keeps the sender from a young person in
  it (`moderation.restricted`); removing is always possible. The original time is in the audit
  trail and the moderation record.
- **Remove:** `state = 'removed'`, with who and when. Nobody sees it but its sender, who sees it
  marked "Removed by a moderator" in the console and in the app (`ConversationMessage.IsRemoved`).
  The moderator's reason isn't shown to the sender.
- **Once:** each change is conditional on the message still being held, so two moderators at
  once get one decision and one `moderation.not_held`. A reason of 1 to 1,000 characters is
  required (`moderation.reason`; the schema's `ck_moderation_reason` too). Each decision is a
  `moderation_action` row (`publish` or `remove`, target `message`), append-only by trigger and
  grant, and an audit event (`moderation.message_released`, `.message_removed`).
- **Not in this:** warning or muting the sender, reports from users (`community.report`), and
  telling the sender's organisation. Screening itself is unchanged (D53's contact-exchange screen;
  Q8 is still open).

No schema change: `moderation_action` and the message states were in `70-community.sql` from the
start. Tests: `HeldMessagesPageTests` (the queue, release and the young person told, removal and
the sender's view, no reason, twice, the sender and the admin reading along refused, a closed
conversation, a provider kept out, a moderator kept out of the organisers' other pages),
`RolePermissionTests`, `KettleSeedTests`, and the route matrix covers the new page.

### D115 — Reporting a message (**accepted 2026-11-27**)

D114 gave moderators what screening held; nothing let a person report what got through. Sam chose
on 2026-11-27: reporting a message next; a message, by the people in its conversation; a moderator
dismisses, removes or escalates, each with a note, and moderators are told of a critical report
at once.
- **Making a report:** `POST /api/v1/reports {targetKind: "message", targetId, reason, details?}`
  (plan/05's "report anything", messages only so far: `reports.target` otherwise). Anyone still in
  the conversation reports a sent message someone else wrote: a young person, a family, staff, or
  the admin reading along. Anything else is `reports.not_found`, as for a message they can't see.
  The reasons are `ck_report_reason`'s nine that fit a message; the app words them for a young
  reader ("Asking to keep secrets, meet up, or talk somewhere else" for `grooming_concern`) and,
  in the form, says to call 911 if someone is in danger now and 988 for thoughts of self-harm.
  Reporting the same message again while the first waits returns the first. The message stays
  until a moderator decides; the app marks it reported for the rest of that visit.
- **Severity is the reason's, not the reporter's:** `grooming_concern` and `self_harm` critical
  (the schema's comment on `ck_report_reason`); sexual content, violence, harassment and hate
  high; the rest normal (`ReportReasons.SeverityOf`). The queue sorts by that rank:
  `ix_report_queue`'s `severity desc` would sort the text, putting normal first, so the order is
  the application's, not the index's.
- **Told at once:** a critical report books one email per moderator (`moderation.triage`, by role:
  `IIdentityQueries.GetUsersWithPermissionAsync`), none to anyone of the conversation's
  organisation, the reporter or the sender (`CriticalReportNotice`, `CriticalReportMailHandler`).
  The email gives the reason in words and a link to the queue, and nothing of the message.
- **The queue:** `/organiser/moderation` is now **Moderation**, reports first, then D114's held
  messages. Each report shows its reason and severity, who reported it by role and what they
  said, the organisation, the message with the three before it, and, for a critical report not
  acknowledged within the hour, that it's overdue.
- **Deciding:** **Take this on** acknowledges a report and assigns it (`triaged`). Then, with a
  note of 1 to 1,000 characters: **Remove the message** (state `removed`, as D114's removal, and
  every report of that message waiting is `actioned` with the note); **Dismiss the report**
  (`dismissed`, the message stays); or **Escalate**, the mandated-reporter hand-off: `escalated`
  with the note of what was done and who was told, the message removed too if the moderator ticks
  it. Escalation is offered on every report, not only critical ones: a moderator may find
  grooming behind a "spam" report. Each decision acknowledges the report if nobody had, is a
  `moderation_action` row with its `report_id` (`remove`, `no_action`, `escalate_external`), and
  an audit event (`reports.acknowledged`, `.dismissed`, `.message_removed`, `.escalated`; reading
  the queue is `reports.read`). Nobody decides a report of their own organisation's conversation,
  their own report or their own message (`reports.own_organisation`); a decided report isn't
  decided again (`reports.not_waiting`).
- **Not in this:** reports of listings, users or spaces; telling the reporter the outcome;
  a report button in the provider console (staff report through the app or the API); a list of
  escalated reports to follow up; and a second email if a critical report is still waiting after
  the hour.

No schema change: `community.report` was in `70-community.sql` from the start. Tests:
`MessagingApiTests` (reporting, severity, the emails booked, once, refusals),
`ReportQueueTests` (the order and overdue mark, taking on, escalating with removal, dismissing,
removing with every report of the message settled, the records, the organisation refused, a
decided report), `CriticalReportMailTests` (the email).

### D116 — Moderation history, and closing escalations (**accepted 2026-11-27**)

M5's acceptance asks that the moderation audit trail reconstruct every decision, and that a
mandated-reporter escalation be a documented, testable workflow. D114 and D115 recorded the
decisions, but nothing read them back, and an escalated report left the queue with nowhere to
follow it up. Sam chose on 2026-11-27: the history next; an escalation is closed with an outcome
note; the history is for the queue's moderators, never of their own organisation.
- **The history** (`/organiser/moderation/history?message=…`, `ModerationHistory`): one
  message as it stands (organisation, subject, the sender's role, the text, its state now), then
  what happened to it, in order: screening's decision and reasons; each report, by the reporter's
  role, with its reason, severity and their words; when it was taken on and by whom; each
  moderator's decision (released, removed, dismissed, escalated) with who and their note; and an
  escalation's close with its outcome. Moderators are named by their address; nobody else by name.
  Without `?message=`, the county's 50 most recent decisions, each linking to its message.
  Every queue item links to its history.
- **From the records, not the audit log:** each step's own row (`screening_result`, `report`, the
  append-only `moderation_action`), so the story doesn't depend on reading back thousands of audit
  rows. Reading it is audited (`moderation.history_read`).
- **Screening is now recorded:** each screened message (an adult's message into a conversation
  with a young person) gets a `community.screening_result` row: provider `contact_exchange`,
  `pass` or `hold`, the reasons as labels, and when. plan/09 asks for screening results to be
  recorded; the table was there from the start and nothing wrote it. A message held before this
  shows its hold without a time, from the message's own `screen_result`.
- **Closing an escalation:** escalated reports wait in the queue under **Escalated, waiting for
  the outcome**, with the escalation note, until a moderator records how it ended (1 to 1,000
  characters, such as the agency's reference). The report becomes `actioned` with the outcome as
  its resolution, and the close is a `moderation_action` (`no_action`: nothing more for
  BrightTime to do) with its `report_id`, so it has an actor; the history shows a `no_action`
  after an escalation as the escalation's close. Audited as `reports.escalation_closed`; reading the
  list is `reports.escalated_read`.
- **Who:** the queue's people (`moderation.triage`). A moderator who is of the conversation's
  organisation, or the sender, is refused the history (`moderation.own_organisation`) and can't
  close its escalation (`reports.own_organisation`).
- **Not in this:** plan/05's `GET /moderation/history` (the console has it; the API doesn't yet),
  the history of anything but a message, and searching the history.

No schema change. Tests: `ModerationHistoryTests` (a message held, released, reported, taken on,
escalated with its removal and closed, rebuilt in order with each moderator and note; one
screening let through; the recent decisions; closing needs an outcome and leaves the list; the
organisation refused; an unknown message).

### D117 — Screening what young people write (**accepted 2026-11-27**)

M5's first acceptance criterion is that nothing youth-authored reaches another user before
screening. A young person's own messages went straight through; only adults' messages to them
were screened (D53). Sam chose on 2026-11-27: screen every message a young person writes; hold
one that shares personal information for a moderator, telling them why; and, answering Q8 in
part, local screening only for now.
- **The screen** (`LocalPiiScreen`, the first `IScreeningService`): rules on our own servers find
  a phone number (7 to 15 digits, a leading bracket allowed; a year range like "2025-2026" isn't
  one), an email address (spelt-out "(at)" and "(dot)" too), a street address (a house number and
  a street word within three words, English only), a social handle and a link, each with its
  offsets and kind; overlaps go to the first found. Any of them holds; nothing else does. No
  model reads the text and nothing leaves. It errs towards holding: "4 on Main St" is held.
- **Every message a young person writes** goes through it before it's stored as sent, whoever
  it's to (`MessageScreen.YouthPii`); an adult's message to a young person still goes through
  D53's contact-exchange screen. Anything but a pass is held, a redaction or a block too, so the
  moderator decides. A screen that throws holds the message (`screening_error`): fail closed.
- **Recorded:** a `screening_result` row for each, provider `local_pii`, the decision, the kinds
  as labels, the spans (`pii_spans`: start, length, kind), the rules' version (`local-pii-1`)
  and how long it took. D116's history shows it.
- **Told why:** the sender's own held message carries its reasons (`MessageView.HeldFor`,
  `ConversationMessage.HeldFor` in the app), and the app says "Held for a moderator because it
  seems to share a phone number. Only you can see it. To send it now, write it again without
  that." Others never see it.
- **The queue:** D114's held messages now hold young people's too; the moderator sees who wrote it
  by role, and "a home address" among the reasons. Release and removal are as D114.
- **Q8, in part:** local PII detection is built and always on. Abuse classification waits for a
  hosted provider and a data-processing agreement; nothing is built for it yet.
- **Not in this:** names, schools and ages (no rule finds them well); other languages' street
  addresses; screening the reporter's own words in a report (only moderators read them).

No schema change. Tests: `LocalPiiScreenTests` (each kind and where, ordinary writing passes,
the outcome), `MessagingApiTests` (a young person's number held, them told why, staff not
seeing it, both messages recorded with the screen's decision and the span).

### D118 — Screening the rest of what young people write (**accepted 2026-11-27**)

D117 screened young people's messages; their other writing still reached staff or the public
unscreened. Sam chose on 2026-11-27: the same screen on projects, playlist reflections, picture
descriptions and the portfolio; refuse and say what to take out, with nothing waiting on a
moderator (these are forms the young person is still filling in, not chat); and move the screen
to Infrastructure, registered once for every host.
- **Where it runs, each where the writing first reaches someone else:**
  - a project, when it's **sent for approval**: its title, its description, and every picture's
    description and caption. Any change to an approved project makes it a draft again (D69), so
    whatever staff or the public read was screened;
  - a playlist **reflection**, when the step is done (staff review it);
  - the **portfolio**, whenever it's saved: the display name (staff see it on every review),
    headline, bio and link name.
    A link name with seven or more digits in a row ("kwesi-91455501") reads as a phone number and is
    refused; the tests' random link names are letters only (`ApiFixture.Letters()`) for that reason.
- **A refusal** is `screening.personal_information`, 400: "Take out any phone number, email or
  home address, social media handle or link before sending this: they can't be shared here." The
  form keeps what was typed. A screen that errs refuses too.
- **Recorded as an audit event, not a `screening_result` row:** that table is Community's, and
  Learning comes before Community in the module order. Each check is `screening.checked` in the
  form's own transaction, allowed or denied, the kinds found as the reason, the form, the rules'
  version and how many spans, never the text. A refused result is returned, not thrown, so the
  row stays.
- **The screen** (`LocalPiiScreen`) moved to `BrightTime.Infrastructure.Screening`, with
  `WritingScreen` (the form check) beside it; `AddLocalScreening()` registers both, and Community,
  Learning and Learning's jobs each call it (a second call changes nothing).
- **Not in this:** goals (private, never shown); a report's own words (moderators only);
  quiz answers (choices); names in a project's text (no rule finds them well, as D117).

No schema change. Tests: `LearnerRecordApiTests` (a project sharing an email isn't sent, the
refusal's audit row), `PlaylistApiTests` (a reflection with a phone number), `PortfolioApiTests`
(a bio with a handle), `LocalPiiScreenTests` (moved).

### D119 — Muting and suspending a person (**accepted 2026-11-27**)

A moderator could act on a message but not on the person who wrote it. Sam chose on 2026-11-27:
mute and suspend; set lengths, liftable early; adults only, for now.
- **Mute:** the adult can't write in any conversation with a young person, can't open one, and an
  announcement of theirs leaves young people out (counted, as other skips are), until the mute
  ends (`messaging.muted`). Conversations with families and no young person go on.
- **Suspend:** the account's status is `suspended`, which every way of signing in already refuses,
  with `suspended_until` (new on `identity.app_user`) for when it ends. Its security stamp changes
  and its refresh tokens are revoked, so cookie sessions and access tokens stop at their next
  check; Identity books an `identity.suspension_ends` job for that time, which makes it active
  again unless a longer suspension now runs (`IAccountSuspensions`, `AccountSuspensions`,
  `SuspensionEndsHandler`). No recurring sweep: each suspension books its own end.
- **For a time:** 24 hours, 7 days or 30 days, with a reason; any moderator can lift either early,
  with a reason. Lifting a suspension makes the account active only if no other suspension of it
  is still running.
- **Recorded:** each measure is a row of the new `community.person_restriction` (who, which, why,
  by whom, from which message, until when, lifted by whom and why) and a `moderation_action`
  on the person (`mute` or `suspend_user` with `duration_hours`; `restore` when lifted); audited as
  `moderation.person_restricted` and `.person_restriction_lifted`. The message's history shows
  each, in order.
- **Where:** a held or reported message's history page, under **The sender**: what's been done to
  them so far, a form to mute or suspend, and a lift form on each one in force. The new permission
  `moderation.suspend_user` (plan/04: network organisers and moderators) guards it.
- **Who:** adults only (`moderation.adults_only` for a young person's message). Nobody of the
  conversation's organisation, and nobody on themselves (`moderation.own_organisation`).
  Suspension is booked with Identity first and recorded after; if the record then fails, it's
  lifted again, so there's never a suspension without its reason.
- **Not in this:** telling the person why (they see only that they're muted or can't sign in),
  muting or suspending a young person, and suspending an organisation (D33's own path).

Schema: `identity.app_user.suspended_until` (with `ck_app_user_suspended_until`), and
`community.person_restriction`. Rebuild the compose volume. Tests: `RestrictionTests` (no reason,
a mute stopping a message and a new conversation, lifting it, a suspension's status, stamp and
booked end, lifting it, the history in order, a young person and the organisation refused),
`SuspensionEndsTests` (an ended suspension, a longer one, one with no end), `RolePermissionTests`.

### D120 — Spaces and posts (**accepted 2026-11-27**)

M5's social learning space had a schema and no code. Sam chose on 2026-11-27: spaces and posts
first; the activity's enrolled young people join by themselves and staff are chosen; a held post
goes to the moderation queue; 13 and over only, as plan/04 has it.
- **A space** belongs to one activity: one open space per listing (`ux_space_listing_active`), a
  `cohort`, visible to its members. An organisation's staff with `spaces.manage_membership` open
  it for a published activity (the opener is its first member of staff), choose its other staff,
  and archive it; an archived space reads as it was, takes no posts, and lets the activity have a
  new one. `spaces.view` lets the organisation's staff read any of its spaces, member or not
  (T1's organisation visibility, as with conversations); only members post.
- **Its staff** are adults on the organisation's staff, with the county's clearances where it
  requires them (D99), and nobody a contact restriction keeps from a young person in it. Nobody is
  taken out if that would leave young people with fewer than two staff (`spaces.unsafe_shape`).
  Someone who leaves the organisation leaves its spaces.
- **Its young people** aren't chosen. Everyone with their own account, a live enrolment in the
  activity, and consent that allows posting in a community (`can_post_in_community`: so 13 and
  over, vouched for by an organisation, with a guardian's consent where it's needed) is a member,
  once the space has two staff and while no restriction keeps a member of staff from them; they
  leave when that stops being so. Membership is brought up to date whenever anyone opens the space
  or a list of spaces, before anything is read or written (there's no enrolment event to follow),
  and each change is audited as `spaces.membership_changed`. That reads the activity's roster on
  every open, which a cohort's size makes cheap; an enrolment event would let it stop. Two opens at
  once give way to each other (`on conflict do nothing` on the active-member index), and a reply
  is counted in its post in one statement.
- **The database's guarantee:** `set_space_member_minor()` sets `is_minor` from the account and
  refuses a child's account outright; the deferred constraint trigger `enforce_safe_space()`
  refuses a minor in a space with fewer than two adult members who aren't there as young people,
  at commit, as `enforce_safe_conversation()` does for conversations.
- **Posts and replies:** a member posts up to 4,000 characters, or replies to a published post
  (one level). Everything a young person writes is screened by `LocalPiiScreen` (D117), and an
  adult's post in a space with young people by the contact-exchange screen (D53); each is a
  `screening_result` row on the post. One that doesn't pass is `held`, with `held_reason`, shown
  only to its author with why. A muted adult (D119) can't post where young people are
  (`spaces.muted`). An author takes down their own post, published or held
  (`deleted_by_author`). Screening is shared with messages now (`ContentScreening`).
- **Names:** a young person is shown as the activity's roster names them (first name and last
  initial, when the family's share names them; D44), to everyone in the space, or as "a young
  person"; staff appear to young people only as the organisation's staff, and to their colleagues
  by email. Account ids never leave the server.
- **Held posts** join the moderation queue (**Posts held**, `HeldPosts`): the space, who wrote it
  by role, why, and the post it answers. A moderator publishes it (as of then) or removes it, with
  a reason, as a `moderation_action` on the post (`publish`, `remove`) and an audit event; never
  someone of the space's organisation (`moderation.own_space`). Publishing is refused once the
  space is archived, its author has left, or the post it answers is gone.
- **Where:** the console's **Spaces** tab (`/provider/orgs/{org}/spaces`, a space's page with its
  people, posts and forms); the app's **Groups** (young people only), from `GET /spaces`,
  `GET /spaces/{id}`, `POST /spaces/{id}/posts` and `DELETE /spaces/{id}/posts/{post}`. New
  permissions `spaces.view` and `spaces.post` (young people, programme staff, provider admins) and
  `spaces.manage_membership` (programme staff, provider admins), all behind the clearance gate.
- **Not in this:** notifications of new posts, pictures in posts, reporting a post (plan/05's
  "report anything"; D121), a post's moderation history page (D121), guardians' view of their children's
  spaces, challenges, submissions, rubrics, feedback and the showcase, mentors (M6), and live
  updates (`/hubs/space/{id}`).

Schema: `ux_space_listing_active` replaces `ix_space_listing`; `set_space_member_minor()` and
`enforce_safe_space()` with their triggers. Rebuild the compose volume. Tests: `SpacesTests`
(opening, joining with two staff and consent, a held post published by a moderator, the second
member of staff kept while young people are in it, a muted adult, leaving with the enrolment,
archiving; the database refusing one adult), `SpacesApiTests` (the app's side), `RolePermissionTests`,
and `ConsoleRouteMatrixTests` (a space's page refuses another organisation's owner).

### D121 — Reporting a post, and a post's history (**accepted 2026-11-28**)

D120 left posts out of plan/05's "report anything", and its moderators' decisions on held posts
out of the history D116 reads back, so M5's "the moderation audit trail reconstructs every
decision" no longer held for spaces. Sam chose on 2026-11-28: reporting posts and their history
next; any member of the space reports; a removed post's replies stay.
- **Reporting:** a member of a space (a young person from the app's **Groups**, staff from the
  space's page in the console) reports a published post someone else wrote there, with the same
  reasons as a message and what happened if they say; `POST /reports` takes `targetKind: "post"`.
  Nobody reports their own post, or one in a space they aren't in (`reports.post_not_found`); a
  second report while the first waits returns the first. Grooming and self-harm are critical
  whoever reports them, and email the moderators who may decide them, as with messages (D115).
- **One queue:** reports of posts wait beside reports of messages, critical first, with the space,
  who wrote it by role, and the post a reply answers. A moderator takes one on, then removes the
  post (settling every report of it waiting), dismisses the report, or escalates it with the post
  removed too if they say; each with a note, as a `moderation_action` on the post and an audit
  event (`reports.post_removed` for a removal). Nobody of the space's organisation decides, nor
  the reporter or the author (`reports.own_organisation`). Escalations wait for their outcome as
  before (D116). `Reports` reads what a report is about through one `ReportTargets`, a message or
  a post, rather than twice.
- **A removed post's replies stay.** A post taken down, by a moderator or by its author, that has
  published replies stays in the feed as a line saying so ("A moderator removed this post", "Its
  author took this post down"), without its words or its author's name, with the replies under
  it; nobody replies to it. This changes D120, where a post its author took down hid its replies
  too. A removed reply stops counting under its post. A moderator's removed post is still shown,
  marked, to its author (as a held one removed is).
- **A post's history:** `/organiser/moderation/history?post={id}` rebuilds a post's story as a
  message's (D116): screening (passed or held, and why), each report and who took it on, each
  decision with the moderator and their note, and an escalation's close. The recent decisions now
  list decisions on posts too, each linking to its story. Held posts in the queue link to theirs.
  Muting and suspending (D119) still start from a message: a post's history has no restriction
  forms (it would need the post as the restriction's source).
- **Wording:** what said "message" in the queue's intro, the "own organisation" refusals, the
  dismissal notice, the history link and the critical-report email now covers posts too, in all
  six languages.
- **Not in this:** muting or suspending from a post, reporting a space, a person or a listing
  (the other `ck_report_target` kinds), notifications to a reporter of the outcome, pictures in
  posts, and the hosted abuse classifier (Q8).

No schema change (`report.target_kind` and `moderation_action.target_kind` already allow
`post`). Tests: `PostReportsTests` (a young person's critical report and its email, the
duplicate, her own post and an outsider refused, staff reporting from the console, the queue's
order, removal with the reply kept under the line, the history in order, the recent decisions,
a dismissal, a post its author took down keeping its reply, and the organisation's own staff
kept from the history), and `SpacesApiTests` (reporting from the app: the receipt, the duplicate,
her own post, an outsider, an unknown kind).

### D122 — Challenges and submissions (**accepted 2026-11-28**)

M5's challenges, submissions and feedback had tables and no code. Sam chose on 2026-11-28:
challenges and submissions next; a young person's work is seen by its author and the space's
staff only; written work only for now.
- **A challenge** belongs to a space. Its staff set one in the console (a title, a brief, and a
  due date if they like: the end of that day in the county's time), and close it. It opens when
  it's set (`open`), and a closed one (`closed`, with `closed_at`) takes no more work while staff
  still give feedback. The app shows a space's challenges under **Challenges** in the group.
- **Who:** setting challenges and giving feedback is docs/plan/04's `submissions.give_feedback`
  (programme staff and provider admins, for their organisation; mentors' share waits for M6),
  behind the clearance gate, and only for someone on the space's staff. Sending work is for its
  young people, as members. The organisation's other staff read a space's challenges and the work
  sent, as they read everything in its spaces (T1), but don't give feedback.
- **Work:** one per young person and challenge (`ux_submission_once`), up to 8,000 characters,
  saved as often as they like while it's a draft or sent back, and sent when it's ready; once
  sent it waits for feedback (`challenges.sent`). Two first saves at once give way to each other
  (`on conflict do nothing`). Drafts are their author's alone; other young people never see
  anyone's work, and staff see what's been sent, named as the roster names its author (D44).
- **Screening:** what a young person sends is screened for personal information (D117), and
  work that doesn't pass isn't sent: it stays theirs to change, they're told what to take out,
  and the reasons stand until they change it again, as a project's are (D118). Each send is a
  `screening_result` on the submission. A brief or feedback, where a young person reads it, is
  screened for an attempt to take them off the platform (D53) and refused, with why, if it
  doesn't pass (`challenges.screened`); a muted adult (D119) writes neither (`challenges.muted`).
- **Feedback** is a comment, and, if staff like, a decision: accept the work, or send it back for
  another go (`feedback.outcome`). A comment alone marks sent work `feedback_given`; work sent back
  takes no decision until its author sends it again. Young people see feedback from the
  organisation's staff, never by name; staff see each other's by email. Every feedback row is
  kept, so the work's history is its feedback in order.
- **Audit:** `challenges.read`, `challenges.set`, `challenges.closed`, `challenges.saved`,
  `challenges.submitted` and `challenges.feedback_given`.
- **Where:** the console's space page lists its challenges and sets one; a challenge's page
  (`/provider/orgs/{org}/spaces/{space}/challenges/{challenge}`) shows the brief, closes it, and
  shows each piece of work sent with its feedback and a feedback form. The app: a group's
  **Challenges**, and a challenge's page with the person's own work. `GET /spaces/{id}/challenges`,
  `GET /spaces/{id}/challenges/{challenge}` and `PUT /spaces/{id}/challenges/{challenge}/submission`
  (`{ body, send }`).
- **Not in this:** rubrics and scores (`rubric`, `rubric_criterion`, `feedback_score`), a badge for
  accepted work (`challenge.badge_class_id`), a project or pictures as work (`submission.project_id`),
  drafts set before opening and an opening time (`draft`, `opens_at`), notifications of a new
  challenge or of feedback, reporting a submission, mentors (M6) and the showcase.

Schema: `challenge.created_at`, `challenge.closed_at` (with `ck_challenge_closed`) and
`ix_challenge_space`; `submission.updated_at`; `feedback.outcome` (with `ck_feedback_outcome`).
Rebuild the compose volume. New permission `submissions.give_feedback`. Tests: `ChallengesTests`
(setting one from the console; a screened brief; a young person setting none; a draft, work kept
back with why and its `screening_result`, sent; another young person and the console never seeing
a draft; sent back, changed, sent again, accepted, with the feedback rows and audit; closing),
`SpacesApiTests` (the app's side), `RolePermissionTests`, and `ConsoleRouteMatrixTests`.

### D123 — Media safety: virus scanning and re-encoding (**accepted 2026-11-28**)

M5's media safety (T19) had D103's checks and D106's decode behind it, but a picture was kept as
it was uploaded, less its metadata, and never virus-scanned. Sam chose on 2026-11-28: media
safety next; clamd over TCP; the scan inline at upload, so every feature still sees only clean
pictures.
- **Scanned as it came:** a file that passes `ImageCleaner`'s type and size checks goes to the
  virus scanner as it was uploaded, before anything is kept, since that's what a scanner's
  signatures are written for. The scanner is clamd (ClamAV's daemon), by its `INSTREAM` command
  over TCP, in 64 KB chunks: no package, and nothing written to disk on our side. `Media:Clamd:Host`
  (with `:Port`, 3310, and `:TimeoutSeconds`, 30) in all three hosts. Compose runs
  `clamav/clamav:1.4`, its signatures in a volume.
- **Fails closed:** a file the scan finds something in isn't kept (`media.infected`), and the
  refusal is audited as `media.infected`, a deny, with the uploader, the signature's name, the
  engine, and the file's SHA-256 and size, but not the file. When the scan can't be done (clamd
  down, a timeout, a dropped stream, an answer it doesn't know), the file isn't kept either
  (`media.unchecked`, 503, "try again in a few minutes"). Outside Development a host without
  `Media:Clamd:Host` doesn't start. In Development without it, a test-pattern scanner finds the
  EICAR test file and nothing else, and `scan_detail` says it isn't a virus scan.
- **Made again:** a picture that passes is decoded and encoded again with Skia (D106's package):
  a PNG as a PNG, without loss; a JPEG as a JPEG at quality 90; turned as it's shown, so it
  carries no orientation; and no more than 4,096 pixels on its longest side, which also bounds the
  memory a decode takes. What's kept is that, never the upload: no metadata, no text chunks,
  nothing after the picture's end and nothing a decoder skips over. Its smaller copies are made
  from it in the same decode, and the width and height recorded are what's kept. `scan_detail`
  says how it was checked, and `scanned_at` when.
- **Kept before:** a picture from before D123 has no `scanned_at`. The jobs worker scans them
  (`platform.media_scan`, booked at start beside D106's sizing, 20 at a time, each scanned outside
  a transaction). One the scan finds something in becomes `infected`, so it's served nowhere, and
  is audited and logged as an error for someone to look at; while the scanner's down the run fails
  and the job runner tries again. They aren't made again: a media object's bytes never change,
  and they're cached as immutable.
- **Where:** every picture goes through `IMediaLibrary`: collection and neighbourhood heroes,
  listing pictures, organisation logos, badge pictures and young people's project pictures. Each
  feature says "not a picture" in its own words; the scan's two refusals are said the same
  everywhere (`MediaRefusals`). `AddImageAsync` returns a `Result<StoredImage>`.
- **Not in this:** CSAM detection (hash matching, such as PhotoDNA, needs a provider and an
  agreement) and the legal reporting path with a named person at the tenant, which T19 calls a
  process rather than a control; moderation of pictures; young people's pictures in posts,
  messages or challenge work (`post_media`, `message_media`), which this makes safe to build; a
  readiness check for clamd; files other than pictures, since nothing else is uploaded.

Schema: `media_object.scanned_at` and `ix_media_object_unscanned`. Rebuild the compose volume. The
unused `IMediaSanitiser` scaffold is gone, and `IVirusScanner` scans bytes. Tests:
`ClamdScannerTests` (what goes on the wire, OK, FOUND, errors, nothing listening, a hang-up, a
timeout, Development's scanner), `MediaSafetyTests` (made again, upright, with nothing else of the
file kept; the 4,096 limit; an infected upload refused and audited; a scanner that's down; the
worker's scan of pictures kept before), and `SqlModeCompositionTests` (Production needs clamd).
The picture tests that compared bytes with the upload now compare pixels.

### D124 — The showcase, with the young person's say-so (**accepted 2026-11-28**)

M5's showcase had a table (`showcase_item`) and no code. Sam chose on 2026-11-28: the showcase next;
challenge work staff accepted (D122) and projects staff approved (D69); staff propose and the young
person opts in.
- **Proposed by staff:** on the organisation's new **Showcase** page in the console
  (`/provider/orgs/{org}/showcase`), its staff with docs/plan/04's `showcase.approve` (programme
  staff and provider admins, for their organisation, behind the clearance gate) see the work they
  could propose (accepted challenge work in their spaces, and projects about their activities they
  approved) and propose a piece, with a caption of up to 300 characters if they like. The caption
  is shown in public, so it's screened for personal information (D117) and refused, with why, if
  it has any (`showcase.screened`). What's proposed is kept on the item as it was approved: its
  title, its words and the organisation's name.
- **Shown only when its author says yes:** the young person sees it in the app (**Portfolio** ›
  **Showcase**), and says **Yes, show it** or **No thanks**. Yes needs:
  - the showcase capability (`showcase.not_open`): nobody under 13, and a guardian's showcase
    consent where a guardian decides (a child account, or a teenager a verified guardian manages);
    a teenager without a guardian link consents for themselves, as everywhere (D4);
  - a portfolio display name (`showcase.display_name`), without their family name
    (`showcase.display_name_legal`, D80); the item is shown under it, kept as it was;
  - the work still approved or accepted (`showcase.changed`).
  The item then records `guardian_managed` and, when a guardian decides, the live consent's id
  (`guardian_consent_id`), and `ck_showcase_minor_consent` refuses a published, guardian-managed
  item without one. No is for good: each piece is asked about once (`ux_showcase_project`,
  `ux_showcase_submission`; `showcase.already`).
- **Taken down:** by its author, at any time (shown or still waiting); by the organisation's
  staff (shown, or withdrawn before an answer); or by the county's network organisers and
  moderators, from the new `/organiser/moderation/showcase` (linked from **Moderation**), which
  lists what's shown and what was taken down. Staff and the county may give a reason, which staff
  see; the author is told only that it was taken down. A take-down is for good.
- **Off by itself:** the public page shows an item only while its author may still publish to the
  showcase (a consent withdrawn or an account suspended takes everything of theirs off at once),
  and while its project is still approved or shown and its challenge work still accepted. A
  project changed after approval goes back to a draft (D69), and so leaves the showcase.
- **The public page:** `/showcase` on the website, linked from every page's footer, and `GET
  /api/v1/public/showcase` (anonymous, rate-limited, `?before=` for the next page): newest first,
  24 at a time, each with the name its author chose, the title, the words, the caption and the
  organisation, and nothing else: no account, legal name or enrolment. Every answer is `no-store`.
  The items sit behind the actor guard, so the page reads them through a definer function,
  `community.public_showcase(tenant, before, limit)`, which applies every rule above; each read is
  audited (`showcase.public_read`).
- **The app:** `GET /me/showcase`, `POST /me/showcase/{id}/answer` (`{ show }`) and `POST
  /me/showcase/{id}/take-down`.
- **Modules:** the showcase is Community's; it reads projects through a new Learning contract,
  `IShowcaseWork`, so Community may now use Learning's contracts (the module DAG gains that edge,
  which follows the schema's keys, D70). Identity answers `GetConsentBasisAsync` (whose consent
  decides a scope, and the live consent's id).
- **Audit:** `showcase.read`, `showcase.proposed`, `showcase.published`, `showcase.declined`,
  `showcase.taken_down` (with who: the author, the organisation or the county) and
  `showcase.public_read`.
- **Not in this:** pictures on the showcase (a project's pictures are private, D104); a notice to
  the young person when work is proposed, or to staff when they answer; asking a guardian from the
  showcase; reporting a showcase item; featuring or ordering items; and the showcase in the app.

Schema: `showcase_item` reshaped: `org_id`, `author_user_id`, `title`, `body`, `org_name`,
`guardian_managed`, `unpublished_by` and `unpublish_reason` added; `display_name` null until it's
shown (`ck_showcase_named`); `author_is_minor` replaced by `guardian_managed`, so
`ck_showcase_minor_consent` follows the capability calculator; `ck_showcase_text`,
`ck_showcase_unpublished`, `ck_showcase_reason`; `ux_showcase_project`, `ux_showcase_submission`,
`ix_showcase_org`, `ix_showcase_author`; the table joins the actor guard; and
`community.public_showcase()`. Rebuild the compose volume. New permission `showcase.approve`.
Tests: `ShowcaseTests` (proposing from the console, a screened caption, once per piece, the family
name refused and a new name accepted, someone who can't publish, no for good, the public page, a
project back to a draft and a withdrawn capability taking work off, the county's take-down and
what the author and staff are told, the audit; the schema's consent check), `ShowcaseApiTests` (the
app's side and the public API), `RolePermissionTests` and `ModuleBoundaryTests`.

### D125 — Rubrics and scores on challenges (**accepted 2026-11-28**)

M5's rubrics had tables (`rubric`, `rubric_criterion`, `feedback_score`) and no code. Sam chose on
2026-11-28: rubrics and scores next; rubrics are the organisation's; scoring is optional, but all
criteria or none.
- **The organisation's:** on its new **Rubrics** page in the console
  (`/provider/orgs/{org}/rubrics`), its owners and admins who give feedback
  (`submissions.give_feedback` at the admin role; programme staff are refused) write a rubric: a
  name, a top score from 2 to 10 (4 unless they say), and 1 to 8 criteria, each with a label, what
  a top score looks like if they like, and a weight above 0 and up to 10 (1 unless they say). The
  words are shown to young people, so they're screened for an attempt to take them off the platform
  (D53) and refused, with why (`rubrics.screened`).
- **Fixed once used:** a rubric can change until feedback is scored with it; after, it can't
  (`rubrics.in_use`), so a score always means what it meant: write a new one. **Archive** takes one
  out of the choice for new challenges; challenges that have it keep it, and **Offer it again**
  brings it back.
- **On a challenge:** staff choose one of the organisation's rubrics that isn't archived as they set
  the challenge, or none (`challenges.rubric`). Its young people see the criteria with the brief, in
  the app and the console.
- **Scoring:** with feedback, staff may score each criterion from 0 to the top score; if they score
  any, they score all (`challenges.scores`), so a partial score never reads as a total. A comment
  alone, and a decision without scores, stay possible. Scores on a challenge without a rubric are
  refused (`challenges.no_rubric`). Each piece of feedback shows its scores and the weighted total
  as a percentage: the sum of score × weight over the sum of top score × weight, rounded. The young
  person sees the same, from the organisation's staff.
- **Audit:** `rubrics.saved` and `rubrics.archived`; scores are part of `challenges.feedback_given`.
- **Not in this:** a rubric changed or attached after a challenge is set; per-criterion notes
  (`feedback_score.note` stays unused: the comment says why); county-wide rubrics (`rubric.org_id`
  null); rubrics on projects or playlist steps; scores in the portfolio or its exports; mentors (M6).

Schema: `rubric.created_by`, `updated_at`, `archived_at`, `ck_rubric_name` and `ix_rubric_org`;
`ck_rubric_weight` now caps weights at 10, and `ck_rubric_criterion_text`; `ck_feedback_score` caps a
score at 10 (a rubric's own top score is the application's check); `ix_feedback_score_criterion`.
Rebuild the compose volume. `Challenges.SetAsync` takes a rubric, and `GiveFeedbackAsync` scores;
`ChallengeView.Rubric`, `FeedbackView.Scores` and `.Percent` are new. Tests: `RubricsTests` (writing
one from the console and staff refused, the refusals, an archived one not offered, setting a
challenge with one, a partial and an out-of-range score refused, a full score and its total, a
comment alone, what the young person sees, fixed once used).

### D126 — Telling a young person when staff ask to show their work (**accepted 2026-11-28**)

D124 left the young person to find a showcase proposal by opening **Showcase**. Sam chose on
2026-11-28: a notice for the proposal, by the same channels as D83's work notices.
- **The notice:** when staff propose a piece of work, its author is told, with the proposal and
  through the outbox, so a proposal that fails tells nobody: "{org} asked to show your work in the
  showcase. Nothing is shown unless you say yes", opening **Portfolio** › **Showcase**
  (`/portfolio/showcase`). It names the organisation, never the work's title or words, which a
  locked phone would show. One notice per piece (`showcase-proposed:{item}`).
- **Their own switch:** a new kind, `showcase_request` (*When staff ask to show your work*), which
  a person turns off for the inbox or the phone under **Account → Notifications**, like the others.
  Push follows the account's capabilities as before.
- **Not in this:** notices for challenge feedback, a new challenge, or a take-down; a notice to
  staff when the young person answers.

Schema: `ck_notification_kind` gains `showcase_request`. Rebuild the compose volume. Tests:
`ShowcaseTests` (each author told once per piece, with the organisation's name and the link, and
not the work).

### D127 — The county's showcase take-downs in the moderation record (**accepted 2026-11-28**)

Writing the M5 report found that when the county's organisers or moderators took a showcase item
down (D124), the decision was in the audit log and on the item, but not in the append-only
`moderation_action` that every other moderation decision is in, and the reason was optional. Sam
asked on 2026-11-28 for the M5 report, and for small gaps a criterion exposes to be filled.
- **A moderation decision:** a county take-down writes a `moderation_action` (`target_kind`
  `showcase_item`, `remove`, the moderator and their reason), in the same transaction as the item.
- **A reason, always:** the county's take-down needs one (`showcase.reason_required`). The
  organisation's staff may still take their own down without one: that's the organisation's
  choice, not a moderation decision.
- **Not in this:** showcase items in D116's history page, which reads messages and posts; the
  showcase's moderation page lists what was taken down, with the reason.

No schema change (`moderation_action.target_kind` is free text). Tests: `ShowcaseTests` (the
county's take-down in `moderation_action` with its reason; one without a reason refused).

### D128 — Reporting from anywhere (**accepted 2026-11-28**)

plan/09's "report from anywhere" was built for messages (D115) and posts (D121) only. Sam chose on
2026-11-28: the rest next; anyone may report a public page, signed in or not, a few times an hour.
- **What's reported, by whom:**
  - **an item on the showcase**, by anyone, from the public `/showcase` page or `POST
    /public/reports`;
  - **a shown portfolio** (its name, headline, bio and shown projects), by anyone, from its page
    or `POST /public/reports` by its link name;
  - **a young person's challenge work**, by the organisation's staff, from the challenge's page in
    the console.

  Signed in, a report is the reporter's own, once per person while it waits, and never of what
  they wrote (`POST /reports` also takes `showcase_item`). The reasons and severities are a
  message's (D115).
- **Not signed in:** `community.report` sits behind the actor guard, so a visitor's report is filed
  by a definer function, `community.file_public_report()`. It files the report only if the item or
  portfolio is shown now, records no reporter, and says whose organisation it's about. The Web host
  (`POST /showcase` and `/portfolios/*`) and the API (`public-reports`) allow ten an hour per
  address (`Moderation:PublicReportsPerHour`).
- **Critical ones:** a visitor can't read who the moderators are either. So a critical report from
  one books a single job (`community.critical_public_report`), and the worker emails each
  moderator who may decide it, as D115's emails are.
- **The queue and the history:** each new kind shows in **Moderation** with what it is and where
  it is:
  - the showcase item, with its caption;
  - the work, with the brief it answered;
  - the portfolio, of no organisation.

  The reporter is shown as *someone not signed in* or *someone signed in* for a public page. Each
  item's story is at `/organiser/moderation/history?kind=…&id=…`, and the county's recent
  decisions include them.
- **Taking it down:**
  - **Remove** (or escalate and remove) takes an item off the showcase.
  - It marks work `removed` (`SubmissionStates.Removed`), which takes no more feedback and is on no
    showcase.
  - It has Learning make a portfolio private: Community publishes `PortfolioTakenDown`, a message
    in Learning's contracts. On the worker, Learning makes the portfolio private, keeps its link
    name, audits it and tells its owner, who can change it and show it again (screened again,
    D118).

  Each removal is a `moderation_action` and is audited (`reports.showcase_item_removed`,
  `reports.submission_removed`, `reports.portfolio_removed`).
- **Not in this:**
  - reporting a project apart from its portfolio, or a person's profile;
  - reporting from the app (its public pages open the website);
  - the young person hearing that their work was removed, or a reporter hearing the outcome;
  - CAPTCHA, for which the rate limit stands in.

Schema: `ck_report_target` gains `showcase_item` and `portfolio`; `community.file_public_report()`.
Rebuild the compose volume. Tests:
- `ReportAnywhereTests`: an anonymous report from the showcase and from a portfolio, a critical one
  booking the fan-out, a signed-in report once, the author and what isn't shown refused, the
  history by role, removing the item, escalating and removing the portfolio with Learning's
  handler run twice, staff reporting work, escalating and removing it, and the recent decisions;
- `ShowcaseApiTests`: the public API and its rate limit.

### D129 — Mentors: made by organisations, found when cleared (**accepted 2026-11-28**)

M6's first slice. The `workforce` schema had mentor profiles and availability and no module. Sam
chose on 2026-11-28: start M6 with mentor profiles; organisations add their mentors.
- **A new module, Workforce** (`BrightTime.Modules.Workforce`, with its contracts), over the
  `workforce` schema. It may use Platform's, Identity's and Directory's contracts; the module order
  and `ModuleBoundaryTests` say so. Its context is `WorkforceDbContext`, which the schema drift test
  checks.
- **Organisations make mentors:**
  - An admin gives someone the **mentor** role on the organisation's staff page, by inviting them
    or by changing a member's role. The role was in `ck_org_membership_role` all along, and is now
    offered (`MemberRoles.Assignable`).
  - An active mentor membership grants the platform's **Mentor** role (`GlobalRoleFor`), whose new
    permission `mentor_profile.manage_own` is the right to keep a mentor's profile. docs/plan/04
    gives it to more roles; for now only mentors have a use for it.
  - A mentor ranks below staff in the organisation, so the provider's console opens nothing of the
    organisation's to them.
- **The profile** (`/mentor/profile` in the console, `GET`/`PUT /me/mentor-profile`):
  - One per person, county-wide.
  - What it holds:
    - the name they're found by (`mentor_profile.display_name`, new);
    - a headline and a bio;
    - skills from the county's `skill` vocabulary, and languages from its `language` vocabulary,
      which organisers now manage too;
    - where they live (a neighbourhood, or not said), and whether they'll meet online;
    - the hours a week they'd like;
    - when they're usually free (`PUT /me/mentor-profile/availability`; on the console page, one
      time a day).

    Only someone with a mentor's role at an approved organisation writes one (`mentors.not_mentor`).
  - **Listing it** makes it `active` and searchable. Unlisting makes it `paused`. A name is needed
    to list (`ck_mentor_named`).
  - The page says whether they can be found now, and why not.
- **Search** (`/provider/orgs/{org}/mentors`, `GET /org/{org}/mentors/search?skill=&dayOfWeek=&neighbourhood=&virtual=`):
  - Who: plan/04's `mentors.search`, for programme staff and admins of the organisation, and for
    network organisers.
  - What it finds: listed mentors county-wide, by a skill, a day they're free, and where they live
    (or anyone who'll meet online), or online only.
  - What each shows: what they wrote, when they're free, the organisations they mentor with, and
    their email address to get in touch.
  - Audited (`workforce.mentors.searched`).
- **Gated on clearances:**
  - A mentor is found only while they hold a mentor's role at an approved organisation, and a
    current clearance of every kind the county requires. That is the platform's minimum plus the
    county's additions, recorded by that organisation or county-wide.
  - The gate applies whether or not the county enforces the rules for staff (D99). The gate's new
    `ClearedAsync` judges it.
  - So a clearance that lapses overnight takes the mentor out of search by morning, with nothing
    for anyone to do.
- **Not in this:**
  - mentors' pictures;
  - travel distance in search (the field is kept);
  - mentors applying county-wide;
  - the county reviewing profiles (`pending_review`), or suspending one;
  - training, curriculum and the gig board;
  - mentors' access to young people, and mentor feedback on challenges (M5's last piece);
  - seeding skills and languages: the seed has none, and organisers add them.

Schema: `mentor_profile.display_name`, `ck_mentor_named`, `ck_mentor_text`. Rebuild the compose
volume. New permissions: `mentor_profile.manage_own` (Mentor) and `mentors.search` (programme staff,
provider admins, network organisers). Tests:
- `MentorsTests`: making a mentor on the staff page; the profile and free times; not found
  uncleared, found cleared by skill and day and not by another; a lapsed clearance; someone not a
  mentor refused; the pages each role can't open;
- `MentorApiTests`: the API's side;
- `RolePermissionTests`, `ModuleBoundaryTests` and `SchemaDriftTests`.

### D130 — Training: county courses, taken unit by unit (**accepted 2026-11-28**)

M6's second slice. The `workforce` schema had courses, units, enrolments, unit progress and
training requirements, and nothing used them. Sam chose on 2026-11-28: a training catalogue, taken
in BrightTime unit by unit.
- **The county writes courses** (`/organiser/training`, plan/04's `courses.author`, network
  organisers only):
  - A course has an address (`/training/{slug}`), a title, a summary, who provides it, how it's
    delivered, its hours, and how many months a completion counts for (or for good).
  - It's written as a **draft**, with up to ten units in order. Each unit has text (the plain
    Markdown of D95) or an `https` link, or both, and the minutes it takes.
  - **Publishing** puts it in the catalogue. It needs a unit, and it fixes the address and the units
    (`training.fixed`), since people's progress is kept against them. The details can still change.
  - **Retiring** takes it out of the catalogue, keeping completions. A course the county requires
    can't be retired (`training.required`).
- **Requirements:**
  - The county requires a published course of **mentors**, **staff**, or **organisations' admins**
    (owners and admins, who count as staff too), each with a grace in days.
  - A requirement **blocks** (must hold) or **advises**.
  - The grace runs from when someone took the role, or from when their completion ran out.
- **Adults take courses** (`/training` and `/training/{slug}` in the console; `GET /courses`,
  `GET /courses/{slug}`, `PUT /courses/{id}/units/{unitId}/complete`):
  - For anyone with an active role at an organisation. A young person is refused
    (`training.adults_only`).
  - They read each unit and mark it done. The last one completes the course, until today plus its
    validity.
  - Marking a unit of a course whose completion has run out starts it again from that unit.
  - Upserts make a second click or a second device harmless.
- **Training status** (`/training`, `GET /me/training`): each course the person's roles require,
  where they stand, when it counts until or is due by, and whether every blocking course counts.
- **Mentors:**
  - Mentor search shows whether a mentor's training is up to date with every blocking course the
    county requires of mentors (`MentorCard.trainingCurrent`).
  - The mentor's profile page says so too, with a link to their training.
  - Nothing refuses an untrained mentor yet: the gig board will.
- **Audited:**
  - `workforce.course.saved`, `.published` and `.retired`;
  - `workforce.training.requirement_set` and `.requirement_removed`;
  - `workforce.training.unit_done` and `.completed`.

  None of it is a young person's record.
- **Not in this:**
  - a badge or certificate for finishing (Workforce can't use Learning);
  - reminders before a completion runs out;
  - courses written by organisations (`course.org_id` is kept);
  - quizzes and scores;
  - requirements of field collectors and kiosk operators;
  - training on the app's screens (the API has it).

Schema: `course.updated_at`, `course.published_at`, `ck_course_text`, `ck_course_numbers`,
`ck_course_published`, `ck_course_unit_text`, `ck_course_unit_link`, `ck_course_unit_minutes`,
`ck_course_expiry`, `ck_training_grace`. Rebuild the compose volume. New permission
`courses.author` (network organisers). Tests:
- `TrainingTests`: writing, refusing a link that isn't https, publishing and the fixed units;
  requiring a course of mentors; a mentor taking it unit by unit to completion for twelve months;
  trained in search only then; running out and starting again; retiring refused while required;
  staff refused the organiser's page; a young person refused;
- `TrainingApiTests`: the catalogue, drafts left out, units marked done, the staff requirement
  counted;
- `RolePermissionTests` and `SchemaDriftTests`; `ConsoleRouteMatrixTests` fills a course's page
  with an unseeded id, so the organiser gets not found there.

### D131 — The gig board: posting, an explained match, applying and offers (**accepted 2026-11-28**)

M6's third slice. The `workforce` schema had gigs and applications, with a `match_explanation`
column waiting for an explainable score. Sam chose on 2026-11-28: the gig board's posting and
applying first, with a mentor missing a clearance or course allowed to apply, flagged.
- **Organisations post gigs** (`/provider/orgs/{org}/gigs`, plan/04's `gigs.post` for the
  organisation's admins):
  - A gig has a title, what the mentor does, and its pay: volunteer, by the hour, a stipend (once,
    or per session, week, month or project), or course credit.
  - It also has hours a week, dates, openings, skills wanted, training required (published courses,
    on top of the county's mentor requirements), online or a neighbourhood, and a last day to
    apply.
  - It's written as a draft, opened to mentors, paused and closed. A gig opens only with an opening
    left and before its last day. A closed gig stays as it was.
- **Mentors see open gigs** (`/gigs` and `/gigs/{id}` in the console, plan/04's `gigs.apply`):
  - Open gigs of approved organisations, before their last day, best match first.
  - Filtered by a skill, or online only.
- **The match** is out of 100, and explains itself to both sides (`MatchExplanation`, kept in
  `gig_application.match_explanation`):

  | Factor | Points | How |
  |---|---|---|
  | Skills | 40 | in proportion to the gig's skills the mentor has |
  | Time | 20 | 10 for giving free times; 10 when the gig's hours fit the hours they want |
  | Place | 20 | online, and they'll meet online, or the same neighbourhood: 20. A neighbourhood not given on one side: 10. Another neighbourhood: 5. Online, and they won't meet online: 0 |
  | Training | 20 | in proportion to the courses held: the gig's, and the county's blocking mentor courses (which count during their grace) |

  - **Flagged, not scored:**
    - a clearance the county requires that isn't current (judged as mentor search judges it, for
      the mentor's organisations or the gig's);
    - each required course not held.
  - No sensitive attribute is an input (the column's comment says so).
- **Applying:**
  - With a note, and only with a mentor profile (`gigs.no_profile`).
  - Flagged mentors can apply (Sam's choice). Both sides see what's missing, and the next slice's
    assignment refuses until it's held.
  - Once per gig (`gigs.already_applied`). Applying again after withdrawing starts afresh.
  - The score at applying is kept.
  - Young people don't apply (`gigs.adults_only`).
- **Deciding** (plan/04's `gigs.decide`, the organisation's programme staff and admins):
  - The applications, live ones first and best match first, each with the match as it stands now.
    The score at applying shows too, when it differs.
  - Shortlist, offer (needs an opening left, `gigs.full`) or reject, with a note the mentor sees.
    Rejecting after an offer withdraws it.
  - Reading the applications is audited (`workforce.gig_applications.read`), since they show
    mentors' details.
- **Answering** (the mentor):
  - Accept an offer: it takes an opening in one statement, so two acceptances can't take the last.
    The last opening fills the gig.
  - Or decline it, or withdraw an application that's still open.
- **API:**
  - The organisation's: `GET`/`POST /org/{org}/gigs`, `GET`/`PUT /org/{org}/gigs/{id}`,
    `POST …/{id}/status`, `GET …/{id}/applications`, and
    `POST /org/{org}/gig-applications/{id}/decide`.
  - The mentor's: `GET /gigs`, `GET /gigs/{id}`, `POST /gigs/{id}/apply`,
    `GET /me/gig-applications`, and `POST …/{id}/accept`, `/decline` and `/withdraw`.

  plan/05's `PATCH` for a gig is a `PUT`: it replaces the gig's fields.
- **Audited:**
  - `workforce.gig.saved` and `.status_set`;
  - `workforce.gig_application.submitted`, `.decided`, `.accepted`, `.declined` and `.withdrawn`;
  - `workforce.gig_applications.read`.
- **Not in this** (the next slice):
  - assignments, gated on clearance and training (`ck_gig_assignment_gates`, M6's acceptance
    test);
  - hours logging and approval;
  - notices to either side;
  - distance search (neighbourhoods only);
  - gigs at a site or for a listing (the columns are kept);
  - per-gig clearances beyond the county's;
  - 16- and 17-year-old mentors (the schema allows a minimum age of 16; nobody under 18 applies yet).

Schema: `gig.updated_at`, `ck_gig_text`, `ck_gig_hours`, `ck_gig_money`, `ck_gig_application_text`,
`ck_gig_application_score`. Rebuild the compose volume. New permissions:
- `gigs.post`: provider admins and network organisers;
- `gigs.apply`: mentors;
- `gigs.decide`: programme staff, provider admins and network organisers.

Tests:
- `GigsTests`: writing and opening a gig; a mentor's match of 80 with a missing clearance and course
  flagged; applying anyway; applying twice refused; staff seeing and offering; accepting fills the
  gig; a whole match once cleared and trained; someone not a mentor refused; another
  organisation's staff refused;
- `GigApiTests`: the API's side, through to a declined offer;
- `RolePermissionTests`; `ConsoleRouteMatrixTests` fills a gig's page with an unseeded id.

### D132 — Assignments: behind both gates, suspended overnight (**accepted 2026-11-28**)

M6's fourth slice. The schema had `gig_assignment`, with `ck_gig_assignment_gates` refusing an active
one without both verification times, and M6's acceptance test: *an assignment cannot go active
without both verification timestamps; a mentor whose clearance expires overnight loses youth-facing
access by morning without manual intervention.* Sam chose on 2026-11-28 three things:
- assignments and the overnight lapse now, with hours next;
- staff start an assignment, and only a clearance from the gig's own organisation or the county
  counts;
- a nightly sweep in Workforce.

- **Starting** (`/provider/orgs/{org}/gigs/{id}`, `gigs.decide`, the organisation's programme staff
  and admins):
  - An accepted offer waits under **Assignments**, with whether its gates hold now.
  - Staff start it on a day from 30 days ago to a year ahead (`gigs.start_date`).
  - It's refused unless both gates hold:
    - **Clearance:** the mentor holds a current clearance of each kind the county requires, recorded
      by the gig's organisation or for the whole county (`gigs.not_cleared`). This is how the
      clearance gate judges staff (D99). A record made by the mentor's own organisation doesn't
      count.
    - **Training:** the gig's courses held, and the county's blocking mentor courses (which count
      during their grace) (`gigs.not_trained`).
  - Both verification times are stamped when it starts.
  - One assignment per accepted offer (`gigs.already_started`, `ux_gig_assignment_application`).
  - A closed gig doesn't start one.
- **The match now judges clearance the same way.** D131 counted a clearance at any of the mentor's
  organisations, so a mentor could be shown cleared and still be refused at the start. Now *cleared*
  on the board, the gig's page and the applications means cleared for that gig's organisation, and
  the words say so.
- **The nightly sweep** (`AssignmentSweepHandler`, `workforce.assignment_sweep`, on the worker):
  - **When:** each tenant's sweep runs at 00:15 in the county's zone. The worker books it at start
    (one waiting absorbs the booking), and each run books the next.
  - **What:** it checks every active assignment's gates again, as starting does. Clearances and
    courses are judged by their dates, so it doesn't wait for the 06:00 clearance sweep to mark
    them expired.
  - **A failing gate:**
    - the assignment is `suspended`, with `suspended_at` and `suspended_for` (`clearance`,
      `training`), audited `workforce.gig_assignment.suspended`;
    - the mentor gets an inbox notice, and so does each of the organisation's owners and admins
      (kind `gig_decision`). The admins' notice names the gig, not the person, since a phone may
      show it locked.
  - **The acceptance test, met:** a clearance that runs out tonight takes the mentor off the gig by
    morning, with no one acting.
  - **One boundary:** a clearance changed during the day (recorded as not cleared, say) is caught
    by the next night's sweep, not at once. Starting and resuming always check afresh.
- **Both sides see why:**
  - The organisation's gig page and the mentor's `/gigs` and gig page show the status (on the gig,
    suspended, completed, ended early), the days, and for a suspension, the date and each gate that
    failed.
  - The mentor is told they're off the gig until it's put right.
- **Resuming:** staff resume a suspended assignment only once both gates hold again, and the times
  are stamped afresh (`gigs.not_suspended` otherwise).
- **Ending:** staff end a running assignment on a day from its start to today, with a note:
  - **Completed:** it keeps its opening.
  - **Ended early:** it gives the opening back, and a filled gig goes to paused for the organisation
    to open again.
- **Mentors' youth-facing access, so far:** an active assignment is all a mentor has. No permission
  of theirs reaches a young person's record yet, so suspension is the whole of losing access today.
  - Hours logging (next) will need an active assignment.
  - `identity.youth_access_grant`'s `gig_assignment` basis is still unused: a mentor seeing named
    young people waits for gigs tied to a listing.
- **API:**
  - The organisation's:
    - `GET /org/{org}/gigs/{id}/assignments` (`assignments` and `waiting`, each waiting offer with
      its `gate`);
    - `POST /org/{org}/gig-applications/{id}/start` (`{ startsOn }`, `201`);
    - `POST /org/{org}/gig-assignments/{id}/resume`;
    - `POST /org/{org}/gig-assignments/{id}/end` (`{ outcome, endedOn, note }`).
  - The mentor's: `GET /me/assignments` (plan/05).
- **Audited:** `workforce.gig_assignment.started`, `.resumed`, `.suspended` and `.ended`, each
  naming the assignment and the mentor.
- **Not in this:**
  - hours logging and approval (`hours.log`, `hours.approve`);
  - the mentor stepping down themselves (they tell the organisation);
  - assignments ending on the gig's end date by themselves;
  - Directory's `ClearanceLapsed` message, still unpublished: the sweep judges dates itself.

Schema: on `gig_assignment`:
- the new columns `started_by`, `created_at`, `updated_at`, `suspended_at`, `suspended_for`,
  `ended_by` and `end_note`;
- the checks `ck_gig_assignment_suspended`, `ck_gig_assignment_ended` and `ck_gig_assignment_note`;
- `ux_gig_assignment_application`;
- `ux_gig_assignment_active`, which now covers suspended ones too;
- indexes on the gig and on active ones.

Rebuild the compose volume. No new permission (starting, resuming and ending are `gigs.decide`). The
worker now has the Workforce context, the county's clearance rules and `AddWorkforce`.

Tests:
- `GigAssignmentsTests`:
  - the schema refusing an active assignment without both times;
  - starting refused when the mentor isn't cleared for the organisation (their own organisation's
    record doesn't count) or isn't trained;
  - starting once both hold, stamped;
  - the mentor seeing it;
  - a clearance lapsing overnight, then the sweep suspending the assignment for it, audited and
    noticed to both sides, with both seeing why;
  - resuming refused until it's renewed, then allowed;
  - ending early, which gives the opening back;
  - an outsider refused;
  - the sweep's time in winter and summer.
- `GigAssignmentApiTests`: the API's side, through to ending once.
- `GigsTests` now shows a clearance recorded by the mentor's own organisation not counting, and a
  county-wide one counting.
- `TrainingTests` and `MentorsTests` now compare against the county's date. Before, they failed
  between about 7 p.m. and midnight in New York, when the database's UTC date is already tomorrow.

### D133 — Hours: logged by the mentor, approved by the organisation (**accepted 2026-11-29**)

M6's fifth slice, and the last of the gig board. The schema had `hours_log`, and plan/04 had
`hours.log` (mentors, their own) and `hours.approve` (an organisation's programme staff and
admins). Sam chose on 2026-11-28 three things:
- logging on an active assignment, and for 14 days after it ends;
- approving or rejecting with a reason, with the mentor able to change a waiting or rejected entry;
- totals on each assignment and for the mentor, with funder reporting left to Q10.

- **Logging** (the mentor's gig page `/gigs/{id}`, `hours.log`):
  - **Which days:** on an active assignment, a day from its start to today, at most 60 days back.
    Once it has ended, for 14 more days, a day up to its last (`hours.day`). Not while it's
    suspended (`hours.suspended`): logging is part of the youth-facing work the suspension stops.
    Past the 14 days its hours are closed (`hours.closed`).
  - **What:** the day, the hours (to the quarter hour in the console; minutes in the API, 1 to
    960), what they did (optional, up to 100 characters) and a note for the organisation.
  - **Limits:** one entry per day and activity (`hours.duplicate`, `ux_hours_log_day`, now
    `nulls not distinct` so a day has one entry with no activity). No more than 16 hours on a day,
    all activities together (`hours.day_total`).
  - Each entry shows waiting, approved or rejected, with the organisation's reason.
- **Changing:** the mentor changes a waiting or rejected entry on the same rules, which sends it
  again (the rejection is cleared, `submitted_at` is now). They can withdraw one too, even while
  the assignment is suspended or closed, since that only takes it away. An approved entry is fixed
  (`hours.approved`).
- **Approving** (`/provider/orgs/{org}/hours`, `hours.approve`, the organisation's programme staff
  and admins; a new **Hours** tab):
  - The page lists the assignments with hours waiting, the longest waiting first, each entry with
    its day, hours, activity and note. `?assignment=` shows one assignment's hours, all of them.
    The gig's page links there from each assignment.
  - Staff approve an entry, or all of an assignment's waiting ones at once. They reject one with a
    reason (`hours.reason`, up to 1000 characters), and the mentor gets an inbox notice
    (`notify.hours.rejected`, kind `gig_decision`) linking to the gig's page.
  - **No one decides on their own hours** (`hours.own`): a member of staff who is also the mentor
    sees them marked as theirs, without the buttons.
  - A decided entry isn't decided again (`hours.decided`); a rejected one comes back when the
    mentor changes it.
  - The county's organisers don't approve hours (plan/04 gives them `gigs.decide`, not
    `hours.approve`).
- **Totals:** every assignment carries `approvedMinutes` and `pendingMinutes`. Both sides see them
  on the assignment, and the mentor sees the hours approved on all their assignments on `/gigs`.
  Reports to funders wait on Q10.
- **API:**
  - The mentor's:
    - `GET /me/assignments/{id}/hours` (`entries`, `logFrom`, `logUntil`, `closed`);
    - `POST /me/assignments/{id}/hours` (`{ workedOn, minutes, activity, note }`, `201`);
    - `PUT /me/hours/{id}` and `DELETE /me/hours/{id}`.
  - The organisation's:
    - `GET /org/{org}/hours` (assignments with their `pending` entries);
    - `GET /org/{org}/gig-assignments/{id}/hours`;
    - `POST /org/{org}/gig-assignments/{id}/hours/approve` (`{ count }`);
    - `POST /org/{org}/hours/{id}/approve` and `POST /org/{org}/hours/{id}/reject` (`{ reason }`).
  - `GET /me/assignments` gains the totals.
- **Audited:** `workforce.hours.logged`, `.edited`, `.withdrawn`, `.approved` and `.rejected`,
  each naming the entry, the assignment and the mentor.
- **Not in this:**
  - pay: a stipend gig's hours aren't turned into money, and nothing is exported;
  - hours on the portfolio or a mentor credential (training credentials come later in M6);
  - a reminder to staff about hours waiting.

Schema: on `hours_log`:
- the new columns `updated_at`, `rejected_by` and `rejected_at`;
- the checks `ck_hours_text`, `ck_hours_approved`, `ck_hours_rejected` (who, when and why
  together) and `ck_hours_decided` (never both approved and rejected);
- `ux_hours_log_day` now `nulls not distinct`;
- `ix_hours_log_approval`, now only undecided entries.

Rebuild the compose volume. New permissions: `hours.log` (mentors) and `hours.approve`
(programme staff and provider admins), as plan/04 has them.

Tests:
- `GigHoursTests`:
  - the days open for logging: active, before the start, suspended, in the grace and after it;
  - a mentor logging hours, refused a second entry for the day and activity, a day before the
    start, and more than 16 hours on a day;
  - staff seeing them waiting, rejecting with a reason (noticed and audited), the mentor seeing
    why and changing the entry, which sends it again;
  - no one approving their own hours;
  - staff approving all at once, both sides seeing the total, and approved hours fixed;
  - a suspended assignment taking no hours, with a waiting entry still withdrawn;
  - an outsider and the mentor refused the organisation's hours page.
- `GigHoursApiTests`: the API's side, from logging to an approved entry that can't change.
- `RolePermissionTests`.

### D134 — The curriculum library: written by organisations, vetted by the county, adopted for listings (**accepted 2026-11-29**)

M6's sixth slice. The schema had `curriculum`, its sessions, resources and adoptions, and plan/04
had `curriculum.vet` (network organisers) but nothing for writing or adopting. Sam chose on
2026-11-29 four things:
- organisations' admins write curricula and submit them, and the county vets them;
- resources as `https` links only;
- an adoption recorded, perhaps for one of the organisation's listings, whose public page says so;
- the library read by signed-in staff and organisers, with no public pages.

- **Writing** (`/provider/orgs/{org}/curriculum`, its new **Curriculum** tab, and
  `/provider/orgs/{org}/curriculum/{id}`; `curriculum.submit`, the organisation's admins):
  - **What:** a curriculum has an address (`/curriculum/{slug}`), a title, a summary, the ages
    (3 to 25) and a licence. The licences are CC BY, BY-SA, BY-NC and BY-NC-SA, all 4.0, with
    BY-NC-SA the default.
  - **Sessions:** up to 20 sessions in order, each with a title, what it's for and its plan (both the
    plain Markdown of D95) and its minutes. The curriculum keeps the session count and the total
    hours of the minutes given.
  - **Resources:** up to 20 resources, each a labelled `https` link of a kind (handout, slides,
    video, worksheet, other), for the whole curriculum or one session.
  - **Saving:** a save replaces the sessions and resources, and a refused save shows what was typed
    again.
  - **Submitting** sends it to the county; it needs a summary and a session (`curriculum.incomplete`)
    and is fixed while it waits (`curriculum.under_review`).
  - **Deleting:** one never vetted, and not waiting, can be deleted.
- **Vetting** (`/organiser/curriculum` and `/organiser/curriculum/{id}`, `curriculum.vet`):
  - The organisers see those waiting, the longest waiting first, then every other one, but not
    organisations' drafts.
  - They decide: **vet it**, which publishes it in the library, or **ask for changes**, or
    **reject it**. The last two need a note (`curriculum.note`), which the authors see on its page.
  - The submitter gets an inbox notice (`notify.curriculum.vetted`, `.changes`, `.rejected`, the new
    kind `curriculum_decision`).
  - Sent back, the curriculum can be changed and submitted again. Rejected, it can only be deleted
    (`curriculum.rejected`).
  - **No one decides on a curriculum from an organisation they belong to** (`curriculum.own`).
  - **The county writes its own** the same way, there, and its organisers vet it.
  - The schema's `in_review` isn't used: decisions are made from `submitted`.
- **Fixed once vetted** (`curriculum.fixed`): organisations adopt what was vetted. To change one,
  archive it and write a new one.
- **Archiving** takes a vetted curriculum out of the library. Its authors archive it, or the county's
  organisers archive any. Adoptions stay on record, but listings stop showing it.
- **The library** (`/curriculum` and `/curriculum/{slug}`; a **Curriculum** link at the top of the
  console):
  - It shows every vetted curriculum by title, with who wrote it, its ages, sessions and hours, and
    how many organisations use it. A curriculum's page shows its sessions and resources.
  - It's for adults with a role at an organisation (staff, admins, mentors), and the county's
    organisers. A young person is refused (`curriculum.adults_only`).
- **Adopting** (`curriculum.adopt`, programme staff and admins):
  - A curriculum's page links to adopting it at each organisation where the reader can adopt.
  - On the **Curriculum** tab, staff choose one from the library, for one of their listings or the
    whole organisation, with a note. Another organisation's listing is refused
    (`curriculum.no_listing`), and so is the same adoption twice (`curriculum.adopted`).
  - The tab lists what the organisation uses, archived ones marked, and stops one.
  - The listing's public page names the vetted curricula it follows, by title and who wrote them,
    without a link, since the library isn't public.
- **API:**
  - The library: `GET /curriculum` and `GET /curriculum/{slug}`.
  - The organisation's authors:
    - `GET` and `POST /org/{org}/curriculum`;
    - `GET`, `PUT` and `DELETE /org/{org}/curriculum/{id}`;
    - `POST .../{id}/submit` and `.../{id}/archive`.
  - Adopting:
    - `POST /org/{org}/curriculum/{id}/adopt` (`{ listingId, note }`);
    - `GET /org/{org}/curriculum-adoptions` and `DELETE /org/{org}/curriculum-adoptions/{id}`.
  - The county's: `GET /organiser/curriculum`, `GET /organiser/curriculum/{id}`,
    `POST /organiser/curriculum/{id}/vet` (`{ decision, note }`) and `.../archive`.
  - The county writes its own only in the console.
- **Audited:** `workforce.curriculum.saved`, `.submitted`, `.deleted`, `.vetted`,
  `.changes_requested`, `.rejected`, `.archived`, `.adopted` and `.unadopted`. None of it is a young
  person's record.
- **Module edge:** Workforce now reads Opportunities' contracts (`IListingDetails`), as Enrollment
  does, to check that a listing is the organisation's own and to name it.
- **Not in this:**
  - uploading files (`curriculum_resource.media_id` is kept for it);
  - subjects (`subject_term_ids` is kept);
  - an organiser taking one into review;
  - withdrawing a submission;
  - a new version of a vetted curriculum;
  - the curriculum on the app's listing screen or in the public listing API;
  - reminders about curricula waiting.

Schema:
- `curriculum`:
  - the new columns `review_note`, `submitted_by`, `submitted_at`, `published_at`, `created_by` and
    `updated_at`;
  - `summary` is now optional until submitting, and `review_state` starts at the new `draft`;
  - the checks `ck_curriculum_vetted_live`, `ck_curriculum_published_at`, `ck_curriculum_text`,
    `ck_curriculum_licence`, `ck_curriculum_counts`, `ck_curriculum_submitted` and
    `ck_curriculum_reviewed`, and wider `ck_curriculum_ages`;
  - the indexes `ix_curriculum_author` and `ix_curriculum_review`.
- `curriculum_session`: `ck_curriculum_session_text` and `ck_curriculum_session_minutes`.
- `curriculum_resource`: `sort_order`, with `ux_curriculum_resource_order`, and
  `ck_curriculum_resource_link`, `_label` and `_kind`.
- `curriculum_adoption`: `ck_curriculum_adoption_note`, `ix_curriculum_adoption_org` and
  `ix_curriculum_adoption_listing`.
- `ck_notification_kind` gains `curriculum_decision`.

Rebuild the compose volume. New permissions:
- `curriculum.submit` (provider admins);
- `curriculum.adopt` (programme staff and provider admins);
- `curriculum.vet` (network organisers), as plan/04 has it.

plan/04 gains the first two rows.

Tests:
- `CurriculumTests`:
  - an admin writing two sessions and a link that isn't https, refused with what was typed kept;
  - a resource for one session, and submitting, fixed while it waits;
  - the organiser asking for changes, a note needed and the submitter told;
  - the admin changing it and submitting again, and the organiser vetting it (audited);
  - another organisation's staff reading it and adopting it for a published listing, a second time
    refused, the listing's public page naming it;
  - archived by its authors, gone from the library and the listing, the adoption kept;
  - staff refused writing, the county not seeing an organisation's draft, a young person refused
    the library.
- `CurriculumApiTests`:
  - staff refused writing, and the admin's curriculum with its session and resource;
  - refused changes while it waits;
  - an organiser from the organisation refused (`curriculum.own`), and an admin not an organiser;
  - the waiting first in the county's list, and a rejection without a note refused;
  - vetting, then deciding again refused;
  - adopting another organisation's listing refused, then their own, then twice refused;
  - the adoption listed and stopped.
- `RolePermissionTests`, `ModuleBoundaryTests` and `ConsoleRouteMatrixTests` (`CurriculumId`).

### D135 — Training badges: the county's Open Badge for completing a course (**accepted 2026-11-29**)

M6's seventh slice. D130 left credentials for finishing a course to later, since Workforce couldn't
use Learning. The schema had `course.badge_class_id` and `course_enrollment.badge_assertion_id`.
Sam chose on 2026-11-29 four things:
- a signed Open Badge from the county's issuer, not a PDF certificate;
- the organiser ticking it on the course;
- the badge expiring with the completion;
- showing it on the adult's training page and in mentor search.

- **The county's issuer** (D68's, with no organisation, under the tenant's id and the
  `clr-issuer-{tenant}` key) now issues badges too. Every badge is OB 3.0 and OB 2.0, as D66's
  are, and checkable at `/badges/{slug}`.
- **Fixes on the way:** the issuer's public routes named by the tenant's id now find the county's
  issuer:
  - its OB 2.0 profile (`/public/issuers/{tenant}/ob2`) and its revocation list, where they answered
    not found;
  - the OB 2.0 assertion and badge class, which pointed at an empty id.

  Organisations' issuers are unchanged.
- **The organiser's side** (the course's page, `courses.author`):
  - **Making it:** a published course gets **Make a badge for this course**. That writes a draft
    county badge from the course: its title as the name, its summary (or a sentence) as the
    description, and its units, numbered, as the criteria. It needs the course published, since
    its units are fixed (`training.badge_unpublished`).
  - **Before starting:** the organiser changes its name, description and criteria, and gives it a
    picture (D87 and D112's rules), or **doesn't award a badge**, which retires the draft.
  - **Starting it** publishes the badge and awards it to everyone whose completion still counts,
    as well as to everyone who completes the course from then on.
  - **Stopping it**, or retiring the course, retires the badge, and the course awards no more.
    Those who hold it keep it until it expires.
- **Awarding** (on the worker):
  - **Who is told:** Workforce publishes `CourseBadgeDue` (the person, the completion, the badge and
    the completion's last day) when a course with a badge is completed, and for each current
    completion when the badge starts.
  - **Signing:** Learning's handler signs the badge as the county's. It expires at the start of the
    day after the completion's last day, in the county's time, or never.
  - **Recorded:** the award keeps the completion (`badge_assertion.source_course_enrollment_id`).
  - **Notice:** the person gets the usual notice ("{org} gave you the {badge} badge"), linking to
    `/training`.
  - **Skipped:** nothing when the badge isn't being awarded, when the completion has run out
    already, or when they hold the badge unexpired and unrevoked.
  - **Taking it again:** completing again after a completion runs out earns a new badge; the old
    one stays, expired.
- **The adult's side:** `/training` lists their badges: valid, expired or revoked, when awarded and
  until when, with the check link and the OB 3.0 credential. `GET /me/training/badges` has the
  same, with the JWT.
- **Organisations' side:**
  - Mentor search (`/provider/orgs/{org}/mentors`, and `GET /org/{org}/mentors/search`'s new
    `badges`) shows each mentor's valid county badges, linked to their check pages. They're
    credentials anyone can check, so showing them isn't audited.
  - Organisations' own badge lists don't include them, nor do the badges a playlist or a listing
    can require (`Badges.CountyAsync` leaves out the county's): they're never for young people.
- **Module edge:** Learning now reads Workforce's contracts, for the message. Workforce doesn't
  read Learning: the console and the API compose the badge with the course and the mentor card.
- **Audited:**
  - `workforce.course.badge_set`, `.badge_removed` and `.badge_holders_awarded`;
  - Learning's `learning.badge.defined` and `.issued` (detail `training`), with no organisation
    as the actor's.
- **Not in this:**
  - a printable certificate (`course_enrollment.certificate_media_id` is kept);
  - revoking an adult's training badge;
  - courses written by organisations;
  - the badges on the app's screens (the API has them).

Schema:
- `course_enrollment.badge_assertion_id` is dropped: Learning keeps the link, in the new
  `badge_assertion.source_course_enrollment_id`, which has no key because `60-learning.sql` comes
  first.
- `course.badge_class_id` is now used.

Rebuild the compose volume. No new permission. Tests:
- `CourseBadgeTests`:
  - a mentor completing a course before it has a badge;
  - the organiser making it (a county draft with the units as criteria), renaming it and starting
    it, and the mentor due it;
  - the award signed and expiring after the last day, a second award and a run-out completion
    getting nothing;
  - the mentor's training page, the public check page and mentor search showing it;
  - stopping it, retired and the mentor's kept.
- `CourseBadgeApiTests`: `GET /me/training/badges` with the JWT, and the county issuer's OB 2.0
  profile, revocation list, DID document and credential answering at the tenant's id.
- `ModuleBoundaryTests` and `SchemaDriftTests`.

### D136 — Workforce notices: training running out, hours waiting, curricula to vet (**accepted 2026-11-29**)

M6's last slice: the notices D130, D133 and D134 left out. Sam chose on 2026-11-29:
- the adult told, 30 days before a completion runs out and on the day, in the inbox and by email;
- a weekly digest of hours waiting;
- a notice to the county's organisers on each curriculum submitted.

- **The morning sweep** (`workforce.notice_sweep`, on the worker, at 06:30 in the county's time,
  booked when the worker starts and then each morning; a restart doesn't run it twice).
- **Training running out**, every day:
  - **When:** a completion of a published course that runs out within 30 days is warned of once
    (`notify.training.expiring`). One that ran out (its last day was yesterday or lately) is told
    of once (`notify.training.lapsed`).
  - **How:** the new kind `training_expiring`, linking to the course to take it again, and an email
    (`email.training.*`, the job `workforce.training_email`).
  - **Once:** each completion keeps the last notice sent and for which expiry
    (`course_enrollment.expiry_notice` and `expiry_notice_for`). A retried sweep says nothing again,
    and taking the course again brings new notices for the new expiry.
  - **Left out:**
    - a completion of a retired course, which can't be taken again;
    - a completion made within the last 30 days, whose whole validity is short; it's still told
      when it runs out;
    - one that ran out more than 7 days before a sweep first saw it, so the county's older
      completions don't arrive as a flood the first morning.
  - **Who:** only the adult. Their organisations hear when the assignment sweep suspends a mentor
    (D132).
- **Hours waiting**, on Mondays:
  - **What:** for each organisation with hours undecided for 3 days or more, one inbox notice
    (`notify.hours.waiting`, the new kind `hours_waiting`) with how many entries are waiting and
    since when, linking to the Hours tab.
  - **Who:** each of its owners, admins and staff who may approve hours (`hours.approve`). It's once
    a day at most, whenever the sweep runs.
- **Curricula submitted:** submitting one (D134) tells every network organiser at once
  (`notify.curriculum.submitted`, or `.submitted_county` for the county's own, the new kind
  `curriculum_submitted`), linking to it. The one who sent it, and members of the organisation that
  wrote it, aren't told: they can't decide on it.
- **Email:**
  - It's worded in the county's language, as clearance emails are (D98): an adult's own language
    isn't kept.
  - The job carries the course's title and address (the county's, not a person's record) and the
    person's id; the address is read when it's sent.
  - A person with no adult address gets the inbox notice only.
- **Not in this:**
  - a digest of curricula waiting;
  - telling organisations about their staff's training;
  - choosing these kinds in notification settings: they arrive with the features that send them.

Schema:
- `course_enrollment.expiry_notice_for` and `expiry_notice`, with `ck_course_expiry_notice`;
- `ck_notification_kind` gains `curriculum_submitted`, `training_expiring` and `hours_waiting`.

Rebuild the compose volume. No new permission. Tests:
- `WorkforceNoticeSweepTests` (integration):
  - one completion warned of and one lapsed, each once;
  - a retired course's, a recent short one and one long run out left alone;
  - the emails to the adult, linking to the course;
  - the owner who may approve hours told of two waiting;
  - tomorrow's sweep booked once.
- `CurriculumTests`: the county's organiser told of a submission.

### D137 — The asset inventory: entered and imported by the county, verified, merged and shown (**accepted 2026-11-29**)

M7's first slice, and the Landscape module's start. The schema had `asset`, its features, photos
and merges, and plan/04 had `assets.view_verified` for everyone. Sam chose on 2026-11-29:
- organisers entering assets by hand and importing a CSV of open data;
- coordinates without a map, with Q7 still open;
- verified assets in the public API and on neighbourhood pages;
- photos reviewed in a queue by any organiser, their own uploads too.

Field collection is the next slice.

- **The module:** `BrightTime.Modules.Landscape` and its contracts, reading Platform, Identity and
  Directory's contracts, with `LandscapeDbContext` mapping the four asset tables. The web and the API
  register it.
- **Entering** (`/organiser/assets`, the new **Assets** link; `assets.manage`, network organisers):
  - **What:** an asset has a kind (plan/02's 17, from school to food site), a name, an address and
    town, a postal code, a phone, a website, and a latitude and longitude in decimal degrees.
  - **Its neighbourhood** is the smallest current one whose boundary covers the point
    (`IGeographyQueries.GetNeighbourhoodAtAsync`, new), or none outside them.
  - **Its state:** an organiser's entry is **proposed** (`source` `organiser_entry`). Proposed ones
    head the list, the longest waiting first. The list filters by kind, state, neighbourhood and name.
- **Importing** a CSV of open data:
  - **The file:** a header naming `kind`, `name`, `latitude` and `longitude` (needed), and
    `address`, `locality`, `postal_code`, `phone`, `website` and `source_ref` if there are; up to 2,000
    rows and 2 MB.
  - **Each row:** a good one is added proposed (`source` `open_data`). One whose `source_ref` was
    imported before is skipped (`ux_asset_source_ref`), so importing again adds only the new. A bad
    one is refused with its line and reason, shown on the page.
- **Reviewing:**
  - **Verify:** a proposed or rejected asset is verified, and its confidence becomes
    `authoritative`.
  - **Reject:** a proposed one is rejected with a note (`assets.note`); it's kept.
  - **Close:** a verified one is marked closed.
  - **Features** are ticked from the county's `asset_feature` taxonomy, which organisers keep on the
    taxonomy page.
- **Duplicates:**
  - **Candidates:** an asset's page lists the proposed and verified ones with a similar name
    (`similarity` of 0.3 or more) within 150 metres, or the same kind within 30, nearest first.
  - **Merging:** **keep this one** or **keep that one** merges the other in. Its features and photos
    move to the one kept, it's marked a **duplicate**, and `asset_merge` records it (once per asset,
    `ux_asset_merge_merged`).
  - A duplicate can't be changed (`assets.duplicate`); its page links to the one kept.
- **Photos:**
  - **Adding:** an organiser adds one to an asset (PNG or JPEG, up to 5 MB, at least 480 pixels a
    side), scanned and made again from its pixels (D123), and **private**.
  - **Reviewing:** it waits on the asset's page and in **Asset photos to review**
    (`/organiser/assets/photos`), shown to organisers from `/organiser/asset-photos/{id}`, never
    cached.
  - **Approving** makes it public, with its smaller copies (`IMediaLibrary.MakePublicAsync`, new).
  - **Rejecting**, for one that shows identifiable people (plan/07), needs a reason, and removes the
    photo and its file; the reason is in the audit log.
- **Shown to anyone:**
  - **On the page:** a neighbourhood's public page (`/neighbourhoods/{code}`) gains **Places in
    {neighbourhood}**: its verified assets by kind, with the first approved photo, the address,
    features, website and phone.
  - **In the API:** `GET /public/assets` (`?kind=&neighbourhood={code}`) lists verified assets, with
    features named in the request's language and approved photos' media ids. Proposed, rejected,
    duplicate and closed ones are never shown.
- **API:**
  - The organisers': `GET` and `POST /organiser/assets`, `POST /organiser/assets/import` (`text/csv`),
    and `GET` and `PUT /organiser/assets/{id}`.
  - Also `GET .../{id}/duplicates`, and `POST .../{id}/verify`, `/reject` (`{ note }`), `/close` and
    `/merge` (`{ into }`).
  - Photos are added and reviewed in the console.
- **Audited:**
  - `landscape.asset.saved`, `.features_set`, `.verified`, `.rejected`, `.closed`, `.merged` and
    `.imported`;
  - `landscape.asset_photo.added`, `.approved` and `.rejected` (with the reason);
  - Platform's new `media.published`.
- **Not in this:**
  - a map (Q7), and geocoding an address;
  - the asset's operator (`operator_org_id` is kept);
  - residents reporting a missing asset;
  - reopening a closed asset;
  - feature values beyond yes (`value_text`, `value_number`);
  - photos in the API, and a photo's caption shown publicly;
  - field collection, which comes next and raises confidence from observations.

Schema:
- `asset`: the new columns `created_by` and `review_note`; the checks `ck_asset_closed` and
  `ck_asset_text`; and `ux_asset_source_ref`.
- `asset_photo`: the new columns `uploaded_by` and `created_at`; the checks `ck_asset_photo_caption`
  and `ck_asset_photo_reviewed`.
- `asset_merge`: `ux_asset_merge_merged`.

Rebuild the compose volume. New permission `assets.manage` (network organisers); plan/04 gains its
row. Tests:
- `AssetsTests`:
  - entering one (a latitude out of range refused), in the neighbourhood its point falls in;
  - importing, with a bad row refused by line, and again adding nothing;
  - a feature and verifying;
  - a near twin offered and merged;
  - a photo private while waiting, public once approved, and a rejected one removed with its file
    (audited);
  - the neighbourhood page showing the verified asset and its feature and not a proposed one, then
    not once it's closed;
  - a provider's admin refused.
- `AssetApiTests`:
  - staff refused, then entering and importing;
  - the twin found and merged;
  - the public list by neighbourhood code, verified only;
  - an unknown kind or neighbourhood refused.
- `RolePermissionTests`, `ModuleBoundaryTests`, `SchemaDriftTests` and `ConsoleRouteMatrixTests`
  (`AssetId`, `PhotoId`).

### D138 — Field collection on the server: campaigns, supervised assignments, offline bundle, idempotent sync and review (**accepted 2026-11-29**)

M7's second slice. The schema had field campaigns, assignments (with `ck_field_assignment_supervisor`,
T15) and observations (with `ux_field_obs_client_record`), and plan/04 had `field.review` for network
organisers. Sam chose on 2026-11-29:
- the server now and the app's offline capture next;
- organisers adding collectors, with a young collector's consents checked;
- cleared adults as supervisors;
- three kinds of observation: new, confirmed and closed.

- **Campaigns** (`/organiser/field`, the new **Field campaigns** link; `field.review`, network
  organisers):
  - **What:** a name; a protocol (the plain Markdown of D95), which goes with collectors on their
    device; dates; the kinds of place to look for (none means every kind); whether each observation
    needs a photo; and the youngest collector (13 to 99, 14 by default).
  - **States:** a campaign begins **planning** and is made **active**, **paused** and **closed**.
    Collectors sync only while it's active (`field.campaign_not_active`); closing is for good, and
    its observations can still be reviewed.
- **Assignments:** an organiser sends a collector to a neighbourhood for a campaign, with a
  supervisor, both named by their account's email (`AccountReader`).
  - **The collector** is an adult, or a young person at least the campaign's youngest age
    (`field.too_young`). The age comes from the month of birth, taking the latest day it could be
    (`IIdentityQueries.GetLeastAgeOnAsync`, new); a young person with no month held is refused.
  - **A young person's consent:** for one whose guardian decides for them (the consent basis of
    D124), the guardian must have consented to location use (`field.no_location_consent`). For a
    campaign that needs photos, they must also have consented to media capture
    (`field.no_media_consent`). Consent is checked again at each sync and photo, since it can be
    withdrawn.
  - **The supervisor** is an organiser, or an adult with a staff, admin or owner role at an
    organisation holding every clearance the county requires there (D99's `ClearedAsync`)
    (`field.supervisor`). It's never the collector (`ck_field_assignment_not_self`). Every
    assignment has one from the start.
  - **Area:** the area is the neighbourhood's boundary; drawn areas wait for a map (Q7). A collector
    has one assignment per campaign and neighbourhood (`ux_field_assignment_area`).
  - **States:** assigned, then in progress at the first observation synced, then submitted by the
    collector. An organiser accepts it, after which nothing more syncs (`field.assignment_closed`),
    or sends it back with a note, after which the collector records more and submits again.
- **The collector's device** (the API; the app's screens are the next slice):
  - **The bundle:** `GET /field/assignments/{id}/bundle` is what goes offline:
    - the assignment and the campaign's protocol, kinds, photo rule and end date;
    - the neighbourhood's outline;
    - the verified and proposed assets there (up to 5,000), to confirm rather than add again;
    - the `asset_feature` terms;
    - the kinds of place.
  - **Syncing:** `POST /field/observations/batch` takes `{ deviceId, observations }`, 1 to 100 at a
    time. Each observation has the device's own `clientRecordId`, its assignment and kind:
    - `new_asset` with a kind and name;
    - `confirm_asset` or `asset_closed` with an asset;
    - and, for each, the features seen, a note, the place's latitude and longitude, accuracy and
      when it was recorded.
  - **Idempotent:** each record is answered on its own, `created`, `duplicate` (sent before from
    the device: the first one's id) or `refused` with a code. The same batch sent again changes
    nothing.
  - **Photos:** `POST /field/observations/{id}/photo` takes the image as the body, once per
    observation and while it waits (`field.photo_taken`). It's scanned, made again from its pixels
    (D123), and private.
  - The collector also has their own observations with how each was reviewed, and submits the
    assignment.
- **What's recorded (T15):** only the place's coordinates, never where the collector went.
  Assignment areas are shown to organisers, the supervisor and the collector, never publicly.
- **Review** (`/organiser/field/review`, `field.review`):
  - **The queue:** observations waiting, the longest waiting first, with the photo
    (`/field/observation-photos/{id}`, for organisers, the supervisor and the collector, never
    cached) and a mark when the place is outside the assigned neighbourhood. The collector isn't
    named.
  - **Accept a new place:** adds a proposed asset (source `field_collection`, confidence
    `single_observation`) for the asset review (D137).
  - **Accept a confirmation:** updates when the asset was first and last seen and adds the features
    seen. It makes the asset `corroborated` once two collectors have been accepted as seeing it,
    though an organiser's `authoritative` stands.
  - **Accept a closure:** closes the asset.
  - **A photo** with an accepted observation goes to the asset's photos, waiting for their own
    review.
  - **Reject or follow up:** **Reject** and **Needs a follow-up** need a note the collector reads. A
    rejected observation's photo is removed.
- **Supervisors** (`/field/supervising`, and `GET /field/supervising`): the assignments they
  supervise, with what's been recorded and how it was reviewed. They read it; organisers decide.
- **API:**
  - The organisers': campaigns (`GET`, `POST`, `GET` and `PUT /{id}`, `POST /{id}/status`),
    `POST /{id}/assignments` (`{ collectorEmail, neighbourhood, supervisorEmail }`), assignments'
    `/accept` and `/return`, `GET /review-queue` and observations' `/review`, all under
    `/organiser/field`.
  - The collector's and supervisor's under `/field`.
- **Audited:**
  - `landscape.field.campaign_saved` and `.campaign_status`;
  - `.assigned`, `.assignment_submitted`, `.assignment_accepted` and `.assignment_returned`;
  - `.observations_synced`, `.photo_added` and `.observation_reviewed`.
- **Not in this:**
  - the app's offline capture, which is the next slice, with M7's acceptance test of 30 assets
    recorded offline and synced;
  - drawn areas and a map (Q7);
  - the other observation kinds (`update_asset`, `duplicate`, `feature_note`);
  - notices to collectors and supervisors;
  - giving collectors plan/04's `field_collector` role: an assignment is what lets someone collect.

Schema:
- `field_campaign`: the new columns `created_at` and `updated_at`, and the checks
  `ck_field_campaign_text`, `_age` and `_kinds`.
- `field_assignment`: the new columns `assigned_by`, `started_at`, `submitted_at` and
  `review_note`, and `ck_field_assignment_not_self`, `ck_field_assignment_note` and
  `ux_field_assignment_area`.
- `field_observation`: the new columns `asset_kind`, `features`, `note` and `photo_media_id`, and
  `ck_field_obs_asset_kind`, `_new`, `_existing`, `_text` and `_reviewed`.

Rebuild the compose volume. New permission `field.review` (network organisers), as plan/04 has it.
Tests:
- `FieldApiTests`:
  - a campaign and assignments: a 12-year-old, a guardian-managed young person without consent, and
    an uncleared supervisor refused;
  - nothing synced while planning;
  - thirty new places synced in one batch, and the same batch again all duplicates with the same
    ids;
  - a confirmation and a refused record, and a photo once;
  - accepting a new place (a proposed asset), a confirmation (its photo waiting in the asset's
    review), and rejecting with a note, again refused;
  - the supervisor's view and the collector's notes;
  - submitted, sent back, accepted, then nothing more syncing;
  - organisers' routes refused to the collector.
- `FieldConsoleTests`: the console's campaign, assignment (an unknown email refused), review and
  supervisor pages, and a provider's admin refused.
- `RolePermissionTests`, `SchemaDriftTests` and `ConsoleRouteMatrixTests` (`CampaignId`).

### D139 — Field capture in the app: assignments offline, places recorded without a signal, sealed, sent once (**accepted 2026-11-30**)

M7's third slice, and the app side of D138. The server had the bundle, the idempotent batch and the
photo route; the app had the sealed store and the offline roster (D52) to build on. Sam chose on
2026-11-30:
- records need a session, and the queue is kept across signing out;
- the camera, with the photo made smaller on the phone;
- a Home card and Field pages;
- unit tests and an emulator walk.

- **Field work** (`/field`, linked from **Account**, and a card on **Home** while the person has an
  open assignment or records waiting):
  - With a signal, the server's list of the person's assignments, each marked when it's on the
    phone. Without one, the assignments on the phone.
  - Packs the server no longer takes records for (sent in, accepted, or the campaign not active)
    are let go once nothing for them waits.
- **One assignment** (`/field/{id}`):
  - **What it is:** the campaign, the neighbourhood, its state and end date, the organiser's note
    when it was sent back, and the protocol under **What to do, and how to stay safe**.
  - **Take it onto this phone:** saves the bundle (D138) for working without a signal, replacing an
    earlier copy. The neighbourhood's outline isn't drawn yet (Q7): its rings come from the server
    as empty points and the app ignores them.
  - **Record a place:** a place not on the list (its name and a kind the campaign looks for), one
    on the list as it is, or one that has closed. Places on the list are found by name or address,
    and **Nearest first** sorts them by distance worked out on the phone. Then the features there
    (not for a closure), a note (asking for no names), and a photo.
  - **Where:** the position is asked for only when the collector saves: the when-in-use permission
    and the best fix the phone gives in 15 seconds, with its accuracy to a tenth of a metre. No fix,
    no record (**The phone couldn't find where you are**). Nothing tracks the collector (T15).
  - **A photo** is required when the campaign needs one, except for a closure. Without a camera the
    app says so and the record can't be saved. The camera's picture is no larger than 2,048 pixels
    on its long side, compressed on the phone (quality 80), and without its metadata, so no
    position or device details ride along. MAUI's own `MediaPickerOptions` (.NET 10) does this: no
    new package. The camera's file is deleted at once; the sealed copy is the one kept. The server
    still scans it and makes it again (D123).
  - **Waiting on this phone:** the records not yet sent, each of which can be taken back (with its
    photo).
  - **Send now:** sends the records, then the photos; **Not taken** lists what the server refused,
    in the app's words for its code.
  - **I've finished:** shown with a signal once nothing for the assignment waits on the phone; it
    submits the assignment.
  - **Sent, and what the county made of it:** the server's records of the assignment with each one's
    review and note.
- **On the phone** (`OfflineField`, in `BrightTime.Ui.Shared.Field`):
  - **Sealed:** everything is in the sealed store (D52): the packs, the queue, the photos waiting
    and the problems, and each photo as its own document. Storage holds only ciphertext: no place,
    neighbourhood or photo bytes are readable.
  - **Per collector:** documents are named by the signed-in person's id (`field.{id}.queue` and so
    on). Signed out, nothing is shown or sent, and the documents stay. Someone else signing in on the
    phone sees and sends none of them; the collector's next session sends them. A young person is
    signed out at every app start, so they sign in again to send.
  - **Sending:** under the phone's own field device id (secret `brighttime.field_device`, `app-` and
    a GUID), never the sign-in one. Records go 100 at a time, each with its own client id:
    - `created` and `duplicate` leave the queue, and a photo then waits for its observation;
    - `refused` becomes a problem, and its photo is deleted;
    - a record with no answer stays.

    The documents are saved after each batch, so a send cut short loses nothing it learned, and a
    batch whose answer was lost goes again and comes back `duplicate`. Photos follow, one by one:
    `field.photo_taken` (it's there already) counts as sent, and another refusal (a guardian's
    media consent missing) becomes a problem. No signal stops the send and keeps everything. A
    whole batch refused for another reason (signed out on the server, say) stops it and is shown.
  - One send at a time: a gate keeps a record saved mid-send from being lost.
- **On the device** (`BrightTime.Mobile`):
  - `IFieldLocation` (`DeviceFieldLocation`, best accuracy, foreground) beside the coarse
    `ILocationProvider` of "near me";
  - `IPhotoCapture` (`DevicePhotoCapture`);
  - `IBlobStore.DeleteAsync` and `SealedStore.DeleteAsync`, for one document;
  - Android: `ACCESS_FINE_LOCATION`, `CAMERA`, both features optional, and the `IMAGE_CAPTURE`
    query. iOS: `NSCameraUsageDescription`, and the location reason now names field work.
- **Found on the walk, fixed here: the app froze offline on Android.** With no network at all
  (airplane mode), Android's HTTP handler fails with a `System.Net.WebException` ("Failed to
  connect"), not the `HttpRequestException` the shared client treats as offline. It escaped the
  page, stopped the Blazor renderer, and every screen, Search included, hung on "Loading…". The
  Android host's client now has a `JavaFailures` handler that turns `WebException` and Java's
  `IOException` into `HttpRequestException`, so every screen gets its offline message.
- **Pushback, kept as it is:** a revoked attendance device (D52) wipes the whole sealed store, field
  records included. The phone is presumed lost, so what it held must not stay readable; a collector
  would record those places again.
- **Not in this:**
  - a map of the neighbourhood and its places (Q7);
  - the other observation kinds (`update_asset`, `duplicate`, `feature_note`);
  - sending in the background or on a schedule: the collector taps **Send now**;
  - a lock for field packs after a long time offline (the roster's 72 hours): a pack holds the
    county's public inventory and the collector's own records, not other people's.

No schema change. 50 catalogue keys in six languages, as drafts.
Tests:
- `OfflineFieldTests`:
  - thirty places recorded without a signal (new, a confirmation and a closure, two with photos),
    sealed, nothing sent offline, the batch taken and its answer lost, then sent again all
    duplicates with nothing twice, and the two photos following;
  - drafts that don't fit the pack refused, a record taken back with its photo, 101 records as 100
    then 1, a refused record and a refused photo kept to look at, a photo already there counted as
    sent;
  - a record waiting while signed out, unseen and unsent by someone else on the phone, then sent
    by its collector;
  - the screens: the assignment with its protocol, form, waiting record and the county's decision,
    the list from the phone without a signal, and the Home card.
- Walked on the Android emulator (Pixel 7, API 36) against the compose stack, run as a separate
  project (`brighttime-walk`, a fresh volume, no ClamAV: the image isn't on this machine and pulling
  it needs approval, so photos weren't virus-scanned on the walk). A 16-year-old collector:
  - saw the Home card, opened Field work and the assignment, and took it onto the phone;
  - in airplane mode, recorded a new place with a camera photo, confirmed a listed one (Nearest
    first put the one 60 m away above the one 400 m away) with a photo, and recorded a closure,
    granting the camera and precise location "only this time";
  - storage held only ciphertext (no names, no JPEG markers), and the camera's own file was gone;
  - Send now without a signal said so and kept all three;
  - signed out by an app restart, the records waited, and came back after signing in;
  - with a signal, Send now sent 3 records and 2 photos. The server had the emulator's fix at 5 m
    accuracy, the `app-` device id and both photos. The console showed each photo, re-encoded
    without EXIF;
  - the organiser accepted the new place (a proposed asset) and asked for a follow-up on the
    closure; the app showed Accepted, Needs a follow-up with the note, and Waiting for review;
  - I've finished submitted it.

  The walk's seed has no `asset_feature` terms, so the features list didn't show there.

### D140 — Resident and youth surveys, with barriers: answered anonymously, read with small counts hidden (**accepted 2026-11-30**)

M7's fourth slice. The schema had surveys, responses, answers and reported barriers, and plan/04
had `surveys.author`, `.respond` and `.view_responses`. Sam chose on 2026-11-30:
- county organisers only;
- choices, a scale, a few words and a barriers question;
- a public page and the app, both anonymous;
- results with small counts hidden, and the words people wrote.

- **Writing** (`/organiser/surveys`, the new **Surveys** link; `surveys.author`, network
  organisers):
  - **Kinds:** a survey is **what residents need** (answered on a public page) or **young people's
    voice** (answered in the app). Each has a title, an optional introduction, and an optional last
    day, after which it closes at the county's midnight.
  - **Questions:** up to 30, each **one choice** or **any choices** (2 to 12 options, one per line),
    **a scale of 1 to 5**, **a few words**, or **what gets in the way**. The last is the county's
    list of barriers (`ck_barrier_kind`: cost, getting there, times, not knowing, safety, language,
    access, full, paperwork, childcare, trust, something else), at most once per survey. Any
    question can need an answer.
  - **States:** questions are added, moved and taken out while it's a draft. Opening needs a
    question and fixes them; an open survey closes, and a closed one opens again.
- **Answering:**
  - **Residents** answer at `/surveys/{id}`, a public page with no account (kept out of search
    engines; the organiser shares the link from the survey's page). Their neighbourhood and age band
    (13 to 14, 15 to 17, 18 to 24, 25 or older) are optional. The page asks anyone under 13 to have a
    parent or carer answer.
  - **Young people** aged 13 to 17 answer youth surveys in the app (**Surveys**, under **Account**,
    and a Home card while one waits), once each. Their age band comes from their account, and their
    neighbourhood is optional. A 12-year-old and an adult are refused (`surveys.not_for_you`).
  - **Anonymous:** a response never holds an account. A young person's carries a keyed hash of the
    survey and their account (`IBlindIndexer`, `ux_survey_response_token`), so a second answer is
    refused (`surveys.answered`) without the response saying who. Nothing about answering is
    audited, and survey words are screened through `IScreeningService` directly rather than the
    audited `WritingScreen`. An audit row naming the actor, or a screening row, would record who
    answered.
  - **Screened:** words with personal information refuse the response
    (`screening.personal_information`), so the answers stay anonymous; a screen that errs refuses
    too.
  - **One way in:** every response is written by `landscape.submit_survey_response`, a definer
    function. It checks the survey is open, in its window and for that audience, then writes the
    response, its answers (`survey_answer`) and each barrier chosen (`reported_barrier`, with the
    neighbourhood and age band). Responses sit behind the actor guard (T15), and a resident has no
    session.
  - **Limited:** anonymous answers are limited to 30 an hour per address, on both the API and the
    page (`Surveys:ResponsesPerHour`), enough for a household or a library's computers.
- **Results** (`/organiser/surveys/{id}/results`; `surveys.view_responses`, network organisers):
  - **Hidden counts:** every count goes through `SmallCells` at the county's `survey` threshold
    (`analytics.min_cell`, 10 unless set). The total responses are hidden below it. A one-choice
    or scale question's counts get complementary suppression; a many-choice one's add up to more
    than its total, so they don't.
  - **The words people wrote** are listed only once the survey has as many responses as the
    threshold, in alphabetical order rather than the order they came, without neighbourhood or age.
  - **Barriers by neighbourhood and by age band:** each barrier's column is suppressed against its
    own total, and the responses per group against the survey's total, so no hidden cell can be
    found by subtracting.
  - The page says how many figures it hid, and why.
  - The survey list and the survey's own page hide the number of responses below the threshold
    too ("fewer than 10"). A known total would let a hidden cell be worked out where everyone
    answered the same question.
- **API:**
  - `GET` and `POST /public/surveys/{id}` (and `/responses`) for residents;
  - `GET /surveys`, `GET /surveys/{id}` and `POST /surveys/{id}/responses` for young people;
  - `/organiser/surveys`: create, read, save, questions (add, take out, move), status and results.
  - A survey's form carries the neighbourhoods to choose from, by id and name.
- **Audited:** `landscape.survey.saved` and `landscape.survey.status`, never a response.
- **Not in this:**
  - providers' program-feedback surveys and the other kinds in the schema (quality
    self-assessment, outcome follow-up);
  - translations of a survey's own words (it's written in one language, the labels around it in
    the reader's);
  - the suppressed barriers view for dashboards (`GET /landscape/barriers`), which comes with the
    dashboards;
  - severity on barriers;
  - exporting responses (with the research export).

Schema:
- `survey`: the new `updated_at`, and `ck_survey_text`.
- `survey_response`: `ck_survey_response_age_band`, `ck_survey_response_locale` and
  `ux_survey_response_token`.
- `survey_answer`: `ck_survey_answer_text`.
- `landscape.submit_survey_response`, owned by the migrator, which is granted select on `survey`
  and insert on the response tables.

Rebuild the compose volume. New permissions `surveys.author` and `surveys.view_responses` (network
organisers); `surveys.respond` stays unused, since answering needs no permission. 129 catalogue keys
in six languages, as drafts.
Tests:
- `SurveyApiTests`:
  - writing a survey: opening with no questions, a choice with one option and a second barriers
    question refused; moving and taking out a question; questions fixed once open;
  - a resident's refusals: a missing required answer, an option not offered, an email in the
    words, an unknown neighbourhood and an age band not on the list;
  - the results below the threshold (total and words hidden, and the count hidden on the survey and
    in the list), and at it (a count of 1 hidden with
    its partner, the words in alphabetical order, barriers by neighbourhood);
  - no response holding an account or a hash, and closed refused;
  - a young person of 15 answering once (the response with no account, a hash and the band 15_17,
    and no new audit row naming them), refused a second time; a 12-year-old and an adult refused;
    the young person kept off the organisers' routes.
- `SurveyConsoleTests`: the console's pages, the public page refusing an email (keeping what was
  chosen) then thanking, the results page, a youth survey not on the public page, and a provider's
  admin refused.
- `SurveyScreenTests`: the app's list, Home card, survey screen and what it sends.
- `RolePermissionTests` and `ConsoleRouteMatrixTests` (`SurveyId`).

### D141 — Supply against need: census populations by neighbourhood, programs and seats per 1,000 (**accepted 2026-11-30**)

M7's fifth slice. The schema had `census_denominator` and `supply_metric`, and plan/05 had
`GET /landscape/supply`. Transit reach and the desert score come next. Sam chose on 2026-11-30:
- a CSV by neighbourhood rather than ACS tracts split by area;
- the census's own school-age bands;
- published in-person programs meeting in the next 90 days;
- a console table, worked out nightly.

- **Need** (`/organiser/census`, **Population figures**, linked from the supply page; the new
  `census.load`, network organisers):
  - **The file:** a CSV with `neighbourhood` (its code), `age_band`, `population`, and
    `margin_of_error` if there is one, for a year (1990 to this year) and a source (ACS 5-year,
    decennial census or local estimate).
  - **Bands:** `5_9`, `10_14`, `15_17` and `5_17`, which are the census's own, so no band is
    estimated. When the file doesn't give 5 to 17, it's the sum of the other three. Its margin is
    the root of the sum of their squares (the Census Bureau's approximation), or none when a part
    has none.
  - **All or nothing:** a load replaces that year's figures for the neighbourhoods in the file. If
    any row is wrong (an unknown code, a band not on the list, a population or margin that isn't
    a whole number, a neighbourhood and band twice), nothing is loaded, and each line is named.
  - The latest year a neighbourhood has is the one used. Loading is audited
    (`landscape.census.loaded`, with the year, source and counts), and then supply is worked out
    again.
  - Splitting ACS tracts across neighbourhoods is done before upload; the seed's county has no real
    tracts.
- **Supply** (`supply_metric`, worked out at 02:00 in the county's time by the worker, booked when
  it starts, or on request):
  - **What counts:** published in-person (or hybrid) programs, live now, with a meeting that isn't
    cancelled in the next 90 days, at an active site in the neighbourhood. They come from
    Opportunities' new `ISupplyQueries`, so Landscape now uses Opportunities' contracts, as
    plan/01's module graph always had it.
  - **Bands:** a program counts in every band its ages overlap; one with no ages counts in all.
  - **Seats:** listed capacity, split evenly across a program's sites. A program that lists none
    counts as a program but not seats.
  - **Free seats:** those of programs free to attend (free, or paying a stipend).
  - **Middle price:** the median of the programs' lowest prices, free ones counting as nothing, and
    ones with no price left out.
  - **Rows:** one for every current neighbourhood and band, including those with no programs, and
    one per category with programs there. A program's category is its primary category, or that
    category's parent if it has one.
  - **Seats per 1,000:** worked out against the latest population. None without a population.
  - **One at a time:** a run replaces the county's rows for its today, under a per-county advisory
    lock, so the nightly job and the button can't collide.
  - Programs aren't people, and the census is public, so nothing here is suppressed.
- **Reading it** (`/organiser/supply`, the new **Supply and need** link; `dashboard.ecosystem`,
  network organisers):
  - By band and category, each neighbourhood's young people (± the census margin), programs,
    seats, seats per 1,000, free seats and middle price.
  - The fewest seats per 1,000 come first. Neighbourhoods with no population figure come last, with
    a pointer to load them.
  - The county's totals, a **Work it out now** button, and when it was last worked out.
- **API:**
  - `GET /landscape/supply?ageBand=&category=` and `POST /landscape/supply/compute`
    (`dashboard.ecosystem`);
  - `GET /organiser/census` (years loaded) and `POST /organiser/census?year=&source=` with the CSV
    as the body (`census.load`).
- **Geography:** `IGeographyQueries.GetNeighbourhoodListAsync` lists every current neighbourhood by
  code and name, with or without a drawn outline.
- **Not in this:**
  - transit reach (`transit_reachable_seat_count` stays empty until the GTFS import and travel
    times);
  - the desert score;
  - maps (with the dashboards);
  - `asOf` on the API: rows are kept by day, but only the latest is read;
  - the civic viewer's access;
  - loading ACS tracts directly.

Schema:
- `census_denominator`: `loaded_by`, `ck_census_age_band`, `ck_census_moe` and `ck_census_vintage`.
- `supply_metric`: `computed_at`, `ck_supply_age_band` and `ck_supply_counts`.

Rebuild the compose volume. New permissions `census.load` and `dashboard.ecosystem` (network
organisers). 66 catalogue keys in six languages, as drafts.
Tests:
- `SupplyApiTests`, with two neighbourhoods and six programs of the test's own:
  - a file with five bad lines loads nothing and names them;
  - a year before 1990, an unknown source and a header without the columns are refused;
  - a good file loads, and 5 to 17 and its margin are worked out;
  - programs, seats (one program's split across two neighbourhoods), free seats, seats per 1,000
    and the middle price are counted in each band, and by category;
  - a program past the window, an online one and a draft aren't counted;
  - loading a year again replaces only the neighbourhoods in it;
  - a band not on the list is refused, working it out on request, and the load audited;
  - an adult without the permissions is refused.
- `SupplyMathTests`: overlap, median, seats per 1,000, rows for every neighbourhood and band, and
  the nightly time.
- `SupplyConsoleTests`: a bad file refused with its line, a good one loaded, the supply page by
  band, working it out again, and a provider's admin refused.
- `RolePermissionTests` and `ModuleBoundaryTests` (Landscape may use Opportunities).

### D142 — Transit reach: GTFS timetables, our own RAPTOR, seats within 45 minutes (**accepted 2026-11-30**)

M7's sixth slice. The schema had `transit_feed`, `transit_stop`, `travel_time` and
`supply_metric.transit_reachable_seat_count`, all unfilled, and plan/05 had
`GET /landscape/travel-time`. Sam chose on 2026-11-30:
- our own RAPTOR rather than an external router or stops nearby;
- an uploaded zip rather than fetching the feed URL;
- 45 minutes after school;
- a supply column and a transit page.

- **Timetables** (`/organiser/transit`, **Transit timetables**, linked from the supply page; the new
  `transit.load`, network organisers):
  - **Upload:** an agency's GTFS zip, up to 25 MB, read in .NET with no new package. It needs
    `agency.txt`, `stops.txt`, `trips.txt`, `stop_times.txt`, and `calendar.txt` or
    `calendar_dates.txt`.
  - **Replacing:** one feed per agency (`ux_transit_feed` is now on the tenant and agency name), so
    loading the same agency again replaces it.
  - **Stops:** the boardable ones (`location_type` 0) go into `transit_stop`, with step-free
    boarding where the feed says.
  - **What's kept:** the weekday in the next 14 days with the most trips (after `calendar_dates`
    exceptions). Its trips that touch 14:30 to 17:30 are kept gzipped on the feed
    (`transit_feed.timetable`, with the stops' places and each trip's times), so travel times are
    worked out again each night without the zip. Times missing between timepoints are filled in by
    position.
  - **Refused, all or nothing:**
    - a feed with no weekday service in the next 14 days (`transit.no_service`);
    - missing files;
    - a line that isn't valid GTFS, with the file and line named in the API's answer;
    - something that isn't a zip;
    - more than 20,000 stops or 200,000 trips a day, or a file unpacking past 400 MB.
  - `frequencies.txt` isn't read, so a headway-only feed has no times and is refused as having no
    service. Loading and removing are audited (`landscape.transit.loaded` and `.removed`).
- **Travel times** (`travel_time`, band `weekday_pm`):
  - **What:** from each neighbourhood's centre to each running program's site. A site placed only
    at its neighbourhood is taken to be at that centre.
  - **On foot:** the straight line plus a quarter for streets, at 4.8 km/h.
  - **By transit:** a RAPTOR router (Delling, Pajor and Werneck, 2012) over every feed's timetable
    together:
    - walk up to 800 m to a stop;
    - ride, with up to 2 changes;
    - change on foot between stops up to 400 m apart, allowing a minute to change;
    - walk up to 800 m to the site.
  - **When:** run for every departure from 3 to 4 pm in 5-minute steps, keeping the shortest door to
    door, so it's the best departure in the hour, not an average.
  - **Kept:** journeys up to 90 minutes, both modes, with transit's changes.
  - **How often:** worked out with supply (nightly, on **Work it out now**, and after a census or
    timetable load), under the same per-county lock.
  - **With no timetable,** only walking counts.
- **Seats within reach:**
  - **What counts:** `transit_reachable_seat_count` (in every band and category, as before, plus
    the new `reachable_per_1000`) is the seats at sites reached from the neighbourhood's centre in
    45 minutes or less, on foot or by transit, wherever they are.
  - **No centre:** a neighbourhood with no centre has none worked out (null), not none reachable.
  - **Per site:** programs now come from `ISupplyQueries` one row per site, with its location, and a
    program's price counts once however many sites it has.
  - **Supply and need** shows the two new columns and says how reach is measured.
- **Travel from a neighbourhood:** the transit page lists the program sites by how long they take,
  on foot and by transit with changes, up to 90 minutes.
- **API:**
  - `GET`, `POST` (the zip as the body) and `DELETE /organiser/transit` (`transit.load`);
  - `GET /landscape/supply/travel-time?origin=&mode=` (`dashboard.ecosystem`; `walk`, `transit`
    or both).
- **Not in this:**
  - other departure bands (weekday morning and evening, Saturday);
  - a street network for walking;
  - bikes;
  - wheelchair-accessible journeys;
  - fetching feeds;
  - the desert score, which comes next;
  - maps.

Schema:
- `transit_feed`: `feed_url` nullable, `loaded_by`, `service_date`, `timetable`, `stop_count`
  and `trip_count`; `ux_transit_feed` on (tenant, agency); `ck_transit_feed_dates` and
  `ck_transit_feed_timetable`.
- `supply_metric`: `reachable_per_1000`.

Rebuild the compose volume. New permission `transit.load` (network organisers). 45 catalogue keys
in six languages, as drafts.
Tests:
- `TransitTests` (no database):
  - two buses with a change come to 37 minutes door to door, from the best departure;
  - a change tighter than a minute is missed;
  - walking alone is kept, with no timetable;
  - the busiest coming weekday is chosen, passing over a day taken out, and a missing time is
    filled in;
  - the timetable survives being stored;
  - a feed with Saturday service only or already over, missing files, an unknown stop, a bad time
    and something that isn't a zip are refused;
  - the CSV reader handles quotes and line endings.
- `TransitApiTests`:
  - a feed uploaded to the seed county routes from a real neighbourhood centre to a site 10 km away
    in 25 minutes with no change, and its seats count as within reach;
  - it's listed beside the seed's feed (stops, no timetable);
  - loading again replaces it;
  - removing it takes its travel times;
  - refusals, and an adult without the permission refused.
- `SupplyMathTests`: seats within reach (45 minutes counted, 46 not), a program's price once
  across sites, categories within reach, and unknown without a centre.
- `TransitConsoleTests`: upload, refusal, travel times, the supply columns, removal, and a
  provider's admin refused.
- `RolePermissionTests`.

### D143 — The opportunity desert score, explained by its drivers (**accepted 2026-11-30**)

M7's seventh slice, and two of its acceptance tests. The schema had `opportunity_desert` with
`drivers` "published alongside the score so the number is arguable rather than oracular", and
plan/05 had `GET /landscape/deserts`. Sam chose on 2026-11-30:
- shortfall from the county median;
- five drivers with fixed weights;
- barriers only with enough responses;
- an organiser page with explanations.

- **The score:** 0 to 100 for each neighbourhood and age band; higher is more of a desert. 0 is as
  well served as the county's middle neighbourhood on every count, and 100 has nothing.
- **Drivers and their published weights:**
  - seats per 1,000 young people (30);
  - seats within reach per 1,000 (30, from D142);
  - the share of seats that are free (20);
  - age bands with no seats (10; for 5 to 17 only, the share of 5 to 9, 10 to 14 and 15 to 17
    with none);
  - the share of survey responses reporting a barrier (10, from D140).
- **Scaling:**
  - Each driver is the shortfall from the county's median neighbourhood. At or above the median is
    0, half of it 0.5, none 1.
  - Barriers are a share where more is worse, so theirs is how far above the median the share is,
    out of what's left above it.
  - Medians are over the neighbourhoods with a value for that driver, in that band.
- **Arithmetic:** each driver's points are 100 × its weight × its shortfall ÷ the weights used. The
  score is those points added up, so the breakdown always explains it exactly.
- **Left out** for a neighbourhood, with the others' weights scaled up to make 100, and the reason
  stored:
  - reach, when it has no centre;
  - barriers, when it has fewer survey responses in the last two years than the county's survey
    threshold (`analytics.min_cell`, 10 unless set), so the rate never speaks for a few people;
  - age gaps, outside 5 to 17.
  A neighbourhood with no population figure for a band has no score for it, and is named apart.
- **Privacy:** the barrier rate is stored rounded to whole percent, without the number of responses.
- **Stored:** in `opportunity_desert`, with `rank_in_tenant` (1 is most of a desert; equal scores
  share a rank) and `drivers`. Each driver has its key, value, median, shortfall, weight and
  points; each one left out has its reason. It's worked out with supply against need in the same
  transaction: nightly, on request, and after a census or timetable load.
- **Reading it** (`/organiser/deserts`, the new **Desert scores** link; `dashboard.ecosystem`):
  - the weights and how scaling works;
  - neighbourhoods ranked by band, with each one's biggest driver;
  - for each neighbourhood, its drivers in words ("Seats per 1,000 young people: 20, against the
    county's middle neighbourhood's 40. Short by 50%, weighted 30: 15 points.") and those left out,
    with why.
  - `GET /landscape/deserts?ageBand=` gives the same.
- **M7's other acceptance test:** `brighttime_readonly` reaches only the two suppressed analytics
  views and four reference tables, which the schema already held and nothing asserted.
  `ReadonlyRoleTests` now asserts it across every module schema and privilege.
- **Not in this:**
  - county-set weights or targets;
  - the score on public neighbourhood pages, which is the county's policy call;
  - trends over time (rows are kept by day);
  - maps;
  - the dashboards and the research export, the rest of M7.

Schema: `opportunity_desert`: `ck_desert_age_band`. Rebuild the compose volume. 34 catalogue keys
in six languages, as drafts.
Tests:
- `DesertMathTests`: three neighbourhoods worked by hand:
  - shortfalls from the medians, 15.333 for one;
  - 100 for one with no seats, its reach and barriers left out and the rest scaled to 50, 33.333 and
    16.667;
  - 0 for one at or above the middle on everything;
  - the ranks, a narrow band leaving age gaps out, no score without figures, and the shortfall and
    median arithmetic.
- `SupplyApiTests`: each neighbourhood's score is its drivers' points added up, the seats driver is
  the supply figure, and reach and barriers are left out with their reasons (the acceptance test).
- `SupplyConsoleTests`: the page explains a neighbourhood's score.
- `ReadonlyRoleTests`.

### D144 — The analytics rollup, and the ecosystem dashboard (**accepted 2026-12-01**)

M7's eighth slice, and the Analytics module's start. The schema had the analytics fact tables,
`analytics.suppress` and two suppressed views, but nothing filled them. Sam chose on 2026-12-01:
- the ecosystem dashboard for organisers first;
- participation, seats and demand as the facts;
- tables with inline bars;
- the last 30, 90 or 365 days, broken down one way.

Two calls changed the plan, both Sam's:
- **The rollup sits outside the modules.** plan/01 says Analytics may use only Platform and Identity
  and "reads events, not other modules' tables", but the facts belong to Attendance, Enrollment and
  Opportunities and no events carry them.
  - So the Analytics module (`BrightTime.Modules.Analytics`) owns the analytics schema,
    pseudonyms and the suppressed reads, using only Platform and Identity.
  - A rollup outside the modules (`BrightTime.Rollup`, as provider reports sit in
    `BrightTime.Reporting`) reads facts through each module's contracts and hands them to Analytics.
  - The module graph is kept as written, and no module reads another's tables.
- **Unmet demand is waitlists and unfilled seats.** The finder logs nothing to
  `opportunity.search_event`, and logging searches is its own privacy decision.

- **New contracts:**
  - `IAttendanceQueries.BetweenAsync`: current records of meetings in a window;
  - `IEnrolmentQueries.PeopleAsync` (the household member and month of birth behind each
    enrolment) and `.SeatsAsync` (built-in seats and the active waitlist per listing);
  - `ISupplyQueries.ListingFactsAsync`: a listing's organisation, first site's neighbourhood,
    category, modality, and whether it's live.
- **The rollup** (`analytics.rollup`, 01:30 in the county's time on the worker, booked when it starts,
  or **Work it out now**):
  - **Window:** the last 14 days again each night, so corrections are taken in; the first run looks
    back 400.
  - **Participation:** one line per young person, listing and county day. Present is present,
    late or left early; absent is absent or excused. An `unknown` record isn't counted.
    `participation_daily` holds counts by organisation, listing, neighbourhood, category, age band
    and modality, with the listing's meetings that day.
  - **Pseudonyms:** `participation_youth_day` holds a keyed pseudonym per young person (`IBlindIndexer`
    over the household member, so stable night to night and irreversible without the county's key).
    Nothing else about a young person is stored but an age band.
  - **Age bands:** the census's (5 to 9, 10 to 14, 15 to 17), so participation sits beside
    population; then other ages, and not known.
  - **Seats and demand, today's:** `seat_utilisation_daily` (now with `category_term_id`) holds
    capacity, filled and waiting for each live listing with built-in seats. `demand_gap_daily` holds
    who is waiting (distinct) and unfilled seats, once per neighbourhood, category and age band and
    once for the county, so each distinct count is exact.
  - Each write replaces the days it covers.
- **The dashboard** (`/organiser/dashboard`, the new **Ecosystem dashboard** link;
  `dashboard.ecosystem`):
  - **Headline figures and a table** by neighbourhood (where programs are), age band or category:
    young people served (distinct over the whole period), attendances, meetings held, seats filled
    of capacity, unfilled seats and waiting. Each count of young people has a server-drawn bar; no
    chart library or JavaScript.
  - **Suppression:** every count of people goes through `SmallCells` at the county's threshold for
    its family (participation, attendance, demand), with complementary suppression against the
    county's total. This happens inside the module, so raw counts never reach the page or the API.
  - **Unfilled seats** are shown only where filled seats are.
  - **No seats by age band:** seats aren't broken down by age.
  - The page says how many figures it hid.
  - `GET /landscape/dashboard?days=&by=` and `POST /landscape/dashboard/refresh` give the same.
  - The readonly role's grants are unchanged (`ReadonlyRoleTests`).
- **Known limits:**
  - A young person in two households (say, separated parents each with a profile) is two
    pseudonyms.
  - A listing at several sites counts in its first site's neighbourhood.
  - Corrections older than 14 days wait for a full re-run.
- **Not in this:**
  - the provider, youth, guardian and civic dashboards, which build on these facts;
  - retention cohorts and badge metrics;
  - zero-result searches;
  - trends over time;
  - maps;
  - the research export.

Schema: `seat_utilisation_daily`: `category_term_id` and `computed_at`. New projects
`BrightTime.Modules.Analytics`, `.Contracts` and `BrightTime.Rollup`; `ModuleBoundaryTests` has
Analytics on Platform and Identity. Rebuild the compose volume. 37 catalogue keys in six languages,
as drafts.
Tests:
- `DashboardApiTests`:
  - twelve young people at a program in one neighbourhood of the test's own, and three in another;
  - the facts hold pseudonyms, not ids, and the same ones on a second run;
  - present counts, and seats filled, waiting and unfilled;
  - the dashboard hides the three and shows the totals; by age band there are no seats;
  - a period or breakdown not on the list is refused, and so is an adult.
- `RollupTests`: age bands from the month of birth, one line per person, listing and county day
  across midnight UTC, present and absent states, and the nightly time.
- `DashboardConsoleTests`: working it out, reading it two ways, the fallback period, and a
  provider's admin refused.

### D145 — An organisation's own dashboard (**accepted 2026-12-01**)

M7's ninth slice: the provider dashboard of plan/09, on D144's facts. Sam chose on 2026-12-01:
- the provider dashboard next;
- providers' own figures suppressed the same way. Providers already see named rosters with the
  roster permission, but plan/09 puts every dashboard through suppressed views, and staff without
  roster access would otherwise learn about small groups.

- **Who:** the new `dashboard.provider`, for program staff and provider admins, at their own
  organisation (`OrganisationScopeRequirement`, staff and up). Network organisers have the county's
  dashboard; their per-organisation view of plan/04 (●) waits, since organisation scope is for
  members.
- **Where:** `/provider/orgs/{id}/dashboard`, the organisation's new **Dashboard** tab, and
  `GET /org/{id}/dashboard?days=&by=`.
- **What:** the same figures as the county's for the organisation's programs only:
  - young people served (distinct over the period);
  - attendances and meetings;
  - for each listing with sign-up, seats filled of capacity, unfilled, and on waitlists;
  - for the last 30, 90 or 365 days, by listing (the default) or age band.
- **Suppression:** every count of people goes through `SmallCells` at the county's thresholds, with
  complementary suppression against the organisation's total.
- **How it's built:**
  - `EcosystemDashboard.ReadForOrganisationAsync` filters each fact by `org_id` and adds the
    `listing` breakdown.
  - Waitlists come from each listing's seats, since demand is kept by place, not organisation. So
    someone waiting for two of its programs counts in each, and the page says so.
  - Listing titles are filled in outside the module by `ProviderDashboard` in `BrightTime.Rollup`,
    which can see listings (`ListingFacts.Title`). Analytics still uses only Platform and Identity.
- **Not in this:**
  - the network organiser's per-organisation view;
  - the youth, guardian and civic dashboards;
  - retention;
  - the research export.

No schema change. New permission `dashboard.provider` (program staff and provider admins). 10
catalogue keys in six languages, as drafts.
Tests:
- `DashboardApiTests`:
  - the organisation's admin reads it by listing with the titles, and the capacity;
  - its two waiting and the second program's three are hidden;
  - by age band works, and by category is refused;
  - another organisation's dashboard and the county's are refused, and so is an adult.
- `DashboardConsoleTests`:
  - the tab and the page;
  - by listing and by age band;
  - another organisation's page refused.
- `RolePermissionTests`.

### D146 — Research exports: approved, k-anonymous, re-keyed, expiring (**accepted 2026-12-01**)

M7's tenth slice: plan/09's "research export pipeline with approval, k-anonymity and DUA", on the
schema's `research_export`. Sam chose on 2026-12-01:
- de-identified microdata, k-anonymous;
- requests from researchers and organisers, approved by another organiser;
- new pseudonyms for every export;
- a CSV for 30 days, for its requester only.

- **Asking** (`/research`, **Research data**; the new `research_export.request`, researchers and
  network organisers):
  - a purpose of 40 to 2,000 characters (`ck_research_purpose`);
  - a period of up to 730 days ending by today;
  - k from 5 to 50 (default 10).
- **Deciding** (`/organiser/research`, **Research requests**; `research_export.approve`, network
  organisers):
  - **Approving** needs the data-use agreement's reference. It's never your own request
    (`research.own`), so one person can't ask, approve and download. Approving makes the extract
    at once.
  - **Refusing** needs a reason, which the requester reads.
  - **Withdrawing** an available extract deletes its file.
  - Each step is audited (`analytics.research_export.requested`, `.approved`, `.rejected`,
    `.revoked`, `.downloaded`, `.expired`).
- **The extract** (`ResearchExtract`), from the pseudonymous facts:
  - **Rows:** one per young person, area and category over the period: days attended, minutes and
    programs, with the age band of their latest day. No organisation or listing.
  - **Quasi-identifiers:** age band, area and category, generalised by levels until no more than 5%
    of rows sit in a group of fewer than k people:
    0. as recorded;
    1. neighbourhood to its town;
    2. town to the county;
    3. the school-age bands to 5 to 17;
    4. category to any.
  - **Small groups:** rows still in groups under k are dropped and counted. Groups are counted in
    people, not rows.
  - **Pseudonyms** are an HMAC of the county pseudonym under a random key made for that export and
    thrown away. Two exports can't be joined, and nobody, the platform included, can turn one back.
    Rows go out in pseudonym order.
  - **The file** is a zip of `research.csv` and a `README.txt` (purpose, data-use agreement,
    period, k, the level and what it generalised, rows, people and rows dropped, the expiry). It's
    kept on the row (`research_export.artifact`; the media store takes only images) and cleared
    when the export is withdrawn or expires.
- **Downloading:** only its requester (`/research/exports/{id}/download` in the console, and the
  API's), for 30 days. Each download is audited, never cached. The nightly rollup expires those past
  their time.
- **Fixed from D144:** the young-person-day roster held days a young person was only absent, so
  "young people served" counted people who didn't come. It now holds only days they were there,
  with their attendances and minutes (`participation_youth_day.present_count`,
  `.attendance_minutes`).
- **Geography:** `NeighbourhoodEntry.ParentCode`, the town a neighbourhood sits in.
- **API:**
  - `GET` and `POST /research/exports`, and `GET /research/exports/{id}/download`;
  - `GET /organiser/research/exports`, and `POST /{id}/approve`, `/reject` and `/revoke`.
- **Not in this:**
  - l-diversity or differential privacy;
  - exports of surveys, seats or other facts;
  - more than one approver;
  - delivery outside the platform;
  - the youth, guardian and civic dashboards.

Schema:
- `research_export`: `decided_by`, `decided_at`, `decision_note`, `artifact`, `generated_at`;
  `ck_research_k_max`, `ck_research_artifact` and `ck_research_rejected`.
- `participation_youth_day`: `present_count`, `attendance_minutes`.

Rebuild the compose volume. New permissions `research_export.request` (researchers and network
organisers) and `research_export.approve` (network organisers). 52 catalogue keys in six languages,
as drafts.
Tests:
- `ResearchExtractTests`:
  - nothing generalised when every group is big enough;
  - a small neighbourhood generalised to its town;
  - a single row dropped rather than generalising everyone;
  - groups counted in people, and a person's latest band;
  - new pseudonyms for every key, and the CSV.
- `ResearchApiTests`:
  - refusals;
  - an organiser can't approve their own;
  - another approves the researcher's, and the extract is made with both neighbourhoods
    generalised and none dropped;
  - only the researcher downloads the zip, and the download is audited;
  - approving twice is refused; withdrawn, it's gone;
  - refused with a reason the requester reads.
- `DashboardApiTests`: someone only absent isn't served.
- `ResearchConsoleTests`: ask, approve, download, withdraw, and a provider's admin refused.
- `RolePermissionTests`: a researcher's only permission beyond browsing is asking for an export
  (the read-only rule for researchers predates this).

### D147 — Civic viewers read the county's dashboards; organisers open any organisation's (**accepted 2026-12-01**)

M7's eleventh slice, closing two plan/04 gaps D144 and D145 left. Sam chose on 2026-12-01:
- civic viewers get the dashboard, supply and deserts;
- working things out now gets its own permission;
- an organisation picker on the county's dashboard.

- **Civic viewers** (plan/04 CV, "read-only, suppressed aggregates only") now hold
  `dashboard.ecosystem` (plan/04 △). They read:
  - the ecosystem dashboard, with every count of people suppressed;
  - supply and need and the desert scores, which are about programs and public census figures.
  Nothing else changes for them: no loading census figures or timetables, no survey results, no
  ecosystem reports.
- **Working it out now** (supply against need, the dashboard rollup) is the new `analytics.refresh`,
  network organisers only, in the console (the **Work it out now** buttons show only to holders) and
  the API (`POST /landscape/supply/compute`, `POST /landscape/dashboard/refresh`). Reading stays under
  `dashboard.ecosystem`.
- **One organisation's view** (plan/04 ● on `dashboard.provider` for organisers): the ecosystem
  dashboard has an **Organisation** choice.
  - Picking one shows that organisation's own view, as its staff see it: by listing (named) or age
    band, the same suppression.
  - It lists the organisations with young people in the last year or seats now, and the one being
    looked at.
  - It's read under `dashboard.ecosystem`, so civic viewers can see it too, as Sam chose.
  - `GET /landscape/dashboard?org=` gives the same.
  - Organisation scope (`dashboard.provider` at `/org/{id}/dashboard`) stays for members.
- **Directory:** `IDirectoryQueries.GetOrganisationNamesAsync` names several organisations at once.
- **Not in this:**
  - survey results and ecosystem reports for civic viewers or researchers;
  - the youth and guardian dashboards.

No schema change. New permission `analytics.refresh` (network organisers); `dashboard.ecosystem` for
civic viewers. 2 catalogue keys in six languages, as drafts.
Tests:
- `CivicViewerApiTests`:
  - a civic viewer reads the dashboard (and one organisation's in it), supply and deserts;
  - they're refused on working anything out, the census and transit pages, and an organisation's
    own route.
- `DashboardApiTests`: an organiser opens an organisation's view from the county's dashboard.
- `DashboardConsoleTests`:
  - a civic viewer reads the three pages without their buttons, and is turned away from population
    figures;
  - an organiser picks an organisation.
- `RolePermissionTests`: the civic viewer's set is browsing plus `dashboard.ecosystem`.

### D148 — The family dashboard, and a young person's record so far (**accepted 2026-12-01**)

M7's last item: plan/09's youth and guardian dashboards. Sam chose plan/06's family dashboard on
2026-12-01, with a small summary for young people.

- **The family dashboard** (the app's Home, for whoever owns a household; `GET
  /family-profile/overview`):
  - **One card per young person** (youth or child) in the household.
  - **On each card:**
    - the programs they're in;
    - those they're waiting for, with their place in line;
    - the next time one of their programs meets, within 60 days;
    - deadlines on their programs and live applications in the next 30 days;
    - what the family has to do: finish a draft, answer an offer, sign the waivers still unsigned
      for an offered or accepted place (with how many), and pay.
  - **Each to-do** opens the application, where it's done.
  - **Fees:** a fee is to pay when an offered or accepted application's program charges and no
    payment for it has succeeded, is going through, or was waived. A fee charged again (weekly,
    say) counts as paid once one payment has gone through; the application's page has the detail.
  - **How it's built:** `FamilyOverview` in Enrollment, with titles, meetings and deadlines through
    Opportunities' contracts (`IListingDetails`, `IListingOccurrences`) and waivers through
    Enrollment's own `Waivers`.
  - **Who:** only the household's owner. The read is audited (`enrollment.family_overview.read`,
    with the young people as subjects), as reading applications is.
- **A young person's record so far** (Home, for young people): sessions attended, hours and
  badges from their own portfolio and badges, linking to the portfolio. Nothing new on the server.
- **Not in this:**
  - the web console (families use the app);
  - notices when something new needs doing (the inbox already has the application's own);
  - a child's own read-only view (plan/06's child context), which is the guardian's switch;
  - season boundaries for the summary (it's everything so far).

No schema change. 10 catalogue keys in six languages, as drafts.
Tests:
- `FamilyOverviewApiTests`:
  - a household with two young people: one in a program meeting tomorrow with a deadline in ten
    days, third in line for another, and offered a place with a waiver and a fee; the other with
    a draft;
  - each card holds just that, with the names as entered;
  - the read is audited;
  - another household sees only its own.
- `FamilyCardsScreenTests`: the cards on Home with each to-do linking to its application, and a
  young person's record so far.

### D149 — Partners' keys for the public API, and its traffic (**accepted 2026-12-01**)

M8's first slice: plan/06's "API clients" screen, without the widget builder. Sam chose on
2026-12-01: keys optional, scoped and faster; one key, shown once and hashed; traffic counted per
minute and shown on the page.

- **Keys are optional.** `/api/v1/public` stays anonymous, limited by network address as before
  (`Api:PublicRequestsPerMinute`). A partner with a key sends it as `X-Api-Key` and gets:
  - **its own limit**, 1 to 6,000 calls a minute, in place of the shared one, reported in
    `X-RateLimit-Limit`;
  - **its traffic counted** under its name, for the county to see.
- **The key.** `{client id}.{secret}`: the client id is `bt` and 16 hex digits, the secret 32
  random bytes (base64url). It is shown once, on the response that makes or rotates it (`no-store`,
  never in a URL). Only the secret's SHA-256 is kept (`secret_hash`), compared in constant time. A
  hash rather than a slow KDF because the secret is 256 random bits: nothing to guess, and every
  call checks it.
- **Checked on every keyed call** (`ApiKeyMiddleware`, after the tenant and before the limiter):
  - the client must be this tenant's (RLS: a key from another county finds nothing), enabled,
    not revoked, and its secret's hash must match; otherwise 401 `api_client.invalid`;
  - its **scopes** must cover the route: each public route names the one it needs
    (`RequireApiScope`): `listings.read` for listings, their forms and eligibility;
    `collections.read`; `geography.read` for neighbourhoods and assets; `orgs.read`;
    `taxonomy.read`. `/public/tenant` is open to any key. Otherwise 403 `api_client.scope`;
  - **a public route that names no scope refuses keyed calls**: the showcase, portfolios, badges,
    issuers, playlists, reports and surveys stay anonymous-only, so a key reaches nothing that
    touches a young person, as `ck_api_client_scopes` already says for the schema;
  - if the client lists **origins**, a call carrying another `Origin` is 403 `api_client.origin`.
    Calls without one (servers) aren't affected. CORS for browsers comes with the widget builder.
- **Lookups are cached for 30 seconds**, unknown ids too. A change made through the API host takes
  effect at once there; one made in the console, within the 30 seconds. The page says "within a
  minute".
- **Managing keys** (`api_clients.manage`: network organisers and platform admins, as plan/04 has
  it): **Public API keys** in the console and `/organiser/api-clients` in the API. Make (name,
  contact email, scopes, limit, up to 20 origins), change (the key stays), rotate (a new key; the
  old one stops), disable and enable, revoke (for good: the hash is forgotten, and it can't be
  enabled or rotated again). Every change is audited (`platform.api_client.created`, `.changed`,
  `.rotated`, `.revoked`). New columns: `created_by`, `key_rotated_at`, `updated_at`, and a check
  that a live client has a hash.
- **Traffic.** Every public call, keyed or not, is counted in the API host by tenant, client
  (none for anonymous), minute, route pattern (never the path, which can carry what a partner
  typed) and status class: 2 to 5, with 429 kept apart (`ck_api_request_metric_status`). Every
  15 seconds (`PublicApi:FlushSeconds`) and at shutdown the counts are added to
  `integration.api_request_metric`; rows older than 30 days are forgotten, once an hour. Counts
  that can't be written are dropped, with a log line. The page shows each client's last 24 hours:
  calls, refused, over the limit, last call; and calls without a key.
- **A new module, Integrations** (plan/01's), holding only the request counts so far
  (`ApiRequestMetrics`); rostering, imports and widgets come later. The hosts put the page
  together from Platform's clients and Integrations' counts.
- **Not in this:**
  - the widget builder and CORS (next);
  - the `ical.read` scope's calendar feed: the scope can be chosen, but no public route serves it
    yet;
  - a key in a query string (it would end up in logs), several keys per client, and expiry dates;
  - a separate OpenAPI document for partners;
  - p95 latency, which the table has room for.

61 catalogue keys in six languages, as drafts.
Tests:
- `ApiClientApiTests`:
  - a key for programs only, from one site, at three a minute: shown once with only its hash kept;
    reads listings and the tenant, refused organisations and the showcase (`api_client.scope`) and
    another site (`api_client.origin`); the fourth call let through is a 429 while anonymous calls
    go on; the page counts 7 calls, 3 refused and 1 held back;
  - a malformed key, another secret and an unknown client are 401; rotating stops the old key at
    once; disable and enable; a change of scopes takes effect at once; revoking forgets the hash,
    and enable or rotate after it is `api_client.revoked`; everything audited;
  - a family adult can't manage keys; a youth scope, a limit over 6,000 and an http origin are
    refused; the schema refuses a youth scope by `ck_api_client_scopes`.
- `ApiClientsConsoleTests`: make a key (one with nothing to read refused first), shown once and
  not again, rotate, disable, revoke; a provider's admin is refused the page.
- `RolePermissionTests` and `ModuleBoundaryTests` for `api_clients.manage` and Integrations.

### D150 — Widgets for partners' pages (**accepted 2026-12-02**)

M8's second slice: plan/06's widget builder. Sam chose on 2026-12-02: an iframe from the website;
a search, a collection or one listing; presets, an accent and a live preview.

- **An iframe, not a script that calls the API.** A widget is a page of the website,
  `/embed/{key}`, which a partner frames. So:
  - no API key sits in the partner's page, and the public API needs no CORS (still not added);
  - the widget is the website's own search, cards and wording, in every language, accessible as
    the site is, and changes with it;
  - the partner's page can't reach into it, nor it into theirs.
- **Who may frame it.** The widget's page sends `Content-Security-Policy: frame-ancestors 'self'`
  and the widget's listed sites (1 to 20 origins, https or loopback http, normalised as keys'
  origins are, `WebOrigin`), and no `X-Frame-Options`. **Every other website page now sends
  `frame-ancestors 'self'`** (`UseEmbedFraming`), where before nothing stopped another site
  framing them: a hardening, so nobody can dress the county's pages up in theirs.
- **What a widget is** (`integration.widget_config`, in the Integrations module, `WidgetConfigs`):
  - a key `w` and 12 hex digits (`ck_widget_key`), a title (1 to 120 characters, the frame's
    name for screen readers and the widget's heading), and the **API key it belongs to**, which
    must be live when made or changed. Its views are counted under that key, as calls are, at
    route `/embed/{key}` (the pattern, not the widget), and **revoking or disabling the key
    switches its widgets off** with it;
  - **a search**: fixed categories (up to 10, from the vocabulary), a neighbourhood, an age, free
    only, kinds of listing. Readers can still type words, and give an age or ask for free ones
    where the widget doesn't fix them. Results page within the frame; "See all" opens `/search`;
  - **a collection** (a published one, by slug) or **one listing** (a published one), shown as
    cards. A widget of one kind keeps only that kind's presets;
  - an **accent** colour for links and buttons, refused unless it reads at 4.5:1 against white
    (`widget.accent_contrast`, with the ratio); widgets are always light, whatever the reader's
    setting, so that check holds;
  - a **language**, or the reader's own (`?lang=`);
  - switched on and off; made and changed audited (`integration.widget.created`, `.changed`).
- **The page in the frame** has no sign-in, no live connection and none of the website's scripts
  (no `blazor.web.js`, import map or preloads): only `embed-frame.js`, which tells the partner's
  page its height. Links open the county's site in a new tab (`<base target="_blank">`); its own
  form and pager stay in the frame. A credit line names the county's site. A widget that's off,
  unknown or under a dead key is a 404.
- **The snippet** a partner pastes: the iframe (titled, `loading="lazy"`, `data-brighttime-widget`)
  and `embed.js`, which fits each such frame to the height its own page reports, only from that
  frame's window and the site's origin, between 120 and 6,000 pixels. Without the script the frame
  is 600 pixels tall and scrolls.
- **The builder**, **Widgets** in the console (`api_clients.manage`, as keys are): each widget with
  its live preview (the saved widget, in a frame, with `?preview=1`, not counted) and its snippet;
  make, change, switch off and on. In the API: `/organiser/widgets` (GET, POST, `PUT /{id}`,
  `/{id}/disable`, `/{id}/enable`), and `GET /public/widgets/{key}`, anonymous or with any key:
  what a live widget shows and where its frame and script are, for a partner building their own.
- **Not in this:** a map and a calendar widget (the schema's kinds allow them); a preview of
  unsaved changes; partners making their own widgets; a style beyond the accent.

68 catalogue keys in six languages, as drafts.
Tests:
- `WidgetApiTests`:
  - a search widget with a category, free only and an accent, read by anyone; switched off it's a
    404, on again it's back; revoking its key makes it a 404 and the list says the key isn't live;
  - a collection and a listing widget take published ones; changing one changes what's read;
    unknown categories, neighbourhoods, ages, accents (malformed, or too light with its ratio), no
    sites or an http one, an unknown kind or collection, and a key that isn't live are refused;
    a family adult can't manage widgets.
- `WidgetConsoleTests`: the organiser makes a key, then a widget (a light accent refused first),
  with its preview and snippet; anyone opens it, framed only by the county's site and its two
  sites, with no `X-Frame-Options`, links opening outside, its accent, and none of the website's
  scripts; one view counted, the preview not; `/search` only by the county's site; an unknown or
  switched-off widget is a 404; a provider's admin is refused the builder.

### D151 — Calendar feeds, and the calendar widget (**accepted 2026-12-02**)

M8's third slice: plan/05's `listings.ics` and plan/06's calendar widget. Sam chose on 2026-12-02:
search and collection feeds with subscribe links on the website; each session in the next 90 days;
the calendar widget in this slice.

- **What a feed is.** The sessions starting in the next 90 days (`FeedCalendar.Days`) of what a
  search or a collection finds, one event per session, earliest first, at most 1,000
  (`FeedCalendar.MaxSessions`). It's what a listing's own `calendar.ics` already does (`ListingCalendar`):
  - the sessions are the materialised occurrences, so exceptions, DST and cancellations are as the
    page has them, written in UTC; no `RRULE` for a calendar app to read differently;
  - each event's UID is the listing file's (`{listing}-{start}@brighttime`), so a refresh updates
    an event instead of adding one;
  - the place is what the page shows (`PublicPlace`, now shared with the listing file): a private
    site is its name and neighbourhood, never its street address;
  - each event has the listing's summary, organisation and page link;
  - the feed is named (`X-WR-CALNAME`: the site's "programs and events", a collection's title, a
    widget's label) and asks to be refreshed hourly (`REFRESH-INTERVAL`, `X-PUBLISHED-TTL`).
- **The finder chooses the listings** (`ISessionFeeds`, `SessionFeeds` in Opportunities): the
  search runs with the 90-day window, soonest first, up to 300 listings (three of its largest
  pages), so a feed can never hold what the search page wouldn't list (unpublished, an unapproved
  organisation's, expired). One query then reads those listings' sessions, checking published and
  live again, and Directory and Platform give the places' names.
- **Public listings only, so cached by anyone.** `Cache-Control: public, max-age=900` and a strong
  ETag over the bytes; a matching `If-None-Match` is a 304 (`CalendarFeedResults`, in Hosting, for
  both hosts). The stamp in the file moves once a quarter hour, so an unchanged feed keeps its ETag.
  No personal feed: a secret address for a family's own schedule would be a long-lived bearer
  token for where a child will be, synced to calendar providers' servers. The signed-in schedule
  download (D97) stays a download.
- **The API** (`CalendarFeedEndpoints`): `GET /public/listings.ics` with `/public/listings`'s own
  filters (sort, cursor and limit are the feed's), a malformed one a 400; `GET
  /public/collections/{slug}/calendar.ics`, 404 for an unknown collection. Anonymous, or with a key
  holding `ical.read` (D149's scope, which now has its routes). Outside `/public`'s one-minute
  cache filter, under the same rate limit.
- **The website:** `/search/calendar.ics` with `/search`'s filters (its neighbourhood and
  organisation lookups moved into `SiteSearch`, so the page and the feed can't disagree) and
  `/collections/{slug}/calendar.ics`. The search results and a collection's page end with **Add
  these to your calendar**: a `webcal:` link that opens the calendar app, and the `https` address
  to copy (`CalendarSubscribe`).
- **The calendar widget** (`ck_widget_kind` already allowed `calendar`): the next 28 days' sessions,
  up to 60, day by day (the day's heading, each session's times, its listing linking out, its
  place), with the subscribe link to the widget's own feed, `/embed/{key}/calendar.ics`, which
  reaches the full 90 days. It shows a collection's sessions when it names one (and then keeps only
  that), and otherwise its search presets', categories included, which `/search` can't express,
  hence its own feed. The widget's presets turn into the finder's query in one place
  (`WidgetSearch`), for the frame and the feed. A feed isn't a view, so its fetches aren't counted.
- **Not in this:** a feed of a neighbourhood page or an organisation's page (both can use
  `/search`'s `hood` and `org`); deadlines in feeds (the saved list's reminders have them); the map
  widget.

9 catalogue keys in six languages, as drafts, and 4 widget strings changed to name the calendar.
Tests:
- `CalendarFeedApiTests`:
  - the search feed: 1,000 sessions, in order, from now to 90 days, distinct UIDs, named,
    refreshing hourly, `public, max-age=900`; its ETag answers 304; a malformed filter is a 400;
  - a private site is its name, not its street; a cancelled session drops out at once;
  - a collection's feed is named for it, an unknown one is a 404; a key for listings only is
    refused (`api_client.scope`), one with `ical.read` reads.
- `CalendarFeedWebTests`: a search offers its feed (webcal and the address) and the feed holds
  sessions linking to the county's listing pages, a malformed filter a 400; a collection's page and
  feed, an unknown one a 404; calendar widgets of a collection and of a search show the coming
  sessions day by day with their own feeds; a search widget and an unknown key have none.
- `WidgetApiTests`: a calendar of a collection keeps only the collection, one of a search its
  presets, an unknown collection refused.

### D152 — The map widget (**accepted 2026-12-02**)

M8's fourth slice: plan/06's last widget kind, the map. Sam chose on 2026-12-02: the map widget now,
ahead of the security headers; choosing an area lists it in the frame.

- **What it shows.** The county's own neighbourhood drawing (`NeighbourhoodMap`, D21's: no tiles,
  no script, no site coordinates, only a count per area), each area with how many listings the
  widget finds there, and the same areas as a list of links below it, the busiest first, with the
  online-only count. Like the calendar (D151), it is of a collection when it names one (and then
  keeps only that), and otherwise of its search presets, categories included
  (`WidgetKinds.OfCollectionOrSearch`, `WidgetSearch.QueryAsync`, now shared by the calendar's
  frame and feed).
- **Choosing an area stays in the frame.** The areas' links (`NeighbourhoodMap` has a `Target` for
  this; the embed page's `<base>` otherwise opens a new tab) go to `/embed/{key}?hood={code}`,
  scrolled to the listings: the map with that area marked, then its listings, the same query
  narrowed to the area, so the list holds what its count says, with More in the frame. A link to
  the same on the county's site follows (`/search` with the area, or the collection's page). An
  unknown area is the map alone. Each page counts as a view, as a search widget's pages do.
- **It can't fix a neighbourhood** (`widget.map_neighbourhood`): the map is how its readers choose
  one. That's checked before whether the area exists.
- **Not in this:** a map of one organisation's sites, or of distance from a reader's address
  (both would place sites, which D21 keeps off the map).

2 catalogue keys in six languages, as drafts, and 4 widget strings changed to name the map.
Tests:
- `MapWidgetWebTests`: maps of a search and of a collection made in the console; each shows the
  drawing with its areas linking within the frame; the busiest area lists as many listings as its
  count (or a full first page), marked as the current one, with the link to the site's search for
  it or the collection's page; an unknown area is the map alone.
- `WidgetApiTests`: a map of a collection keeps only the collection, one of a search its presets,
  one fixing a neighbourhood refused; an unknown kind is still refused.

### D153 — Security headers and an enforced content security policy (**accepted 2026-12-02**)

M8's fifth slice, the first of its hardening: plan/09's "CSP, security headers". Sam chose on
2026-12-02: enforce the policy from the start, with a nonce, and fail the E2E gate on anything it
refuses; limit form posts to this site and the external sign-in providers; the standard header
set on both hosts, with no CORP and no HSTS preload.

- **The website's policy** (`ContentSecurity`, replacing D150's `EmbedFraming`), on every page:
  `default-src 'self'; script-src 'self' 'nonce-…'; style-src 'self' 'nonce-…'; img-src 'self' data:;
  font-src 'self'; connect-src 'self'` plus the host's own socket (`ws:`/`wss:`, which 'self'
  doesn't cover everywhere; in Development also `localhost:*` for the browser refresh);
  `frame-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'` plus each external
  provider's origin; and `frame-ancestors` as D150 has it. No `unsafe-inline`, no `unsafe-eval`,
  no third-party origin.
  - **The nonce** is 16 random bytes in hex, made on first use per request (`ContentSecurity.Nonce`),
    so the markup and the header agree whichever comes first. Hex, because Razor encodes `+` in
    an attribute.
  - **What carries it:** Blazor's import map, the one inline script that runs (`<ImportMap nonce>`),
    and a widget's accent, now a nonce'd `<style>` rule instead of a `style` attribute. The survey
    introduction's `style` became the `.pre-line` class, so no page has a style attribute. The
    passkey script's messages are a JSON data block, which never runs.
  - **form-action** follows a form's redirect, so the external sign-in form needs each provider
    in `Auth:External`: its authority's origin, read at start-up. A provider whose authorisation
    endpoint is on another host than its authority would need that host added.
  - **Other responses** (files, feeds, downloads) keep only `frame-ancestors`; a response that sets
    a policy of its own keeps it (pictures: `default-src 'none'; sandbox`, D103).
  - **A widget's page** says who may frame it with `ContentSecurity.AllowFramingBy`, and the
    header is written when the response starts.
- **On both hosts** (`SecurityHeaders`, in Hosting): `X-Content-Type-Options: nosniff`;
  `Permissions-Policy: camera=(), microphone=(), geolocation=(), payment=(), usb=()` (no page asks
  for them; passkeys keep their default, this site only). The website sends
  `Referrer-Policy: strict-origin-when-cross-origin` (pages with a token in their address already
  say `no-referrer` themselves) and `Cross-Origin-Opener-Policy: same-origin`. The API sends
  `no-referrer` and `default-src 'none'; frame-ancestors 'none'` on everything. HSTS stays as it
  was, on both outside Development. No `Cross-Origin-Resource-Policy`: partners' pages frame the
  widgets and badge verifiers load the issuer images from elsewhere. No HSTS preload: it is close
  to irreversible for a domain, so it belongs to whoever deploys it.
- **The proxy adds none** (`deploy/nginx/dev.conf`): its fixed policy would have been enforced as
  well as the site's, refusing the import map and every widget's framing.
- **The gate.** Every E2E test fails if the browser reports a refusal on the console
  (`SiteFixture.RunAsync`), in Chromium and WebKit, so a page that needs something the policy
  doesn't allow fails CI. `ContentSecurityTests` is the control: a planted inline script doesn't
  run and a planted style attribute doesn't apply, and the gate hears both.
- **Not in this:** a report endpoint (`report-to`); Trusted Types, which Blazor doesn't support;
  CORS for the public API (D149 deferred it to widgets, which are iframes and need none).

No catalogue keys. Tests:
- `SecurityHeadersWebTests`: a search page's and a console page's policy, directive by directive,
  with a fresh nonce each time and the import map carrying it; no script without a source or the
  nonce, no style attribute; the provider in `form-action`; the standard headers; a file has only
  `frame-ancestors 'self'`; a widget's page lets its site frame it, sends no `X-Frame-Options`, and
  sets its accent with the nonce.
- `SecurityHeadersApiTests`: JSON, a feed and a problem all locked down, no Referer, no opener policy.
- `ContentSecurityTests` (E2E) and the gate in every E2E test; `WidgetConsoleTests` now reads
  `frame-ancestors` out of the fuller policy.

### D154 — Backups, point-in-time restore, and the drill (**accepted 2026-12-02**)

M8's sixth slice: plan/09's "backup and restore drill, PITR verification", and its acceptance
"restore from backup into a clean environment verified". Sam chose on 2026-12-02: the drill now,
with PostgreSQL's own tools (no pgBackRest, no new dependency); a managed host's PITR may replace
the taking later.

- **Taking** (`deploy/backup/base-backup.sh`): `pg_basebackup` in tar format, gzipped, with the WAL
  it needs streamed alongside and a SHA-256 manifest, then `pg_verifybackup` over every file (not
  the WAL, which a tar backup can't have parsed in place; the restore replays it). WAL archiving
  is the server's `archive_command`, to storage off the host; `archive_timeout = 60` bounds the loss.
- **Restoring** (`deploy/backup/restore.sh`): into an empty directory only; the base and its WAL
  unpacked, a `restore_command` reading the archive, `recovery.signal`, and with a moment,
  `recovery_target_time` and `recovery_target_action = 'promote'`. The restored server opens on a
  new timeline and must get a new archive location before it takes writes.
- **Checking** (`deploy/backup/fingerprint.sql`): every permanent table's row count and a digest of
  its rows (each row digested, the digests sorted, so physical order doesn't matter), one line per
  table. Two databases with the same lines hold the same data. Run as a superuser, which row-level
  security hides nothing from.
- **The drill** (`deploy/backup/drill.sh`, and a CI job, `restore-drill`, on every push): a source
  server archiving its WAL and seeded from db/schema; a marker, the base backup; a second marker,
  only in the archive; the source's fingerprint and the target moment; after it, a third marker
  and a change to a collection, which the fingerprint must see (the control); the WAL switched and
  archived, the source stopped. Then a clean server from the image alone, restored to the target.
  It passes when every table matches the source's fingerprint at the target, the first two
  markers are there and the third isn't, the change isn't, the timeline is new, every module
  table still has row-level security and `brighttime_app` still can't bypass it, and PostGIS
  answers. Locally: 184 tables, 24,030 rows, promoted in about 5 seconds.
- **Keys are not in the database.** A restore is readable only with the same `Security:Keys`
  (the data keys and the data-protection ring's key); operations.md says to back up the vault
  apart from the database.
- **Retention** stays open (Q4); operations.md says 14 days until it's answered.
- **Not in this:** shipping backups off the host (deployment's, with the object store);
  encrypting backups at rest beyond what the storage does; timing a restore at production size.

No code or catalogue changes. Tests: the drill itself, which fails on any mismatch, in CI.

### D155 — Load testing, and admission control for the August opening (**accepted 2026-12-02**)

M8's seventh slice: plan/09's "load testing: the finder at 50x expected concurrent search;
registration admission control under a simulated August opening", and T22. Sam chose on
2026-12-02:
- the load tool together with admission control;
- a bounded gate with a fair retry, not a numbered waiting room, since the order families arrive
  in decides no seats;
- 200 searches at once as the expected peak, for a county of about 250,000 in the evening after
  the registration emails. So 50 times that, 10,000, for the staging run.

**Admission** (`RegistrationAdmission`, `.Admitted()`):
- It covers every application write: create, saving answers, submit, withdraw, accepting or
  declining an offer, and signing a waiver.
- Each tenant has its own gate, so one county's surge never holds another's.
- A write runs at once if one of `Registration:Admission:Concurrent` places (32) is free.
- Otherwise it waits in a queue of up to `:Queue` (256), first come first served, for up to
  `:MaxWaitSeconds` (10).
- If the queue is full, or the wait runs out, it is refused: a 503 problem `registration.busy`
  with `retryAfter` and a `Retry-After` header (`:RetryAfterSeconds`, 15).
- A refusal is recorded in the audit log, as a refusal of the endpoint's action.
- Nothing is lost. Answers are saved as they are typed, and the app retries with the same
  Idempotency-Key. Creating an application again with the same key returns the same
  application.
- Meters: `brighttime.registration.running`, `.waiting` and `.refused` (with the reason).

**The app** reads a problem's numeric members as arguments, and words `registration.busy` as
"Lots of families are applying right now. Your answers are kept; try again in N seconds."

**The load tool** (`tools/BrightTime.Load`, plain HttpClient, no packages; operations.md
"Load testing") has two runs:
- `finder`: a random mix of filters on the website's search and listing pages and the public
  API's, with p50, p95, p99 and maximum latency, failures and 429s per kind, and thresholds.
- `opening`: families from a tokens file apply at once and retry after `Retry-After`.

`--connect` stands in for curl's `--resolve`.

**Laptop baseline:**
- 200 searches in flight: 482 requests a second, search p95 256 ms, listing page p95 912 ms, no
  errors.
- 400 families against a gate of 8: every one through, with one application each, at p95 8.2 s.

**What the opening run found.** The gate guards the write, but the work around it doesn't wait
at the gate. Every signed-in request opens an auth connection for its principal, and the audit
flush opens another. With every pool at Npgsql's default of 100, 8 families of 200 got a 500,
because Postgres had no connections left (`53300`).

Each process also makes **two pools per connection string**: Entity Framework's
`UseNpgsql(string)`, and the explicit `NpgsqlDataSource` for the same string. A
`Maximum Pool Size` therefore counts twice.

operations.md now has a connection budget: the pools listed, a formula, and a sketch for
`max_connections = 200`. With the API's pools at 20, the same run passed.

Making it one pool per connection string is left as its own change.

**Not in this:**
- running at 10,000 (that is staging's);
- a busy page on the website (families apply in the app);
- turning a database out of connections into a 503 everywhere. The audit flush needs a
  connection too, so with the pool truly exhausted a clean 503 can't be promised. The budget is
  the fix.

Tests:
- `RegistrationAdmissionTests`: the limit, first come first served, a full queue, a long wait, a
  family that gives up, and counties apart.
- `RegistrationOpeningTests`: 10 families against 2 places and 4 waiting. The 4 that waited get
  through, the 6 others get 503 with Retry-After, every family has one application after
  retrying with its key, and the refusals are audited.
- `UiTests`: the app's words.

### D156 — One connection pool per connection string (**accepted 2026-12-02**)

M8's eighth slice, and the change D155 left: Sam chose on 2026-12-02 to make each process's
pools one per connection string, re-run the opening to prove it, and update the budget.

**What changed.** `DataSources` (Infrastructure) is a singleton in each host that makes one
`NpgsqlDataSource` per connection string, the first time it is asked for, with PostGIS mapped
to NetTopologySuite:
- `AddBrightTimeDbContext` gives each module context the data source for its string, through
  `UseNpgsql(dataSource)`, instead of letting Entity Framework make a pool of its own from the
  string.
- The hosts register their own data sources through it: `AddDataSource(string)` for the
  unkeyed one (Api App, Web Finder, Jobs) and `AddKeyedDataSource(key, string)` for the auth
  logins (Api, Web).
- So the audit trail, tenant lookup, health, the jobs runner and the finder's search draw on
  the same pool as the contexts on that login.
- The same settings written in a different order are the same pool: the key is the string as
  `NpgsqlConnectionStringBuilder` writes it.

**Why sharing is safe.** Nothing is left on a connection past its transaction. The tenant and
actor go in with `set_config(..., true)`, which unwinds at commit, and Npgsql resets a
connection's session when it goes back to the pool. No raw ADO code reads or writes geometry,
so mapping NetTopologySuite on the shared data sources changes nothing for it.

**Who owns the pools.** Each service provider owns its registry, and the registry disposes its
data sources with it. Before, Entity Framework's pools sat in a cache for the life of the
process. Two test helpers built a provider per call and never disposed it, so they now keep one
provider per connection string. Otherwise each call would have left a pool's idle connections
open for up to five minutes.

**The opening run again:** the same 400 families, gate (8 running, 32 waiting) and
`Maximum Pool Size=20` as D155's. Every family got through, with one application each: 360 were
told busy 515 times, p95 8.6 s. The application login peaked at **20** connections, where D155's
run peaked at 40 (two pools of 20). The auth login peaked at 20, as before.

operations.md's connection budget now counts one pool per connection string. The sketch for
`max_connections = 200` doubles each size for the same total of 160. The "Not yet in place"
line is gone.

**Not in this:** the seed's one-off data sources, which open and close in one command.

Tests:
- `ConnectionPoolTests` (Api): every module context the composed API resolves uses the host's
  own `NpgsqlDataSource`, and the API has two pools, App and Auth.
- `EfTenancyTests`:
  - `Module_contexts_and_the_hosts_own_connections_share_one_pool`: with a pool of one held by
    the host, a module context waits and gives up; once it is free, the context uses it, and
    the server sees one connection.
  - `A_tenant_does_not_outlive_its_transaction_on_a_pooled_connection`: now certain rather than
    likely, on a pool of one: the host's next connection has the same backend process as the
    one EF used, with no tenant left on it.
- With Entity Framework given back its own pool, all three fail.

### D157 — Supply-chain scanning: NuGet audit, the images, and the actions (**accepted 2026-12-02**)

M8's hardening: plan/09's "dependency and container scanning, SBOM". Sam chose on 2026-12-02
scanning with Trivy, and NuGet's own audit for packages.

**Packages.** The .NET 10 SDK already audits every restore: every package, transitive ones too,
from low severity up. With warnings as errors, NU1901 to NU1904 fail the build. That was in
force without being written anywhere. `Directory.Build.props` now sets `NuGetAudit`,
`NuGetAuditMode=all` and `NuGetAuditLevel=low` explicitly, so a later SDK or a stray override
can't loosen them. I offered "moderate"; low is what was already true and costs nothing, so it
stays. A probe confirmed both directions: System.Text.Json 8.0.0 fails the restore with two
NU1903s, and passes once both advisories are listed as `NuGetAuditSuppress`.

A restore that does nothing (assets already up to date) checks nothing, so `ci.yml` now also
runs every Monday at 06:00 UTC. Its mobile job covers the app, which sits outside the solution.

**Images** (`.github/workflows/supply-chain.yml`, on push, pull request and the same weekly
slot). For each of api, web, jobs and seed, the job builds the image as `deploy/` does and then:
- keeps a CycloneDX SBOM of everything in it, OS packages and .NET assemblies (from their
  `.deps.json`);
- keeps a JSON report of every known vulnerability, any severity, fixed or not;
- fails on a HIGH or CRITICAL vulnerability that has a fix. An unfixed one can't be acted on
  and would fail every run, so it is in the report but not the gate.

A Dockerfiles job runs Trivy's configuration checks on `deploy/`, failing on HIGH or CRITICAL.

**Accepted risks** lapse. `.trivyignore.yaml` entries need a `statement` and an `expired_at`;
Trivy reports them again from that day. `NuGetAuditSuppress` items need a `Reason` and an
`Until`. `SupplyChainTests` fails on either list's entry without them, or past its date.

**Trivy's own compromise.** On 2026-03-19, attackers force-pushed 76 of trivy-action's 77 tags
and all of setup-trivy's to credential stealers, and published malicious Trivy builds (v0.69.4
everywhere; v0.69.5 and v0.69.6 on Docker Hub). That is GHSA-69fq-xp46-6x23. Below 0.71.1, a
crafted vulnerability database can also write outside its directory (GHSA-mcj4-mphf-j9ff). So:
- the action is pinned by commit, `ed142fd`, which is v0.36.0: an immutable release from
  2026-04-22, a signed commit on master. Its tag object resolves to that commit;
- the binary is pinned to `v0.76.2`, an immutable release from 2026-11-05, rather than the
  action's default `v0.70.0` or yesterday's v0.77.0;
- the setup-trivy commit the action pins is from January, before the compromise. The attack
  added commits and moved tags; it didn't rewrite existing commits.

`SupplyChainTests` also holds that every action not from `actions/` is pinned to a 40-character
commit, and that every Trivy version in the workflow is at least 0.71.1.

**Run locally before committing:** with Trivy 0.76.2's image, on images built from this tree
(Sam agreed to the download):
- every scan passed: no fixable HIGH or CRITICAL in any image, and no HIGH or CRITICAL in the
  Dockerfiles;
- the scanner sees inside them. The api image's SBOM has 97 Ubuntu packages and 121 NuGet
  packages, read from `.deps.json` (web 104, jobs 90, seed 57);
- each image has 40 known vulnerabilities, 35 medium and 5 low, all in Ubuntu packages (gnutls,
  glibc, dash, systemd and others), none with a fix yet, and none in a NuGet package;
- with a filter that matches them (medium and low, unfixed included), the gate fails, as it
  should.

The local base image was seven weeks old (2026-10-13, ASP.NET Core 10.0.15). CI pulls
`10.0-noble` fresh, so its first run scans a newer base than this one did.

**Not in this:**
- pinning GitHub's own actions (`actions/*`) and the base images by digest. Both are trusted
  at a tag here; digests would need something to bump them;
- Dependabot or Renovate to raise packages: the audit says when, a person decides;
- signing the images or attesting the SBOM, which wait for a registry and a release pipeline;
- licence scanning.

Tests: `SupplyChainTests` (architecture): the audit settings, both exception lists' reasons and
dates, the ignore-file reader on a file with entries, commit pinning, and Trivy's version. Each
fails when its rule is broken.

### D158 — District connections: the agreement, four eyes, and the county's switch (**accepted 2026-12-02**)

M8's first piece of district rostering (plan/09: "OneRoster and Ed-Fi connectors, Clever and
ClassLink SSO, all flag-gated and disabled, with the DPA constraint live"). Sam chose on
2026-12-02 to build the connection records now, with the sync next, and answered Q2: build it,
keep it off, and keep `ny-ed-law-2d` as the pack.

**What a connection is** (`integration.district_connection`, the schema planned from the start):
where a district's data would come from (OneRoster, Ed-Fi, Clever, ClassLink or files over
SFTP), which of the county's school districts (or none), an address, the data-sharing
agreement (its reference, the day it was signed, the day it runs out, if it does), a purpose,
and the fields it may read, from the schema's fixed list of nine. `DistrictConnections` in
Integrations does the work; the console page is **District connections**
(`/organiser/districts`) and the API is `/api/v1/organiser/district-connections` (list, one,
create, change, enable, disable). Both need the new `district_connection.configure`: network
organisers and platform admins, as plan/04 has it.

**Switching one on.** A connection is recorded switched off. Switching it on needs:
- the agreement's reference and signed day, an agreement that hasn't run out by the county's
  today, a purpose (20 to 2,000 characters) and at least one field. The page lists what's still
  missing. The schema's `ck_district_enabled_needs_dpa`, there since the start, refuses the same
  thing whatever writes it;
- **someone other than whoever last changed it** (four eyes). The new
  `ck_district_enabled_by_another` holds it in the schema too: `enabled_by` must differ from
  `updated_by`. A change to a connection that's on switches it off (`switched_off_reason`
  `changed`), so someone else looks at the new terms. Saving it unchanged changes nothing.

I added the four-eyes rule myself, as D146 did for research exports: one organiser shouldn't
both write down an agreement and open the flow of district data on it.

**The county's switch** is the feature flag `integrations.district_connections`, off by default
and set like D99's flags (`tenant.feature_flags`, audited as `platform.feature_flag.changed`).
While it's off, nothing can be made, changed or switched on (`district.off`), and none counts
as live. Turning it off also switches every connection off, so turning it on again brings none
back without a second look. Switching a connection off always works.

**Agreements run out.** At a quarter past midnight in the county's time,
`integration.district_agreements` switches off any connection whose agreement ran out by today
(`agreement_lapsed`, audited `integration.district_connection.lapsed`) and tells everyone who
holds the permission (notification kind `district_agreement`). It also warns of one running out
within 30 days, once for each organiser, connection and date. It runs whether the flag is on or
not, and is booked at the worker's start, so one that lapsed while the worker was down goes off
at once. An agreement's run-out day is the first day it doesn't cover, as the schema's
`dpa_expires_on > current_date` already had it.

**Smaller rules.**
- An address may not carry a secret: https for the APIs, sftp for files, with no user name,
  password, query or fragment. Credentials will live in the vault (`credential_ref`), with the sync.
- One connection per kind and district (`ux_district_connection`, there already).
- The schema gains who created, changed and switched on each connection, when, and why it went
  off, plus checks on the name, purpose, reference and dates.
- The database judges "run out" by its own date, which can be a day ahead of the county's in the
  evening. Switching on just then fails as not ready, not as an error.

**Not in this:** reading anything from a district. The sync (OneRoster first, with the field
allowlist enforced on what arrives, keyed hashes for district IDs in `external_identity_map`,
and `roster_sync_run` with its dropped fields), credentials in the vault, the `sync` and `runs`
routes, and Clever and ClassLink sign-in are the next slices. Recording that a district has
published the parents' bill of rights and supplemental information that Part 121 asks for is
for the agreement itself, not this record.

Tests: `DistrictConnectionTests` (integration): the flag, validation, four eyes, change switches
off, the county's switch, the audit trail, the schema's own refusals, and the night's sweep and
notices; `DistrictApiTests`; `DistrictsConsoleTests`; `RolePermissionTests` for who holds the
permission.

### D159 — Key rotation: the data keys re-encrypted, the index key pinned, and a runbook for every secret (**accepted 2026-12-02**)

M8's hardening asks for a secret rotation runbook (plan/09). Sam chose on 2026-12-02 to build
re-encryption for the tenant data keys, with a runbook covering every key and what to do when one
leaks, and to leave the blind-index key fixed for now.

**A bug found first.** The blind index (`HmacBlindIndexer`) and the token hash (`HmacTokenHasher`)
were keyed from the *newest* data-key version. Adding a version, as operations.md said to, would
have changed every lookup key at once, with no error: no account found by email or phone, every
young person given a new analytics pseudonym, survey one-answer-per-person checks reset, and every
phone's push token unmatched. Nothing had been rotated, so nothing broke. Both are now keyed from
one fixed version, `Security:IndexKeyVersion`, 1 unless set, which is what every stored hash was
made under. A host whose `Security:DataKeys` doesn't hold it refuses the first lookup rather than
quietly finding nothing. `IBlindIndexer.CurrentKeyVersion` is now `KeyVersion`.

**Rolling it out.** The newest version listed seals new values, so a host given a new version
before the others would write values they can't read. `Security:EncryptKeyVersion` names the
version to seal under; rotation is: hold the new version everywhere while still sealing under the
old, then switch sealing to the new.

**The re-encryption pass** (`FieldReencryptionHandler`, job `platform.reencrypt_fields`, in
Infrastructure, run by the worker):
- each night at half past three in the county's time, and for every tenant when the worker
  starts, since a rotation restarts it;
- the columns are found, not listed: every `bytea` column named `*_enc`. Twelve today. One on a
  table without a `uuid` primary key `id` and a `tenant_id` is logged as an error each night, and
  `FieldReencryptionTests` holds every one to the convention;
- it runs as the worker's login under row-level security, one tenant at a time, in batches of 500,
  each its own transaction. It picks values whose key version (bytes 1 and 2 of the envelope)
  isn't the current one, and replaces each only if it's still the value it read, so an edit made
  meanwhile wins;
- `updated_at` isn't touched: `platform.touch_updated_at()` leaves it alone while the transaction
  has `brighttime.reencrypting` on. Setting that changes nothing else;
- a value that won't decrypt is logged (column and row id, never the value) and left. So is a row
  the database refuses: an active child account whose consent has run out fails the deferred
  consent check on any update. Each is tried alone after its batch fails, and they're tried again
  each night;
- a run works for three minutes, then books its continuation from the column and row it reached,
  because a job's lock isn't renewed while it runs;
- a finished pass replaces the tenant's rows in the new `platform.field_key_status`: per column and
  version, how many values, the current version, and when. An operator reads it as the owner before
  dropping a version. The worker writes it; the application role has no grant.

**The runbook** (operations.md, Keys): every secret, where it's set, how to rotate it and what to
do if it leaks (the data keys, the data-protection ring key, access-token signing, badge signing,
the audit client hash, database logins, Stripe, Firebase, mail, sign-in providers, partner API
keys, the vault); the data-key rotation step by step, with the query that says when an old version
can go; keeping a dropped version in the vault's archive for as long as backups made under it are
kept; and a leaked data key: a breach under the privacy pack, rotate at once, destroy the leaked
version, take a new base backup.

**Not in this:** remaking the blind indexes and token hashes under a new version. If the index
version itself leaks, those hashes stay under it until that job exists, and the runbook says to
put that in the breach assessment. `platform.blind_index_key`, in the schema since the start, is
still unused. Per-tenant wrapped keys, which would let a tenant's data be destroyed by destroying
its key, stay as D32 left them.

Tests: `IndexKeyVersionTests` (adding a version leaves every lookup token as it was, the index
version must be held, sealing can stay on the old version, the time of the pass);
`FieldReencryptionTests` (integration: the convention, and a pass that stops out of time and
finishes, rewrites under the new version without touching `updated_at`, leaves an unreadable value
and a refused row and counts them, records what's left, and is booked once at start).

### D160 — The OneRoster sync: district students matched to the families who added them (**accepted 2026-12-02**)

M8 lists the roster sync (plan/09) and Q2 was answered "build it, keep it off". Sam chose on
2026-12-02 to build OneRoster first, and to match a district's students to the young people
families have already added, never to make records from the roster.

**What it reads.** A OneRoster 1.2 rostering service, signed in with OAuth 2 client credentials.
The connection names them by `credential_ref`, a vault name (`ck_district_credential_ref`: lower
case letters, digits, dots, dashes, underscores), and the vault holds
`{"client_id", "client_secret", "token_url"}` under `Security:Secrets:<ref>`; the token address
must be https. `IKeyVault.GetSecretAsync` is new, and never makes a secret up, in Development
either. The scope is read-only rostering, plus demographics only when the agreement allows the day
of birth. Each collection is read a page of 500 at a time, with `fields=` naming only what the
agreement allows:
- students: `sourcedId`, `givenName`, `familyName`, `agents`; `grades` for grade; `primaryOrg`
  and `roles` for school; `status` and `enabledUser` for enrolment status;
- users: `sourcedId`, `email`, `roles`, for the agents only, and only with a parent or guardian
  role;
- demographics (`sourcedId`, `birthDate`) and schools (`sourcedId`, `name`, `identifier`), each
  only when allowed.

A field the district sends anyway is named in the run (`fields_dropped`) and dropped. More than
200,000 records in a collection is refused.

**How a student is matched** (Enrollment's `IRosterMatching`, so Integrations never reads
households):
- the guardians the district names are looked up by email among live **adult accounts whose
  address is confirmed** (`IIdentityQueries.FindAdultsByConfirmedEmailAsync`). An unconfirmed
  address proves nothing about who holds it: without this, anyone could add a household with a
  guardian's email and a child's name, and learn the child's school;
- the student is matched to a youth or child member of a household one of those accounts owns or
  is a linked guardian in, with the same first and last name, compared without case, accents,
  spaces or punctuation, and the same day of birth when both sides have one;
- one fit is a match. Two are ambiguous, and so are two students who fit the same young person:
  neither is used. None is unmatched. An inactive student (`status` not active, or
  `enabledUser` false, when enrolment status is allowed) isn't matched at all;
- a match is remembered in `external_identity_map` under a keyed hash of the district's id
  (`HmacTokenHasher`, purpose `roster.student`, over the connection and the `sourcedId`), so the
  next night the same student stays matched while the young person is still in the household,
  even if the family corrects a name;
- a guardian's phone is never used: account phones aren't indexed, and household contact numbers
  aren't confirmed.

**What a match changes.** Grade (CEDS codes: PK is -1, KG 0, 01 to 12) and school, each only when
the agreement allows it, and only where it differs. The district's value **replaces** the
family's, audited as one `enrollment.family_member.roster_applied` event per batch: the district
is the record of grade and school. A district school is the county's school in the connection's
district with the same NCES id, else the only one with the same name. Nothing else is written: no
household, member or account is ever made, and no name, day of birth or address is kept.

**When it runs.** Job `integration.roster_sync` on the worker: each night at half past four in the
county's time, booked when a OneRoster connection is switched on and for every one that's on when
the worker starts; and when an organiser asks (**Sync now** on `/organiser/districts`,
`POST …/district-connections/{id}/sync`, 202). The two are booked under different keys, so asking
never absorbs tonight's. A run needs the county's switch on, the connection on, and nothing in its
`SyncNeeds`: a OneRoster connection with an address, a credential reference, and the student id,
first and last name and a guardian's email among its fields. Only one runs at a time per
connection; one left running for an hour is presumed dead.

**What's recorded.** Each run in `roster_sync_run`: who asked (null at night), when, how many
read, matched, unmatched, ambiguous and inactive, how many young people changed, the fields
dropped, and on failure a code (`ck_roster_sync_error`), never the district's own words:
`oneroster.credentials`, `oneroster.token`, `oneroster.http_401` and so on, `oneroster.response`,
`oneroster.too_many`, `oneroster.unreachable`, or `sync.internal`. A failed run changes nothing.
The connection keeps `last_sync_at` and `last_sync_state`, the console shows the last run's
counts, `GET …/{id}/runs` lists the latest 20, and `integration.roster_sync.requested` and
`.finished` are audited.

**Not in this:** Ed-Fi, Clever, ClassLink and SFTP files; school sign-in (SSO); offering a family
the match to confirm before it's applied; removing map rows for students no longer on the roster;
deleting what an earlier sync filled in when the agreement drops a field.

Tests: `RosterSyncTests` (integration, against a district faked in memory: matching through a
confirmed guardian and day of birth, an unconfirmed guardian and a differing day unmatched, two
fits ambiguous, an inactive student, nothing created, grade and school applied and audited, the
id kept as a 32-byte hash, a second run held by the remembered match; only allowed fields and
scopes asked for, and a field sent unasked dropped; a missing secret and a 401 failing with codes
and changing nothing; asking books one job and needs a ready connection that's on; grades,
name folding, credentials and the nightly time), `DistrictApiTests` and `DistrictsConsoleTests`.

### D161 — Roster retention: what a district filled in is taken back, and students are forgotten (**accepted 2026-12-02**)

D160 kept what it learned with no end: every matched student stayed remembered, and the grades
and schools it filled in stayed whatever happened to the agreement. Education Law 2-d wants a
district's data kept no longer than the agreement allows. Sam chose on 2026-12-02 to record
where each filled-in value came from, put the family's own back when the district's data goes,
purge on a lapsed agreement and on an organiser's request, and forget students not matched for
30 days, with run records kept a year.

**Where a value came from.** Enrollment's new `enrollment.roster_fact`: one row per young person
and field (grade or school), naming the connection, the value it applied, and what the family had
before. A later sync that changes the value again keeps the family's original as "before", unless
the family had changed it in between, in which case theirs is the new "before". Only Enrollment
touches it; there's no foreign key to `integration`, and Integrations asks through
`IRosterMatching.RestoreAsync`. It's a youth table, under the restrictive actor policy.

**Taking a value back** (`RestoreAsync`): for a connection, all its young people or some, both
fields or some. Where the young person's value is still the district's, the family's comes back;
where the family has changed it since, theirs stays. The record goes either way, and the members
put back are audited as one `enrollment.family_member.roster_restored` event with the reason.

**When** (`DistrictDataRetention`, in Integrations):
- **A purge** takes back everything the connection filled in and forgets every student it
  remembers (`external_identity_map`), sets `district_connection.data_purged_at`, and audits
  `integration.district_data.purged` with the reason and counts. Run records stay: they only ever
  held counts.
- **The agreement lapses**: the night's sweep that switches the connection off now purges it too,
  and the organisers' notice says so.
- **An organiser asks**: **Remove this district's data** on `/organiser/districts`, or
  `POST …/district-connections/{id}/purge` (202), for a connection that's off
  (`district.purge_on` otherwise), so a sync can't put it straight back. It's allowed whatever the
  county's switch says, like switching off; audited as `integration.district_data.purge_requested`
  and done on the worker (job `integration.district_purge`).
- **Each night**, in the same sweep, for every connection: a young person none of whose district
  ids has been matched for 30 days is forgotten and their values taken back; a field the agreement
  no longer allows is taken back for everyone; run records older than a year are deleted.

**A sync switched off part-way** now stops before its next batch (`sync.switched_off`), so a purge
running at the same time isn't undone. Batches applied before it stay until the purge or the
night takes them back: D160's "a failed run changes nothing" holds for every failure but this one.

The console shows how many young people a connection remembers and when its data was last
removed, and the button on a connection that's off and remembers someone. `DistrictConnectionView`
gains `DataPurgedAt` and `Remembered`.

**Not in this:** a purge when the county's switch is turned off (Sam chose lapse and the
organiser's request only); telling families their child's grade or school came from the
district; holding back a district's value the family has changed since.

Tests: `RosterSyncTests` (a purge puts back the family's grade, keeps the school they chose since,
forgets the student, records the time and audits; a second sync keeps the family's original value
to put back; it can't be asked for while on; the night takes back a dropped field, forgets a
student not matched for 31 days and deletes a run over a year old; a lapsed agreement removes the
data that night; a sync switched off part-way fills nothing in), `DistrictApiTests`,
`DistrictsConsoleTests`.

### D162 — School sign-in: Clever and ClassLink, behind the county's switch (**accepted 2026-12-02**)

The plan had school SSO through Clever and ClassLink, flag-gated and off by default (05's
`/auth/sso/{provider}/start`, 09's M8). Sam chose on 2026-12-02 to build it for young people and
staff, behind a county switch that's off by default, connecting only to an account that already
exists, with the connection confirmed once by the person signed in, and never making an account.

**Not a new kind of sign-in.** Clever and ClassLink are OpenID Connect providers, so each is an
ordinary `Auth:External:<key>` provider (D17) with the new `School: true`. Everything D17 and D41
hold still holds: authorization code with PKCE, the ID token checked by ASP.NET Core's handler,
lookup by issuer and subject only, no account made, no match by email, child accounts never
signed in. So there's no separate `/auth/sso` route; 05's line is replaced by the routes below.

**The county's switch** is the feature flag `integrations.school_sign_in`, off until turned on.
`ExternalProviders` (Web) answers which providers are offered now, and every step asks it, not
only the buttons: the sign-in page, Sign-in and security, starting a flow (web, app, portal),
connecting, and finishing. A flow started while on and finished after it went off is refused at
the finish (`external_provider_off` in the audit; `/sign-in?external=unavailable`). Connections
stay while it's off and sign nobody in; their owners still see them, marked as switched off, and
can remove them. The API's `GET /auth/external/providers` lists a school's provider only while
it's on. The switch is on `/organiser/districts`, for whoever may change the county's switches
(`tenant.feature_flags`), with the school providers this deployment has configured; turning it on
or off is audited as `platform.feature_flag.changed`.

**The school portal.** Students mostly reach apps from their school's launch page, so a school's
provider can start a sign-in from outside: `GET /sign-in/external/{provider}/launch?iss=` (OpenID
Connect Core's third-party initiated login), for a school's provider that's offered and an `iss`
equal to its configured issuer. Unlike the sign-in page's start it's a GET with no antiforgery
token, so another site can send someone there; the worst that does is sign them in to their own
connected account. A portal that instead sends the person straight to the callback with a code and
no state gets the sign-in started again from the launch address; the code it sent is never used.
Which of the two Clever and ClassLink each do has to be confirmed in their sandboxes.

**Connecting from the app.** Young people use the app, which has no session on the web, so D17's
"connect from Sign-in and security" can't work for them. Now:
1. The app opens `/sign-in/external/app/{provider}/connect?challenge=&state=` in the system
   browser, as D41's sign-in does.
2. The web runs the provider's flow and, instead of signing anyone in, keeps the identity (issuer,
   subject, provider) for two minutes in the new `identity.external_link_code`, under the SHA-256
   of a one-time code bound to the app's PKCE challenge, and hands the code to the app's scheme.
3. The app, signed in, sends the code and its verifier to `POST /auth/external/connect`, which
   needs a sign-in within 15 minutes, as adding a passkey does. The API connects the identity to
   that account (`ExternalLogins.LinkAsync`: one per provider per account, never one already used)
   and audits `auth.external.connected`.

The code names no account and is spent on the first attempt. Caught by another app that claims the
scheme, it's useless without the verifier; with the verifier, it still connects only to whoever is
signed in. The app's **Account → Connected accounts** lists the offered providers and any
connections (`GET /me/external-logins`), connects, and removes (`DELETE /me/external-logins/{provider}`,
recent sign-in). Problems: `external.code_rejected`, `external.unavailable`, D17's `external.in_use`
and `external.already_connected`.

**Not in this:** limiting a school's provider to particular districts by the token's claims
(anyone can try, but only a connected account signs in); landing a young person who signs in on
the web somewhere useful (the web is the adults' console; the portal launch lands staff in it);
`login_hint` from the portal; Ed-Fi; making accounts from a district's roster.

Tests: `SchoolSignInTests` (web: not offered or started while off; connected, signs in while on,
refused at the finish once off, still removable; the portal's start needs the provider's own
issuer and a school's provider, and a callback without state starts again; the app's code is
bound to its verifier, spent once, connects nothing by itself, and isn't issued once switched off;
the organiser's switch), `SchoolConnectApiTests` (connected only by the signed-in holder of the
verifier, once per provider, audited; refused while off; listed and removable while off; recent
sign-in needed), and the app's `SessionAndClientTests` (state checked, verifier and bearer sent).

### D163 — Requests about one's data: a copy at once, corrections answered by the county (**accepted 2026-12-03**)

The plan had `platform.subject_request` with `POST /me/export`, `POST /me/delete` and an organiser's
fulfil route (05, 07's compliance mapping, 09's M2 line), waiting on Q5. Sam chose on 2026-12-03 to
build subject requests next, answered Q5 (erase the record, keep the audit entry with the person's
id pseudonymised), and set 30 days to answer. This slice is the copy and corrections; deletion,
which Q5's answer shapes, is the next.

**Where it lives.** `identity.subject_request`, not `platform`: the requests are about accounts,
guardian links and the people they name, which Identity owns, and Identity's module is the one that
checks who may ask about whom. `platform.subject_request` was never built on, and is gone. Each row
holds its `kind` (`export` or `correct`), `state` (`received`, `in_progress`, `completed`,
`rejected`, `withdrawn`), who it's about and who asked, `verified_at` (the asker's recent sign-in),
`due_at` (30 days on), who handled it, the answer's `note`, and for a copy the zip itself with
`artifact_expires_at`. Checks keep a closed request closed with a time, a rejection with its reason,
and a copy's file only on a completed export with an expiry. RLS is the tenant's, plus D96's layer
three: nobody reads it without a person acting, except the worker.

**A copy is made at once, in the API.** Only a host that runs every module can make it, and the
worker runs without Community. Each module declares an `ISubjectData` (Infrastructure.Privacy):
the person's records as lists of rows, with
- encrypted columns it names decrypted (`*_enc`, through the field cipher) and renamed without the
  suffix;
- every other column of a kind that can't help the person dropped whatever a query selects
  (`SubjectRows.Keeps`): tenant ids; password, token, key, salt and blind-index columns; stamps;
  any other person's account id (`*user_id`, `*_by`); any byte string;
- files that go with them: project pictures and the avatar, up to 100 MB, with a note if any were
  left out.

The zip has a JSON file per module with anything in it, D96's record log (up to 5,000 entries, the
rest in the app), and an English README saying what's in it and what's left out on purpose. It's
kept on the request for 7 days, for whoever asked, then removed by a job booked for that moment
(`identity.subject_copy_expires`); the download also refuses once it's past. The request stays, as
the record that it happened. One copy a day per asker and person (`subject_request.too_soon`).

**Every column that names a person is decided.** Each `ISubjectData` lists the columns it reads
(`Covers`) and the ones it leaves out with a reason (`LeftOut`: staff work, a secret, anonymous by
design, a young person's safety, bookkeeping). A test compares their union with every foreign key
to `identity.app_user` and every `*user_id` column in the database, so a new table naming a person
fails until someone decides.

**Left out on purpose**, as the README says:
- what other young people wrote: of a conversation, the person's own messages and those adults sent
  that reached them (`state = 'sent'`, from someone not a minor);
- moderators' notes on reports the person made, which are about someone else;
- restricted contacts: who may not reach a young person is kept from everyone it names;
- staff work: who approved, recorded, removed or reviewed something (the attendance itself is in
  the copy; who marked it isn't);
- survey answers, anonymous by design (D140); the county's statistics, pseudonymous (D144).

**Who may ask.** Anyone signed in, for themselves. A guardian, for a child profile in their care:
verified link, and not yet claimed, as D96's record log and D93's portfolio view
(`subject_request.child_not_found`, `.guardian_view`, `.child_claimed`). A young person of 13 to 17
with their own account asks for their own; their guardian can't. Asking and downloading need a
sign-in within 15 minutes, as adding a passkey does; an older session gets a 403 with no code, and
the app asks the person to sign in again.

**A correction** says what's wrong (10 to 2,000 characters) and goes on the county's list,
`/organiser/subject-requests`, for whoever holds the new `subject_request.fulfil` (network
organisers and platform admins), who are told by notice (kind `subject_request`). Soonest due
first, marked late past 30 days. An organiser takes one on so others can see it's had, then marks
it corrected or not, with a note (1 to 1,000 characters) the asker reads, and the asker is told.
Nobody answers a request about themselves (`subject_request.own`). The asker can withdraw one
nobody has answered. The correction itself is made where the record is kept: most by the person
in the app, others by the organiser in the console.

**Audited** as `identity.subject_request.{copied, asked, downloaded, withdrawn, taken, completed,
rejected, expired}` with the request and the person as subjects.

**Routes.** `GET`, `POST /me/subject-requests` (`{ kind, childId?, details? }`),
`GET /me/subject-requests/{id}/copy` (zip, `no-store`), `POST /me/subject-requests/{id}/withdraw`;
`GET /organiser/subject-requests?all=`, `POST /organiser/subject-requests/{id}/take`, `/complete`,
`/reject` (`{ note }`). 05's `/me/export`, `/me/requests/{id}` and `…/{id}/fulfil` are replaced by
these; `/me/delete` comes with deletion.

**The app:** **Account → Your data** makes a copy (for oneself, and each verified child profile),
hands the zip to the share sheet, lists what's been asked with the answer and a copy's last day,
asks for a correction (about oneself or a child), and withdraws.

**Not in this:** deletion (next, with Q5's pseudonymising); a request the county logs on someone's
behalf (a phone call, a letter); a web page for staff to ask for their own (the app has it);
names for the ids in a copy beyond those each module keeps itself; the README in other languages;
telling organisers about copies, which need nothing from them.

Tests: `SubjectRequestApiTests` (a guardian's copy of a child profile, names and date of birth
decrypted, no secrets, ciphertext, tenant or guardian id in it, refused until the link is verified,
one a day, its asker only, audited, expiry booked and run as the worker; one's own copy needs a
recent sign-in; a correction through the county's list to its answer and notice, `own` and
`withdraw`; every column that names a person decided; `SubjectRows.Keeps`),
`SubjectRequestsConsoleTests` (late ones first, take, correct, don't correct, one's own not
offered, providers refused) and the app's `YourDataScreenTests` (copies for verified child
profiles only, the list, the client's requests, the step-up told from a refusal).

### D164 — Deleting an account: fourteen days, then each module erases its part (**accepted 2026-12-03**)

Q5 was answered on 2026-12-03 (erase the record; keep the audit entry with the person's id
pseudonymised), and D163 built copies and corrections. This is deletion. Sam chose on 2026-12-03:
the account stays as an emptied tombstone and each module erases its own records; deletion waits
14 days and signs the person out everywhere at once; young people of 13 to 17 delete their own
account and their guardians are told, and a guardian deletes a child profile; records others rely
on are kept, unnamed, and a deletion waits while a safety matter involves the person.

**Why a tombstone.** 73 foreign keys to `identity.app_user` are `restrict` or `no action`: an
application someone submitted, a waiver they signed, a payment, attendance someone marked, a report
they made. Deleting the row would mean deleting or rewriting the organisations' and the county's
records. Instead the account stays with `status = 'deleted'`, `deleted_at`, a user name
`deleted-<id>`, and no email, phone, password, date of birth, place, locale or stamps that would
let it sign in. Whatever still points at it names no one.

**Asking.** `POST /me/subject-requests { kind: "delete", childId? }`, with D163's recent sign-in.
The request is `received`, due in 14 days; an erase job (`identity.subject_erase`) is booked for
that moment. For one's own account the API then signs the person out on every device
(`TokenSessions.SignOutEverywhereAsync`). Signing in again before the day and choosing **Keep my
account** withdraws it (only while it's still `received`). One open deletion per person
(`subject_request.already_asked`, 409).
- Anyone signed in asks for their own, young people of 13 to 17 included; each verified guardian
  of a young person is told (`notify.subject_request.youth_delete_asked`) and can't stop it.
- A guardian asks for a child profile in their care: verified, not yet claimed, as D163's copy.
  They stay signed in, and are told when it's done (`child_deleted`).
- The asker is told it's booked, with the day (`delete_asked`, `child_delete_asked`).

**Holds.** Each module says what its part must wait for (`ISubjectErasure.HoldsAsync`). They're
asked when the deletion is asked for, and saved on the request's new `held_for` so the person and
the county can see them; and asked again on the day. If any holds, the job looks again in a day.
- `safety`: an active mute or suspension, a message or post still being screened or held, an open
  report about the person or something they wrote, or a restricted contact keeping them from
  someone. The person is told only that a safety matter is being looked at; which could put a
  young person at risk.
- `household` (added): someone else in a household they own is enrolled or waiting for a place;
  clearing the household would take a child's name off a register.
- `child_profiles` (added): they're the only verified guardian of a child profile, which would be
  left with nobody to look after it. Deleting the child's profile first, or another guardian,
  lifts it.
- `organisation` (added): they're the last active owner or admin of an organisation that isn't
  withdrawn or rejected.

**On the day.** The worker (which now has Community's context for this) runs every module's
`ISubjectErasure.EraseAsync`, Identity's last, each in its own transaction and safe to run again;
then `platform.pseudonymise_audit`; then marks the request `completed`. A failure part-way is
finished by the job's next try: the request is `in_progress` and holds aren't asked again.
- **Deleted with the person:** saved activities, reminders, interests and search preferences; org
  memberships and clearances; notices, notification preferences, push devices and phone
  verifications; the analytics pseudonym; mentor profile, availability, applications to gigs and
  course enrolments; portfolio, projects, skills, goals, playlists, badges they hold and
  participation; their showcase items, challenge work and space memberships; field assignments
  they collected for; their household's contacts, support needs, shares with organisations, a
  district's filled-in facts, unsent applications and every application's answers; claims,
  sign-ins, passkeys, tokens, roles, consents and terms, guardian links, youth capabilities and
  access grants; every request about their data but deletions. Their pictures go where nothing
  else uses them (`IMediaLibrary.RemoveIfUnusedAsync`).
- **Kept, unnamed:** applications, enrolments, waivers, payments and attendance (the organisations'
  records, for funders under Q4); messages others received (the person leaves each conversation);
  posts, emptied to `deleted_by_author` so replies stay (a moderator's take-down is left as it
  was); reports they made, survey answers and supervision, unlinked; staff work (who approved,
  marked, decided), pointing at the tombstone. A household member still referenced is kept with
  an empty name and a date of birth only to its month; the household with no size, language or
  interpreter flag.
- A guardian link that a young person's parental consent rests on (`on delete restrict`) is kept,
  revoked, `revoked_reason = 'account deleted'`: the consent is the young person's record and says
  who gave it.
- A waiver keeps the name typed on it: it's an append-only signed record.

**The audit log.** `platform.audit_event` stays append-only. Its parent's statement trigger now
calls `platform.audit_append_only()`, which lets an `UPDATE` through only while
`brighttime.audit_pseudonymising` is `on`. That's set, and set back, only by
`platform.pseudonymise_audit(person)`, a `security definer` function only `brighttime_jobs` may
run. It replaces the person's id, as actor, among the subjects and in the detail, with one new
random id kept nowhere, in the current tenant only: the entries stay, and stay together, but no
longer lead to them. No application role has `UPDATE` on the table, so the setting alone opens
nothing; partitions keep `deny_write()` for anything that names them.

**Every column that names a person is decided again.** Each module's `ISubjectErasure.Columns`
says, for each of its columns pointing at an account, what erasing does with its rows (deleted,
unlinked, cleared, kept as staff work, kept as a record, or a hold). A test holds their union to
the same list from the database as D163's copy test.

**The console.** `/organiser/subject-requests` lists deletions with their day and anything holding
them, marked late once held past it; there's nothing to take or answer.

**The app.** **Account → Your data → Delete your account**, and **Delete {child}'s profile** for
each verified child profile, each behind a confirm step. One's own signs the device out at once,
with the day shown. The list shows a deletion's day, what holds it, and **Keep my account** (or
**Keep this profile**) while it can still be kept.

**Routes.** No new ones: `kind: "delete"` on `POST /me/subject-requests`; `heldFor` on the request
in `GET /me/subject-requests` and `GET /organiser/subject-requests`; withdraw as before. 05's
`POST /me/delete` is replaced.

**Known gaps.**
- Reports about a project, a listing or an asset photo don't hold a deletion; only those about the
  person, their messages, posts, challenge work and showcase items do.
- Pseudonymising reads the tenant's whole audit log for the id (no index on `subject_ids` or the
  detail): fine at Kettle's size, worth an index or a batch at a county's.
- Outbox messages and job payloads already written may carry the id until they're delivered or
  cleared.
- The kept records point at the tombstone's id, which names no one but is stable: two kept records
  of one deleted person can still be seen to be the same person's.
- The worker's registrations mirror the API's by hand; a test runs the erasure with the API's set.

Tests: `SubjectErasureApiTests` (a guardian's own deletion asked, signed out everywhere, held for
a child profile and looked at again in a day, `already_asked`, kept by signing in again; the child
profile deleted on its day and not before, a tombstone with no names, links or audit entries left;
then their own, the household gone, the requests kept as the only record, signing in refused; a
young person's tells their guardian and waits for a safety matter until it's lifted; the last
owner of an organisation waits; every column decided), `AuditTableTests` (only the worker
pseudonymises, only in its tenant, one new id, the way through closes behind it; the application
can't, even with the setting on by hand), `SubjectRequestsConsoleTests` (a deletion with its day
and holds, nothing to answer) and the app's `YourDataScreenTests` (delete offered until asked, the
day, the holds, keep while it can be kept).

*Q5 answered 2026-12-03 and built here: pseudonymise, keep.*

### D165 — Security incidents: a register, the seven-day clock, notices four-eyed; runbooks (**accepted 2026-12-03**)

M8 asks for breach notification within Part 121's seven days and four runbooks. Sam chose on
2026-12-03:
- each district is told within 7 calendar days of discovery;
- families are told in the app and by email once the county approves the wording;
- keepers are network organisers and platform admins, under a new `incident.manage`, with four
  eyes: whoever drafts a notice can't approve it;
- every district connection needs a privacy contact before it can be switched on.

**The register.** `/organiser/incidents` (console) and `/api/v1/organiser/incidents` (API) keep
`integration.security_incident` with:
- the incident's title and summary;
- the kinds of data involved;
- when it was discovered, and when it happened if known;
- `notify_within_days`, fixed when it's opened from the tenant's pack: 7 for `ny-ed-law-2d`,
  30 otherwise (a placeholder, not a reading of other laws).

Discovery can only move earlier. `security_incident_district` lists the districts involved, each
with its privacy contact and whether it has been told (by email, or by hand with a note). The
deadline is discovery plus the days. An untold district past it, or one told after it, marks the
incident late. Every keeper is sent a reminder a day before the deadline and at it
(`integration.incident_deadline`). An incident can be closed only once every district is told,
and needs an outcome note.

**Notices.** `security_incident_notice` holds one waiting draft per audience. The database
refuses an approval by the drafter (`ck_incident_notice_four_eyes`). Approving sends:
- **Districts' notice:** one email per untold district, to its contact
  (`integration.incident_district_mail`). Each district is marked told when its email is sent;
  a refused send retries.
- **Families' notice:** goes to one of three scopes, through `integration.incident_families`:
  - the households of students the OneRoster sync matched for the incident's districts;
  - households with an application or share at chosen organisations;
  - everyone with an account.

  Each recipient is recorded in `security_incident_recipient` and gets a notification and the
  app's **Account → Notices about your data** (`GET /me/security-notices`). Adults also get an
  email.

**District contact.** `district_connection.privacy_contact_name` and `privacy_contact_email`:
- both or neither (`district.contact`);
- required to be on (`ck_district_enabled_needs_contact`, and StillNeeds `contact`);
- changing only the contact keeps the connection on and isn't a change of terms.

**Privacy.** The copy of a person's data includes the notices they were sent. Deletion keeps the
recipient row, pointing at the tombstone. Staff columns are staff work.

**Runbooks.** `docs/technical/runbooks.md`:
- incident response;
- breach notification;
- requests about a person's data;
- bringing a tenant on.

**Also fixed.** Main's CI was red after D164: `YourDataScreenTests` expected the household hold's
wording from before its reading-level rewrite.

**Known gaps.**
- The district-students scope finds nobody once a connection's data is purged.
- A refused family email is logged, not retried.
- Districts' own duties under Part 121 (to the State Education Department and to parents) are
  theirs.
- Adding `incident.manage` to an existing database's roles needs its role claims added by hand.

Tests:
- `SecurityIncidentTests`;
- `IncidentApiTests`;
- `IncidentsConsoleTests`;
- `SecurityNoticesScreenTests`;
- `DistrictConnectionTests`, now with the contact;
- the route matrix and subject-data coverage.

### D166 — The Ed-Fi sync: read through the district's API Profile, matched as OneRoster's (**accepted 2026-12-03**)

M8 names OneRoster and Ed-Fi connectors. D160 built OneRoster's; this is Ed-Fi's. Sam chose on
2026-12-03:
- the sync reads only through an Ed-Fi **API Profile** the district sets up, which every
  connection must name;
- it uses Data Standard 5's contacts, falling back to Data Standard 4's parents;
- only legal guardians or parents can match a student.

**Why a profile.** OneRoster lets a client ask for fields (`fields=`), so D160 asks only for the
agreed ones. Ed-Fi's API has no field selection: a student's record carries birth place,
addresses, race, languages and more, whatever the agreement says. What Ed-Fi does have is API
Profiles, which a district defines to limit a resource's readable properties. A client reads
through one by asking for its media type,
`application/vnd.ed-fi.{resource}.{profile}.readable+json`. So the connection names the profile
(`district_connection.api_profile`, Ed-Fi only, `ck_district_api_profile`), every read asks for
it, and without one the sync doesn't run (`SyncNeeds` → `profile`). Anything that still arrives
beyond what's used is named in the run as `{resource}.{field}` and dropped, as D160 does, so the
district can tighten its profile. The resources' own ids and versions (`id`, `_etag`,
`_lastModifiedDate`, `link`) aren't named. A school's record isn't anyone's personal data, so
its fields aren't named either.

**What it reads.** The base address is the data root (`…/data/v3`, with a school year where the
district has one). The credentials are the vault's `client_id`, `client_secret` and `token_url`,
as OneRoster's, used for an OAuth 2 client-credentials token. Pages of 500 are read until a short
page.
- `students`: `studentUniqueId`, `firstName`, `lastSurname`, and `birthDate` when
  `date_of_birth` is allowed.
- `studentSchoolAssociations`, when grade, school or enrolment status is allowed. A student's
  current enrolment is the latest begun by today; when `enrollment_status` is allowed, one that
  has ended (`exitWithdrawDate` by today) doesn't count, and a student with no current enrolment
  is inactive. From it come the school and `entryGradeLevelDescriptor`: pre-K is -1,
  kindergarten 0, first to twelfth grade 1 to 12.
- Guardians: `contacts` and `studentContactAssociations` (DS5). If contacts answer 404, the sync
  uses `parents` and `studentParentAssociations` (DS4). A guardian is a link with `legalGuardian`
  true, or a relation of Mother, Father, Parent or Guardian. A step-parent who isn't a legal
  guardian, or an emergency contact, never matches. Each of a guardian's email addresses is
  tried.
- `schools`, when school is allowed: matched to the county's by NCES id, else by name, as D160.

**Everything after the reading is D160's and D161's**, now shared by both providers:
- matching through confirmed guardian emails, name and day of birth;
- filling in grade and school;
- the keyed-hash memory of students;
- runs and their counts;
- the nightly sync at 04:30 and Sync now;
- switching off part-way;
- retention, ageing and purge.

`RosterSync` now reads through a per-provider reader (`ReadOneRosterAsync`, `EdFiRoster`) into a
`RosterRead`, and matches once.

**Errors** are codes, as D160: `edfi.credentials`, `.token`, `.response`, `.too_many`,
`.unreachable`, `.http_{status}`, and `edfi.profile` when the district answers 406 or 415 (the
profile isn't set up for a resource, or not given to the client).

**The console** has an **Ed-Fi API Profile** field, listed with the connection. A change of
profile is a change of terms: a connection that's on switches off until someone else switches
it on. The API takes `apiProfile` on the connection (`district.api_profile` refuses one on any
other kind, or a malformed name).

**Known gaps.**
- Unverified against a real ODS/API:
  - whether it accepts the profile's media type in lower case (media types are case-insensitive
    under RFC 6838, so a conforming server must);
  - the exact status it answers for a profile it lacks.
- Ed-Fi's change queries (`minChangeVersion`) aren't used. Each run reads everything, which is
  fine at a county's size.
- A district with several school years under different roots needs a connection per root.

Tests:
- `RosterSyncTests`:
  - an Ed-Fi district read through its profile, with every media type checked;
  - the current enrolment's grade and school;
  - a step-mother who isn't a legal guardian not matching until she's marked one;
  - fields beyond the profile named;
  - DS4's parents when contacts are absent;
  - a missing profile failing as `edfi.profile`, and missing credentials;
  - readiness and the schema check.
- `DistrictApiTests`: the profile refused on other kinds, needed to sync, and a change switching
  the connection off.
- `DistrictsConsoleTests`: the field.

### D167 — Store readiness: what the app declares, held to the app, and deletion on the web (**accepted 2026-12-03**)

M8 asks for store submission: Apple's privacy manifest, Google's Data Safety form, the
kids-category review and both checklists. Sam chose on 2026-12-03:
- store readiness as the slice;
- the listings declare an audience of 13 and over, plus parents, in neither Apple's Kids Category
  nor Google's Families program.

**Declared once, held to the app.** `src/BrightTime.Mobile/Store/declarations.json` says:
- the audience and age rating;
- no tracking, no advertising, no data sold or shared;
- each kind of data collected, with Apple's type, Google's types, whether it's optional and
  examples;
- what isn't collected and why;
- the permissions, the iOS usage descriptions and the app's packages.

It isn't packaged. `StoreDeclarationTests` (architecture) fails when the app and the file
disagree:
- the privacy manifest's `NSPrivacyCollectedDataTypes` must equal the declared types, each
  linked, never for tracking, and for app functionality only;
- every Apple and Google type must be one the stores know;
- the Android manifest must ask for exactly the declared permissions, remove exactly the
  declared ones, and never ask for background location, contacts, audio, broad storage, SMS or
  the advertising ID; backups must stay off;
- `Info.plist` must have exactly the declared usage descriptions, no background modes, no
  "always" location, and no non-exempt encryption;
- code that reaches precise location, pictures or the camera must come with that data declared;
- the app's packages, through its project references, must equal the declared list;
- the deletion page it names must exist.

**What's declared.** All of it linked, none for tracking, for app functionality:
- name, email, phone, user id, device id;
- health (support needs), sensitive info (a funder's form questions);
- other financial info (income band for a waiver), purchase history;
- precise location (staff field collection), photos, other user content;
- product interaction (the audit of who read a young person's record);
- other data (birth month, school, grade, pronouns, search preferences).

Not collected:
- coarse location: "near me" is sent with one search and not kept, which Apple counts as not
  collected (Google may want "processed ephemerally");
- a home address, which is never stored (the schema's own rule);
- card details;
- crash and performance data.

The manifest gains the fourteen types. The Android manifest removes
`com.google.android.gms.permission.AD_ID` with `tools:node="remove"`, so no library can merge
it back.

**Why not Kids or Families.** Registration refuses anyone under 13, and a child under 13 is a
profile in a guardian's account, not a user. Apple's Kids Category is for apps made mainly for
children 11 and under. It would add parental gates on every link out, forbid most third-party
code, and bring a stricter review, none of which fits. Google's Families policy applies only
when a target age is under 13; the declared ages are 13 to 15, 16 to 17, and 18 and over. The
age rating is 13+, for moderated user content and messaging.

**Deletion on the web.** Google Play requires a web page where people can ask to delete their
account without the app, and App Review checks for one too. **`/account/delete`** is public.
- It says how (the app, this page, a child's profile through the guardian in the app), what
  happens (14 days, signed out everywhere, what can hold it, guardians told), what's deleted, and
  what's kept with no name on it, per D164.
- Someone signed in asks there:
  - a recent sign-in is needed (`StepUp`), as in the app; an older one is sent to confirm first;
  - they tick that they understand, then choose **Delete my account**;
  - the website's session ends at once.
- Signing in again shows the day, anything holding it (in the app's words), and **Keep my
  account**.
- It's linked from every page's footer and from **Sign-in and security**.

The API and the website now share **`AccountDeletions`** (Identity): every module's holds, the
request, and signing out everywhere for one's own account. To ask every module for its holds,
the website now registers all twelve `ISubjectErasure`, which means a reference to the
Notifications module and its context. A web test holds the website's list to every
implementation in the module assemblies.

**`docs/technical/store-submission.md`** turns the file into each console's answers: App
Privacy, the age rating, export compliance, deletion, In-App Purchase, sign-in with another
service, Data Safety, ads, app access and the government-apps declaration.

**Known gaps.**
- **No privacy notice page**, and no parents' bill of rights, which Ed Law 2-d requires. Both
  stores require a privacy policy address. The wording is counsel's.
- **The iOS app has never been compiled**, so the manifest hasn't been through Xcode's privacy
  report.
- Only the Android debug build's merged manifest has been looked at:
  - it has no `AD_ID`;
  - libraries add `USE_BIOMETRIC` and `USE_FINGERPRINT`, for passkeys through Credential
    Manager, which gives the app no biometric data;
  - the app's own dynamic-receiver permission is there too.

  A release build is to be checked the same way.
- Guideline 4.8: a consumer sign-in provider configured for the app may need Sign in with Apple
  alongside it.

Tests:
- `StoreDeclarationTests`: the manifest, the store type lists, the permissions and usage
  descriptions, device APIs, packages, and the deletion page.
- `DeleteAccountPageTests`:
  - the page read without signing in;
  - asking (refused without the tick), held as the last owner of an organisation, the erase job
    booked, signed out;
  - signing in again to keep it, which withdraws it;
  - the website's erasures equal the modules'.
- E2E: `/account/delete` joins the public routes the accessibility and keyboard gates visit.

### D168 — The privacy notice and the parents' bill of rights (**accepted 2026-12-03**)

Both stores ask for a privacy policy address, and New York's Education Law 2-d asks a
contractor that receives student data for a parents' bill of rights with supplemental
information for each agreement. D167 left both as known gaps. Sam chose on 2026-12-03:
- the privacy notice and the bill of rights as the slice;
- the notice's text versioned in code, as the terms are (D37);
- the bill of rights as the rights, plus a live supplement for each district agreement in force.

**The notice.** `PrivacyNotice` (Identity, `Consent`) holds one current version in English, with
`Version` and a SHA-256 `Hash` of the words before they're filled in. Counsel changes the words
in review with the code, and `Version` moves with them. Its headings: what we keep, why, who sees
it, what we never do, young people, keeping it safe, how long we keep it, your choices, changes,
and contact. **`/privacy`** shows it to anyone. The tenant fills in:
- its name and region;
- `privacy_contact_email`, whom to write to;
- `data_location`, where its data is kept.

Both are new nullable columns on `platform.tenant`. The first must look like an address, and the
second must be 2 to 200 characters. While they're not set, the notice says "the county's
BrightTime organisers" and "the place the county has chosen", never a blank. Kettle's seed sets
both. `TenantPrivacy` (Platform) reads them for the current tenant.

The page's chrome is translated, and a reader in another language is told the notice is in
English, as the consent disclosure does. It links to the bill of rights (under Ed Law 2-d), to
deleting an account and to the terms. Every page's footer links to it. In the app, **Account**
opens it in the browser. `declarations.json` names it as `privacyPolicy`, and
`StoreDeclarationTests` checks the page exists, as it does the deletion page.

**Held to the declarations.** `PrivacyNoticeTests` (architecture) map each kind of data the app
declares to the stores to words in the notice. A kind added to `declarations.json` fails the test
until the notice names it. The same goes for each kind declared not collected, and for no
tracking, no ads, nothing sold, the 14-day wait and the youngest account.

**The bill of rights.** **`/privacy/student-data`** exists only for a tenant on `ny-ed-law-2d`.
Any other tenant gets not found. `ParentsBillOfRights` (Integrations, `Districts`) holds:
- **the rights:** the statute's eight, in plain words;
- **the supplement, for each agreement in force:** each district connection that's switched on
  (`DistrictConnections.InForceAsync`):
  - the district;
  - the agreement's purpose;
  - the fields it may read;
  - the days it was signed and ends;
- **how BrightTime handles every district's data,** the same for each agreement:
  - subcontractors;
  - what happens when the agreement ends (D161);
  - challenging accuracy (the district, or a correction request, D163);
  - where it's kept and how (the tenant's `data_location`; the hashed student id; only grade
    and school);
  - encryption and who can change a connection (D158).

The supplement shows nothing about where or how a connection connects, nor the agreement's
reference, nor the district's breach contact. Because it's drawn from the connections, it changes
the moment one is switched on or off. The web consent page links to the notice and, under Ed Law
2-d, to the bill of rights, which the pack wants at every consent point.

**Production.** The configuration checklist now asks for the database's volumes and backups on
encrypted storage, which the bill of rights says they are, and for the tenant's contact and data
location. The tenant-onboarding runbook sets both.

**Known gaps.**
- **The words are drafts** until counsel reviews them: the notice, the rights and the handling.
  `Version` ends `.draft` until then.
- **The app's own consent screens** link to the notice only through **Account**, not to the bill
  of rights. The web consent page links to both.
- **Encrypted disks and backups** are a deployment promise, on the checklist; no code checks it.
- **Nothing records which version someone saw.** The notice is information, not something agreed
  to, so unlike the terms (D37) no acceptance is kept. `Hash` is there if that changes.

Tests:
- `PrivacyNoticeTests`: each declared kind named in the notice, each kind not collected said not
  to be kept, the declared promises in its words; filling it in, never blank; the hash; the
  bill of rights' items and handling.
- `StoreDeclarationTests`: the privacy page, like the deletion page, exists.
- `PrivacyPagesTests`:
  - `/privacy` read without signing in, filled in for Kettle, footer link;
  - `/privacy/student-data` lists an agreement that's switched on, not one that's off, and none
    of its reference or contact;
  - not found on another pack;
  - the tenant's constraints.
- `YouthAccountPagesTests`: the consent page links to both.
- E2E: `/privacy` and `/privacy/student-data` join the public routes.

### D169 — The accessibility statement and barrier reports (**accepted 2026-12-03**)

M8 asks for "a full manual audit, screen-reader pass, published conformance statement". The
audit needs people with assistive technology; the statement and a way to be told about barriers
don't. Sam chose on 2026-12-03:
- the accessibility statement as the slice;
- a claim of **partial** conformance until the manual audit is done;
- reports of a barrier through a public form into an organisers' queue.

**The statement.** **`/accessibility`** is public, in all six languages, and linked from every
page's footer and from the app's **Account**. It says:
- the county wants everyone to be able to use BrightTime;
- the standard aimed at: WCAG 2.2, level AA;
- how far the site meets it: partly, for now;
- the day it was last checked;
- how it's checked:
  - axe on every public page, in two browsers, on each change;
  - the keyboard gate;
  - six languages, one right to left;
  - plain English;
  - tagged PDFs;
- what doesn't work well yet:
  - no manual audit yet;
  - signed-in pages aren't checked by axe;
  - the app hasn't been through a phone screen reader;
  - the legal texts are English only.

The claim lives beside the code in `AccessibilityStatement` (Platform): `Standard`, `Level`,
`Conformance` (`partial` or `full`) and `ReviewedOn`. The words are catalogue drafts, so they're
held to grade 8 like every other string.

**Reporting a barrier.** A form on the statement asks:
- what happened (required);
- where;
- what they use (optional);
- an email for a reply (optional).

Anyone may send one, signed in or not. **No account is recorded**, even when someone is signed in,
and the page says so. Their language is kept, so the reply can be in it. The POST shares the
public report limit (`Moderation:PublicReportsPerHour`, ten an hour per address, D128).

Reports go in **`platform.accessibility_report`**, under tenant isolation. The checks:
- what happened is 10 to 4,000 characters;
- the email looks like one;
- the outcome is one of five;
- a closed report says when, by whom and how, and **has no email**.

`BarrierReports` (Platform) receives, lists and closes them. Receiving and closing are audited,
never with what was written.

**The queue.** **`/organiser/accessibility`**, under a new permission, **`accessibility.respond`**
(network organisers and platform admins), lists:
- the open reports, oldest first, each with a `mailto:` link where an address was left;
- the 50 most recently closed.

Closing records the outcome and a note:
- fixed;
- fix planned;
- helped another way;
- couldn't find it;
- already reported.

It also forgets the address, so the organiser replies first. Existing tenants' organiser and
admin roles need the new claim (runbooks, tenant onboarding).

**The audit worksheet.** `docs/accessibility/audit.md` is for whoever does the audit:
- what to audit (pages, flows, the app, the PDFs);
- the screen reader and browser pairs;
- what the machine checks already cover;
- each WCAG 2.2 AA criterion, with what's covered and what's for people;
- what to change afterwards: `ReviewedOn`, `Conformance`, the listed gaps.

**Known gaps.**
- **The manual audit and screen-reader pass aren't done.** They need people using NVDA, JAWS,
  VoiceOver and TalkBack. The statement says so.
- **Nobody is told when a report arrives.** Organisers see it in the queue; an email to them is a
  follow-up.
- **The reply is by the organiser's own email,** not sent or recorded by BrightTime.
- **Closed reports aren't deleted** after any period. What happened stays, with no name or
  address.
- An email left on an open report isn't found by a request about one's data (D163), which works
  by account. It's gone when the report closes.

Tests:
- `AccessibilityPagesTests`:
  - the statement read without signing in, with the claim, the date and the gaps, and the
    footer link;
  - a report refused when too short, keeping what was typed, then sent, stored with its language
    and audited;
  - the organiser's queue with the reply address, a bad outcome refused, closing it, which
    forgets the address, audits it and moves it to recently closed;
  - the constraint against a closed report keeping an address;
  - a provider's admin refused the queue.
- E2E: `/accessibility` joins the public routes.

### D170 — OneRoster files over SFTP: the district's newest export, from a server whose key is pinned (**accepted 2026-12-03**)

M8 names the roster connectors; D160 and D166 built OneRoster's and Ed-Fi's APIs. Many districts
can only send files, so D158 already had a connection kind for files over SFTP, which read
nothing. Sam chose on 2026-12-03:
- to read them, as OneRoster 1.1 or 1.2 CSV, with the nightly sync;
- to add **SSH.NET** (`SSH.NET` 2026.0.1, MIT, published 2026-11-14) for SFTP. It brings
  `BouncyCastle.Cryptography` 2.7.0 (MIT);
- to pin the server's **host key** on the connection.

**What a district does.** It drops a OneRoster CSV bulk export, zipped, into a folder on its
SFTP server, at least weekly. The connection's address is that folder (`sftp://host[:port]/path`,
as D158 already checked). Its credentials in the vault are `{"username": "…", "private_key":
"-----BEGIN …"}`, with `"passphrase"` if the key has one, or `{"username": "…", "password": "…"}`.
A key is used over a password when both are there.

**The host key.** An SFTP client that accepts any key can be pointed at anyone's server, and
would send the county's key or password there and read whatever roster it found. So a file
connection names its server's key: its SHA-256 fingerprint as `ssh-keygen -l` prints it
(`SHA256:` and 43 characters of base64). The organiser gets it from the district, not from the
server. The rules:
- `district_connection.host_key`, only for files (`ck_district_host_key`);
- a file connection can't be switched on without one (`DistrictReadiness.HostKey`, and the
  schema's `ck_district_enabled_needs_host_key`);
- changing it is a change of terms. A connection that's on switches off until someone else
  switches it on, so one organiser can't quietly point the sync at another server;
- pasted keys are kept in one form: the prefix is optional, padding is dropped, and anything that
  isn't 32 bytes of base64 is refused (`district.host_key`);
- a server presenting any other key fails the run as `sftp.host_key`, and the worker logs a
  warning with the host.

I chose pinning over trusting the first key seen, as you picked. Trust-on-first-use leaves the
first run unchecked, and that first run is the one that sends the credentials.

**What a run reads.** The newest `.zip` in the folder, not its subfolders. Newest is by modified
time, then name. It reads nothing from the district's server but that file, and moves, renames
or deletes nothing there. The file goes to a temporary file that's deleted when it's closed, and
it's read a record at a time. Limits:
- 256 MB for the zip, and 1 GB for any file inside it once unpacked;
- 30 seconds to connect and for each operation;
- a newest file older than **8 days** isn't read (`sftp.stale`). A district that stops sending
  then stops being matched, and D161's 30-day ageing takes back what it filled in. Without this,
  an export from last spring would keep its grades and schools alive for ever. Eight days lets a
  weekly export be a day late.

**OneRoster CSV.**
- `manifest.csv` must say `oneroster.version` 1.1 or 1.2 (`csv.manifest`). Only bulk files are
  read: a file the sync reads marked `delta` fails it (`csv.delta`).
- A user's roles come from `roles.csv` (1.2) or the users' `role` column (1.1).
  - **Students** are users with the student role.
  - **Guardians** are users with the parent or guardian role and an email address.
  - A student's school is `primaryOrgSourcedId` (1.2), else their primary student role's
    organisation, else the first of `orgSourcedIds` (1.1).
  - Grades and agents are the comma-separated lists in `grades` and `agentSourcedIds`.
  - A user `tobedeleted`, or with `enabledUser` false, is inactive when enrolment status is
    allowed.
- `demographics.csv` is read only when a day of birth is allowed, and `orgs.csv` only when the
  school is. Organisations of type school are matched to the county's by NCES id, else by name.
- The CSV reader follows RFC 4180 and is strict: a quote out of place fails the run
  (`csv.quoting`) rather than shifting every later column. A file without the columns the sync
  needs fails as `csv.columns`, and no `users.csv` as `csv.no_users`. A byte-order mark is fine.

**What's dropped is named**, as D160 and D166 do, so the district can trim its export:
- `students.{column}` or `guardians.{column}`: a column that has a value the sync doesn't use;
- `demographics.{column}`: the same, for the students read;
- `others.{role}`: people with any other role, such as teachers;
- `enrollments`, `results`, `userProfiles`, `userResources`, and `demographics` when a day of
  birth isn't allowed: a file about people that's there and not read at all.

The record's id, status, last-modified date and `enabledUser` are never named. Because OneRoster
CSV requires every user's names, a guardian's `givenName` and `familyName` are always named:
they arrived, and they were dropped. Organisations and the other files about classes and courses
aren't anyone's personal data, so they aren't named.

**Everything after the reading is D160's and D161's**: matching, filling in, the keyed-hash
memory, runs, the nightly sync and **Sync now**, switching off part-way, retention and purge.
`RosterSync` reads files through `OneRosterFiles`, an `IRosterFileDrop` (SSH.NET's
`SftpRosterDrop` in the worker), and the new `OneRosterCsv`, into the same `RosterRead`. The
nightly jobs now book every syncing kind (`DistrictProviders.Syncing`).

**Errors** are codes, never the server's words:
- `sftp.credentials`, `sftp.host_key`, `sftp.sign_in`, `sftp.unreachable`;
- `sftp.folder` (missing or not readable), `sftp.no_file`, `sftp.stale`, `sftp.too_big`;
- `csv.not_zip`, `csv.manifest`, `csv.delta`, `csv.no_users`, `csv.columns`, `csv.quoting`.

**The console** has a **File server's key fingerprint** field, listed with the connection. The
API takes `hostKey`.

**Known gaps.**
- **Not run against a real SFTP server.** The tests reach SSH.NET only for a refused
  connection. Signing in with a key or a password, the host-key check, listing and downloading
  are tested through a fake drop. A test against an SFTP server in a container (for example
  `atmoz/sftp` through Testcontainers, already in the solution) would close that gap. It needs
  the image downloaded in CI and here.
- **Which file was read isn't recorded** on the run, only its counts. An organiser asking which
  export was used has to ask the district.
- **Only zips.** A district that drops loose CSV files, or a zip inside a folder per day, needs to
  change its export.
- **The roster sits on the worker's disk briefly**, as a temporary file deleted when the run
  closes it. A crash part-way could leave it until the temporary folder is cleared. This is the
  first time a roster touches the worker's disk, so check the deployment encrypts it before
  switching a file connection on.
- Public-key sign-in with an SSH certificate, and keyboard-interactive sign-in, aren't supported.

Tests:
- `RosterSyncTests`:
  - a 1.2 export read from the drop and matched as the API's records are, with every dropped
    column, role and file named, and the drop asked with the connection's folder, user and key;
  - a 1.1 export read through its role column, with only the agreement's fields used;
  - eight broken cases, each failing with its code and changing nothing: stale, delta, no
    manifest, no users, bad quoting, missing columns, not a zip, another server's key;
  - an OAuth secret where a user name and key should be, failing as `sftp.credentials`;
  - SSH.NET itself against a closed port, failing as `sftp.unreachable`;
  - the host key needed to switch on, normalised, refused on other kinds, and a change switching
    the connection off; the schema's two checks.
- `DistrictApiTests`: `hostKey` kept, refused when malformed or on another kind.
- `DistrictsConsoleTests`: the field.

### D171 — Schema upgrades: numbered migrations from a frozen baseline, proved against `db/schema` (**accepted 2026-12-03**)

Q12 made the SQL in `db/schema` the source of truth, and `apply-schema.sh` builds a database
from it, but only an empty one. The first schema change after launch had no safe path onto a
database that holds data (operations.md said so). M8 is launch readiness, so Sam chose on
2026-12-03:
- **forward migrations**, run by **our own runner** (`BrightTime.Migrate`, Npgsql only, no new
  package);
- a **frozen baseline**: today's schema becomes migration 0000, and a test builds one database
  from `db/schema` and one from the migrations and compares their catalogs.

**`db/schema` stays the source of truth.** It's still what you read, review and change, and
what the tests, CI and compose build from. `db/migrations` is how a database that holds data
gets there:
- `0000-baseline.sql` is `db/schema` as it stood at 9618bdc (through D170), its files in order.
  It's never edited.
- Each later change is the next file, `NNNN-lower-case-words.sql`, numbered with no gaps.

**The runner.** `BrightTime.Migrate --connection "…"` (or `BRIGHTTIME_MIGRATE_CONNECTION`),
from `deploy/migrate.Dockerfile` or `dotnet run`. The migrations are copied beside the program.
- **The journal** is `brighttime_migration.applied`: each file's number, name, SHA-256, the role
  that ran it, when, and how long it took. It lives in a schema of its own, with nothing granted
  to anyone, so it's never part of the application's schema.
- **One run at a time**, by a session advisory lock. A second run waits, then finds nothing left
  to do, so it's safe to run from every replica on start.
- **Before anything runs**, every row of the journal must match a file of the same number, name
  and checksum. A changed file, a renamed one, or one this build doesn't have (a newer build ran
  it) stops the run before it changes anything. Line endings and a byte-order mark aren't
  changes: the text is made LF before it's hashed and run.
- **Each file** runs on its own connection, in one transaction with its journal row: all of it
  happens, or none of it does. A file whose first line is `-- migrate:no-transaction` runs a
  statement at a time without one, for `create index concurrently`. It must be safe to run
  again, because a failure part-way through leaves what's done.
- **Locks:** each file waits at most 10 seconds for a lock (`--lock-timeout`), so a migration
  queued behind a long query fails instead of stalling everything queued behind it. There's no
  statement timeout.
- **The same role every time.** Tables belong to the role that made them, so a migration run as
  another role can fail part-way, or leave new tables owned by someone else. The runner refuses
  when the last migration ran as a different role, unless `--allow-other-user`. The baseline
  needs a superuser, since it creates extensions and roles, so in practice every migration runs
  as the same administrative role.
- **A failure** names the file and the line PostgreSQL pointed at, with its code, message, detail
  and context. To know the line, the runner splits a file into statements at the semicolons that
  end them, as psql does: not inside quotes, quoted names, dollar-quoted bodies or comments. A
  `begin atomic` function body is refused, because its semicolons would split it; write the body
  dollar-quoted. Every file is split when the folder is read, so one that can't be split stops
  the run before anything runs. The baseline's 5,760 lines go through the same splitter in the
  tests.
- `--status` lists what has run and what would run, and changes nothing. Exit codes: 0 up to
  date, 1 refused or failed, 2 usage, 3 migrations to run.

**The proof.** `MigrationTests` builds `brighttime_mig_files` from `db/schema` and
`brighttime_mig_steps` with the runner, reads both catalogs, and fails on any difference:
- schemas, tables, partitions and their bounds, views, sequences, composite types;
- columns: type, nullability, default, identity, generation, collation, storage and grants;
- constraints, including PostgreSQL 18's named not-null ones; indexes; extended statistics;
- functions, whole, with owner and grants; triggers; rules;
- row-level security, forced or not, and every policy;
- enums, domains and ranges; text-search configurations and dictionaries;
- default privileges, event triggers, extensions, and comments throughout;
- every table's rows, hashed, so reference data a schema file inserts needs a migration too.

Left out on purpose:
- **Column order:** a migration can only add a column at the end. Add new columns at the end
  in `db/schema` too, or the two differ in a way no test sees. That matters only to positional
  SQL (`insert` without a column list, `select *` into a row type).
- **Roles:** they belong to the cluster, and both test databases share one, so a role created
  in `db/schema` but missing from a migration isn't caught.
- The migrator's journal, and objects that belong to an extension.

A merge that changes `db/schema` without a migration, or the other way round, fails CI. So do
two branches that took the same number: the second merge has two files with one number. Nine
deliberate changes (a column, a default, a constraint, an index, a grant, forced RLS, a policy, a
function's comment, a table with a row) each show up in the comparison.

**A data migration** (a backfill, or a permission every tenant's roles need, as D165 and D169
added) is a migration too. It must do nothing on an empty database, or the comparison sees rows
that `db/schema` doesn't make.

**What doesn't change:** tests, CI, compose and `apply-schema.sh` still build from `db/schema`,
and the comparison keeps the two in step. Compose's database is still rebuilt with `down -v`
after a schema change; it has no journal, so the runner would try the baseline on it and fail
on the first object.

**Known gaps.**
- **No down migrations.** A bad migration is undone by the next one, or by restoring
  (operations.md, the restore drill).
- **A run that fails part-way through the pending files keeps the ones before.** Each file is
  its own transaction, so if the third of three fails, the first two stay applied and the next
  run starts at the third. Every file's name, number and statements are checked before the first
  runs; what PostgreSQL will refuse isn't known until it runs.
- **Nothing checks a live database against `db/schema`.** Someone who alters production by hand
  isn't caught until a migration trips over it. The comparison could run against production
  read-only; it doesn't yet.
- **Long-running changes** (a rewrite of a big table, a backfill of millions of rows) need
  writing with care. The runner gives a lock timeout and a no-transaction mode, nothing more.
- The image is built and scanned in CI, but not run there. It was run here against an empty
  database.

Tests:
- `MigrationTests`:
  - the migrations build what `db/schema` builds, and the comparison reads every kind of object;
  - each of nine deliberate changes shows up in the comparison;
  - each file runs once, in order, and is recorded with its checksum and role; the journal isn't
    readable by the application's roles;
  - a changed file stops the run before anything runs, but CRLF and a byte-order mark aren't a
    change;
  - a database a newer build migrated is refused, and so is a renamed file;
  - a failed migration is rolled back whole, names its line, and the earlier one stays;
  - a no-transaction file runs `create index concurrently`;
  - two runs at once apply each file once;
  - a run as another role is refused, while reading the status isn't;
  - misnamed, duplicate and missing numbers, and a file that can't be split, are refused before
    connecting;
  - the splitter: semicolons in strings, `E''` strings, quoted names, dollar quotes with and
    without tags, `$1`, nested comments; unclosed quotes, bodies and comments, and
    `begin atomic`, refused.

### D172 — Tenant provisioning: a tool that makes a county from one file and invites its first organisers (**accepted 2026-12-03**)

Bringing a county on meant writing its rows by hand, as `SeedWriter` writes Kettle's
(runbooks.md §4): the tenant, its domains and languages, its geography, the taxonomy, every role
with its permissions, and the first organisers. M8 is launch readiness, so Sam chose on
2026-12-03:
- a **command-line tool working from a tenant file**, not a console screen: an operator runs it
  once per county, and the file can be reviewed before anything is written;
- the first organisers get **accounts and an email with a link to choose a password**.

**`BrightTime.Provision`**, from `deploy/provision.Dockerfile` or `dotnet run`. Four commands:
- `check --tenant <file> [--connection …]`: everything wrong with the file at once. With a
  connection, also whether the slug and the domains are free and every boundary is a valid shape.
- `create --tenant <file> --connection …`: writes the tenant in one transaction, `provisioning`,
  so its site answers 503. It only makes new tenants: a slug or a domain in use is refused, and
  nothing is written.
- `activate --slug <slug> --connection …`: checks the tenant is ready, sets it `active`, then
  sends the invitations.
- `invite --slug <slug> --connection …`: sends a fresh link to each organiser who still has no
  password. Run again, it sends nothing to those who have one.

The connection must bypass row-level security, as the seed's and the migrator's do: a superuser,
or a login with `Options=-c role=brighttime_migrator`. Anything else is refused. Exit codes: 0
done, 1 refused or failed, 2 usage.

**The tenant file** is JSON (comments and trailing commas allowed; a property the format doesn't
have is refused, so a typo isn't dropped). `deploy/tenant-file.example.json` is a fictional one,
and a test keeps it valid. It holds:
- the tenant: slug, names, region kind, IANA time zone, default and offered languages, privacy
  pack, smallest reported count, and the privacy contact and data location. Those two are
  required: the privacy notice and the bill of rights show them (D168), and no console sets them;
- its domains, the first primary;
- its places: a code, a kind, a parent, a name in each language (the default's required) and a
  GeoJSON Polygon or MultiPolygon in WGS 84. At least one neighbourhood needs a boundary;
- school districts, each with the places it covers, and schools, each a point with grades, a
  district and optionally a place;
- the first network organisers: at least two different people.

**What `create` writes:**
- the tenant (`provisioning`), its domains and its languages, with each one's direction and
  text-search configuration;
- the places, parents first. A place with no boundary of its own is the union of its children's,
  from the deepest up, so a county over towns over neighbourhoods fills in. Every place with a
  boundary gets a centroid and an area, as the seed's do. Names in each language given;
- each district's boundary, the union of its places; each school's neighbourhood, the one named
  or else the smallest neighbourhood that covers it. A school no neighbourhood covers is kept
  without one, and `create` lists it;
- the standard categories, interests and accommodations (Kettle's, `KettleTaxonomy`), with ids of
  the tenant's own and names in the tenant's languages only;
- one role for each in `BrightTimeRoles` with its permissions, as the seed writes them;
- the organisers' accounts: adult, active, no password, the address not yet confirmed, each a
  network organiser;
- an audit row, `tenant.provisioned`.

Feature flags aren't written, so district connections and school sign-in start off. Census
bands and the transit timetable are loaded later in the console (D141, D142).

**Activating** checks, in the same transaction that opens the site:
- the tenant is `provisioning` (a suspended or archived one is reopened deliberately, not by this
  tool);
- it has a primary domain, a privacy contact and data location, its default language among its
  languages, a neighbourhood with a boundary, and every standard role;
- at least two active network organisers.

Anything missing is listed and nothing changes. Then `active`, and the audit row
`tenant.activated`. The worker books each tenant's nightly jobs when it starts, so it must be
restarted; the tool says so. A host that served the closed site keeps that answer for up to 5
minutes (`CachedTenantLookup`).

**The invitation** is the reset link, which sets the password and confirms the address:
- It lasts **3 days** (`PasswordAccounts.InvitationLifetime`), not the reset's hour: an operator
  sent it, nobody asked for it, and it may wait in an inbox. Asking for a reset replaces it with
  an hour-long one.
- It's issued **by account id** (`PasswordAccounts.CreateInvitationAsync`), not by email. The
  tool's connection bypasses row-level security, and a lookup by email relies on it to stay in
  the tenant: the same address could be an account in another county.
- In the tenant's default language: the accounts have no language of their own yet. The new keys
  `email.organiser_invite.*` are drafts in six languages (Q13).
- The link is the tenant's primary domain with `Tenancy__PublicScheme` and `Tenancy__PublicPort`,
  or `Auth__PublicBaseUrl`, as the hosts build it (D91). It must be https outside Development.
- Mail goes through `Email__*`, as the hosts send it. `activate` refuses before changing
  anything if mail isn't configured.
- Each send is audited (`tenant.organiser_invited`, for that account), with whether the mail
  server took it. A refused send is reported and the tool exits 1, but the activation stands:
  `invite` tries again. Within a minute of the last link, an organiser gets none, and the tool
  says so (the reset's resend interval).
- Invitations wait for activation: a link to a closed site would show a 503.

The account emails' shape (paragraphs, a button, a footer, the direction set) moved from
`AccountMailDispatcher` into `LinkEmail`, so the invitation is built as every other account email.

The tool's audit rows are the service's: there's no signed-in user. The database login that ran
it is recorded in each row's detail.

**Known gaps.**
- **No undo, and no edits.** The tool makes new tenants only. A mistake found before activation
  is fixed in SQL; a tenant's domains, places and schools change in SQL after that too. A tenant
  can't simply be deleted: accounts refer to it with `on delete restrict`.
- **The taxonomy's names outside English** were written for the seed, not by a translator. They
  need a native speaker's review before a county relies on them (Q13).
- **The organisers are told nothing else**: no welcome to the console, no checklist. The runbook
  is the operator's checklist.
- **Centroids and areas are as the seed's**: a centroid can fall outside a concave place, and the
  area is the boundary's, water included.
- **Not run against a real mail server.** The tests use a recording sender; the tool was run here
  against the test database with mail written to a folder. The image is built and scanned in CI,
  not run there.

Tests (`ProvisionTests`, on a database of their own built from `db/schema`):
- a file makes a whole tenant that waits to open: domains, languages, places with their unions,
  centroids and areas, names, a district's boundary, schools placed by point and by name, one
  listed as outside every neighbourhood, the taxonomy with new ids and only the tenant's
  languages, every role and permission, the organisers without passwords, the audit row;
- a slug or a domain in use is refused, and nothing is written;
- every problem in a file is listed at once (twenty-three of them), and a property the format
  doesn't have is refused; the example file is valid;
- a boundary that crosses itself, one with latitude first, and one PostGIS can't read are each
  refused before anything is written;
- a tenant opens only when it has two active organisers, and only once;
- each organiser is sent a link that lasts three days, sets their password and confirms their
  address; a second run sends nothing to one who has a password and a fresh link to one who
  hasn't; a third within the minute sends nothing and says why; nothing before activation;
- an Arabic county's invitation is in Arabic, right to left, on a fixed base address, and a
  refused send is reported and audited as not sent;
- a role that obeys row-level security is refused.

### D173 — Re-erasing after a restore: a ledger of deletions kept off the host, and a command that books them again (**accepted 2026-12-04**)

Restoring a backup (D154) rolls the database back to a moment, and with it every deletion
completed since (D164): the person is back, signed-in sessions aside. Runbooks §3 said to find
those deletions with a query on `identity.subject_request`, but that table is rolled back too, so
the query finds none of them. Sam chose on 2026-12-03:
- **re-erasing after a restore**, built now rather than left to the runbook;
- the record kept in **files beside the WAL archive**: a folder of append-only files that goes
  off the host as the archive does;
- the command **books the worker's job**: it puts each deletion back in progress and books the
  existing erase job for now, so the second erasure is the first one's code.

**The ledger** (`IErasureLedger`, Infrastructure/Privacy). A folder, `Privacy:ErasureLedger`, with
one JSON file per completed deletion, named `<completed, UTC>-<request id>.json`:
- It holds ids and a time, no names: the tenant, the request, the person, who asked, when it was
  completed. A version number, 1.
- The worker writes it after every module has erased its part and the audit log no longer names
  the person, and **before** it marks the request completed. If writing fails, the job fails and
  is tried again, so a request the database calls completed is always in the ledger. A deletion
  already in the folder isn't written again.
- Each file is written to a hidden `.…tmp` file opened write-through, flushed, then renamed, so a
  reader never sees half of one. Nothing rewrites or removes a file.
- Required outside Development: the worker refuses to start without it. In Development, with no
  backups to restore, a deletion is logged as not kept (`NoErasureLedger`).
- Keep it as the WAL archive is kept: synced off the database host, at least as often, for at
  least as long as the oldest backup kept. A deletion is only as safe as the last copy of the
  folder taken off the host.

**After a restore**, before the web and API hosts start:

```sh
BrightTime.Jobs replay-erasures [--ledger <folder>] [--since <ISO 8601 time>]
```

It starts as the worker does, with its configuration and its database login (so row-level
security applies, in each record's tenant), reads the whole ledger, and for each record:
- **no account** with that id here (made after the backup, or another database's): skipped;
- the request **completed** here: skipped. This is why it's safe to run at any time, and twice;
- the request **missing** here (asked for after the backup): written again, `in_progress`, as
  asked by the requester if the account exists, else by the person;
- otherwise (waiting for its day, held, withdrawn): set `in_progress`, its holds and note
  cleared. The ledger says it was carried out, so holds aren't asked again.

Then the erase job is booked for now; a job already booked for later is moved to now. Each
booking is audited, `identity.subject_request.replayed`, with the state it found. The command
lists what it booked and exits: 0 done, 1 the ledger can't be read (a missing folder, or a file
that isn't a record; nothing is changed), 2 usage. `--since` looks only at records completed
after a time, for a long ledger; without it every record is checked, which is always safe. Then
the worker starts and erases them as it did the first time: every module's part, the tombstone,
the audit log, the ledger (already there, so not written again).

**Known gaps.**
- **An email the first erasure sent is sent again**: the outbox was rolled back with everything
  else, so a guardian is told again that a child profile was deleted.
- **Nothing prunes the ledger.** Entries older than the oldest backup kept could go; how long
  backups are kept is Q4.
- **Not part of the restore drill.** The drill (`deploy/backup/drill.sh`) restores a database but
  doesn't replay a ledger. The tests simulate a restore on one database; the command was run here
  against the test database, with an unknown person and with a missing folder.
- **Between the hosts starting and the worker's run** someone restored could sign in. Hence the
  order: the command, then the worker, then the web and API hosts.

Tests:
- `ErasureLedgerTests`: a record is one file named by its time, read back oldest first; a
  deletion already recorded isn't written again; a hidden or half-written file is ignored, a
  broken record or a missing folder stops the read; the worker needs a ledger outside
  Development.
- `SubjectErasureApiTests`: a completed deletion is written to the ledger once; after a
  simulated restore, a deletion missing from the database and one back to waiting for its day
  are booked, due now, audited, and erased by the worker; one still erased and an unknown person
  are skipped; a second replay books nothing.

### D174 — Changing a tenant after it's made: plan and update from its tenant file (**accepted 2026-12-04**)

`BrightTime.Provision` made new tenants only (D172): after `create`, a county's domains, places,
districts and schools changed in SQL. Sam chose on 2026-12-04:
- **update from the file**: the tenant file stays the county's source of truth, `plan` lists
  every change, `update` makes them;
- something left out of the file is **removed only if nothing refers to it**;
- **every setting but the slug and the time zone** can change. The time zone can change only
  before the tenant opens.

Then, building it, it turned out that people's homes and schools refer to almost every place and
school (`identity.app_user`, `enrollment.family_member`, sites, search preferences), so refusing
would block nearly every real change, such as a school closing or neighbourhoods redrawn. The
schema can already retire both: the finder, maps and pickers skip a neighbourhood whose
`effective_to` has passed and a school that isn't `is_active`. Sam chose on 2026-12-04 to
**retire a place or school something refers to**, rather than refuse.

**Two commands**, with a connection that bypasses row-level security, as `create` takes:
- `plan --tenant <file> --connection …` lists the changes and writes nothing;
- `update --tenant <file> --connection …` makes them, in one transaction, and audits it
  (`tenant.updated`, with the number of changes).

Both do the whole update inside a transaction, read the tenant before and after, and list every
difference; `plan` rolls it back. So a plan lists exactly what the update would write, and a file
the tenant already matches lists nothing. Run twice, `update` changes nothing the second time.
Exit codes as before: 0 done, 1 refused, 2 usage.

**What's checked first**, all of it at once, with nothing written if anything is wrong: the file's
own rules, as `create` checks them; every boundary a valid shape; the slug is a tenant, and not an
archived one; no domain is another tenant's; the time zone unchanged unless the tenant is still
`provisioning`.

**What changes:**
- **Settings**: the display and region names, the region kind, the default language, the privacy
  pack, the smallest reported count, the privacy contact and the data location.
- **Domains**: added, removed, the first one primary.
- **Languages**: added, removed and reordered, the default among them. A language added gets the
  standard taxonomy's names in it for every standard term the county hasn't named in it already
  (drafts, Q13). For a language removed, the tool says how many accounts chose it.
- **Places**, matched by code: kind, parent, names, boundary; one added is written as `create`
  writes it. A place without a boundary of its own is again the union of its children's, a
  retired child no longer counting; centroids and areas are worked out again.
- **Districts and schools**, matched by NCES id, else by name, so one with an NCES id can be
  renamed. A district's boundary is again the union of its places. A school's neighbourhood is the
  one named, else the smallest covering it, not counting places on their way out.

**What's left out of the file**, schools first, then districts, then places:
- Nothing refers to it: removed. Its names go with it, and so do the rollup's figures for a place,
  which are worked out again each night.
- Something refers to it: a **place** is retired (`effective_to` yesterday) and a **school** is
  set inactive. What refers to it still does, and the tool says what that is. Put back in the
  file, it's brought back.
- A **district** can't be retired, so one still referred to (by a school, retired ones too, or a
  district connection) stops the update, naming what refers to it.

What counts as referring to it is read from the database's own foreign keys, so a table a later
release adds is counted without changing the tool. A row that's leaving itself doesn't keep
another: a neighbourhood and its town can go together.

**Not changed by an update**: the slug, which finds the tenant; the organisers, which `create`
reads once (roles are the console's after that); the taxonomy and the roles. A host keeps the
tenant's name, languages, default language and primary domain for up to 5 minutes
(`CachedTenantLookup`); the tool says so.

**Known gaps.**
- **A swap in one file**, such as two schools trading names, is refused: names are kept unique at
  every step. Make it in two updates.
- **A retired place's rows stay**: a neighbourhood page or census figures for it are kept. A
  family whose home neighbourhood was retired keeps it until they change it; nothing asks them
  to.
- **Removing a language** keeps the taxonomy's names in it; the site stops offering it.
- **Not run against a real county.** The tests and a run of the command here used the test
  database and the example file.

Tests (`ProvisionTests`, on its own database built from `db/schema`):
- an unchanged file changes nothing; a changed one (name, domains with a new primary, a language
  added, a place's name and boundary, a new place, a district renamed by its NCES id, a school's
  grades and neighbourhood) is planned as exactly fifteen changes, nothing written, then updated
  with the same fifteen. The taxonomy gets names in the new language, the town is the union of
  its three places, the audit row is written once, and a second run changes nothing;
- left out, an unused place and school are removed, and a place and school someone lives in and
  goes to are retired, with what refers to them said; the town's boundary no longer counts the
  retired place; the full file again brings them back;
- a district a retired school still names is refused, with nothing written; the time zone
  changes while provisioning and is refused once active; another tenant's host and a slug that
  isn't a tenant are refused.

### D175 — Test reliability: job time limits, a retried browser install, and waits that say what they waited for (**accepted 2026-12-04**)

Two things made CI less trustworthy than the suite here:
- **The accessibility job's browser install once took 53 minutes** (the D171 run), against under
  a minute normally. Playwright's `install --with-deps` fetched 152 MB of system packages from the
  runner's apt mirror at about 50 KB/s. No job had a time limit, so a stuck step would have run
  for GitHub's six hours.
- **Tests that wait for what happens after a response gave up quietly.** Registration makes the
  account, the outbox sends the email and the dispatcher writes the audit row after the response
  returns, and eight places in the API and web suites polled for these about 5 seconds (100 × 50
  ms). Most then carried on as if the wait had worked: `NewAdultAsync` went on with no account, an
  audit wait returned 0. On a slow runner the test then failed further on, on something that
  wasn't the problem. A run of `SubjectErasureApiTests` here once failed this way with its output
  lost, and didn't fail again in about 18 runs.

Sam chose on 2026-12-04 to **fix the tests' reliability** next, and for the install, **time limits
and one retry** rather than a cached or prebuilt image.

**CI time limits** (`timeout-minutes`), a few times each job's usual length: build 25, Android 25,
schema 15, finder plans 20, accessibility 40, web and API suites 25, restore drill 20; in
supply-chain, each image 30 and the Dockerfiles 10.

**The browser install** stops at 10 minutes (`timeout --kill-after=30s 10m`) and tries once more,
with a warning annotation saying the first didn't finish. A kill in the middle of unpacking leaves
dpkg needing `dpkg --configure -a` before apt runs again, so that runs between the two.

**`Eventually`** (`tests/Shared/Eventually.cs`, compiled into every test project through
`tests/Directory.Build.props`, namespace `BrightTime.Testing`):
- `UntilAsync(read, done, waitingFor)` reads every 50 ms until `done`, for up to 30 seconds by
  default (`Eventually.Patience`), and returns the value;
- `SomethingAsync(read, waitingFor)` waits for a non-null value;
- running out throws a `TimeoutException` naming what it waited for and the last value read,
  such as "Waited 30 s for email number 2 to someone@example.test; the last read was null."

All eight waits use it: `ApiFixture.NewAdultAsync` and a new `ApiFixture.RegisteredIdAsync(email)`
(replacing the same loop copied into the messaging, showcase and spaces tests), the fixture's
`Mail.WaitForAsync`, `YouthAccountTests`, the audit waits in `RegistrationTests` and
`EmailPlusTests`, and the web suite's `ConsoleFixture.WaitForAsync` and `AuditTests`. Nothing
waits silently any more. A wait that's met returns as soon as it is, as before, so the suite takes
no longer.

The D164 failure in CI was not one of these: it was a real wording mismatch, fixed in D165.

**Known gaps.**
- **The retry may meet the same mirror.** If it's slow for 20 minutes the job fails at the
  second attempt, sooner than before but still failed. A runner image with the browsers in it
  would avoid apt altogether; it wasn't chosen.
- **A wait that's never met takes 30 seconds to fail**, where it took about 5. A test that checks
  something doesn't happen shouldn't be written as a wait; none is.
- **The erasure failure wasn't reproduced**, so it can't be shown fixed. If it was a wait running
  out, the next one names what it waited for.

Tests (`EventuallyTests`, in the shared-kernel tests, no database): a wait met on the third read
returns that value after three reads; one that runs out says "Waited 0.2 s for more than seven;
the last read was 7.", and `SomethingAsync`'s message ends "for a name; the last read was null.".
The whole suite passed here.

### D176 — Retention: Q4's periods for every tenant, and the nightly sweep that keeps to them (**accepted 2026-12-04**)

Q4 asked for retention periods. `platform.retention_policy` had been in the schema since the start,
but nothing wrote it or read it, and nothing was ever deleted for age: the outbox and the job
table grew with every change, and the erasure ledger (D173) only ever grew. Sam chose on
2026-12-04:
- **Q4's periods as proposed, with attendance at 3 years** rather than 400 days. A county whose
  programmes are federally funded (21st CCLC) keeps grant records, attendance among them, for 3
  years after the final expenditure report (2 CFR 200.334), which 400 days can fall short of. A
  county without grant funding can lower it;
- **the engine and the operational data first**; the records people made (attendance,
  applications, messages, posts, media, surveys) follow, each with its own rule, because deleting
  them has consequences beyond the row: a conversation, a report a funder was given;
- **the erasure ledger kept 30 days longer than the backups**, with a check at start-up.

**The periods.** `platform.retention_defaults()` holds Q4's numbers; a trigger on `platform.tenant`
writes them into a new tenant's policy, whoever makes it (the provisioning tool, the seed, a
test), as `brighttime_migrator`, past row-level security. Migration `0001-retention-defaults`
adds the function and the trigger, and writes the defaults for the tenants already there, keeping
a period a county has set already.

| Data class | Kept | Why |
|---|---|---|
| attendance | 3 years (1,096 days) | federal grant records, 2 CFR 200.334 |
| application | 3 years | funder audit |
| community_post, message | 2 years (731 days) | Q4 |
| media | 2 years after the record that owns it | Q4 |
| search_log | 90 days | Q4 |
| audit | 7 years (2,557 days) | Q4 |
| survey_response | 5 years (1,827 days) | Q4 |
| notification_delivery | 90 days | my addition: Q4 didn't name it; long enough for bounces and suppression |
| learner_portfolio, field_observation | no row: kept | the young person's own, deleted on request; public-asset data |

Each row has `legal_basis` saying why. A county changes its periods in SQL for now.

**The tenant sweep** (`platform.retention_sweep`, Platform module), at half past three each night
in the county's time, booked for each tenant when the worker starts:
- each module that owns rows of a data class registers an `IRetentionPruner`; the sweep calls each
  one the tenant's policy gives a period, with the moment that period began;
- so far: `SearchLogPruner` (`opportunity.search_event`) and `DeliveryPruner` (`notify.delivery`);
- deletes run in batches of 5,000, each in its own transaction, on the jobs login, under the
  tenant's row-level security;
- a class whose action is `anonymise` or `archive` is skipped with a warning: only `delete` is
  built. A class with no row is kept;
- what was deleted is audited once per sweep as counts (`retention.pruned`), and the next night
  booked.

**The worker's own bookkeeping** (`PlatformRetention`, once a day, every tenant at once):
- outbox messages dispatched more than `Retention:OutboxDays` (30) ago, and jobs that succeeded or
  were cancelled more than `Retention:JobDays` (30) ago. A message never dispatched and a job that
  died are kept however old: each is a failure someone has to look at, and the readiness probe
  counts dead jobs;
- erasure-ledger records older than `Privacy:ErasureLedgerDays` (44), by the time in the file's
  name, not the file's own time, which a sync can change. A file whose name doesn't say is kept;
- the worker refuses to start unless `Privacy:ErasureLedgerDays` is more than
  `Privacy:BackupRetentionDays` (14), the days a base backup and its WAL are kept: a record
  forgotten while a backup from before its deletion can still be restored leaves that person to
  come back.

**Found on the way:** `opportunity.search_event` and `notify.delivery` are in the schema, but
nothing writes them yet, so the two pruners have nothing to delete in a real database until
something does. They're built now because they're the two classes whose rule is simply "delete",
and they prove the engine. The tenant-isolation matrix also assumed the empty test tenant owned no
rows; it now counts the policy rows every tenant owns as its own, and still fails on any of
Kettle's.

**Known gaps.**
- **Nothing deletes people's records yet**: attendance, applications, messages, posts, media,
  surveys and the audit log have periods but no pruner. Each needs its rule first (D177 onwards):
  for example, whether a conversation goes when its last message is past the period, and whether
  the rollup's figures, kept as counts, outlive the rows they were made from.
- **No console or tenant-file setting** for the periods: a county's change is SQL.
- **Backups' own retention** isn't enforced here: `Privacy:BackupRetentionDays` says what the
  operator keeps, and the check trusts it.
- **The first sweep on a large backlog** deletes it in batches, one after another; there's no
  pause between them.

Tests:
- `RetentionApiTests`: Kettle and a newly made tenant both start with the nine periods; a tenant's
  sweep on the jobs login deletes its search events and deliveries past 90 days and keeps the
  newer ones and another tenant's, audits the counts, books the next run at 03:30 in New York, and
  a second sweep deletes and audits nothing; another tenant set to anonymise its deliveries keeps
  them; the worker's daily run forgets a dispatched message 31 days old and keeps one 29 days old
  and one never dispatched, forgets succeeded and cancelled jobs past 30 days and keeps a dead
  one, and forgets the ledger record past 44 days.
- `ErasureLedgerTests`: records pruned by the time their name says, not the file's; a stray file
  kept; the ledger must outlast the backups, or the worker doesn't start.
- `MigrationTests` holds the migration to `db/schema`; `TenantIsolationMatrixTests` checks the
  policy rows. The whole suite, 1762 tests, passed here.

### D177 — Retention for posts and messages: whole threads and conversations, held while reported (**accepted 2026-12-04**)

D176 gave every tenant its periods but deleted none of what people wrote. Posts and messages are
2 years (`community_post`, `message`). Sam chose on 2026-12-04:
- **posts and messages first**, of the record classes: the most sensitive things young people
  write, and their rules stay inside the Community module;
- **held while reported**: something an open, triaged or escalated report is about (a grooming
  concern passed to a mandated reporter, say) is kept until every such report is actioned or
  dismissed, then goes on the next night's sweep;
- **whole threads and conversations**, not each item on its own date.

**Posts** (`PostPruner`). Replies are one level deep, and deleting a post deletes its replies
(`on delete cascade`), so a thread goes at once: a top-level post and every reply to it, once the
newest of them was written, published or edited before the period began. A report on the post or
on any reply holds the thread.

**Conversations** (`MessagePruner`). A conversation goes with its messages and participants once
its last message was sent or edited before the period began, or, with no messages, once it was
started before then. A report on any of its messages holds it.

**With them:**
- their screening results (labels and the offsets of personal information found in the text);
- their pictures, each removed with its bytes unless something else uses it, audited
  `media.removed` with the job as the actor;
- a mute that names a message as its cause keeps the mute and loses the link
  (`on delete set null`).

**Kept:** reports about them, closed ones too, with the reporter's words, and moderation actions:
the moderation record. Neither holds the content once the report is closed.

Each batch is 5,000 threads or conversations in one transaction, the rows locked `skip locked` so a
moderator working on one isn't blocked. The sweep audits the posts and messages deleted as counts
(`retention.pruned`).

**Found on the way:** `MediaLibrary.RemoveIfUnusedAsync` treated only `foreign_key_violation`
as "still in use". The links from posts and messages to their pictures are `on delete restrict`,
which refuses with `restrict_violation` instead, so the call threw rather than keeping the
picture. That broke account deletion (D164) too: deleting someone whose picture is on a post a
moderator removed failed the job each time it ran. It now treats both as in use.

**Known gaps.**
- **A conversation still in use keeps its old messages**: one message this month keeps the
  whole conversation, years of it, as chosen. The other rule (each message on its own date) is
  simple for messages, which have no replies, if long-running conversations turn out to matter.
- **An empty conversation isn't counted** in the audited counts, which count messages.
- **Group spaces stay** when their posts go, and so do challenge submissions, feedback and
  showcase items, which aren't in a retention class yet.
- **Attendance, applications, media in general, surveys and the audit log** still have periods
  and no pruner.

Tests (`RetentionApiTests`): a thread 800 and 790 days old goes with its screening result and the
picture only it used, while a picture a recent post also shows stays, removed by the job; a
thread with a reply from 10 days ago, a thread with a triaged report on its reply, and a recent
post stay; a conversation with messages 790 and 780 days old goes, as does an empty one started
800 days ago, while one with a message from 5 days ago and one with an escalated report on its
message stay. Once the report is dismissed the next sweep takes that thread, and the report stays.
The whole suite, 1763 tests, passed here.

### D178 — Retention for attendance: whole enrolments, their hours kept (**accepted 2026-12-04**)

Attendance is 3 years (`attendance`, under 2 CFR 200.334). Portfolios are kept without limit, and
the participation projector (D65) recounts an enrolment's hours from its attendance whenever the
enrolment changes, for example when a child gets their own account years later. Deleting old
attendance would then wipe the hours. Sam chose on 2026-12-04:
- **whole enrolment, hours kept**: an enrolment's attendance goes together once its last meeting
  is past the period, and the learner's participation stays as it was counted;
- **the same 3 years** for corrected versions and staff notes, which often hold health and
  behaviour detail: they go with their enrolment's attendance, nothing sooner.

**The pruner** (`AttendancePruner`, in Attendance). It takes enrolments whose live records all
started before the period began, 5,000 at a time, and deletes their records in one statement:
corrected versions and notes with them, and the correction and the record it superseded
together. A correction keeps its meeting's start, so the delete keeps to the same cut-off: a
meeting recorded while the sweep runs stays, and the next sweep finds the enrolment in use. An
enrolment with a meeting inside the period keeps all of its attendance, its old meetings too.
Devices' sync batches (counts and a device id, no people) go on the same period by when they
arrived.

**What's kept.** Each pruned enrolment leaves a row in the new `attendance.pruned_enrollment`:
the enrolment, its tenant, when, and how many records went. No meetings, times, states or notes.
It is tenant-isolated and needs an actor, like the rest of the schema; migration `0002` adds it.
`IAttendanceQueries.WasPrunedAsync` answers from it.

**The projector.** When an enrolment has no attendance left, it has been pruned, and a
participation record exists, the projector keeps that record's sessions, hours and dates. If
the enrolment has moved to another account it moves the record there and recounts both totals.
Otherwise nothing changes. Without the note it would remove the record, as before for an
enrolment with no sessions attended.

The sweep audits the records deleted as counts (`retention.pruned`).

**Known gaps.**
- **Attendance added later to a pruned enrolment** (a meeting recorded years on, or one recorded
  during the sweep) makes the projector recount from the new records only, and the old hours
  are lost from that record.
- **An enrolment pruned before the young person had an account** has no participation record to
  keep, so linking an account later gives none.
- **The audited count leaves out sync batches**, which aren't attendance records.
- **Check-in tokens** (`attendance.checkin_token`) aren't pruned yet. They expire, but a used
  one still names its enrolment and who used it.
- **Applications, media in general, surveys and the audit log** still have periods and no
  pruner.

Tests (`RetentionApiTests`): an enrolment with meetings 1,200 and 1,150 days ago, one corrected,
loses all three records and leaves a note saying 3, in its tenant; an enrolment with meetings
1,200 and 30 days ago keeps both; a sync batch from 1,100 days ago goes and one from 10 days ago
stays. Another county's sweep deletes none of them. After pruning, the projector keeps the
participation record's 2 sessions and 2.00 hours, and moves them when the enrolment is linked to
another account. A second sweep finds nothing. The whole suite, 1764 tests, passed here.

### D179 — Retention for applications: from the last change, held while open or enrolled, a signed one emptied (**accepted 2026-12-04**)

Applications are 3 years (`application`, for funders' audits). They hold a family's answers,
some sensitive (income, disability detail), the eligibility result and score, and staff's
decision note. Sam chose on 2026-12-04:
- **from the last change, held if enrolled**: the clock starts at the latest of when it was
  started, submitted, decided, withdrawn or last updated, so a draft never submitted counts from
  its last edit. One whose enrolment is still active is held until the enrolment ends;
- **a signed one is emptied, not deleted**: a signed waiver points at its application, and
  signatures are append-only evidence (D46), so the application can't go. Its contents go
  instead, and its shell stays.

**Also held** (my addition, not one of the options): an application still open, that is
submitted, under review, waitlisted or offered. It is in someone's queue, and deleting it
silently would take a family out of it. Account deletion (D164) holds the same set.

**The pruner** (`ApplicationPruner`, in Enrollment). It takes up to 5,000 applications past the
period at a time, locked `skip locked`, in one transaction:
- **deleted**, with their answers (`on delete cascade`): every one that no signed waiver points
  at. An enrolment or payment it led to stays, without the link (`on delete set null`);
- **emptied**: the ones a signature points at lose their answers (the snapshot and the rows),
  the eligibility result, `is_eligible`, the priority score and the decision note. The listing,
  member, status, dates and who submitted and decided it stay. An emptied one isn't taken again.

The sweep audits the applications deleted and emptied as one count (`retention.pruned`).

**Known gaps.**
- **The household stays**: the family's profile, members, contacts and support needs aren't in
  a retention class, so they outlive their applications. Account deletion (D164) is what clears
  them now.
- **Emptying an application resets its `updated_at`** (the touch trigger), so its last change
  becomes the night it was emptied. Nothing reads that for a shell.
- **The count doesn't split** deleted from emptied.
- **No index serves the clock** (`greatest` of five columns): each sweep reads the tenant's
  applications. That's fine at county scale; an expression index is the fix if it isn't.
- **Media, surveys and the audit log** still have periods and no pruner.

Tests (`RetentionApiTests`), with a household of the test's own: an application withdrawn 1,200
days ago is deleted with its answers and its payment stays unlinked; one rejected 100 days ago,
one still submitted from 1,200 days ago and one accepted 1,200 days ago with an active enrolment
stay whole; one declined 1,200 days ago with a signed waiver keeps its status and dates and
loses its answers, eligibility, score and note. Once the enrolment completes, the next sweep
deletes the accepted one and the enrolment stays unlinked; a sweep after that finds nothing.
Another county's sweep touches none of them. The attendance test (D178) now makes its own
household too: it had relied on enrolments other tests left behind, and failed run alone.
The whole suite, 1765 tests, passed here.

### D180 — Retention for surveys: a survey's responses together, once it's over (**accepted 2026-12-04**)

Survey responses are 5 years (`survey_response`). A survey's results (D140) are counted live
from its responses, so deleting some of them changes what the survey says. Sam chose on
2026-12-04:
- **a whole survey once it's over**: all of a survey's responses go together once it's no longer
  open and its newest response is past the period, so its results are all there or not at all;
- **barriers go with the response**: the barriers a response reported (kind, neighbourhood, age
  band, no respondent) are deleted with it, as the schema already cascades, so the county's need
  maps cover the period at most.

**The pruner** (`SurveyResponsePruner`, in Landscape). "Over" is what
`landscape.submit_survey_response` refuses: not open, or open with its window closed. A
response's date is when it was submitted, or started if it never was. It takes up to 5,000
surveys at a time and locks them (`skip locked`) while their responses go, so a survey can't be
reopened in between. Answers and reported barriers go with their responses (`on delete
cascade`). The survey, its questions and its settings stay, with no responses. Analytics keeps
no copy of survey counts, only the small-cell threshold.

The sweep audits the responses deleted as counts (`retention.pruned`).

**Known gaps.**
- **A survey that never ends keeps every response**: an open survey with no closing date, or one
  that still gets answers, keeps all of them, as chosen.
- **The results don't say why they're empty**: a pruned survey shows no responses, the same as
  one nobody answered.
- **Media and the audit log** still have periods and no pruner.

Tests (`RetentionApiTests`): a closed survey with responses 1,900 and 1,850 days old, and an open
one whose window shut 1,840 days ago, lose their responses, answers and barriers and keep the
survey; a closed survey with a response from 100 days ago keeps its 1,900-day-old one too; an
open survey with no end keeps its old response. Another county's sweep touches none of them, and
a second sweep finds nothing. The whole suite, 1766 tests, passed here.

### D181 — Retention for media: two years after nothing pointed at it (**accepted 2026-12-04**)

Media is 2 years "after the record that owns it" (D176), but nothing recorded when a picture
lost its owner, and 25 columns in 10 modules can own one: a listing's pictures, an
organisation's logo, a signature, a consent's evidence, a badge's image, an export's file, and
more. Pictures on posts and messages already go with them (D177). Sam chose on 2026-12-04:
- **mark when it lost its owner**: a new `platform.media_object.unowned_since`. Each night the
  sweep stamps it on the tenant's media nothing points at, clears it on any that something points
  at again, and deletes what was stamped before the period began. An upload never used counts
  from the first night after it was added;
- **owners read from the catalogue**: every foreign key to `platform.media_object`, found at run
  time, but the picture's own smaller copies (`media_variant`), which go with it. A column a
  module adds later is an owner without a change to the pruner, and the delete is still refused
  by the key if something the check missed points at the picture.

**The pruner** (`MediaPruner`, in Platform). It clears, then stamps, then deletes, each in
batches of 5,000 in their own transactions, the rows taken `skip locked`. A deleted picture's
bytes and its copies' bytes go with it, through the object store, in the same transaction, and
each batch is audited `media.removed` with the job as the actor and the pictures' ids. The sweep
audits how many went (`retention.pruned`).

Migration `0003-media-unowned-since` adds the column. Existing media starts unstamped, so nothing
is deleted until a full period after the first sweep.

**Found on the way:** none of the 25 owning columns had an index that leads with it. So every
picture deleted, by retention, by `RemoveIfUnusedAsync` or by account deletion, made the
foreign keys' own checks scan each of those tables whole, and the sweep's check would have done
the same for every picture. Each now has one (partial where the column can be null), in the
schema and in the migration. A test fails if a column added later points at media without an
index.

**Known gaps.**
- **A media id kept outside a foreign key isn't an owner.** None is today but the search
  index's copy of a listing's main picture, which the listing itself owns.
- **The stamp is a night late at most**, and a picture used again and dropped again starts
  waiting from scratch, as chosen.
- **Quarantined and infected files** wait like any other unowned picture rather than going
  sooner.
- **The audit log** still has its period and no pruner.

Tests (`RetentionApiTests`): a picture unowned for 800 days goes with its copy and both blobs,
audited as the job; one unowned for 100 days, and one never stamped, wait; one stamped 800 days
ago but on a post again has its stamp cleared, and one on the post is never stamped. Once the
post lets go of them, they wait from that night. Another county's sweep touches none of them. A
second test checks every column pointing at media has an index. The whole suite, 1768 tests,
passed here.

### D182 — Retention for the audit log: whole months, once past every tenant's period (**accepted 2026-12-04**)

The audit log is 7 years (`audit`, 2,557 days), the last data class with a period and nothing
deleting it. It is one table, `platform.audit_event`, in monthly partitions every tenant shares,
append-only by trigger and by grant, each partition sealed as it's made. Sam chose on
2026-12-04:
- **whole months**: a month's partition goes once it's past every tenant's audit period. The
  longest period wins, and a tenant with no audit period, or one set to anonymise or archive,
  keeps every month. No row is ever updated or deleted, so the log stays append-only;
- **dropped**, not detached for later: gone, as Q4 intends, and the operator's backups hold it
  for `Privacy:BackupRetentionDays` (14) as they hold everything else.

**The function** (`platform.drop_expired_audit_partitions()`, migration
`0004-audit-partition-expiry`). It reads every tenant's audit policy, takes the latest moment
all of them allow, and drops each partition whose range ends by then, oldest first, reading the
range from the partition's own bound rather than its name. The default partition has no month
and is never dropped. It's a security definer like the other partition functions, so it reads
every tenant's policy and drops what the owner made, and only the jobs role may call it.
Dropping a partition locks the whole log for a moment, so it gives up after 5 seconds' wait
(`lock_timeout`) rather than hold every write up behind a long read, and tries again the next
day.

**The worker** calls it in the daily partition upkeep (`AuditPartitionMaintenance`), after making
the months ahead. It logs each partition dropped as a warning (event 5104), and returns them
with the stray-row count (`AuditUpkeep`). The per-tenant nightly sweep has no audit pruner: the
months aren't any one tenant's.

**Known gaps.**
- **A county with a shorter period keeps the longest one any county has**, and a county that
  keeps its audit keeps everyone's, as chosen.
- **A month goes when its last day is past the period**, so a row is kept up to a month longer.
- **Rows in the default partition never go.** They're already an alarm (a month arrived before
  its partition) for someone to move.
- **Dropping a month isn't itself in the audit log**: an entry needs a tenant, and the months
  are everyone's. The worker's log says so instead.
- **A long read on the log** can make the drop wait a day, then another.

Tests (`AuditTableTests`): two old months made and sealed as the upkeep makes them, with a row
each. The app's login can't call the function; with one county keeping its audit another way,
or one keeping it 10 years, nothing goes; with every county at 7 years, the worker's login
would drop January 2018 and the daily upkeep does, keeping January 2020 and its row, and a
second run drops nothing. The whole suite, 1769 tests, passed here.

### D183 — Geocoding: the county's own Nominatim, for sites and for "near an address" (**accepted 2026-12-04**)

Q7 left geocoding open, so a site made in the console sat at its neighbourhood's centre with
`locality` accuracy, which distance search skips, and the finder had no "near an address".
`IGeocoder` existed with no implementation; compose had a Nominatim service behind a profile.
Sam chose on 2026-12-04:
- **self-hosted Nominatim**, so no family's typed address reaches a third party (D8). The county
  runs it, with a New York extract;
- **sites and address search together**: a saved site is found by a background job, and the
  finder and the public API take an address, geocoded in the request and kept nowhere.

**The geocoder** (`NominatimGeocoder`, Platform). One `/search` per call, the best match only,
inside the county's box (`IGeographyQueries.GetExtentAsync`, the extent of every current area).
Accuracy comes from Nominatim's rank: 30 is an address or building (a building is `rooftop`, a
house number on an interpolation line `interpolated`, anything else `parcel`), 26 and 27 a
street, anything coarser a place, which distance never uses. `Geocoding:Nominatim:BaseUrl` turns
it on and `Geocoding:Nominatim:Timeout` bounds each call (3 seconds). Its HTTP client has no
loggers, because the default ones write each request's URL, and the URL holds the address. A
failure says only that the geocoder couldn't answer (`GeocoderUnavailableException`), never the
query, and is told apart from "not found". Without a base address the hosts get `NoGeocoder`.

**Sites** (`SitePlacement`, Directory, job `directory.place_site`). Saving a new site, or one
whose street, town, ZIP or neighbourhood changed, puts it at its neighbourhood's centre and books
the job in the same transaction; an edit that leaves the address alone now keeps the place the
site has (before, every edit moved it back to the centre, a seeded site's exact place included).
The job sends street, town, state and ZIP, never the second line. A street or better moves the
site, publishes `SiteChanged` so its listings are re-projected, and is audited as `site.placed`
with the accuracy. A match outside the neighbourhood the organisation chose leaves the site at
that neighbourhood's centre, since one of the two is wrong (event 4352). A geocoder that can't
answer fails the job, which the runner retries; with none set up the job does nothing. When the
worker starts with a geocoder, `SitePlacementScheduler` books every site still waiting, so the
sites made before a geocoder existed, and any whose retries ran out, are found. The sites list
says which are still at their neighbourhood's centre.

**"Near an address"** (`NearAddress`, Opportunities). The website's search has an address field
and a radius (1, 2, 5, 10 or 25 km, as each result's distance is given in km), and the public
API takes `nearAddress` and `radiusM` (100 to 80,000 metres) on `/public/listings`. The address
is geocoded in the request and only the point goes on, as the search's origin, as a signed-in
person's neighbourhood centre does (D33). An address and a neighbourhood are one or the other,
and a radius needs an address. Not found, or found only as a town, is a field error. A geocoder
that can't answer leaves the search without the address and says so in a notice. Nothing keeps
the address: there's no column, the finder logs no searches, the nginx config in `deploy/`
already logs no query strings (a production proxy must do the same), ASP.NET's own request lines
are below the hosts' log level, and the referrer policy sends other sites only the origin. A calendar feed refuses an address, and the website's feed link leaves it out, because
calendar services fetch and keep feed addresses. Choosing a neighbourhood on the map drops the
address. The address does stay in the family's own browser history, since the form is a plain
GET so that it works without JavaScript and pages on.

**Known gaps.**
- **The county runs Nominatim**: a long first import for New York, a lot of disk, and
  updates. Compose's service is behind the `geocoding` profile; `BRIGHTTIME_GEOCODER_URL` points
  the hosts at it. Kettle County is fictional, so its addresses aren't found.
- **The app** (`Ui.Shared`) has no address field yet, and the plan's `/api/v1/geocode` proxy
  isn't built; the app searches near a neighbourhood as before.
- **`nearSchool`** isn't built.
- **Distances are in kilometres**, on the radius and on each result, in a county that thinks in
  miles.
- **A site at a county edge** whose point falls outside every neighbourhood's boundary stays at
  its centre.
- **No caching**: each search with an address is one call to Nominatim, which is the county's own.

Tests: `NominatimGeocoderTests` (the request, accuracy from rank, matches outside the county,
errors and timeouts that never carry the address, and no log line with it, which fails without
the guard); `SitePlacementTests` (found in its neighbourhood, moved, told and audited; found
elsewhere, as a town, or not at all, kept at the centre; a geocoder down fails for a retry; the
worker books every waiting site once); `AddressSearchApiTests` and `AddressSearchPagesTests`
(narrowed to the radius nearest first; not found; with a neighbourhood; a bad radius; a geocoder
down; kept out of feeds); `ProviderManagementTests` (a new site booked and shown at its centre;
an edit keeps its place unless its address changes). The whole suite, 1804 tests, passed here.

### D184 — Near a school, and an address in the app (**accepted 2026-12-04**)

D183 left two gaps in "near a place": the app had no address field, and `nearSchool` wasn't
built. Sam chose on 2026-12-04:
- **the app's address search and `nearSchool`**, on the website, the public API and the app;
- **no `/api/v1/geocode` proxy**: the app sends its address with the search, as the website
  does, and nothing else asks for one.

**Schools** (`IGeographyQueries.GetSchoolPlacesAsync`, Platform). The county's active schools
that have a place, by name: reference data (`platform.school`), with no student in it.
`GET /api/v1/public/schools` lists them (id, name, location) under the `geography.read` scope,
as neighbourhoods are.

**Near a school** (`NearSchool`, Opportunities). `nearSchool` takes a school's id. Its place is
the search's origin and `radiusM` narrows to that distance, so "nearest" sorts from the school
and each result has its distance; nothing is geocoded. A search is near one place at most: a
neighbourhood, a school or an address. Two of them is a validation error on the API
("Near one place at most: …", which replaces D183's "an address or a neighbourhood, not both")
and a field error on the website ("Choose one place: a neighbourhood, a school or an address.").
A radius needs a school or an address. On the API an unknown id, a closed school or one with no
place is a validation error; on the website, whose select offers only schools with a place, a
stale id is ignored with a notice, as a stale neighbourhood code is. The website's results
heading says "within 2 km of" the school.

**Feeds take a school.** A school, like a neighbourhood, is the county's own reference data, so
`listings.ics` and the website's feed link carry `nearSchool` and its radius, and the feed lists
what the page lists (`SiteSearch.NarrowAsync` reads both). An address stays out of every feed
(D183). The website's feed refuses a radius without a school, and a school with a neighbourhood.

**The app** (`Ui.Shared`). The filter sheet has a school select (from `/public/schools`), an
address field with the website's hint, a radius (1, 2, 5, 10 or 25 km, enabled only with a
school or an address), and "Nearest" among the sorts. `PlaceChoice` keeps one place: choosing a
neighbourhood (or "near me"), a school or an address clears the other two. The address goes to
the server with the search, over the same request as every other filter, and is geocoded there
and kept nowhere (D183); the phone's own position still never leaves it (D8). An address the
server couldn't find is said beside the field in the app's language
(`finder.error.address_not_found`), with the sheet open, rather than as a problem.

**Known gaps.**
- **Distances are in kilometres**, as D183 left them.
- **A school's place** is the point the county's file gives; a big campus is one point.
- **The app's address isn't remembered** between visits, deliberately: it would be the one place
  the app kept an address.
- **No typeahead** for the address: there's no geocode proxy, so the app can't suggest matches
  before searching.

Tests: `SchoolSearchApiTests` (the schools listed, closed and placeless ones not; narrowed to the
radius nearest first; an unknown, closed or placeless school, or a school with a neighbourhood
or an address, refused; a feed with a school); `SchoolSearchPagesTests` (narrowed, headed and
selected, with a feed that carries the school and answers; one place too many; an unknown school
ignored; a feed's radius without a school refused); `UiTests` (the app's query with a school or
an address and its radius, `PlaceChoice` keeping one place, the refused address told apart, and
the search screen asking for the schools); `AddressSearchPagesTests` (the one-place wording).
The whole suite, 1820 tests, passed here.

### D185 — Miles or kilometres, per tenant, miles by default (**accepted 2026-12-04**)

D183 and D184 gave every distance in kilometres: the radius choices, each result's "1.2 km away"
and the "within 2 km of" headings, in a county that thinks in miles. Sam chose on 2026-12-04:
- **a tenant setting**, `mi` or `km`, **miles by default**, since every tenant is a New York
  county; Kettle County reads miles;
- **½, 1, 2, 5, 10 and 25 miles** as a miles county's radii; a kilometre county keeps 1, 2, 5,
  10 and 25 km.

**The setting.** `platform.tenant.distance_unit` (`ck_tenant_distance_unit`: `mi` or `km`,
default `mi`), added by migration `0005-tenant-distance-unit`, so every tenant already there reads
miles. The tenant file has `distanceUnit` (`mi` unless it says `km`; anything else is refused),
which `BrightTime.Provision create` writes and `update` changes and lists as a change. Each
request's tenant carries it (`TenantSite.DistanceUnit`, `ITenantContext.DistanceUnit`), from the
same cached lookup as its time zone.

**Only what's shown changes.** Distances are still measured, kept and sent in metres: `radiusM`,
`distanceMetres`, the search preference's `maxDistanceMetres`. `DistanceUnits` (SharedKernel) has
the radii in metres for each unit (a mile's radii rounded to the metre: 805 to 40,234) and the
amount to show, to one decimal place with none on a whole number ("0.5 mi", "2 mi").
- **The website**: the radius list and the headings ("within 2 mi of the address", "within 2 mi
  of" a school) in the tenant's unit.
- **Each result's reason**: under a tenth of a mile in feet, to the nearest 10 ("490 ft away"),
  then miles ("0.7 mi away"); a kilometre county keeps metres under a kilometre, then kilometres.
  The search carries the unit (`SearchQuery.DistanceUnit`), set by the website's search, the
  public API's and the personal finder's, since the finders are shared by every tenant.
- **The API**: `/public/tenant` says `distanceUnit` and `radiusChoicesMetres`, so a client offers
  the county's own radii.
- **The app**: its radius list and labels follow `/public/tenant`. A region the app kept from
  before has no unit and reads miles.

**Known gaps.**
- **The consoles** still say metres and kilometres where they show a distance: a possible
  duplicate asset's "{metres} m away" and the reach notes' walking speed (4.8 km/h).
- **API validation messages** name metres ("A distance from 100 to 80,000 metres."), as the
  parameters are metres.
- **A county changes its unit** by editing its tenant file and running `update`; the cached
  lookup picks it up within five minutes.

Tests: `DistanceUnitTests` (codes, the radii in both units inside the search's bounds, amounts);
`RankingTests` (feet, then miles; metres, then kilometres); `ProvisionTests` (miles unless the
file says, a bad unit refused, an update to km listed, written and read back by the lookup);
`PublicApiTests` (the tenant's unit and radii); `SessionAndClientTests` (the app's region in its
unit, and miles for one kept from before); `AddressSearchPagesTests` and `SchoolSearchPagesTests`
(the miles radii, headings and a result's feet). The whole suite, 1839 tests, passed here.

### D186 — Idle households: deleted after three years unused, with a month's notice (**accepted 2026-12-04**)

D176 to D182 forget records past their periods, but a household and its account were kept for as
long as nobody deleted them: a family that stopped using BrightTime kept its children's names,
dates of birth and support needs here for ever. Sam chose on 2026-12-04:
- **three years without use**, Q4's period for applications and attendance, as the default;
- **30 days' notice**, by email, before anything goes.

**One way to delete.** Nothing new erases: an idle household's owner's account is deleted
through D164's deletion, so every module erases its part, its holds still apply, the audit log is
pseudonymised and the ledger written (D173), exactly as when someone asks.

**What "unused" means.** The retention policy has a new class, `household`, 1,096 days by
default for every tenant (migration `0006-household-retention`, and `platform.retention_defaults()`
for tenants made from now on). Each night `HouseholdPruner` (Enrollment) finds households with no
application started, sent, decided, withdrawn or changed, and no enrolment begun or ended, within
the period, and none still open or active; attendance only happens while an enrolment runs.
`IHouseholdDeletions` (Identity) then passes over a household when any of its accounts, the
owner's or another member's, was made, signed in to, or had a session renewed (as the app does
while it's used) within the period; when the owner isn't an active grown-up's account; or when
the owner has asked anything about their data since then, which covers keeping the account last
time. The rest are booked.

**Booking.** A deletion of the owner's account (`identity.subject_request`, `origin = 'retention'`,
asked in the owner's name so they can keep it), due 30 days on (`SubjectRequests.IdleNoticeDays`),
with the household's other accounts in `watched_user_ids`. It's audited as asked, with
`origin: retention`. The owner and the household's other grown-ups are each emailed
(`identity.idle_household_email`, sent by the worker in the county's language: the owner to keep
the account, the others to sign in) and told in the inbox. The retention sweep's
`retention.pruned` count for `household` is of deletions booked, not rows deleted.

**Keeping it.** The owner chooses Keep my account (D164's withdrawal), on the website or in the
app, where the request says the county asked for it. And when its day comes the worker first
withdraws it, audited with `by: sign_in`, if the owner or any watched account signed in or renewed
a session since it was booked. Either way the household counts as used again, so it isn't asked
again for three years.

**Known gaps.**
- **Signing in withdraws it on its day, not at once.** Until then the account page still shows
  the deletion, with Keep my account. Withdrawing at sign-in would mean the sign-in login
  (`brighttime_auth`) writing to subject requests, which it deliberately can't.
- **A website session kept open** without signing in again isn't use: the website's cookie
  doesn't stamp anything. Signing in, or the app opening, does.
- **The first night** books every household already idle past three years: a county going live
  with old data should expect a month of these emails. A county can lengthen the period first
  (`platform.retention_policy`, as for any class).
- **A member's own account** (a young person's, or another guardian's) isn't deleted with the
  household; it has its own life.

Tests: `SubjectErasureApiTests` (an idle household booked with a month's notice and both
grown-ups emailed, an enrolment within the period or a renewed session passing a household over,
not asked twice, the owner seeing why in the API and kept by signing in; on its day, an idle
household erased with its owner and another withdrawn because its other grown-up signed in);
`IdleHouseholdMailTests` (each email's wording and link); `YourDataScreenTests` (the app says the
county asked); `RetentionApiTests` (the new default period). The whole suite, 1843 tests,
passed here.

### D187 — An address in more than one place: the person chooses, and a site isn't guessed (**accepted 2026-12-04**)

D183 asked Nominatim for one match (`limit=1`) and took it. "12 Main St" in a county with three
Main Streets searched near whichever Nominatim ranked first, and said nothing; a site whose best
match was in another neighbourhood stayed at its centre even when the second match was in its own,
and its organisation was never told why it wasn't on the map. Sam chose this over typeahead on
2026-12-04: Nominatim doesn't match half-typed words, so suggestions while typing would need
another service (Photon), which stays a gap.

**Matches and places.** `IGeocoder` returns up to five matches inside the county, best first
(`GeocodePlaces.MaxMatches`), each with a short label of its number and street, or its name, then
the most local place a neighbour would name it by (hamlet, village, city, town), from Nominatim's
`addressdetails`. `GeocodePlaces.Distinct` keeps those close enough to measure distance from and
drops any within a kilometre of a better one (`SamePlaceMetres`): an address and its building, or
two pieces of one road, are one place. Two places whose labels would read alike take Nominatim's
whole line instead.

**Searching near an address.** One place: searched from, as before. Several: the search doesn't
run, and the person chooses.
- On the website, the field says the address is in more than one place and lists each as a link:
  the same search with `addressChoice` set to that place's label, so it works without JavaScript.
  The page then says which place it searched near, and carries the choice in the form, the map
  link and the next page, never in the calendar feed.
- In the API, `GET /public/listings` answers 400 with the error on `nearAddress` and the labels in
  `nearAddressChoices`; the client sends the same address with `addressChoice`. A choice without
  an address is refused.
- In the app, the filter sheet shows the places as buttons; one searches again with it. Typing
  another address forgets the choice.

The address is looked up again with the choice and the match with that label (in any case) is
taken, so no point rides in a URL and nothing is kept between requests (D8). A choice that no
longer matches anything, because the map data changed, asks again.

**Placing a site.** The job now takes the one place in the neighbourhood the organisation chose,
whatever its rank. None there: it stays at the centre, as before. Two or more there: neither is
guessed, and it stays at the centre (`SitePlaced.Ambiguous`, logged as event 4354). Why it wasn't
placed is kept in `directory.site.placement_problem` (`not_found`, `elsewhere` or `ambiguous`,
migration `0007-site-placement-problem`) and shown beside the site in the organisation's list, and
on the site with what to check. It's cleared when the site is placed or its address changes; saving
the site books another try.

**Known gaps.**
- **No suggestions while typing** (above).
- **A label is only as good as the map.** Where OpenStreetMap has no hamlet, village or town for
  two matches, they're told apart by Nominatim's whole line, which is long.
- **Matches within a kilometre are one place**, so two different addresses that close (a street
  that changes name across a town line, say) are searched from the better one.

Tests: `GeocodePlacesTests` (a kilometre measured, near matches merged and a town dropped,
labels that read alike given the whole line); `NominatimGeocoderTests` (five matches with
addresses asked for, every match in the county returned best first, labels); `AddressSearchApiTests`
(the choices returned and the chosen place searched from, a stale choice asking again, matches
under a kilometre apart taken as one, a choice without an address refused);
`AddressSearchPagesTests` (the choices as links, the chosen place searched from and carried by
the map link but not the feed); `UiTests` (the app reads the choices and sends the choice with
its address, and forgets it for another address); `SitePlacementTests` (the match in the site's
own neighbourhood taken over a better one elsewhere, two in it left at the centre, the reason kept
and cleared); `ProviderManagementTests` (the reason on the list and the site, gone with a new
address). The whole suite, 1857 tests, passed here.

### D188 — Reminders by text, through Twilio, behind the county's switch (**accepted 2026-12-05**)

Q9 asked whether texts ship and through whom. Sam chose on 2026-12-05: Twilio, behind a switch the
county turns on, for the two reminders a family asks for on a listing (a day before the deadline,
an hour before it starts), with the phone added and managed on the website and in the API. The
app's screens come in a later slice. Nothing else is texted.

**The switch.** Texts are offered only when the deployment has Twilio's settings
(`Sms:Twilio:AccountSid`, `:AuthToken`, `:MessagingServiceSid`) and the tenant's feature flag
`notify.texts` is on. Without either, the page says texts aren't offered, the API answers
`texts.not_offered`, and reminders already booked aren't sent.

**Who may.** The capability calculator decides, as for everything else a young person may do: an
adult may; a child profile or an under-13 account never may; a young person whose guardian manages
their consents may once the guardian has agreed to messages (`texts.needs_guardian` until then).
`IAccountPhones` asks it with the phone taken as confirmed, and a young person's
`can_receive_sms` is worked out again when the phone is set or removed.

**Adding a phone.** A US number, typed however (`UsPhoneNumber`: ten digits, an optional 1 or +1,
punctuation allowed), with the text terms shown and agreed. A 6-digit code is texted; it works
for 10 minutes and 5 tries, and is kept only as a keyed hash. At most 3 codes an hour and 6 a
day, per account and per number. A number on the stop list isn't texted. The right code puts
the number on the account (`identity.app_user.phone_enc`, encrypted, with its blind index), records
the person's agreement to the terms (`consent_record`, kind `sms_terms`, version, hash, address
hash), and turns on both reminders by text. Removing the phone turns them off and cancels any
waiting.

**The terms** (`TextTerms`) say who sends, what, how often (at most 5 a day), that rates may apply,
STOP and HELP, that numbers aren't sold, and that carriers aren't liable. They're an English draft,
version `2026-12-05.draft`, agreed by hash like the other terms; a page showing older terms is
refused (`texts.terms_stale`).

**Sending.** When a deadline or session reminder is made and the person has it on by text, a job
(`notify.send_text`) is booked for the first time allowed: 8 am to 9 pm in the county's time zone,
and outside the person's own quiet hours. If that's after the reminder stops mattering, none is
booked. The job checks again (switch, permission, phone, choice), keeps a `notify.delivery` row
(`sms`), and sends `sms.<kind>` in the person's language with the link, from the Messaging Service
with a status callback. At most 5 texts a day reach a person; more are cancelled
(`daily_limit`). Twilio too busy or out of reach: tried again, up to 5 times. Refused as opted out
or not a mobile number: the number goes on the suppression list.

**Hearing back.** Two anonymous webhooks, each believed only with `X-Twilio-Signature` for its URL
and fields:
- `/webhooks/sms/twilio/status`: delivered, undelivered or failed, applied by the worker (the
  delivery rows are behind row-level security, as with payments) and only forward. 30005 and 30006
  (unknown or unreachable) put the number on the suppression list.
- `/webhooks/sms/twilio/inbound`: STOP (and its synonyms) puts the number on it, START takes it
  off. Twilio's Advanced Opt-Out answers the person.

The suppression list is by keyed hash of the number, per tenant, so a stopped number stays stopped
when it's removed and added again, or added to another account. Deliveries are looked up by
Twilio's id (`ix_delivery_provider_ref`, migration `0008-delivery-provider-ref`).

**API.** `GET /me/texts` (whether offered, eligibility, the phone masked, the choices, the
terms); `PUT /me/texts` (the choices); `POST /me/texts/phone` (send a code) and
`/me/texts/phone/confirm`, both under the sign-in rate limit; `DELETE /me/texts/phone`.

**Website.** **Sign-in and security** links to **Text reminders** (`/account/texts`): add a phone,
type the code, choose the reminders, remove it. It works without JavaScript; the number rides in
the form, never in the address.

**Known gaps.**
- **One Twilio account per deployment**, not per county.
- **The app's screens** come later; the API is ready for them.
- **The terms are an English draft** waiting on counsel, and the texts are machine-drafted in five
  languages (Q13).
- **A2P 10DLC registration** (Q9) is the county's: the brand, the campaign and the Messaging
  Service, with Advanced Opt-Out on. Until then carriers may block the texts.
- **HELP** is answered by Twilio's Advanced Opt-Out, not by BrightTime.
- **The status callback needs the tenant's public address**; behind a proxy, the forwarded scheme
  and host must reach the API, or signatures won't match and callbacks are refused.

Tests: `TwilioSmsSenderTests` (the request Twilio gets, what each answer means, the signature,
numbers taken and refused, the daytime and quiet-hours window across a clock change);
`TextApiTests` (adding, confirming, choosing and removing a phone; the code limits and a
guardian-managed teen refused; status and STOP and START callbacks, unsigned ones refused);
`TextReminderTests` (a reminder texted once by the worker with only a link, and held by the
window, a stop, the day's limit and the switch); `TextRemindersPageTests` (the page off and on, the terms to be agreed, a wrong code,
choices saved, the phone removed). The whole suite, 1893 tests, passed here.

### D189 — Reminders by text in the app (**accepted 2026-12-05**)

D188 built texts on the website and in the API, and left the app's screens for later. Sam chose
them next on 2026-12-05.

**The screen.** **Text reminders** (`/account/texts` in the app) does what the website's page does,
through the same calls (`/me/texts`):
- not offered, or not for this account, or waiting for a guardian: it says so, and asks for nothing;
- no phone: the terms (the server's text, marked as English until they're translated), the number,
  and the box to agree; **Text me a code** sends the number as typed with the terms' hash;
- a code sent: the code, **Add my phone**, and **Use a different number**;
- a phone on file: the number masked, which reminders come by text, **Save**, and **Remove my phone**.

A refusal is said above the form, in the words the website uses (`error.texts.*`). One that changes
what the screen should offer (switched off, not allowed, terms changed, no phone) loads it again.
The number typed is kept on the screen only until it's confirmed, and is never kept on the device.

**Getting there.** **Notification settings** shows **Get reminders by text** only where the county
offers texts. If asking fails, the rest of the page is as it was. It isn't on the account menu:
everywhere else, it would lead to a screen saying texts aren't offered.

**Known gaps.**
- **The code's lifetime** (10 minutes) is written into the screen as well as the server, since the
  API's 202 answer to sending a code isn't read by the app's client.
- **Too many codes** is said in the app's general words for too many tries (a 429), not the
  website's.
- **Not walked on a phone.** The compose stack has no Twilio, so texts aren't offered there; the
  screen is checked by its tests and the client against the real API.

Tests: `TextRemindersScreenTests` (nothing asked for until switched on; a young person told a
guardian must agree; the terms before the number; a phone on file masked with its reminders; the
link from notification settings only where offered, and the page unharmed when texts fail to load;
what the client sends); `AppClientContractTests` (the app's client adds a phone with a real code,
is refused stale terms, chooses reminders, and removes it). The whole suite, 1900 tests, passed
here.

### D190 — Notification emails, off until chosen, with one-click unsubscribe (**accepted 2026-12-05**)

Notification settings have offered **By email** for every kind since D33, but nothing was sent,
and the guides told families to choose the inbox or their phone. Sam chose on 2026-12-05 to send
them, with three calls: email starts **off until chosen**; **every kind a person can set** may
come by email; and stopping is **one click, without signing in**.

**Off until chosen.** The default for email is now off (`NotificationPreferences.DefaultOn`); the
inbox and push stay on. Every email setting stored before now was saved while nothing was sent,
and the app's settings screen saves every choice as shown, so none was anyone's choice: migration
`0009-email-notifications-opt-in` turns them all off. Nobody gets mail on the day this ships
without having chosen it since.

**Sending.** When a notification of a kind the person can set is made and they have that kind on
by email, a job (`notify.send_email`) is booked at once: an email wakes nobody, so quiet hours
don't hold it. The job checks again: the choice; the account (adult or young person, active,
with a confirmed address); not under 13, and with account consent where a guardian gives it, as
for pushes (D31); the address not on the suppression list; and at most **20 a day**
(`daily_limit`, then cancelled). It keeps a `notify.delivery` row (`email`, provider `smtp`,
the address as a keyed hash) and sends through the hosts' SMTP (`Email:*`).
- **What it says:** what the push says and no more, in the account's language: the title as the
  subject, the words, **Open in BrightTime** with the link, then why it came ("email is on for:
  Session reminders") and **Stop these emails**. Every value is encoded; the direction is set for
  Arabic.
- **The mail server busy or out of reach** (`GeneralFailure`, `ServiceNotAvailable`, `MailboxBusy`,
  `LocalErrorInProcessing`, `InsufficientStorage`, `ClientNotPermitted`): the row goes back to
  queued and the job tries again, up to 5 times. **Refused for good:** failed, with the code.
  Sent at most once, as texts are (D188).

**Stopping.** Each email carries a link that stops that kind of email for that person, and
nothing else: `{user}.{kind}.{mac}`, the mac a keyed hash of both under the tenant's data key
(`EmailUnsubscribe`). Nothing is kept to check it, and it doesn't run out.
- **`List-Unsubscribe` and `List-Unsubscribe-Post: List-Unsubscribe=One-Click`** (RFC 8058, which
  Gmail and Yahoo ask of bulk senders) point at `POST /api/v1/email/unsubscribe?t=…`, anonymous:
  200, or 404 for a link that isn't good. A `GET` there does nothing.
- **The footer link** opens `/unsubscribe?t=…` on the website, which asks first ("Stop emails
  for: Deadline reminders?"), since mail scanners open links, and stops it on the button. It
  isn't indexed and sends no referrer.

Turning email back on is in the app's **Notification settings**; the website has none.

**Known gaps.**
- **No bounce or complaint handling.** SMTP reports nothing after it accepts a message, so
  `bounced`, `hard_bounce` and `complaint` stay unused until a mail provider that reports them is
  chosen. The suppression list is checked, but only an operator adds to it.
- **No digest.** Each notification is its own email, up to 20 a day.
- **The website has no notification settings**, so a person turns email on in the app.
- **The new words are machine-drafted** in five languages (Q13).

Tests: `NotificationEmailTests` (nothing booked until chosen, only the kind chosen; sent once in
the account's language with the link, the one-click headers and the footer link; a token that
stops only its kind and person; an unconfirmed address, the suppression list, a refusal, a busy
server and the day's limit); `NotificationApiTests` (email off by default and not chosen by saving
other choices; the one-click unsubscribe, anonymous, for that kind only, and a forged link
refused); `UnsubscribePageTests` (the page asks first, then stops that kind; a bad link says so).
The whole suite, 1903 tests, passed here.

### D191 — Notification settings on the website (**accepted 2026-12-05**)

D190 made email off until chosen, but only the app's **Notification settings** could turn it on,
and the stop page sent people there. A family without the app had no way to choose email. Sam
chose on 2026-12-05 to put the same settings on the website.

**The page.** `/account/notifications`, for anyone signed in, linked from **Sign-in and
security**. It shows what the app's screen shows, from the same service
(`NotificationPreferences`): every kind a person can set, each with **On your phone**, **By
email** and **In your inbox**, and one quiet window for the phone. It's a plain form that posts,
and a saved form goes back to the page with **Saved.**
- **Half a quiet window is refused** with the service's own words ("Set both the start and the end
  of quiet hours, or neither."), and nothing is saved; what was ticked and typed stays on the
  page. The app instead saves no window when one end is empty.
- **Text reminders:** where the county offers them, the page links to **Text reminders**
  (`/account/texts`, D188), as the app's screen does.
- The words say email is off until it's turned on and that phone notifications need the app; the
  choices still show, since a person may also have the app.

**The stop page.** After stopping, and when a link doesn't work, `/unsubscribe` now says the
setting can be changed "here or in the app" and links to **Open Notification settings**
(signing in first if needed).

**Known gaps.**
- **Nothing is sent to an account under 13, or without account consent**, whatever is ticked
  (D190), and the page doesn't say so, as the app's screen doesn't.
- **The new words are machine-drafted** in five languages (Q13).

Tests: `NotificationSettingsPageTests` (reached from the account's page; email off and the phone
on before anything is chosen; half a window refused with nothing saved; email and quiet hours
saved; the text reminders link only where offered); `UnsubscribePageTests` (the stop page links
to the settings).
The whole suite, 1904 tests, passed here.

### D192 — Address suggestions while typing (**accepted 2026-12-05**)

The address field had no suggestions: the plan's `/api/v1/geocode` proxy was never built, so a
family typed a whole address, searched, and only then heard it was in two towns (D187). Sam
chose on 2026-12-05 to suggest the county's addresses while typing, from the county's own
Nominatim, in the app and on the website.

**What Nominatim can do.** Nominatim matches whole words; it isn't built for autocomplete, so
"12 Main St, Mill" finds nothing until "Millbrook" is typed out. Suggestions come once typing
pauses (400 ms) with at least 6 characters, and improve as words are finished. Photon, which
matches as you type, would be a second service for the county to run; it wasn't chosen.

**The proxy.** `GET /api/v1/geocode?q=` (`GeocodeEndpoints`), anonymous as the search is, asks
the same lookup a search does (`NearAddress.SuggestAsync`: inside the county, matches closer
than a kilometre as one, a street or better) and answers `{ available, suggestions }`, labels
only, best first, up to 5.
- **Nothing kept.** No point comes back, the answer is `no-store`, the geocoder's client logs
  nothing, and the proxy in front logs no query strings (D183).
- **Limited by network,** `Api:AddressSuggestionsPerMinute` (120): each call reaches the
  county's Nominatim. A partner's key is refused, as on any route without a scope (D149).
- **Fewer than 6 characters** asks nothing; a geocoder not set up or not answering is
  `available: false` with none, and the field just offers nothing.

**In the app.** The search sheet's address field asks on a pause, drops any question still
out when typing goes on, and lists the matches as buttons under the field; one tapped fills the
field. Escape clears the list. A hidden status line says how many there are.

**On the website.** `address-suggest.js` does the same on `/search`, asking `/api/v1/geocode`
on the site's own origin (the proxy sends `/api/` to the API, as D190's links need), without
cookies or a referrer. The field carries `data-suggest` only where a geocoder is set up.
Without JavaScript the page is the plain form it was, and D187's choice after searching still
applies.

**Known gaps.**
- **Not tried against a real Nominatim** or in a browser: the compose stack runs none, and the
  seeded county is fictional. The tests use a fake geocoder; the website's script has no test
  that runs it.
- **The app's screen** has no test of its own: screen tests render, they don't type.
- **Not a combobox.** The suggestions are a list of buttons after the field, reached with Tab;
  the arrow keys don't move through them.
- **Widgets** don't load the script, so an embedded finder has no suggestions.
- **The new words are machine-drafted** in five languages (Q13).

Tests: `GeocodeApiTests` (labels best first, `no-store`, no point; nothing asked under 6
characters; a geocoder that can't answer says so); `AppClientContractTests` (the app's client
reads them); `AddressSuggestionsWebTests` (the field, the empty list, the live count and the
script on `/search`); `SearchPageTests` (no suggestions without a geocoder).
The whole suite, 1908 tests, passed here.

### D193 — Notification settings say what can't reach an account (**accepted 2026-12-05**)

D190 sends nothing by email to an account under 13, and nothing by email or push to one without
account consent, whatever it has ticked; D191 left the settings saying nothing about it, in the
app and on the website. The app also saved half a quiet window as no window, where the website and
the API refuse it. Sam chose on 2026-12-05 to tidy both.

**One rule.** `ChannelsHeld.For(capabilities)` says which channels can't reach an account, and
why: without account consent, or when the account's state isn't known, `needs_consent` with email
and push; under 13, `under_13` with email; otherwise none. The push path and the email job
(`NotificationEmailJob`) now both ask it, so the screens and the senders can't disagree. What
each sends is unchanged.

**Saying so.** `NotificationPreferences.HeldAsync` gives it to the screens.
- **The API:** `GET` and `PUT /me/notification-preferences` answer with `held`, `{ reason,
  channels }` or null. A `PUT` that sends it is not refused; it's ignored.
- **The website and the app:** above the choices, a notice in the reader's words ("Because you're
  under 13, nothing comes by email, whatever is ticked here. Notifications still come to your phone
  and your inbox."). Each box for a held channel points at it with `aria-describedby`. The boxes
  still show and still save, so the choices are there once the account can be sent them.

**Half a quiet window in the app** is refused on the screen with the website's words ("Set both
the start and the end of quiet hours, or neither."), and nothing is sent. Before, the app saved no
window and said **Saved.**

**Known gaps.**
- **An email address that isn't confirmed** stops email too (D190), and the settings don't say
  so. Nor do they say when an address is on the suppression list.
- **The app's save** has no test that presses it: screen tests render, they don't submit.
- **The new words are machine-drafted** in five languages (Q13).

Tests: `NotificationSettingsPageTests` (an adult told nothing; a young person under 13 told email
won't come, before the choices, with only the email boxes pointing at it; without consent, email
and the phone); `TextRemindersScreenTests` (the app's screen shows the notice from `held`, and
nothing without it); `NotificationApiTests` and `AppClientContractTests` (`held` is null for an
adult, and the app's client reads it).
The whole suite, 1910 tests, passed here.

### D194 — The address field as a combobox (**accepted 2026-12-05**)

D192's suggestions were a list of buttons after the address field, reached with Tab: the arrow
keys did nothing, and a screen reader wasn't told the field had a list. Sam chose on 2026-12-05
to make it an ARIA 1.2 combobox, in the app and on the website.

**The pattern.** The field is `role="combobox"` with `aria-autocomplete="list"`,
`aria-controls` on the list and `aria-expanded` kept in step. The list is `role="listbox"`, and
each suggestion is `role="option"` with its own id. Focus stays in the field; the option the
arrow keys are on is `aria-selected="true"` and named by the field's `aria-activedescendant`.
- **Down** opens a closed list on its first option, then moves on; **Up** opens on the last, then
  moves back. Both wrap round.
- **Enter** takes the option the arrows are on. With none active it does what it did before: on
  the website it sends the form.
- **Escape** closes the list and keeps what's typed, and drops a question still out; Down opens
  the list again. Leaving the field closes it too.
- **A click or tap** takes an option. Pressing one doesn't take focus from the field, so the list
  isn't closed under it.
- The active option is filled and outlined, so it reads without colour. The count is still said
  once suggestions come ("Addresses that match: 2").

**On the website** `address-suggest.js` adds the combobox's attributes when it starts, so without
JavaScript the field stays a plain text field over an empty, hidden list. **In the app** the
state is `SuggestionList` (the items, whether open, the active one), and the screen draws it.

**A browser test at last.** The E2E site now has a geocoder address set
(`Geocoding:Nominatim:BaseUrl`, at which nothing answers), so `/search` offers suggestions there.
`AddressComboboxTests` answers `/api/v1/geocode` in the browser and drives the field in Chromium
and WebKit, closing D192's gap that the website's script had no test that runs it.

**Known gaps.**
- **In the app, Up and Down also move the caret** to the start or end of the field: Blazor can't
  stop a key's default for some keys and not others.
- **The app's screen** still has no test that types into it; `SuggestionList` is tested on its own.
- **No screen-reader pass** (NVDA, VoiceOver, TalkBack): the pattern is the ARIA practices', and
  the browser tests check the attributes, not what's spoken.
- **Not tried against a real Nominatim** (D192).

Tests: `AddressComboboxTests` (the attributes, the arrows wrapping, Enter taking an option without
searching, Escape, a click, asked without cookies or a referrer; and Enter still searching when
nothing is suggested); `SuggestionListTests`; `AddressSuggestionsWebTests` (a listbox, and no
combobox until the script runs).
The whole suite, 1918 tests, passed here.

### D195 — One notification email a day (**accepted 2026-12-06**)

D190 sends a notification email for each notification as it comes, up to 20 a day. A family with
two children in three programs could get a dozen. Sam chose on 2026-12-06 to let a person have
them once a day instead.

**The choice.** Notification settings, in the app and on the website, ask **How often emails
come**: **As each one comes** (as before) or **Once a day, in the morning**. It's one choice for
the account, kept as a row in `notify.email_digest`; which kinds come by email is still chosen
kind by kind. The API's settings carry it as `dailyEmail`. A `PUT` without it leaves it as it was,
so the older app's saves don't undo it.

**What waits.** Every kind waits except deadline and session reminders
(`DailyEmailSchedule.ComesAtOnce`): a reminder is about a time, and the morning may be too late.
The inbox and the phone are unchanged; only email waits.

**How it goes.** For a kind on by email, for someone who chose once a day, the handler keeps the
notification in `notify.digest_item` (its kind, title key, arguments, link and expiry, once per
notification). It then books `notify.send_daily_email` for the next send time,
`Notifications:DigestAt` (7:00 unless set) in the county's zone. The job is booked once per person
per day (`UniqueKey`), so later notifications join it.
- **At the send time** the job takes what waited until then, newest first, and checks each again.
  A kind switched off by email since, or one past its expiry (a deadline gone), is left out.
- **The account is checked as for any notification email** (D190, D193): email allowed, a
  confirmed address not on the suppression list, and under the day's limit. The daily email
  counts once towards the 20.
- **One email** lists each notification's title, words and **Open** link, up to 50, then "And 12
  more." It is sent through `Email:*`, with a row in `notify.delivery` (`email.digest`).
- **What it took is deleted** once it's sent, or once it can't be. A mail server that can't take it
  now keeps them for the job's next try, as D190's job does.
- Something that comes after the send time waits for the next day's email. On a day the clocks go
  forward over the send time (only a time in the hour they skip), it goes an hour later.

**Stopping it.** The daily email's **Stop these emails** link and its `List-Unsubscribe` header
stop every kind of notification email, since that's what the email is. The stop page says so
("every kind of notification"). A link from a single notification email still stops only its
kind.

**Known gaps.**
- **One time for everyone.** Nobody can choose their own hour.
- **Changing back to "as each comes"** doesn't send what's already waiting: it still comes in the
  next morning's email.
- **A daily email held back** by the day's limit or the suppression list drops what waited. It's
  all still in the inbox.
- **Nothing prunes `notify.digest_item`.** If a job dies after its five tries, what it held goes
  out in the next day's email. If no next email comes, it stays until the account is deleted.
- **Not tried against a mail server:** the tests write to a folder, and it wasn't walked in
  mailpit.
- **The app's save** has no test that presses it: screen tests render, they don't submit.
- **The new words are machine-drafted** in five languages (Q13).

Migration `0010-daily-notification-email` adds both tables, with row-level security and the
worker's grants. A copy of one's data includes them (`daily_email`,
`waiting_for_daily_email`), and deleting an account deletes them.

Tests: `DailyEmailTests` (the next send time in New York, over the clocks changing; the whole
flow: four held, a reminder sent at once, one job at 7:00, a kind switched off and an expired one
left out, one email newest first, the items deleted, its link stopping every kind, and a day with
nothing still wanted sending nothing); `NotificationSettingsPageTests` (as each comes until
chosen, once a day saved); `NotificationApiTests` and `AppClientContractTests` (`dailyEmail`,
and a `PUT` without it keeping it); `TextRemindersScreenTests` (the app's radios);
`UnsubscribePageTests` (a link for every kind).
The whole suite, 1920 tests, passed here.

### D196 — Notification email tidy-up (**accepted 2026-12-06**)

D193 and D195 left three gaps in notification email. Sam chose on 2026-12-06 to close them.

**The settings say every reason email can't come.** D193's notice covered age and consent. The
email jobs also send nothing to an account with no address, an address never confirmed, or an
address on the suppression list, and the settings said nothing about those.
`NotificationPreferences.HeldAsync` now asks, after consent and age, for the address on the account
(`IIdentityQueries.GetEmailOnFileAsync`, confirmed or not). Then:
- **No address:** `no_email`. "There's no email address on your account, so nothing comes by
  email…"
- **Not confirmed:** `email_unconfirmed`, with how to confirm it. "To confirm it, use “Forgot your
  password?” on the sign-in page: choosing a new password from the link we email you confirms it."
  Claiming an account from an invitation confirms it too, but a person can't start that
  themselves; a password reset they can.
- **On the suppression list:** `email_suppressed`. "Email to your address has been stopped… To have
  it again, ask your county's BrightTime team." Only the county can take an address off the list
  (D190).

Each holds email only. The API's `held` carries them, and the website and the app show them as
D193's are shown, with each email box pointing at the notice.

**Switching back sends what's waiting.** Saving "As each one comes" after "Once a day" now books
the daily email job (`notify.send_daily_email`) to run at once, with everything that waited until
that moment, in one email. The morning's job then finds nothing and sends nothing. With nothing
waiting, nothing is booked.

**What a daily email never took is forgotten.** The daily email deletes what it takes (D195). What
a job that died after its five tries, or one that never came, left behind is now its own retention
class, `daily_email_item`, a week for every county (migration `0011-daily-email-retention`).
`DigestItemPruner` deletes it in the nightly sweep (D176), in batches by `created_at`. A county can
change the period as for any other class.

**Known gaps.**
- **No button to confirm an address.** The notice points at the password reset, which also
  confirms it. A "send me a link" button would be a new token flow.
- **The suppression notice can't say why** the county stopped mail (a bounce or a complaint):
  SMTP reports neither, so the list is kept by hand.
- **The prune reads `created_at` without an index of its own.** The table holds a day's
  notifications at most, so the scan is small.
- **The app's screen** still has no test that saves: screen tests render, they don't submit.
- **The new words are machine-drafted** in five languages (Q13).

Tests: `NotificationEmailTests` (the settings say nothing for a confirmed address, then
`email_unconfirmed`, `no_email` and `email_suppressed` as the account changes);
`NotificationSettingsPageTests` (the unconfirmed notice on the website, before the choices,
pointing at "Forgot your password?"); `DailyEmailTests` (switching back sends what waited at
once and the morning sends nothing; switching with nothing waiting books nothing; the pruner
keeps a day-6 item and deletes a day-8 one); `RetentionApiTests` (every tenant starts with
`daily_email_item` at 7 days).
The whole suite, 1920 tests, passed here.

### D197 — Typo tolerance through the catalogue's words (**accepted 2026-12-06**)

A misspelt search cost about 66 ms on the synthetic load (D113): when the words as written
matched nothing, the finder ran `<<%` against every candidate row of `listing_search`. Sam chose on
2026-12-06 to correct the words first, then search them as full text.

**Every language first.** A listing's words are indexed in its own language, but a search runs in
the county's: in an English county, a Spanish title ("Orquesta juvenil") matches nothing by its
words. The `<<%` arm used to find it; the full suite caught the loss (`OrganisationLogoApiTests`
searches a Spanish title). So when the words match nothing in the county's language, the finder
probes them as every catalogue language reads them. That is one `tsquery` joining the English,
Spanish and simple readings with `||` (`SearchQuery.TextInEveryLanguage`), served by `ix_ls_fts`.
If that matches, it is the search, and nothing is said.

**Then a misspelt search is corrected, and searched.** When the words match nothing in any
language, `SearchQueryBuilder.BuildCorrection` looks at each word, in one statement:
- a word in the county's list of published words stays;
- a word not in the list becomes its nearest word there, at strict word similarity 0.5, the
  threshold `<<%` had;
- a word with nothing that near stays as it was.

If any word changed, the finder runs the ordinary full-text search for the corrected words, in
every language.
`FinderPage.CorrectedText` carries them only when that search finds something. The `<<%` arm and
`ix_ls_fuzzy` are gone.

**The list.** `opportunity.search_word (tenant_id, word)` holds the words of the published
listings' fuzzy text (title, organisation, categories, interests): lower case, three
characters or more, no bare numbers (`opportunity.search_words`).
- **The projector adds** a listing's words as it writes its published rows.
- **The nightly sweep rebuilds** each county's list: `SearchWordUpkeep` drops words no published
  listing has and adds any missing. It is the first `ITenantUpkeep`, a nightly task that
  `RetentionSweepHandler` runs after the pruners, with its count in the audit (`search_word`).
- **Migration `0012-catalogue-words`** makes the table, fills it from what is published, and
  drops `ix_ls_fuzzy`.
- **The index is GiST**, `ix_search_word_trgm (tenant_id, word gist_trgm_ops)`. It finds a word's
  nearest neighbour by distance order (`<->>>`), then the threshold is checked. A GIN index can
  only filter by `<<%` and sort what it finds; on a large list the planner read the whole list
  instead.

**The finder role may read the list.** The guard in `99-rls-and-grants.sql` allowed it SELECT on
`listing_search` alone; it now allows `search_word` too, and nothing else. The list holds only
published listings' words. A word left by a listing unpublished since the last sweep can be a
correction, but the search still finds only published listings, and the notice shows only
when something is found.

**Saying so.** The API's `/public/listings` adds the notice `finder.notice.corrected`, with `text`,
the words searched. The website's search page shows it: "Nothing matched what was typed, so these
are the results for “…”." The app's search page already shows every notice the API returns, in
the shared strings, so it shows this one with no change. Sam chose to say it
"on the website and in the app". **This is a notice, not a new field such as `correctedText`**:
notices are how the API already reports what it changed in a search, and the app already shows
them.

**Measured** on synthetic load v5 (55,290 rows), as `brighttime_finder`, medians of seven runs:
- the correction takes 0.10 ms;
- full text for "basketball", the corrected word, in every language, takes 16.0 ms (17.0 ms in
  English alone);
- the `<<%` arm it replaces took about 66 ms.

The load's list has only 30 words, so the correction was also timed with 16,760 made-up words on
the list: 2.9 ms for one word, 9.6 ms for three. Those words are built from 30 syllables and
share trigrams more than real words do. The first shape of the query took 180 to 260 ms there:
- JIT compiled it, because `regexp_split_to_table` is estimated at a thousand rows;
- the lookups ran once for each aggregate;
- the list was read whole.

The shipped shape avoids all three ([plan/03](03-indexing-and-query-plans.md), "Typo tolerance
through the catalogue's words").

**Known gaps.**
- **The map says nothing.** It counts what the corrected words find, as the list does, but shows no
  notice.
- **One correction per word**, the nearest. The runners-up aren't tried.
- **Only the fuzzy text's words**, as before: a misspelling of a word found only in a summary
  isn't corrected.
- **Chinese is unchanged**: a run of characters without spaces is one word (D113).
- **The words searched are shown in lower case**, as the list keeps them.
- **No test shows the notice in the app.** The app's search page renders the API's notices, but
  no screen test gives it this one.
- **Real words weren't measured** at scale; the synthetic catalogue has 30 distinct words.
- **The notice is machine-drafted** in five languages (Q13).

Tests: `QueryBuilderTests` (the correction's statement: the tenant named, distance order, the
array, `offset 0`, no `listing_search`); `FinderPlanTests` (scenario 09, the correction, and 05,
now full text for the corrected word, held to the plan gates; "robtics" is corrected to
"robotics"); `KettleSeedDatabaseTests` (misspellings corrected and searched, a correct spelling
not marked, and the list equal to the published listings' words); `RetentionApiTests` (the sweep
drops a stale word and restores a missing one in its own county only); `PublicApiTests` (the
notice for "robtics", none for "robotics" or for a word near nothing);
`FinderPagesTests` (the website's results for a misspelling, and the notice); `FinderRoleTests`
(the finder reads the two tables and no others). For every language: `QueryBuilderTests` (one
`tsquery` of the three readings in the search, the probe and the map counts, the county's
configuration unbound) and `KettleSeedDatabaseTests` ("Orquesta juvenil" found in English Kettle
with nothing said, "orqesta juvenil" corrected and found).
The whole suite, 1927 tests, passed here.

### D198 — The app's screens pressed in tests, and quiet hours that save (**accepted 2026-12-06**)

Each of D189, D191, D193, D194, D195 and D196 recorded the same gap. The app's screen tests render
a screen to HTML and read it, so nothing typed into a screen or pressed a save. Sam chose on
2026-12-06 to close it with bUnit, for the screens those gaps name, keeping the render-only tests
as they are.

**bUnit 2.11.3, in `BrightTime.Ui.Shared.Tests` only.** It renders a component, fires its events
and re-renders, as the app's WebView would. 2.11.3 is the newest release that takes ASP.NET Core
10.0.12, which the solution pins; 2.12 and later need 10.0.13, an upgrade not made here. It brings
AngleSharp, AngleSharp.Css and AngleSharp.Diffing with it, all into the test project, and NuGet's
audit passes.

**`ScreenPressTests`** is the base:
- `StartAsync` registers the app's own services (`AddBrightTimeApp`) over a `FakeApi` in bUnit's
  context and signs in. bUnit supplies the navigation manager and a loose JS runtime.
- `FakeApi` now keeps each request's method, path, query and body as it arrives (`SentTo`), since
  the client disposes a request's content once it's sent.

**What is pressed.**
- **Notification settings:**
  - a box ticked, "Once a day" chosen and a quiet window set are what the save sends, and the
    screen says "Saved." until something changes;
  - half a window is refused on the screen with nothing sent;
  - a refused save says why and keeps what was ticked.
- **Text reminders:**
  - a number and the terms agreed ask for a code, and the code confirms the phone;
  - a reminder unticked saves, and removing the phone loads the page again;
  - no code is asked for without the terms;
  - a wrong code is said beside the field (`aria-describedby`), and "Start over" goes back to the
    number.
- **The address combobox on the search screen:**
  - five characters ask nothing;
  - once typing pauses, the matches open the list;
  - the arrows move through it, wrapping round, with `aria-activedescendant` and `aria-selected`;
  - Enter or a press takes an option, and Escape closes the list;
  - the search then goes near the address taken.
- **The corrected-search notice (D197):** the app shows "Nothing matched what was typed, so these
  are the results for “robotics”." when the API says so. This was D197's untested path.

**A bug the first test found: quiet hours set in the app weren't saved.** The time fields used
`@bind` on a `TimeOnly?`. For `type="time"` the Razor compiler's binder reads only `HH:mm:ss`. A
field filled in from empty sends `HH:mm`, so the binder dropped it, and the window was saved as
none while the screen said "Saved."; half a window went through the same way. The bug was found
by the test failing and confirmed against the generated binder: "21:00" stays null, "21:00:00"
binds. The fields now write `HH:mm` and read either form (`NotificationPreferences.Time`). Quiet
hours set before this in the app may not have been saved; there is no production yet. The
website's quiet hours are a posted form that already reads both forms, as the app now does, and
no other app screen binds a time.

**Known gaps.**
- **bUnit is not a WebView.** It doesn't lay out, focus or move a caret, so D194's "Up and Down
  also move the caret" is still untested, as is anything that needs real focus.
- **The other screens with forms** (apply, surveys, household, your data…) still have render-only
  tests; Sam chose to start with the recorded gaps.
- **No screen-reader pass**, as before (D194).

Tests: `NotificationSettingsPressTests` (3), `TextRemindersPressTests` (3), `SearchPressTests` (3).
The whole suite, 1936 tests, passed here.

### D199 — Every form in the app pressed in tests, and what they found (**accepted 2026-12-06**)

D198 pressed three of the app's screens and recorded the rest as a gap. Sam chose on 2026-12-06
to press the other 18 screens with a form, each for a save and a refusal, and to fix in this slice
whatever the tests found.

**What each test holds.** For every screen:
- what is filled in, chosen or ticked is exactly what the save sends (`SentTo`), trimmed where the
  screen trims, and empty fields sent as none;
- the screen then shows what came back: a notice, the list reloaded, or the next page
  (`ScreenPressTests.Address`, where bUnit's navigation manager now is);
- a refusal from the server is said on the screen, in the catalogue's words for its code, and
  what was typed or chosen stays, with the save able to be pressed again.

**The screens.**
- **Account:** signing in, and back to the page that asked (only a path inside the app); a wrong
  password said beside the email; a password link asked for; making an account from the birth
  month and the email, under 13 on the screen sending nothing, and the server's under-13 answer
  still winning; a passkey added with its name (a stand-in for the phone's passkeys), a
  cancelled one sending nothing, and an older sign-in asked to sign in again.
- **Household and child:** the household's details; the first person added saving the household
  first; a young person's details, support needs and account each saved; a contact; removing
  either asking first; a child added from a name, birth month and relationship; consent given
  against the words shown (their hash sent); the profile handed over to the email typed; where
  the feed searches from, chosen from the phone's position (a stand-in).
- **Learning and portfolio:** interests; a skill added, its level changed and removed; a goal new
  and changed (sent whole, where it stands kept); a project and its activity; a picture refused
  as the wrong type before anything is sent, then sent with what it shows; the portfolio's
  settings and its link name; a playlist started, refused for a missing badge, a reflection and
  a quiz's answers.
- **Applying:** the young person chosen, a refused start, and one already started opening with
  the same idempotency key sent each time; answers saved; Send asking for a missing answer, then
  an unsigned waiver, before anything goes; a waiver signed by name; what is shared and until the
  end of the day chosen; a refused send said beside it; a draft deleted; an offered place taken.

**Four bugs the tests found, fixed.**
- **The place screen wiped the search distance.** Its save sent no distance, and the route sets
  both the neighbourhood and the distance, so saving a neighbourhood cleared a distance set
  before. The screen now sends back the distance it loaded. No screen sets a distance yet, so
  only one set through the API was at risk.
- **The place screen's refused save offered a reload.** It was said in the page's load notice,
  whose "Try again" reloads and puts back the neighbourhood saved before. It's now said beside
  the save, with no reload.
- **The interests screen, the same.** A refused save was said with a "Try again" that reloads.
  It's now beside the save.
- **Making an account repeated the email untrimmed.** "Check your email at  teen@example.net ."
  kept the spaces typed around the address. The screen now keeps it trimmed, as it sends it.

**Known gaps.**
- **Screens that act by buttons alone** (a survey's answers, your data, messages, the check-in
  roster, saved items, and others) still have render-only tests. Every screen with a form is
  now pressed.
- **bUnit is not a WebView**, as D198 said: nothing here lays out, focuses or reads aloud.

Tests: `AccountPressTests` (10), `HouseholdPressTests` (13), `LearningPressTests` (15),
`ApplicationPressTests` (7). The fixtures of the render tests they share are now `internal`.
The whole suite, 1981 tests, passed here.

### D200 — Every screen in the app pressed in tests, and what they found (**accepted 2026-12-06**)

D199 pressed every screen with a form and left the 23 that act by buttons alone as render-only.
Sam chose on 2026-12-06 to press all 23, each for its action and a refusal, and to fix in this
slice whatever the tests found.

**What each test holds.** For every screen:
- each button sends what its route expects (`SentTo`), and the screen then says what came back:
  a notice, the list or card changed, the file handed to the share sheet, or the page it goes to;
- a refusal from the server is said on the screen, in the catalogue's words for its code, beside
  the button or on the card it was for, and what was typed or chosen stays;
- the page's own notice, whose "Try again" reloads, is for loading only: an action's refusal is
  never said there.

**The screens.**
- **Account and data:** the language switched; signing out, and out everywhere; the terms agreed
  to by their hash, and a stale copy read again; a guardian's consent link verified from its
  token; a copy of your data shared as a file, a correction sent with what it's about, and the
  account deleted after asking; a household share stopped; a sign-in provider connected (a
  stand-in for the system browser), disconnected, and one switched off said in words.
- **Day to day:** a reply, a held one saying why, and a message reported; the inbox, an item
  opened and marked read, its link followed only inside the app, and pushes asked for only with
  consent (a stand-in phone); a saved activity removed; the schedule's calendar file shared; the
  feed's next page; a group's post, reply, take-down and report; a listing saved, reminded,
  shared, its calendar and the provider's sign-up opened.
- **A young person's record:** a goal moved on, sent whole; a project sent for approval, shown
  and removed after asking; a record hidden; the portfolio's link and badges shared or opened,
  and a download shared; a showcase request answered and taken down; a challenge's work saved,
  sent, and held back by screening with the words kept.
- **Taking part:** a field assignment taken onto the phone, a place recorded with its photo (a
  stand-in camera and position), taken back, sent, and the assignment finished; a roster taken,
  marked and sent, and the phone set up for it; a check-in code shown again once it ran out; a
  survey answered; a child's portfolio downloaded.

**What the tests found, fixed.**
- **A challenge's "Check for feedback" lost what was typed.** The reload put the last saved copy
  back over the box. The saved work now fills the box only on opening.
- **A refused new check-in code brought the dead one back.** The refusal restarted the
  countdown for the code that had run out, so its QR showed again as if it worked. Only a new
  code now starts the clock.
- **A refused phone set-up was said nowhere with a roster open.** The register form shows on the
  roster too, but its refusal went to the page's notice, which shows only on the meetings list.
  It now has its own, beside "Set up phone".
- **A refused agreement to the terms said nothing.** It was set, then cleared by the reload that
  followed. It's now said beside "I agree"; a stale copy still reloads.
- **Action refusals said with the page's reload.** On the feed's "More", a saved activity's
  remove, a group post's take-down, a goal's move, a project's send, show or remove, a record's
  hide, and taking a roster, the refusal went to the page's load notice: at the top of a long
  list, with a "Try again" that reloads rather than repeats the action, and on the feed and the
  saved list it stayed after a later press worked. Each is now said on its card or beside its
  button, and cleared by the next press. The showcase's answers, already without a reload, now
  say a refusal on their card too.

**Known gaps.**
- **bUnit is not a WebView**, as D198 said: nothing here lays out, focuses or reads aloud, and
  the stand-ins (share sheet, system browser, camera, position, push) answer as a phone would
  without being one.
- **A failed "mark as read"** in the inbox says nothing; the item stays unread and the link is
  still followed. Left as it is: nothing is lost.

Tests: `AccountScreensPressTests` (13), `ActivityPressTests` (14), `PortfolioPressTests` (8),
`AssignmentPressTests` (3), `AttendancePressTests` (5). The stand-in share sheet, browser and
push phone are on `ScreenPressTests`; the render tests' fixtures the new tests share are now
`internal`. The whole suite, 2024 tests, passed here.

### D201 — A widget's frame fits it when it gets shorter (**accepted 2026-12-06**)

Writing the M8 report, the search widget was walked in Edge on the compose stack from a partner's
origin (the report's first acceptance criterion). The frame grew to fit 24 listings, 5,496 pixels,
but a search in it that found nothing left 340 pixels of widget in the same 5,496-pixel frame: a
partner's page with a screenful of blank space under it. Sam chose on 2026-12-06 to fix it before
committing the report.

**Why.** `embed-frame.js` told the partner's page `document.documentElement.scrollHeight`. The
root element's scroll height is never less than the viewport, and inside a frame the viewport is
the frame. So the height it reported could only grow, and its `ResizeObserver`, on the root
element, didn't fire when the content shrank. Every page in the frame is a fresh load (the form
and the pager say `_self`), so every search or page told the frame at least its current height.

**The fix.** It reports the body's height: the larger of its `scrollHeight` and its box's height,
rounded up, and observes the body. The body has no margin and no height of its own (`app.css`), so
its height is the widget's, and its `scrollHeight` adds anything that overflows it. `embed.js` on
the partner's page is unchanged: it still checks the message came from that frame's own window and
origin, and keeps the height between 120 and 6,000 pixels. Partners don't need a new snippet.

**The test that would have caught it.** No test had framed a widget from another origin in a
browser: the widget tests read the page's headers and markup. `WidgetEmbedTests` (E2E, Chromium
and WebKit) does it now, with a partner's page served from a loopback port of its own:
- the partner's origin frames a free-only search widget, which shows its heading and results; the
  frame fits the widget's body to the pixel, taller than its first 600; a search inside the frame
  that finds nothing, and the frame fits again, under 600;
- an origin the widget doesn't list gets no widget, and the browser's refusal names
  `frame-ancestors`.

With the old script, both engines fail the first: "a frame of 5496 px for a widget of 339.8125 px".

The partner's page isn't answered by the browser itself (`RouteAsync`). Chromium counts a page it
was handed as public, and its local network access checks then refuse both `embed.js` and the
frame (`ERR_BLOCKED_BY_LOCAL_NETWORK_ACCESS_CHECKS`) before the site's policy is asked. The
refusal test would have passed for the wrong reason. The test's own server, a few lines over a
`TcpListener`, avoids that.

**Known gaps.**
- **Not tried over https.** The tests and the walk frame the widget from loopback http, which
  `WebOrigin` allows for that reason; a partner's real page and the county's site will both be
  https.

No catalogue or schema changes. Tests: `WidgetEmbedTests` (2 theories, 4 tests). The whole suite,
2028 tests, passed here.

### D202 — The consoles' tables, filter links and text boxes styled (**accepted 2026-12-06**)

The user guides' screenshots (2026-12-06) showed the provider console's applications queue and
attendance roster as a browser's bare tables, and the queue's status filters as a bulleted list.
Sam chose on 2026-12-06 to fix the console's styling.

**What was wrong.** `app.css` styles a table by its class, and only by its class. Of the website's
42 tables, 29 are `queue` and four more have classes the stylesheet rules (`staff`,
`import-report`, `hours`, `diff`). Nine weren't: `applications`, `roster`, `payments` and
`data-table` have classes it never named, and five had none (moderation history, closed barrier
reports, incidents, an organisation's clearances in review, and staff clearances). The queue's
filters are `<nav class="filters"><ul>`, and `.filters` is written for the filter forms: a flex row
of labels, which a list inside a `nav` doesn't use.

Looking at the roster also showed its reason box as a bare browser text box. A `.field` styled
its selects and its search and number boxes, but no other text box and no text area, so a form
with both had a styled select beside a bare text box. And the border it gave them,
`--bt-line`, is about 1.4:1 against the page, short of the 3:1 a control's edge needs
(WCAG 1.4.11). The editor's own controls already used `--bt-muted` (6.1:1).

**The fix.** In `app.css` only, besides a class on five tables:
- `applications`, `roster`, `payments` and `data-table` join the ruled-rows rule beside `staff`;
  the five tables with no class are `data-table`.
- `nav.filters ul` is a wrapping row with no bullets, and its current link is bold and not
  underlined, like the finder's list and map switch.
- A `.field`'s text boxes (no type, text, email, tel, url, date, time) and text areas get the rule
  its selects had, and so does the roster's mark select; the rule's border is `--bt-muted`.
  Every styled select and search box in a field now has a darker edge.

**The test that would have caught it.** `StylesheetTests` (architecture tests) reads the `.razor`
files and `app.css`: every `<table>` has a class that a `border-collapse` rule names; the filter
links' list has no bullets and marks the current one; and a field's text boxes are in its selects'
rule, with the muted border. Against the old stylesheet and markup all three fail.

**Known gaps.**
- **Only these.** Controls outside a `.field` and the editor (a few inline forms) are still the
  browser's own, and nothing checks them.
- **Two screenshots retaken.** The providers' guide's applications and roster pictures are new;
  the guides' other pictures were taken before the darker edges and still show the old ones.
  *Retaken 2026-12-07: the guides' other 21 website pictures on the same stack; seven changed
  (the listing editor, forms, reports and the dashboards, supply and need, and the audit log).*

No catalogue or schema changes. Tests: `StylesheetTests` (3). The whole suite, 2031 tests,
passed here.

### D203 — The audit log fits its page, and every table scrolls inside itself (**accepted 2026-12-07**)

Retaking the user guides' pictures after D202 showed the audit log's table wider than the page
(896 pixels in a 760-pixel window; the earlier picture was 907), so the whole page scrolled
sideways, and its filters as bare browser controls. Sam chose on 2026-12-07 to fix the page.

**What was wrong.**
- **The table.** 33 of the website's 42 tables are inside `.table-scroll`, which keeps a wide table
  from scrolling the page. Nine weren't: the audit log, closed barrier reports, API keys, incidents,
  the review queue's four, and the wording list. And the audit log's table couldn't fit its column:
  an email address and a request's path are each one long word, so the table was 729 pixels in a
  672-pixel column at any window width.
- **The filters.** The audit log's and the wording page's filter forms wrapped each control in its
  label. The other filter forms put each in a `.field`, which D202 styles; these two weren't, so
  their boxes were the browser's own.

**The fix.**
- The nine tables are inside `.table-scroll`.
- The audit log's who column and request paths may break anywhere (`overflow-wrap: anywhere`);
  the action's code already could. Its table now fits the column, 672 pixels, at 760 and 1,280
  pixels wide. At 375 it scrolls inside itself, and the page doesn't.
- The two filter forms put each control in a `.field` with a `<label for>`, like the rest.

**The tests.** `StylesheetTests` adds two: every `<table>` sits straight inside
`<div class="table-scroll">`, and no filter form has a `<label>` without `for`. Against the old
markup both fail.

**Known gaps.**
- **Nothing checks a table fits.** A table inside `.table-scroll` can still be wider than its
  column; it scrolls inside itself rather than pushing the page. Only a browser can measure that.

No catalogue or schema changes. Tests: `StylesheetTests` (5 now). The whole suite, 2033 tests,
passed here.

### D204 — No bare browser controls left on the website (**accepted 2026-12-07**)

D202 styled a `.field`'s controls and left the rest as a known gap. Sam chose on 2026-12-07 to
style them.

**Finding them.** A crawl of the compose stack in Edge, following every link, reached 93 page
shapes as an organisation's admin, 76 as the county's organiser and 53 pages as a parent. It looked
for a visible text box, select or text area without the field rule's look: a rounded edge and a
2.75rem height. It found five kinds:
- the home page's search box (`.home-search`);
- the address to add to a calendar, on searches, collections and a calendar widget
  (`.calendar-subscribe`);
- the incident form's three dates and times: inside a `.field`, but `datetime-local` wasn't in
  the field rule's list of types;
- a widget's snippet for the partner's page (`.widget-snippet`);
- a select beside its button, in a row (`.inline-actions`): a form's "Use it for" listing, and a
  member of staff's role.

The password boxes on the sign-in pages are in the editor's rule. The crawl didn't reach them, but
the markup shows it.

**The fix.** All five join the field rule, and so do `password`, `month` and `week` in a field. A
select in a row keeps its own width (`.inline-actions > select { width: auto }`) rather than taking
the whole line. The calendar address and the snippet keep their monospace type from their own
rules, which come later.

**The test.** `ControlStyleTests` (E2E, Chromium) runs the same check as the crawl in the browser:
on every public route, then on eleven pages of an organisation's console and ten of the
organiser's. Against the old stylesheet it fails on the home page, the searches, a collection and
the organiser's incidents.

**Known gaps.**
- **The test's seed has no second member of staff, no form used by a listing and no widget**, so
  the role select, the "Use it for" select and the snippet are covered by the crawl, not by the
  test. The organisation test passes on the old stylesheet.
- **Fieldsets** still have the browser's own border, as the announcement form and a member of
  staff's sites show.
- **The crawl changed the demo stack:** opening a conversation as the admin marked it read, and
  each page it opened is in the audit log.

No catalogue or schema changes. Tests: `ControlStyleTests` (27). The whole suite, 2060 tests,
passed here.

### D205 — Partners' API keys can run out (**accepted 2026-12-09**)

D149 left out expiry dates for partners' keys. Sam chose on 2026-12-09 to add them: an optional
last day set by the county, expired keys refused, the days left shown in the console, and the
county reminded before a key lapses.

**The day.** `platform.api_client.expires_on` is a `date`, the key's last day in the county's time,
or null for a key that doesn't run out. Keys already issued have none and keep working. A key works
through its last day and is refused from the next. (D158's agreements stop on their date; a key's
day is the last it works, so the console can say "Works until".) The county sets it when
it makes a key or under **Change**, and may move it, clear it, or leave a day already past as it
is. A new day must be today or later and at most three years away (`api_client.expires`). A key
that ran out works again with a later day, or none, and keeps its secret; rotating it doesn't
change the day. The day is in the audit detail of `created` and `changed` (`expires_on`).

**Refused.** The API's key middleware checks the day after the secret's hash. So only a caller
holding the whole key learns it ran out: 401 `api_client.expired`, with the day in `date`. A wrong
secret is still `api_client.invalid`. The refusal is counted on the traffic page under the client,
like a scope or origin refusal. A client's row stays cached for 30 seconds (D149), so a key runs
out within that of midnight. Saving a new day through the API host forgets the cache, as other
changes do. A widget (D150) whose key has run out is no longer shown, since its client isn't live
(`ApiClientSummary.IsLive` now also needs the key not run out). The console's widget form offers
only live keys.

**The console.** A **Works until** column shows the last day and the days left ("9 days left",
"Its last day is today"), "Ran out after …", or "No end date". The state reads **Run out** once
it has. Each live key's card shows the same.

**The reminder.** `integration.api_key_expiry` runs at twenty past midnight in the county's time,
booked per tenant when the worker starts and each night after, like D158's sweep. It tells each
holder of `api_clients.manage` of every key that's on (enabled and not revoked) whose last day is
within 14 days, today included, and of every one that ran out in the last 7 days. Each is told once
per key, last day and notice, so a later day brings a new reminder. The notification kind is
`api_key_expiry`, with keys `notify.apikey.expiring` and `notify.apikey.lapsed`, and it links to
`/organiser/api-clients`. Nothing is switched off: the refusal is where the key is checked. A key
run out for more than a week isn't news, and a worker down for longer than that misses telling of
it.

**Migration `0013-api-key-expiry`** adds the column and the notification kind to
`ck_notification_kind`.

**Tests.**
- `ApiKeyExpiryTests` (integration): the sweep over eight keys (due soon, last day today, ran out
  three days ago, far off, long gone, disabled, revoked, no day). Two organisers are told of three,
  once across two nights; nobody else is told. The next night is booked once. A key is live through
  its last day and not after. Also the permission name, the last-day rule, and the next run.
- `ApiClientApiTests`: a key works on its last day; it's refused a day on, with the day, and a
  wrong secret is still invalid; it works again with a later day or none. The day is audited, and
  past or too-far days are refused.
- `ApiClientsConsoleTests`: the console refuses a past day, keeps a good one, and shows the days
  left.

**Known gaps.**
- **The reminder is a notification only.** An organiser gets it by email only if they chose
  emails for notifications (D190, D195). Nothing emails the partner's contact.
- **The partner learns it ran out only when a call is refused.** The API sends no warning header
  before the day.
- **Translations are machine drafts**, as for the rest of `apiclients.` (Q13).

Tests: `ApiKeyExpiryTests` (7), one new in `ApiClientApiTests`, and `ApiClientsConsoleTests`
extended. The whole suite, 2068 tests, passed here.

### D206 — A partner hears before its key runs out (**accepted 2026-12-15**)

D205 told only the county, and left two gaps: nothing emailed the partner, and the API gave no
warning before refusing a key. Sam chose on 2026-12-13 to close both.

**The email.** The night's `integration.api_key_expiry` sweep, for each key it tells the county
of, also books `platform.api_key_expiry_mail` if the key has a contact address (D149's
`contact_email`). The worker sends it: two weeks before the last day ("Your API key for … stops
after …") and once it has run out ("… has stopped"). It names the key and its public client id,
never its secret; gives the last day; says to ask the county for a later day, with the key kept;
and says why they got it (they're the key's contact). It's worded in the county's language, since a
partner's own isn't kept, and every value is encoded. Nothing links to the console: a partner has
no sign-in there.

**Once for each last day.** A job's unique key only dedupes jobs still waiting, so the key's row
records what was sent: `contact_warned_for` and `contact_lapsed_for`, the last day each notice was
about. The worker reads the letter just before sending and sends nothing if the key is off,
revoked, has no contact, has a different last day now, the notice no longer fits the day, or the
contact was told. It marks the row after the mail server accepts. A refused send is retried by
the job, since a missed warning means calls refused without notice. A send that's accepted but
not marked (the worker stops between the two) sends again: twice is better than never. A later
last day is a new warning, as for the county.

**The header.** From 14 days before its last day, today included, each answer to a call with the
key carries `Sunset` (RFC 8594): the start of the day after the last, in the county's zone, as an
HTTP date. A refused call (`api_client.expired`) doesn't carry it: the problem has the day.
`ApiClients.StopsAt` works out the moment; a day whose midnight a clock change skips starts at the
first moment after.

**Migration `0014-api-key-contact`** adds the two columns.

**Strings.** `email.api_key.*` in six languages, listed in each catalogue's `@@drafts` with the
other emails for counsel's review. The console's hint now says the contact is reminded too.

**Tests.**
- `ApiKeyExpiryTests` (integration): over four keys (due soon, ran out, no contact, disabled) and
  three nights, the two with contacts are emailed once each, with the key's name and client id
  encoded and no raw string keys; the marks hold the days; a new last day sends a new warning.
  The letter answers nothing for an old day, a notice that doesn't fit, or a contact told already.
  Also the moment a key stops.
- `ApiClientApiTests`: no `Sunset` far off; on the last day it's the start of the next day in the
  county's zone.

**Known gaps.**
- **The county's language, not the partner's.**
- **No email if the worker is down** for longer than D205's week; the header still warns.
- **Translations are machine drafts** (Q13).

Tests: `ApiKeyExpiryTests` (9), `ApiClientApiTests` extended. The whole suite, 2070 tests,
passed here.

## Open questions

**Q1 — Which New York county?** You chose "a New York county" without naming
it. Nothing is blocked: the prompt asks for a fictional seed region, and I
will seed **Kettle County, NY** (fictional — 11 municipalities, 4 school
districts, 18 neighbourhoods, 1 transit agency). The real county only
affects production tenant configuration: boundary import source, GTFS feed,
ACS vintage and the neighbourhood vocabulary. Name it when convenient.

**Q2 — Is `ny-ed-law-2d` the right privacy pack, and is a district
integration actually in scope for launch?** The pack is built and selectable.
But Part 121 obligations (parents' bill of rights, 7-day breach notification,
annual training records, DPA before connection) attach meaningfully once
district data flows. If no district integration is planned for year one, I
would keep the pack active for the encryption and notification requirements
and leave `district_connection` disabled — which is already the default.
*Answered 2026-12-02: build it, keep it off. The pack stays `ny-ed-law-2d`. D158 records
connections behind the county's switch, off by default; nothing is read from a district until
a signed agreement and the sync exist.*

**Q3 — Verifiable parental consent method.** COPPA permits several. The
schema supports email-plus, payment-card verification, government-ID match,
signed-form review and video-call review. Email-plus is cheapest and weakest;
card verification costs a small charge and excludes unbanked families;
ID match costs a vendor and excludes undocumented families. My recommendation
is **email-plus as default, with organiser-attested signed-form review as the
in-person fallback at enrollment** — which also fits how families actually
reach these programs. Confirm, or name a vendor.
*Answered 2026-10-19: as recommended. Email-plus is the default, and an organiser-attested signed
form reviewed in person at enrollment is the fallback.*

**Q4 — Retention defaults.** I need numbers, or I will seed these and you can
change them per tenant: attendance 400 days; applications 3 years (funder
audit); community posts 2 years; messages 2 years; media 2 years after the
owning record; search logs 90 days; audit 7 years; learner portfolio
indefinite (owned by the young person, deleted on request); field
observations indefinite (they are public-asset data); survey responses 5
years.
*Answered 2026-12-04: as proposed, except attendance at 3 years for federal grant records (2 CFR
200.334); processed outbox rows and finished jobs 30 days; the erasure ledger 30 days longer than
the backups. D176 seeds the periods for every tenant and prunes the search log and deliveries;
the record classes follow.*

**Q5 — Deletion versus audit.** A youth exercises deletion. I propose: erase
the record, pseudonymise `subject_ids` in the audit log, keep the audit entry.
The alternative (erase the audit entries too) destroys the thing that
protects them. Your counsel's call, and it changes the deletion job.
*Answered 2026-12-03: pseudonymise, keep. Erase the record; keep the audit entry with the person's
id pseudonymised. D163 builds copies and corrections; D164 builds deletion.*

**Q6 — Payment provider.** `IPaymentGateway` abstracts it, and the schema
holds no card data either way. Stripe is the default assumption. Confirm, or
name one, because sliding-scale behaviour and refund semantics differ enough
to matter in M3.

*Until then (2026-10-21):* D55 built everything that doesn't depend on the
provider. The manual gateway records payments an organisation takes itself.
The provider gateway and webhooks (D56) wait on this answer.
*Answered 2026-10-21: Stripe. D56 builds its gateway and webhooks; the manual gateway stays for
deployments without Stripe's secrets.*

**Q7 — Geocoding and map tiles.** Default is MapLibre + OpenStreetMap as the
prompt specifies. For *geocoding* I need to pick: self-hosted Nominatim or
Pelias (no third party sees a family's address, but it is infrastructure you
operate), or a hosted geocoder (easier, but a family's typed address reaches
a vendor). Given D8 I lean self-hosted Nominatim in the compose stack.
Confirm, since it changes the deployment footprint.

*Until then (2026-10-17):* a site made in the provider console is placed at its
neighbourhood's centre with `geocode_accuracy = 'locality'`. It appears in neighbourhood and
map results, but distance search skips it: locality accuracy is not used for distance, and
the finder now enforces that. Seeded sites keep their exact places.
*Answered 2026-12-04: self-hosted Nominatim. D183 builds it: sites are found by a background job,
and the finder and the public API search near an address geocoded in the request and kept nowhere.*

**Q8 — Content screening provider.** "Automated screening for personal
information and abuse before posting" needs an implementation.
`IScreeningService` is the seam. Options: a hosted moderation API (quality,
but youth-authored text leaves the perimeter), or a local model plus
regex/NER for PII (nothing leaves, weaker on abuse detection). I lean local
PII detection always, plus a hosted abuse classifier behind a tenant feature
flag that is **off** until a DPA exists. Your call.

*Answered in part (2026-11-27, D117):* local PII detection is built and always on for what young
people write. The hosted abuse classifier, and who provides it, is still open.

**Q9 — SMS provider and A2P registration.** US A2P 10DLC registration takes
weeks and requires a brand and campaign. If SMS is in scope for M3 this needs
starting now. Confirm whether SMS ships in M3 or slips to M8.

*Answered in part (2026-12-05, D188):* Twilio, for reminders, behind the county's switch. The
A2P 10DLC brand and campaign are the county's to register before the switch goes on.

**Q10 — Who are the three concrete reporting consumers?** "Reports for the
provider and for its funders" is the vaguest requirement in the prompt and
reporting is where scope goes to die. Name three real reports — ideally actual
funder templates — and I will build those and a generic builder, rather than
guessing at a universal one.

*Until then (2026-10-21):* D57 built the provider reports docs/plan/09 names (roster,
attendance, participation) with small counts hidden. The funder packet waits on this answer.

**Q11 — Docker.** Not installed on this machine, and neither is `psql`. That
blocks Testcontainers, the local PostGIS stack, and the real `EXPLAIN` output
you asked for. Docker Desktop, OrbStack or Colima — your preference. This is
the only true blocker to starting M1.
*Answered 2026-10-18: Docker Desktop, on the Windows machine. The compose gate runs there (D29).*

**Q12 — Do you want EF migrations or SQL-first?** You asked for "migrations
reviewed as SQL". Two ways: (a) EF Core migrations as the source of truth,
with `dotnet ef migrations script` committed alongside and CI asserting the
generated SQL matches, or (b) hand-written SQL as the source of truth with
`dotnet ef dbcontext scaffold`-verified models and a CI drift check. The DDL
in `db/schema/` is written for (b) and uses several things EF cannot express
cleanly — partial indexes with `coalesce`, `UNIQUE NULLS NOT DISTINCT`,
generated columns, constraint triggers, RLS policies, partitioning. I lean
**(b)**: SQL-first, EF models mapped to it, CI failing on drift in either
direction. As a DBA you may have a strong view.

*Implemented (approved with the plan).* `SchemaDriftTests` compares every table a
module context maps against the live schema: a mapped column the database lacks, a
database column the model leaves unmapped, a type difference, or a nullability
difference. Its first run found 75 differences across three contexts that had never
touched a database. 72 came from one convention (strings mapped to `varchar(4000)`;
the schema is `text`), one was a real runtime bug (`youth_capability.is_under_13`,
which the naming convention wrote as `is_under13`), and two were spelling. All four
module contexts now match exactly. Tables no context maps yet are not checked;
a table that is mapped must be mapped completely.

*Upgrades (D171):* a database that holds data is brought up to date by numbered migrations in
`db/migrations`, from a baseline frozen at D170. `MigrationTests` proves they build what
`db/schema` builds.

**Q13 — Who reviews the translations?** All five non-English catalogues (about 560 strings
each) were drafted by machine on 2026-10-17. Their files say so (`@@review`), and the pages
are fully wired. Machine drafts are not fit to launch for a youth audience:
- Haitian Creole and Bengali are the weakest.
- The legal and safety copy that comes in M2 must not ship unreviewed in any language.

I propose that native-speaker review of each locale is a launch gate, tracked by the
`@@review` line. Does the county have translators, or should we budget for a vendor? The
listing content (D6) is a separate question: providers write it, and machine translations are
already marked as such on the page.

