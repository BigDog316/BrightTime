# M6 report: the mentor workforce and the gig board

The end-of-milestone report that [plan/09](plan/09-milestones.md) promises.
Written 2026-11-29. M6 ran from 2026-11-28 to 2026-11-29 in eight slices, D129 to D136:
- the people first: mentors (D129) and the county's training (D130);
- then the work: the gig board (D131), assignments behind clearance and training (D132), and hours
  (D133);
- then the curriculum library (D134), training badges (D135), and the notices the earlier slices
  left out (D136).

The user guides and technical documentation were updated alongside each slice.

**Not yet signed off.** Both acceptance criteria are met and tested, within the limits each row
states. The main thing to weigh before signing off is what *youth-facing access* covers today. An
active assignment is all a mentor has: no permission of theirs reaches a named young person's
record yet, so a suspended assignment is the whole of losing access (D132). Open beyond that is a
decision (Q10, reporting hours to funders), mentor feedback carried from M5, and work for later.
The sections below give the detail.

## Acceptance

| Criterion | Status | Kept true by |
|---|---|---|
| An assignment cannot go active without both verification timestamps | Met. The database refuses it (`ck_gig_assignment_gates`: an `active` assignment has `clearance_verified_at` and `training_verified_at`). **Starting** checks both gates first. The mentor must hold a current clearance of every kind the county requires, recorded by the gig's organisation or for the whole county, and the gig's courses with the county's blocking mentor courses. Both times are then stamped, and resuming a suspended one checks and stamps them again (D132). One assignment per accepted offer (`ux_gig_assignment_application`) | `GigAssignmentsTests` (the schema refusing an active row without both times, then starting behind both gates), `GigAssignmentApiTests` |
| A mentor whose clearance expires overnight loses youth-facing access by morning without manual intervention | Met, for the access mentors have. The worker's assignment sweep runs at 00:15 in the county's time and checks every active assignment's gates again, as starting does. It judges clearances and courses by their dates, so it doesn't wait for the 06:00 clearance sweep. A failing gate suspends the assignment with which gate failed, audited, and tells the mentor and the organisation's owners and admins (D132). A suspended assignment takes no hours (D133). **The limit:** a clearance changed during the day (recorded as not cleared, say) is caught by the next night's sweep, not at once; starting and resuming always check afresh. And mentors don't yet see named young people: `youth_access_grant`'s `gig_assignment` basis waits for gigs tied to a listing | `GigAssignmentsTests` (a clearance that ran out yesterday, suspended by the sweep with nobody acting; the sweep's time in the county's zone), `GigHoursTests` (a suspended assignment takes no hours) |

## plan/09's M6 scope

| Scope | Status |
|---|---|
| Mentor profiles, availability | Built (D129): organisations make mentors, as they make staff; the mentor writes one profile county-wide |
| Searchability gated on clearance currency | Built (D129): search finds only listed mentors with every clearance the county requires current, and one whose clearance lapses drops out by itself |
| Training catalogue, units, completion, expiry | Built (D130): the county writes courses unit by unit; adults mark units done; a completion counts for the course's months, or for good, and starts again once it runs out |
| Training credentials | Built (D135): a course can award the county's Open Badge (OB 3.0 and 2.0), expiring with the completion. **A printable certificate isn't** |
| Blocking training requirements per role | Built (D130): required of mentors, staff or organisations' admins, blocking or advised, with a grace. The gig board and assignments refuse a mentor without the blocking ones (D131, D132) |
| Curriculum library with organiser vetting and provider adoption | Built (D134): organisations write and submit, the county vets, staff adopt for the organisation or a listing, whose public page names it |
| Gig board: posting, matching with an explainable score | Built (D131): a match out of 100, with each part explained and missing clearances and courses flagged |
| Applications, decisions | Built (D131): apply, shortlist, offer, decline, accept, which fills an opening |
| Assignment gated on clearance + training | Built (D132) |
| Hours logging and approval | Built (D133): the mentor logs, staff approve or reject with a reason, never their own; totals on both sides |

## What was built

**Mentors** (D129):
- **Making one:** an organisation's admins make someone a mentor on the staff page.
- **Their profile:** the mentor writes it once, county-wide: what they offer, the languages they
  speak, where they live and whether they'll meet online, the hours a week they want, and when
  they're free. They list it when they're ready.
- **Search:** organisations' staff (`mentors.search`) find listed mentors who are cleared, by skill,
  day and neighbourhood. Each shows whether their training is current (D130), and the county's
  badges they hold (D135).

