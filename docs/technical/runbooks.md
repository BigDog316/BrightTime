# Runbooks

The four runbooks M8 asks for ([plan/09](../plan/09-milestones.md)): responding to an incident,
telling districts and families of a breach within Part 121's seven days, answering requests about
a person's data, and bringing a new tenant on. Each one says who acts, in what order, and with what
the system already provides. The steps it leaves to people are marked as such.

Who's who here:
- **Operator:** whoever runs the hosts, the database and the keys.
- **County organiser:** a network organiser. Platform admins hold the same incident and request
  permissions.
- **Keeper:** anyone holding `incident.manage`. That is network organisers and platform admins (D165).

## 1. Responding to an incident

An incident is anything that may have exposed, changed or lost data, or that stops the service.
Examples: a leaked key, a host or account someone else got into, a misdirected export, a vendor's
compromise, or an upload that got past the scanner.

**First hour: contain.** Use the smallest switch that stops it. Each of these exists today:

| What's exposed | Switch | Where |
|---|---|---|
| A partner's API key | Revoke it | `/organiser/api-clients` (D149) |
| A district connection or its sync | Switch the connection off, or the county's switch (which switches all of them off) | `/organiser/districts` (D158). Switching off doesn't purge; purging is separate (D161) |
| School sign-in | The county's school sign-in switch | `/organiser/districts` (D162) |
| An adult's account | Suspend it | `/organiser/moderation/history` (D119) |
| Something written or uploaded | Remove it | `/organiser/moderation` (D114 to D116, D121, D127) |
| A data key, signing key or any other secret | Rotate it | [operations.md → Keys](operations.md#keys) |
| A whole host | Stop it. The worker can stop without losing jobs: they wait in `platform.job` | Compose or the orchestrator |

**Keep the evidence.** `platform.audit_event` is append-only, and nothing in the application can
change it (D164 lets only the worker pseudonymise a deleted person's id). Before changing anything
else:
- take a base backup ([operations.md → Backups](operations.md#backups-and-restores));
- copy the hosts' logs for the period.

Never restore over the live database to "undo" an incident. Restore into a clean server, as the
drill does, and compare.

**Decide whether it's a breach.** If personal data may have been seen, taken, changed or lost by
someone not allowed to, treat it as a breach and **open it in the register now** (runbook 2).
The clock runs from when it was discovered, not from when that's decided. An incident that turns
out to involve no personal data can be closed with that as its outcome.

**Recover, then review.**
- Bring switches back on one at a time. A district connection needs a second organiser to switch
  it on again (D158).
- Write down what happened, how it was found, and what changes. The incident's outcome note
  holds the summary.

## 2. Breach notification (Part 121)

Under the `ny-ed-law-2d` pack, each district whose students' data is involved is to be told
**within seven calendar days of discovery**. The register at **`/organiser/incidents`** (D165)
keeps that clock and shows anything late. A tenant on another pack gets 30 days. That default is
not a statement of any other law: check it with counsel for any tenant outside New York.

**Before anything happens:** every district connection needs a privacy contact, a name and an
email at the district. A connection can't be switched on without one. A connection made before
D165 shows that it needs one on `/organiser/districts`. Adding or changing only the contact
doesn't switch a connection off.

**Day 0: open it.** Choose **Record an incident** and fill in:
- the title;
- what's known so far;
- when it was discovered, in the county's time;
- when it happened, if known;
- the kinds of data involved;
- the districts whose students' data is involved.

A district without a privacy contact can't be chosen until its connection has one. The deadline
is the moment of discovery plus seven days, and it's fixed when the incident is opened. Discovery
can later be moved earlier, never later.

**Day 0 to 6: tell the districts.**
1. One keeper drafts the districts' notice. Say:
   - what happened;
   - what data was involved;
   - what's been done;
   - whom at the county to call.

   The email adds the incident's title, when it was discovered, when it happened, the kinds of
   data and the agreement's name.
2. **A different keeper approves it.** Approving sends it: an email to each district on the
   incident not yet told, at its privacy contact. Each district is marked told when its email is
   sent. A refused send is tried again by the worker.
3. A district told another way (a call, a letter) is marked **Told another way**, with how,
   when and whom. Do that too if the email can't get through.
4. A district added later is told by approving a new districts' notice. Only the districts not
   yet told get it.

Every keeper is sent a reminder the day before the deadline, and another at the deadline if any
district is still untold. The register marks the incident late, and so does each district told
after the deadline or still untold past it.

**Then: tell families, once the county has approved the wording.** Draft a families' notice and
choose who gets it:
- the families of the involved districts' students: the young people the OneRoster sync matched
  and the county still remembers (D160). Once a connection's data has been purged (D161) this
  finds nobody, so use another choice;
- the families of chosen organisations: households with an application or enrolment there, or
  that shared their profile with one;
- everyone with an account.

A different keeper approves it. Each person gets it in the app (**Account → Notices about your
data**, and a notification), and adults also by email.

**What the register doesn't do.**
- Under Part 121 the districts then have duties of their own, including reporting to the State
  Education Department and telling parents. The county's notice to families doesn't replace
  them. Counsel should confirm the county's role (contractor or educational agency) for each
  agreement.
- It doesn't decide whether something is a breach: people do.

**Close it** once every district on it has been told, with what came of it. The audit log holds
every step (`integration.incident.*`).

## 3. Requests about a person's data (D163, D164)

**A copy.** People get their own in the app, at once, with no one at the county involved:
**Account → Your data**.
- A guardian can get one for a verified child profile not yet claimed by the young person.
- The zip is kept for 7 days.
- One copy a day.

**A correction** comes to `/organiser/subject-requests` and is due in 30 days. A holder of
`subject_request.fulfil` (network organisers and platform admins) answers it, but never one they
asked for themselves:
- **Corrected**, after making the change where it belongs (the household, the profile, the
  organisation's record);
- **Not corrected**, with the reason, in words the person will read.

Anything held past its due date is marked late.

**A deletion** is asked for in the app or on the website's `/account/delete` page (D167), the
page both app stores link to. It takes effect 14 days after it's asked for. Nothing needs answering, but watch
`/organiser/subject-requests` for deletions marked late because something holds them:

| Hold | What lifts it |
|---|---|
| `safety` | The moderation matter ends: the report is closed, the hold released or removed, the mute or suspension lifted |
| `household` | Nobody else in the household is enrolled or waiting |
| `child_profiles` | The child's profile is deleted, or another guardian is verified |
| `organisation` | Someone else becomes the organisation's owner or admin |

The worker looks again every day.

**A request that comes by email, letter or phone.** There's no console tool to file one for
someone.
1. Confirm who they are the way the county already does.
2. Help them sign in and ask in the app.
3. If they can't, record the request and its date outside the system, and do it by hand within
   the same 30 days.

**After restoring a backup:** the restored database holds again everyone deleted since the backup
was taken. Before letting anyone use it, find the deletions completed after the backup's time:

```sql
select id, subject_user_id, closed_at from identity.subject_request
 where kind = 'delete' and state = 'completed' and closed_at > '<backup time>';
```

Erase each of them again. There's no command for this yet ([Not yet in place](operations.md#not-yet-in-place)).

## 4. Bringing a new tenant on

There's no provisioning screen yet. A tenant is a set of rows, written as the seed writes Kettle's
(`src/BrightTime.Seed`). An operator does this with `brighttime_migrator`.

1. **Hosts and keys** per [operations.md → Deploying](operations.md#deploying) and the
   [production checklist](configuration.md#a-production-checklist). Data keys are per tenant but
   derived from the master keys, so a new tenant needs no new key. The site's CLR signing key, if
   CLRs are used, is `clr-issuer-{tenantId:N}` (or `default`).
2. **`platform.tenant`:**
   - `status = 'provisioning'`;
   - the IANA `timezone`;
   - `default_locale`;
   - `min_cell_size` (5 or more);
   - `student_privacy_pack`: `ny-ed-law-2d` for a New York county. It sets the breach clock
     (above) and the consent copy, and gives the site the parents' bill of rights (D168);
   - `privacy_contact_email` and `data_location` (for example `the United States`), which the
     privacy notice and the bill of rights show (D168). An existing database gets the columns
     with `alter table platform.tenant add column privacy_contact_email text, add column
     data_location text` plus the two checks from `10-platform.sql`, then an `update`.
3. **`platform.tenant_domain`**, one marked primary: the tenant's address in every link and
   email. Also **`platform.tenant_locale`** for each language offered.
4. **Geography and words:**
   - neighbourhoods, school districts and schools;
   - the taxonomy, as Kettle's (`KettleGeography`, `KettleTaxonomy`).

   Census bands and the transit timetable are loaded later in the console (D141, D142).
5. **Roles:** `identity.app_role` and `identity.app_role_claim`, one role for each in
   `BrightTimeRoles`, with its permissions, as `SeedWriter` writes them. Permissions are read from
   these rows. So when a release adds a permission, as D165 adds `incident.manage` and D169
   `accessibility.respond`, every existing tenant's roles need the new claim.
6. **The first organisers:** at least **two** network organisers. Several things need a second
   person:
   - switching a district connection on;
   - approving a breach notice;
   - approving a research export;
   - answering a correction someone else asked for.

   Make their accounts, then send each a password reset.
7. **Switches** (`platform.feature_flag`) start off: district connections, school sign-in.
   Leave them off until there's a signed agreement and a privacy contact for each district.
8. **Go live:**
   - set `status = 'active'`;
   - restart the worker. It books each tenant's nightly jobs at start: agreements, clearances,
     the rollup, supply, re-encryption. A tenant counts once it has a domain.
9. **Check:**
   - the site answers on its domain;
   - an organiser can sign in and reach `/organiser/incidents` and `/organiser/districts`;
   - `/health/ready` is green;
   - the next morning, the worker's log shows the tenant's nightly jobs ran.
