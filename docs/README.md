# BrightTime documentation

BrightTime is a countywide out-of-school-time platform. Families and young people find
after-school, summer and weekend activities. Organisations run those activities, take
registrations and record attendance. A network organiser vets the organisations and their
listings. The seed region is Kettle County, NY (fictional), in six languages: English, Spanish,
Chinese (Simplified), Bengali, Haitian Creole and Arabic.

This documentation describes the application as built through decision D200 (2026-12-06):
milestones M1 to M8 are built, M1 and M3 are signed off, and M4 to M8 are reported and await
sign-off. M8's sign-off also waits on the pen test, the manual accessibility audit and store
submission.

## For people who use BrightTime

[User guides](user/README.md): what each kind of person can do, on the website and in the app.

| Guide | For |
|---|---|
| [Families](user/families.md) | Parents and guardians: finding activities, accounts, children's profiles and consent |
| [Young people](user/young-people.md) | Anyone 13 or over with their own account |
| [Organisations](user/providers.md) | Owners, admins and staff of organisations that run activities |
| [Network organisers](user/organisers.md) | The people who run the county's site: vetting, review, moderation, the landscape and dashboards, research requests, partners' keys and widgets, district connections, requests about people's data, security incidents, audit |

## For people who build and run it

[Technical documentation](technical/README.md): how the system is put together and how to operate it.

| Document | Covers |
|---|---|
| [Installing](technical/installation.md) | Trying it on one machine, setting up to develop, and installing it for a county |
| [Architecture](technical/architecture.md) | Hosts, modules, how they talk, tenancy, the request pipeline |
| [Data and security](technical/data-and-security.md) | The schema, row-level security, encryption, keys, authentication, authorisation, audit |
| [API reference](technical/api.md) | Conventions and every route of `/api/v1` |
| [Configuration](technical/configuration.md) | Every setting each host reads |
| [Operations](technical/operations.md) | Running the stack, the schema, the worker, keys, backups, load testing, the connection budget, the supply-chain scans, payments, push, mail, health |
| [Development](technical/development.md) | The solution, tests, CI and the conventions the tests enforce |
| [Runbooks](technical/runbooks.md) | Responding to an incident, breach notification within Part 121's seven days, requests about a person's data, bringing a tenant on |

## PDF editions

The same guides and the technical reference are in [pdf/](pdf/) as PDFs, each with a cover, contents,
bookmarks and page numbers. Rebuild them after changing the Markdown, with Python 3, Microsoft Edge
and `pip install markdown pymupdf playwright`:

```bash
python tools/docs-pdf/build.py . docs/pdf
```

The guides' pictures are in [user/images/](user/images/): `web-*` from the website and console at
760 pixels wide, `app-*` from the app on an Android emulator, scaled to 400. They were taken on
6 December 2026 (as built through D200) from the compose stack with the Kettle County seed, plus a
made-up family, a young person and their records added through the API. The PDFs draw `app-*`
pictures phone-sized.

## Records of decisions and progress

- [plan/](plan/README.md): the plan as approved, and [plan/08-decisions.md](plan/08-decisions.md),
  which records every decision (D1 to D200) and every open question.
- [m1-report.md](m1-report.md), [m3-report.md](m3-report.md), [m4-report.md](m4-report.md),
  [m5-report.md](m5-report.md), [m6-report.md](m6-report.md), [m7-report.md](m7-report.md) and
  [m8-report.md](m8-report.md): the milestone reports.
- [HANDOFF.md](HANDOFF.md): where the work stands, and setting up a development machine.
- [seed.md](seed.md) and [import.md](import.md): the Kettle County seed, and importing listings.
- [accessibility/](accessibility/): the keyboard-only pass, and the worksheet for the manual audit.
