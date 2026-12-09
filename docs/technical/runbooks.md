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

**After restoring a backup** (D173): the restored database holds again everyone deleted since
the moment it was restored to, and its own record of those deletions is rolled back too. The
erasure ledger, kept off the host, still has them. Before anyone can use the restored database:
1. Restore the ledger folder's latest copy to where the worker reads it.
2. Run `BrightTime.Jobs replay-erasures` with the worker's configuration. It books each deletion
   the database doesn't have as completed, and says how many.
3. Start the worker. It erases them as it did the first time.
4. Then start the web and API hosts.

See [operations.md → Backups and restores](operations.md#backups-and-restores).

## 4. Bringing a new tenant on

`BrightTime.Provision` does it from one file (D172). An operator runs it with a connection that
bypasses row-level security: a superuser, or a login with `Options=-c role=brighttime_migrator`.

1. **Hosts and keys** per [operations.md → Deploying](operations.md#deploying) and the
   [production checklist](configuration.md#a-production-checklist). Data keys are per tenant but
   derived from the master keys, so a new tenant needs no new key. The site's CLR signing key, if
   CLRs are used, is `clr-issuer-{tenantId:N}` (or `default`).
2. **Write the tenant file**, starting from `deploy/tenant-file.example.json`:
   - the IANA `timezone`, the `defaultLocale` and the `locales` offered;
   - `minCellSize` (5 or more);
   - `distanceUnit`: `mi`, the default, or `km`: how a search's radius and each result's
     distance read to families (D185);
   - `studentPrivacyPack`: `ny-ed-law-2d` for a New York county. It sets the breach clock
     (above) and the consent copy, and gives the site the parents' bill of rights (D168);
   - `privacyContactEmail` and `dataLocation` (for example `the United States`), which the
     privacy notice and the bill of rights show (D168);
   - the `domains`, the first primary: the tenant's address in every link and email;
   - the places, with GeoJSON boundaries in WGS 84, longitude first; school districts and
     schools;
   - at least **two** network `organisers`. Several things need a second person:
     - switching a district connection on;
     - approving a breach notice;
     - approving a research export;
     - answering a correction someone else asked for.

   The taxonomy and the roles aren't in the file: every tenant starts with the standard ones.
   Permissions are read from the role rows, so when a release adds one, as D165 adds
   `incident.manage` and D169 `accessibility.respond`, every existing tenant's roles need the
   new claim: a data migration in `db/migrations` (D171). Census bands and the transit timetable are loaded later in the console (D141, D142).
3. **Check it**, then **create it**:

   ```sh
   docker run --rm -v "$PWD/county.json:/work/county.json:ro" brighttime-provision check --tenant /work/county.json --connection "…"
   docker run --rm -v "$PWD/county.json:/work/county.json:ro" brighttime-provision create --tenant /work/county.json --connection "…"
   ```

   `check` lists every problem at once and writes nothing. `create` writes everything in one
   transaction and leaves the tenant `provisioning`: its site answers 503. It lists any school
   no neighbourhood covers. A mistake found now is fixed in SQL; there's no undo.
4. **Switches** (`platform.feature_flag`) start off: district connections, school sign-in.
   Leave them off until there's a signed agreement and a privacy contact for each district.
5. **Go live:**

   ```sh
   docker run --rm -e Email__Host=… -e Email__From=… -e Email__UserName=… -e Email__Password=… \
     -e Tenancy__PublicScheme=https brighttime-provision activate --slug <slug> --connection "…"
   ```

   - It refuses, changing nothing, until the tenant has a primary domain, a privacy contact and
     data location, a neighbourhood with a boundary, every standard role and two active
     organisers, or if mail isn't configured.
   - Then it sets `status = 'active'` and emails each organiser a link to choose a password. The
     link lasts 3 days. If a send fails, or the link runs out, run `invite --slug <slug>`: it
     sends a fresh one to each organiser still without a password.
   - Restart the worker. It books each tenant's nightly jobs at start: agreements, partners' API
     keys, clearances, the rollup, supply, re-encryption. A tenant counts once it has a domain.
   - A host that served the closed site keeps saying so for up to 5 minutes.
6. **Check:**
   - the site answers on its domain;
   - both organisers have chosen a password, can sign in, and reach `/organiser/incidents` and
     `/organiser/districts`;
   - `/health/ready` is green;
   - the next morning, the worker's log shows the tenant's nightly jobs ran.
7. **Keep the file.** It's the county's from now on. To change its domains, languages, settings,
   places, districts or schools, change the file and run (D174):

   ```sh
   docker run --rm -v "$PWD/county.json:/work/county.json:ro" brighttime-provision plan --tenant /work/county.json --connection "…"
   docker run --rm -v "$PWD/county.json:/work/county.json:ro" brighttime-provision update --tenant /work/county.json --connection "…"
   ```

   - `plan` lists every change and writes nothing; `update` makes the same changes in one
     transaction.
   - A place or school left out goes if nothing refers to it. If something does (someone's home
     or school, a site), it's retired instead: hidden from the finder and the pickers, and what
     refers to it is listed. A district still referred to stops the update.
   - The slug and the organisers aren't changed, and the time zone changes only before the tenant
     opens.
   - Hosts may show the old name, languages and domains for up to 5 minutes.