**Training** (D130, D135, D136), at `/organiser/training` for network organisers
(`courses.author`) and `/training` for any adult with a role at an organisation:
- **Courses:** the county writes them, up to ten units each, as text, a link or both. Publishing
  fixes the units, since progress is kept against them.
- **Requirements:** courses are required of mentors, staff or organisations' admins, each with a
  grace in days.
- **Taking a course:** adults read each unit and mark it done. A young person is refused.
- **The badge:** a published course can award the county's Open Badge, signed on the worker by the
  county's issuer. It goes to everyone whose completion still counts when it starts, and to everyone
  who completes it after. Anyone can check one at its link.
- **Reminders:** the adult hears 30 days before a completion runs out and when it has, in the inbox
  and by email.

**The gig board** (D131, D132, D133):
- **Gigs:** an organisation's admins post one (`gigs.post`), volunteer, paid by the hour, a stipend
  or course credit, with the skills, clearances and courses it needs.
- **Applying:** mentors (`gigs.apply`) see open gigs, the best match for them first, with the score
  explained, and apply with a note.
- **Deciding:** programme staff and admins (`gigs.decide`) shortlist, offer or decline. A mentor
  accepting an offer fills an opening.
- **Assignments:** staff start an accepted offer behind both gates. The nightly sweep suspends one
  whose gate no longer holds; staff resume it once both hold, and end it as completed or early.
- **Hours:** the mentor logs hours on the gig's page, from the start to today and for 14 days after
  the end, never while suspended. Staff with `hours.approve` approve them, all at once or one by
  one, or reject one with a reason, never their own. On Mondays they hear of hours that have
  waited three days or more (D136).

**The curriculum library** (D134, D136):
- **Writing:** an organisation's admins (`curriculum.submit`) write a curriculum session by session,
  with `https` links to its resources, and submit it. The county's organisers are told at once
  (D136).
- **Vetting:** the organisers (`curriculum.vet`) vet it into the library, ask for changes, or reject
  it, never one from their own organisation. Vetted, it's fixed; archiving takes it out.
- **Adopting:** staff and mentors read the library at `/curriculum`, and programme staff and admins
  (`curriculum.adopt`) adopt one for the organisation or a listing.

**API:** every M6 flow is in the API too ([technical/api.md](technical/api.md)). The exceptions are
writing courses and the county's own curricula, which are the console's.

## How to run it

```bash
docker compose -f deploy/compose.yml down -v
```

```bash
docker compose -f deploy/compose.yml up --build
```

Rebuild the volume: M6 changed the schema (below). The worker runs three daily jobs that M6's
people depend on, all in the county's time: Workforce's assignment sweep at 00:15, Directory's
clearance sweep at 06:00 (D98), and Workforce's notice sweep at 06:30.
- Sign in at `/dev/sign-in`:
  - as `organiser@kettle.example.org` for **Training courses** and **Curriculum vetting**;
  - as an organisation's admin for its **Staff** (to make a mentor), **Gigs**, **Hours** and
    **Curriculum**.
- **No mentor is seeded.** To see the gig board as a mentor, make one on an organisation's staff
  page, record their clearances there, and sign in as them.

**Not run by hand for M6:** the compose stack, and the worker's jobs on a real schedule. Each job is
tested by running it directly, against the database, with the real logins: `GigAssignmentsTests`,
`WorkforceNoticeSweepTests` and `CourseBadgeTests`. A real worker processing the badge message is
only checked for playlist badges.

## Test results

1,477 tests, all passing against PostgreSQL 18.6 + PostGIS 3.6.4, in 1,039 test methods:

| Project | Methods | | Project | Methods |
|---|---:|---|---|---:|
| Web | 246 | | Directory module | 44 |
| Opportunities module | 188 | | Identity module | 42 |
| API | 128 | | SharedKernel | 39 |
| Integration | 118 | | Localisation | 20 |
| Ui.Shared | 117 | | Seed | 18 |
| Infrastructure | 45 | | Platform module | 13 |
| E2E (Playwright, axe) | 11 | | Architecture | 10 |

Each M6 slice's flow runs end to end as the real logins, with row-level security in force:
- `MentorsTests`, `TrainingTests`, `GigsTests`, `GigAssignmentsTests` and `GigHoursTests`;
- `CurriculumTests`, `CourseBadgeTests` and `WorkforceNoticeSweepTests`;
- their API counterparts: `MentorApiTests`, `TrainingApiTests`, `GigApiTests`,
  `GigAssignmentApiTests`, `GigHoursApiTests`, `CurriculumApiTests` and `CourseBadgeApiTests`.

