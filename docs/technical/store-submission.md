# Store submission

What the BrightTime app declares to the App Store and Google Play, and the answers each console
asks for (D167). The declarations are kept in one file,
[`src/BrightTime.Mobile/Store/declarations.json`](../../src/BrightTime.Mobile/Store/declarations.json).
`StoreDeclarationTests` holds that file to the app itself:
- the privacy manifest lists exactly the declared data, all of it linked to the person, none of it
  for tracking, each type only for the app's own working;
- the Android manifest asks for exactly the declared permissions, and none that needs a
  declaration nobody has made (background location, contacts, the microphone, broad storage,
  SMS, the advertising ID);
- `Info.plist` has a usage description for exactly the declared iOS permissions, with no
  background modes and no "always" location;
- a device API the code uses comes with the data it collects (precise location, photos, the
  camera);
- the app carries only the declared packages, so an analytics or advertising library can't
  arrive unnoticed;
- the deletion page and the privacy page the declarations name exist (and the notice names
  every kind declared, `PrivacyNoticeTests`, D168).

**When the app starts collecting something new**, change `declarations.json` first, then the
manifests, then the answers in both consoles. The tests fail until all three agree.

## Before either store

These are not done, and both stores refuse an app without them:
- **Counsel's review of the privacy notice** (D168). Its address, for both consoles, is the
  tenant's site with `/privacy` (for Kettle, `https://<primary host>/privacy`), and the
  parents' bill of rights is at `/privacy/student-data`. Both are drafts until counsel
  reviews them; take `.draft` off the version then.
- **The iOS app has never been compiled** (M2). Build it on a Mac, then run Xcode's privacy
  report (Product → Archive → Generate Privacy Report). It checks the manifest against the
  required-reason APIs that the .NET and MAUI libraries use.
- **A review account.** Each store's reviewer needs an account that can sign in, with a household
  and a young person in it. Give the details in the console's review notes, never in the
  repository.

## Who it's for

- **Age:** 13 and over. Registration refuses anyone under 13. A child under 13 exists only as a
  profile their guardian manages from the guardian's own account.
- **Apple:** not in the Kids Category, which is for apps made mainly for children 11 and under.
- **Google Play:** under **Target audience and content**, the target ages are 13 to 15, 16 to 17,
  and 18 and over. Because no target age is under 13, the Families policy doesn't apply. If the
  console asks whether the app could unintentionally appeal to children, answer no: it's a
  registration and records app for families and organisations, not a children's game.

## Apple: App Store Connect

**App Privacy.**
- **Data used to track you:** none. The manifest says `NSPrivacyTracking` false, with no tracking
  domains.
- **Data linked to you,** each for **App Functionality** only:

  | App Store Connect | What it is here |
  |---|---|
  | Contact Info: Name | The account's name; household members' names |
  | Contact Info: Email Address | Signing in; confirming guardians; notices |
  | Contact Info: Phone Number | A household contact's phone; a verified phone for notices (optional) |
  | Health & Fitness: Health | Support needs a family chooses to give: allergies, medication, medical notes |
  | Financial Info: Purchase History | Fees paid for activities |
  | Financial Info: Other Financial Info | Income band, for a fee waiver (optional) |
  | Location: Precise Location | A field collector's record of where a place is (staff, foreground only) |
  | Sensitive Info | Answers an organisation's form may ask for a funder: race or ethnicity, disability, immigration status |
  | User Content: Photos or Videos | Project pictures; field photos |
  | User Content: Other User Content | Messages, posts, projects, reflections, challenge work, survey answers, reports |
  | Identifiers: User ID | The account's id |
  | Identifiers: Device ID | The device a sign-in or an offline roster belongs to; a push registration. Never an advertising identifier |
  | Usage Data: Product Interaction | The audit record of who read or changed a young person's record |
  | Other Data | Birth month; school and grade; pronouns; search preferences |

