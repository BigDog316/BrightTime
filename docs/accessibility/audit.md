# The manual audit and screen-reader pass

M8 asks for "a full manual audit, screen-reader pass, published conformance statement". The
statement is published at `/accessibility` (D169) and claims **partial** conformance with WCAG
2.2 AA until this audit is done and its findings are fixed. This page is the worksheet for whoever
does the audit, in-house or a vendor. It says what is already checked by machine, so the audit can
spend its time on what only people can judge.

## What to audit

**Websites** (the seeded Kettle County site is fine, `docs/seed.md`):
- the public pages, every route in
  [`PublicRoutes`](../../tests/BrightTime.E2E.Tests/PublicRoutes.cs);
- the signed-in pages people use most:
  - sign-in, registration, password reset, passkeys, **Sign-in and security**;
  - a guardian's consent from the email link;
  - deleting an account;
  - a provider's listing editor, applications, attendance and messages;
  - an organiser's review queue, moderation and the accessibility reports.

**The app** (Android and iOS), signed in as a guardian and as a young person:
- finding an activity, saving it, the map;
- a child's profile and consent;
- applying, paying, signing a waiver;
- messages, check-in, the portfolio;
- **Account**, including **Your data**.

**Documents:** a provider's roster and attendance PDFs, and a portfolio PDF. They're tagged
PDF/UA-1 (D108); check them in PAC or veraPDF and with a screen reader.

## Assistive technology

| Platform | Screen reader | Browser or app |
|---|---|---|
| Windows | NVDA | Firefox and Chrome |
| Windows | JAWS | Chrome |
| macOS | VoiceOver | Safari |
| iOS | VoiceOver | Safari, and the app |
| Android | TalkBack | Chrome, and the app |

Also: keyboard alone (done for the public pages, see below), 200% and 400% zoom, Windows high
contrast, voice control (Voice Access or Dragon) on the main flows, and the app at the largest
text size.

## What is already checked by machine

| What | How |
|---|---|
| No WCAG 2.2 A or AA violation axe-core can find, on every public route, in Chromium and WebKit | `AccessibilityTests`, CI job `e2e` |
| Every public route by keyboard: skip link first, every stop visible and on screen, no trap, order follows the page | `KeyboardTests`, [keyboard.md](keyboard.md) |
| Some console flows by keyboard: sign-in, the review queue, approving a listing, a listing's errors | `KeyboardTests` |
| Every string in six languages, Arabic right to left, and the page's `lang` and `dir` | `CatalogueTests` and the layout |
| English strings at grade 8 or below | `ReadingLevelTests` |
| Tagged PDFs: language, title, headings, table headers, pictures' descriptions | `ReportRenderingTests` (D108) |

Not checked by machine: the signed-in pages by axe, the app by anything but its component tests,
and everything that needs judgement.

## WCAG 2.2 AA, criterion by criterion

✓ means a machine checks it on the pages above; ◐ that it checks part of it; blank that it's
for the audit. Every row needs the audit on the signed-in pages and in the app.

| Criterion | Machine | For the audit |
|---|---|---|
| 1.1.1 Non-text content | ◐ axe: missing text | Is the text right? Pictures people upload carry their own descriptions (D107) |
| 1.2.1 to 1.2.5 Audio and video | | Whether any page carries audio or video |
| 1.3.1 Info and relationships | ◐ axe | Headings, lists, tables and form groups read as they look |
| 1.3.2 Meaningful sequence | ◐ keyboard order | Reading order in a screen reader, both directions |
| 1.3.3 Sensory characteristics | | |
| 1.3.4 Orientation | | The app in landscape |
| 1.3.5 Identify input purpose | ◐ axe | `autocomplete` on personal fields |
| 1.4.1 Use of colour | | Status, severity, the map's legend |
| 1.4.2 Audio control | | |
| 1.4.3 Contrast (minimum) | ✓ axe | Text over pictures and the map |
| 1.4.4 Resize text | | 200% |
| 1.4.5 Images of text | | |
| 1.4.10 Reflow | | 320 CSS pixels wide, 400% |
| 1.4.11 Non-text contrast | | Focus rings, form borders, map shapes |
| 1.4.12 Text spacing | | |
| 1.4.13 Content on hover or focus | | |
| 2.1.1 Keyboard | ✓ public pages | Signed-in pages, the map, date pickers |
| 2.1.2 No keyboard trap | ✓ public pages | Dialogs and the map |
| 2.1.4 Character key shortcuts | | |
| 2.2.1 Timing adjustable | | Sign-in sessions, step-up, consent links' expiry |
| 2.2.2 Pause, stop, hide | | |
| 2.3.1 Three flashes | | |
| 2.4.1 Bypass blocks | ✓ skip link | |
| 2.4.2 Page titled | ✓ axe | Titles say where you are |
| 2.4.3 Focus order | ✓ public pages | After a form error, after enhanced navigation |
| 2.4.4 Link purpose | ◐ axe | |
| 2.4.5 Multiple ways | | |
| 2.4.6 Headings and labels | | |
| 2.4.7 Focus visible | ✓ public pages | |
| 2.4.11 Focus not obscured | ◐ "on screen" | The sticky header, the app's bottom bar |
| 2.5.1 Pointer gestures | | Can the map be panned and zoomed without dragging or pinching? |
| 2.5.2 Pointer cancellation | | |
| 2.5.3 Label in name | ◐ axe | Voice control |
| 2.5.4 Motion actuation | | |
| 2.5.7 Dragging movements | | |
| 2.5.8 Target size (minimum) | | The app especially |
| 3.1.1 Language of page | ✓ axe | |
| 3.1.2 Language of parts | | English legal text on a translated page (`lang="en"`) |
| 3.2.1 On focus, 3.2.2 On input | | Filters that reload |
| 3.2.3 Consistent navigation, 3.2.4 Consistent identification | | |
| 3.2.6 Consistent help | | The footer's links |
| 3.3.1 Error identification | | Every form's errors, read out |
| 3.3.2 Labels or instructions | ◐ axe | |
| 3.3.3 Error suggestion | | |
| 3.3.4 Error prevention | | Payments, withdrawing consent, deleting an account |
| 3.3.7 Redundant entry | | Applying for more than one child |
| 3.3.8 Accessible authentication | | Can passwords be pasted and filled by a password manager? Passkeys |
| 4.1.2 Name, role, value | ◐ axe | Custom controls in the app |
| 4.1.3 Status messages | | Notices use `role="status"` or `alert`; check they're read |

## After the audit

1. Each finding is a report in **Accessibility reports** or an issue, fixed or with a reason.
2. Update the statement: in `AccessibilityStatement` (Platform), `ReviewedOn`, and
   `Conformance` to `full` only when nothing found at A or AA is left. Change the gaps it lists
   (`accessibility.gaps.*`) to match.
3. Add what's worth keeping true to the machine checks, as the keyboard pass did.