One run during M6 failed once and passed on rerun: `AttendanceApiTests` in D133's full run, during
the New York evening, when the database's UTC date is already tomorrow. It hasn't failed since;
it may still be a date edge in that test.

Found by tests and runs, not by reading:
- **The match and the start judged clearance differently** (found in D132). D131's match counted a
  clearance recorded at any of the mentor's organisations, so a mentor could be shown cleared and
  then refused at the start. *Cleared* now means for the gig's organisation everywhere.
- **The county issuer's public documents answered not found** (found in D135). Its OB 2.0 profile
  and revocation list only looked up organisations' issuers. Its OB 2.0 assertions and badge
  classes pointed at an empty id. All four now answer at the tenant's id, which the CLR exports of
  D68 also needed.

## Schema changes during M6

The DDL stayed the source of truth:
- **`workforce.mentor_profile`** `display_name`, with `ck_mentor_named` and `ck_mentor_text` (D129).
- **`workforce.course`** `updated_at`, `published_at` and checks on its text, numbers and units
  (D130); `badge_class_id`, now used (D135).
- **`workforce.course_enrollment`** `expiry_notice_for` and `expiry_notice` (D136).
  `badge_assertion_id` was dropped: Learning keeps the link instead (D135).
- **`workforce.gig`** and **`gig_application`**: `updated_at`, with text, hours, money and score
  checks (D131).
- **`workforce.gig_assignment`**: who started and ended it, suspension and end details, and
  `ux_gig_assignment_application` (D132).
- **`workforce.hours_log`**: rejection, `updated_at`, text and decision checks, and one entry per
  day and activity (D133).
- **`workforce.curriculum`**, **`curriculum_session`**, **`curriculum_resource`** and
  **`curriculum_adoption`**: review fields, text, licence, link and count checks, and indexes
  (D134).
- **`learning.badge_assertion.source_course_enrollment_id`** (D135).
- **`ck_notification_kind`** gains `curriculum_decision` (D134), `curriculum_submitted`,
  `training_expiring` and `hours_waiting` (D136).

**Two new edges between modules:**
- Workforce reads Opportunities' contracts, to check a listing is an organisation's own (D134).
- Learning reads Workforce's, for the badge message (D135).

## Known gaps

From M6's scope and M5's:
- **Mentors seeing named young people:** `youth_access_grant`'s `gig_assignment` basis is unused,
  and gigs aren't tied to a listing or site yet (the columns are kept).
- **Mentor feedback on challenges**, which M5 left for M6: staff give feedback today.
- **A printable training certificate** (`certificate_media_id` is kept).

Left for later, by decision:
- **Mentors:** pictures; travel distance in search; applying county-wide; the county reviewing or
  suspending profiles.
- **Training:** courses written by organisations; quizzes; requirements of field collectors and
  kiosk operators; revoking an adult's training badge; training badges on the app's screens (the
  API has them).
- **Gigs and assignments:** distance search; per-gig clearances beyond the county's; 16- and
  17-year-old mentors; a mentor stepping down themselves; assignments ending on the gig's end date
  by themselves.
- **Hours:** turning a paid gig's hours into pay; exporting them; logging tied to current mentor
  status rather than the assignment.
- **The curriculum library:**
  - file uploads; subjects;
  - an organiser taking one into review; withdrawing a submission;
  - new versions of a vetted curriculum;
  - the curriculum on the app's listing screen and the public listing API.
- **Notices:** a digest of curricula waiting. The new kinds can't yet be switched off in
  notification settings.

## Decisions needed

| | Question | Needed by |
|---|---|---|
| Q10 | The three concrete reporting consumers, which decides whether approved hours go to funders and in what shape | Hours in funder reports |
| — | When mentors see named young people: gigs tied to a listing, and what an assignment grants (`youth_access_grant`) | Mentors working inside a programme's records |
| — | Whether one organiser may write and vet a county curriculum alone (D134 allows it) | Launch |
| — | Keeping an adult's preferred language, so training and clearance emails reach them in it (D136, D98) | Launch |
| Q13 | Who reviews the translations (M6's new strings are machine drafts in `@@drafts`) | Launch |
| — | Carried: Q8 and T19 from M5, and a public host for the OB 3.0 validator check from M4 | Signing off M4 and M5 |