- **Data not linked to you:** none.
- **Not collected:**
  - coarse location: "near me" sends a low-accuracy position with the search, and nothing keeps it;
  - a home address, which is never kept;
  - card details, which go on the payment processor's own page;
  - crash and performance data, since the app has no crash-reporting or analytics library.

**Age rating.** Answer the questionnaire as follows:
- user-generated content: **yes**, screened and moderated (D114 to D121);
- messaging and chat: **yes**. Conversations are between families and organisations, never a
  one-to-one with a young person (D53);
- unrestricted web access: **no**. External links open in the system browser.
- everything else (violence, gambling, mature themes, contests and so on): **no**.

That gives **13+**.

**Other questions.**
- **Export compliance:** `ITSAppUsesNonExemptEncryption` is false. The app uses only the
  operating system's HTTPS and keychain.
- **Account deletion** (guideline 5.1.1(v)): in the app, **Account → Your data → Delete my
  account** (D164). On the web, `/account/delete`.
- **Paying for activities** (guideline 3.1.3(e)): fees are for activities that take place in
  person, so they're paid through the payment processor, not In-App Purchase.
- **Sign-in with another service** (guideline 4.8):
  - school sign-in (Clever, ClassLink, D162) uses an existing education account, which is
    exempt;
  - if the county configures a consumer provider for the app, such as Google, check 4.8 before
    submitting. It may need Sign in with Apple, or another sign-in that keeps the email
    private, offered alongside it.

## Google Play: Play Console

**Data safety.**
- **Data shared:** none. Several things the app does are not sharing under Play's definition:
  - an application goes to the organisation the family chooses to apply to (a user-initiated
    transfer);
  - the payment processor is a service provider;
  - research exports are de-identified (D146).
- **Data collected:**
  - **Purpose:** **App functionality**, and for the audit record also **Fraud prevention,
    security, and compliance**.
  - **Linked to the user:** all of it.
  - **Optional** where `declarations.json` says `optional`.
  - **Collected:**
    - Location: Precise location;
    - Personal info: Name, Email address, User IDs, Phone number, Race and ethnicity, and Other
      info (birth month, school, grade, pronouns, immigration status in a funder's form);
    - Financial info: Purchase history, Other financial info;
    - Health and fitness: Health info;
    - Messages: Other in-app messages;
    - Photos and videos: Photos;
    - App activity: App interactions, Other user-generated content;
    - Device or other IDs.
  - **Approximate location:** if the form asks about it, answer **collected, processed
    ephemerally**. "Near me" uses it for the one search.
- **Security practices:**
  - data is encrypted in transit: **yes**;
  - people can ask for their data to be deleted: **yes**;
  - the delete account URL is `https://<the county's site>/account/delete`. It describes the
    steps, what's deleted and what's kept, and lets someone who's signed in ask, without the
    app.

**Other declarations.**
- **Ads:** the app contains no ads. The merged manifest removes `AD_ID` (`tools:node="remove"`),
  so a library can't add it back.
- **App access:** give the review account and say that most screens need it.
- **Government apps:** if the app is published for the county, Play asks for proof that the
  developer account may publish on the county's behalf.
- **Financial features, health apps:** none. Support needs are part of registration; the app
  gives no health advice and keeps no health records of its own.
- **Permissions:**
  - location is foreground only, so there's no background-location declaration;
  - the camera and fine location are for staff field collection.

## Not verified

- The Play Console and App Store Connect wording above is as of this writing. Their forms change,
  so match each answer to the category it names.
- The Android debug build's merged manifest was checked on 2026-12-03:
  - it has no `AD_ID`;
  - libraries add `USE_BIOMETRIC` and `USE_FINGERPRINT`, for passkeys through the system's
    Credential Manager. The app never receives biometric data, so there's nothing to declare;
  - it also has the app's own `DYNAMIC_RECEIVER_NOT_EXPORTED_PERMISSION`.

  Check a release build's merged manifest the same way before each submission.
