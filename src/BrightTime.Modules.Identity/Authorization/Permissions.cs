namespace BrightTime.Modules.Identity.Authorization;

/// <summary>
/// The permission vocabulary, as constants.
/// </summary>
/// <remarks>
/// Roles map to sets of these in <c>identity.app_role_claim</c>, seeded per
/// tenant and editable by a network organiser — but only from this list. A
/// tenant cannot invent a permission the code does not define, and cannot grant
/// a youth-record permission without a scope, because the requirement handler
/// resolves the scope separately.
/// </remarks>
public static class Permissions
{
    public static class Listings
    {
        public const string Search = "listings.search";
        public const string ViewPublished = "listings.view_published";
        public const string Save = "listings.save";
        public const string Create = "listings.create";
        public const string SubmitForReview = "listings.submit_for_review";
        public const string Publish = "listings.publish";
        public const string Review = "listings.review";
        public const string BulkImport = "listings.bulk_import";
    }

    public static class Collections
    {
        public const string Manage = "collections.manage";
    }

    public static class NeighbourhoodPages
    {
        public const string Manage = "neighbourhood_pages.manage";
    }

    public static class Organisations
    {
        public const string ViewPublic = "orgs.view_public";
        public const string Apply = "orgs.apply";
        public const string Edit = "orgs.edit";
        public const string Vet = "orgs.vet";
        public const string Approve = "orgs.approve";
        public const string Suspend = "orgs.suspend";
    }

    public static class Sites
    {
        public const string Manage = "sites.manage";
    }

    public static class Staff
    {
        public const string Invite = "staff.invite";
    }

    public static class Clearances
    {
        public const string Record = "clearances.record";
        public const string ViewStatus = "clearances.view_status";
    }

    public static class Youth
    {
        /// <summary>
        /// Reading a young person's record. Never sufficient on its own: the
        /// requirement handler also resolves a live
        /// <c>identity.youth_access_grant</c> for the organisation.
        /// </summary>
        public const string ReadRecord = "youth_record.read";

        /// <summary>Support needs — health, disability, IEP/504. Needs the grant and a family-profile share.</summary>
        public const string ReadSupportNeeds = "support_needs.read";
    }

    public static class Applications
    {
        /// <summary>An organisation's applications: who applied (as far as their share shows), their answers, the verdict.</summary>
        public const string View = "applications.view";

        /// <summary>Accepting, waitlisting and declining an organisation's applications, and offering freed seats.</summary>
        public const string Decide = "applications.decide";
    }

    public static class Attendance
    {
        /// <summary>Recording and correcting attendance for the organisation's enrolments.</summary>
        public const string Record = "attendance.record";

        /// <summary>Reading a meeting's roster and the organisation's attendance records.</summary>
        public const string ViewRoster = "attendance.view_roster";

        /// <summary>Sending a phone's offline queue of records.</summary>
        public const string OfflineSync = "attendance.offline_sync";
    }

    public static class Messages
    {
        /// <summary>
        /// Opening and writing conversations with the families of the organisation's enrolments and
        /// applications (D53). There is deliberately no permission to message a young person alone:
        /// docs/plan/04's <c>messages.send_to_youth_1to1</c> is a permanent never, with no row to grant.
        /// </summary>
        public const string SendToFamily = "messages.send_to_family";
    }

    public static class Spaces
    {
        /// <summary>Reading the organisation's spaces and their posts (D120): staff for their organisation; a young person is a member of their activity's.</summary>
        public const string View = "spaces.view";

        /// <summary>Posting and replying in a space one is a member of.</summary>
        public const string Post = "spaces.post";

        /// <summary>Opening and archiving the organisation's spaces, and choosing their staff.</summary>
        public const string ManageMembership = "spaces.manage_membership";
    }

    public static class Submissions
    {
        /// <summary>
        /// Setting challenges in a space one is on the staff of, and giving feedback on the work sent
        /// for them (docs/plan/04, D122). Mentors' share (◐ member) comes with M6.
        /// </summary>
        public const string GiveFeedback = "submissions.give_feedback";
    }

    public static class Mentors
    {
        /// <summary>Writing one's own mentor profile and availability (docs/plan/04, D129): mentors, whom an organisation makes.</summary>
        public const string ManageOwnProfile = "mentor_profile.manage_own";

        /// <summary>Finding mentors for the organisation (docs/plan/04, D129): its programme staff and admins, and the county's organisers.</summary>
        public const string Search = "mentors.search";
    }

    public static class Gigs
    {
        /// <summary>Posting the organisation's gigs, opening, pausing and closing them (docs/plan/04, D131): its admins, and the county's organisers.</summary>
        public const string Post = "gigs.post";

        /// <summary>Applying for gigs, and answering offers (docs/plan/04, D131): mentors.</summary>
        public const string Apply = "gigs.apply";

        /// <summary>Shortlisting, offering and rejecting applications for the organisation's gigs (docs/plan/04, D131): its programme staff and admins, and the county's organisers.</summary>
        public const string Decide = "gigs.decide";
    }

    public static class Hours
    {
        /// <summary>Logging hours on one's own assignments, and editing or withdrawing them before they're approved (docs/plan/04, D133): mentors.</summary>
        public const string Log = "hours.log";

        /// <summary>Approving or rejecting the hours logged on the organisation's assignments (docs/plan/04, D133): its programme staff and admins.</summary>
        public const string Approve = "hours.approve";
    }

    public static class Curriculum
    {
        /// <summary>Writing the organisation's curricula and submitting them to the county (D134): its admins.</summary>
        public const string Submit = "curriculum.submit";

        /// <summary>Adopting a vetted curriculum for the organisation, or one of its listings (D134): its programme staff and admins.</summary>
        public const string Adopt = "curriculum.adopt";

        /// <summary>Vetting the curricula organisations submit, writing the county's own, and archiving any (docs/plan/04, D134): the county's network organisers.</summary>
        public const string Vet = "curriculum.vet";
    }

    public static class Field
    {
        /// <summary>Running field campaigns, assigning collectors, and reviewing what they record (docs/plan/04, D138): the county's network organisers.</summary>
        public const string Review = "field.review";
    }

    public static class Surveys
    {
        /// <summary>Writing the county's resident and youth surveys, opening and closing them (docs/plan/04, D140): the county's network organisers.</summary>
        public const string Author = "surveys.author";

        /// <summary>Reading a survey's results, suppressed below the county's threshold (docs/plan/04, D140): the county's network organisers.</summary>
        public const string ViewResponses = "surveys.view_responses";
    }

    public static class Census
    {
        /// <summary>Loading how many young people live in each neighbourhood, by age band, from the census or a local estimate (D141): the county's network organisers.</summary>
        public const string Load = "census.load";
    }

    public static class Transit
    {
        /// <summary>Loading and removing the county's transit timetables (GTFS), which travel times are worked out from (D142): the county's network organisers.</summary>
        public const string Load = "transit.load";
    }

    public static class Analytics
    {
        /// <summary>Working supply against need and the dashboard rollup out now, rather than waiting for the night (D147): the county's network organisers.</summary>
        public const string Refresh = "analytics.refresh";
    }

    public static class ApiClients
    {
        /// <summary>Making, changing, rotating and revoking the public API's partner keys, and seeing their traffic (docs/plan/04, D149): the county's network organisers and platform admins.</summary>
        public const string Manage = "api_clients.manage";
    }

    public static class Districts
    {
        /// <summary>Recording district connections and their data-sharing agreements, and switching them on and off (docs/plan/04, D158): the county's network organisers and platform admins. Whoever last changed an agreement can't switch it on.</summary>
        public const string Configure = "district_connection.configure";
    }

    public static class Accessibility
    {
        /// <summary>Reading and closing the barriers people report from the accessibility statement (docs/plan/04, D169): the county's network organisers and platform admins.</summary>
        public const string Respond = "accessibility.respond";
    }

    public static class Incidents
    {
        /// <summary>Recording security incidents, the districts and families to tell, and writing and approving the notices (docs/plan/04, D165): the county's network organisers and platform admins. Whoever wrote a notice can't approve it.</summary>
        public const string Manage = "incident.manage";
    }

    public static class Research
    {
        /// <summary>Asking for a de-identified, k-anonymous research extract, with a purpose (docs/plan/04, D146): researchers and the county's network organisers.</summary>
        public const string Request = "research_export.request";

        /// <summary>Approving (with a data-use agreement), refusing or revoking someone else's research extract (docs/plan/04, D146): the county's network organisers.</summary>
        public const string Approve = "research_export.approve";
    }

    public static class Dashboards
    {
        /// <summary>The county's view of its own landscape: supply against need by neighbourhood (docs/plan/04, D141), and later the ecosystem dashboards: the county's network organisers.</summary>
        public const string Ecosystem = "dashboard.ecosystem";

        /// <summary>An organisation's own dashboard: its programs' young people, attendances, meetings and seats, suppressed as the county's are (docs/plan/04, D145): the organisation's staff and admins.</summary>
        public const string Provider = "dashboard.provider";
    }

    public static class Assets
    {
        /// <summary>Entering, importing, verifying, merging and closing the county's assets, and reviewing their photos (D137): the county's network organisers.</summary>
        public const string Manage = "assets.manage";
    }

    public static class Courses
    {
        /// <summary>Writing the county's training courses, and requiring them of roles (docs/plan/04, D130): the county's network organisers.</summary>
        public const string Author = "courses.author";
    }

    public static class Showcase
    {
        /// <summary>
        /// Proposing the organisation's young people's work for the public showcase, and taking it
        /// down (docs/plan/04, D124): programme staff and provider admins for their organisation; the
        /// county's organisers and moderators take anything down. Nothing is shown until its author
        /// says yes.
        /// </summary>
        public const string Approve = "showcase.approve";
    }

    public static class Badges
    {
        /// <summary>Writing and publishing the organisation's badges (D66).</summary>
        public const string Define = "badges.define";

        /// <summary>Awarding the organisation's published badges to young people who took part.</summary>
        public const string Issue = "badges.issue";

        /// <summary>Revoking a badge the organisation awarded, with a reason.</summary>
        public const string Revoke = "badges.revoke";
    }

    public static class Playlists
    {
        /// <summary>Writing, publishing and archiving the organisation's playlists (D67).</summary>
        public const string Author = "playlists.author";

        /// <summary>Approving or sending back the steps young people submit on the organisation's playlists.</summary>
        public const string ReviewSteps = "playlists.review_steps";
    }

    public static class Projects
    {
        /// <summary>Approving, or sending back, projects young people submit about the organisation's activities (D69).</summary>
        public const string Review = "projects.review";
    }

    public static class Skills
    {
        /// <summary>Endorsing a skill for a young person enrolled with the organisation (D69).</summary>
        public const string Endorse = "skills.endorse";
    }

    public static class Reports
    {
        /// <summary>Running the organisation's own reports: roster, attendance and participation (D57).</summary>
        public const string RunProvider = "reports.run_provider";
    }

    public static class Payments
    {
        /// <summary>Waiving an organisation's fees, and recording money it received outside the platform (D55).</summary>
        public const string Waive = "payments.waive";
    }

    public static class Consent
    {
        /// <summary>
        /// Recording that a guardian's signed consent form was reviewed in person, which verifies
        /// their link to a child (Q3's fallback). Network organisers only in M2: a provider
        /// attesting for any child in the tenant is too broad until enrolment gives it a scope.
        /// </summary>
        public const string AttestSignedForm = "consent.attest_signed_form";
    }

    public static class Moderation
    {
        /// <summary>
        /// The county's moderation queue (D114): reading what screening held, and releasing it. County-wide;
        /// docs/plan/04 gives it to network organisers and moderators, and nobody of the organisation whose
        /// staff wrote it.
        /// </summary>
        public const string Triage = "moderation.triage";

        /// <summary>Removing held content, so that nobody but its author sees it.</summary>
        public const string Remove = "moderation.remove";

        /// <summary>Muting an adult from writing to young people, or suspending their account, for a time (D119).</summary>
        public const string SuspendUser = "moderation.suspend_user";
    }

    public static class Taxonomy
    {
        public const string Manage = "taxonomy.manage";
    }

    public static class Tenant
    {
        public const string Settings = "tenant.settings";
        public const string FeatureFlags = "tenant.feature_flags";
    }

    public static class Audit
    {
        public const string Read = "audit.read";
    }

    public static class SubjectRequests
    {
        public const string Fulfil = "subject_request.fulfil";
    }

    /// <summary>
    /// Every permission the code defines. A role claim naming anything outside
    /// this set is rejected at seed time rather than silently granting nothing.
    /// </summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Listings.Search, Listings.ViewPublished, Listings.Save, Listings.Create,
        Listings.SubmitForReview, Listings.Publish, Listings.Review, Listings.BulkImport,
        Collections.Manage,
        NeighbourhoodPages.Manage,
        Organisations.ViewPublic, Organisations.Apply, Organisations.Edit,
        Organisations.Vet, Organisations.Approve, Organisations.Suspend,
        Sites.Manage,
        Staff.Invite,
        Clearances.Record, Clearances.ViewStatus,
        Youth.ReadRecord, Youth.ReadSupportNeeds,
        Applications.View, Applications.Decide,
        Attendance.Record, Attendance.ViewRoster, Attendance.OfflineSync,
        Messages.SendToFamily,
        Spaces.View, Spaces.Post, Spaces.ManageMembership,
        Submissions.GiveFeedback,
        Showcase.Approve,
        Mentors.ManageOwnProfile, Mentors.Search,
        Courses.Author,
        Gigs.Post, Gigs.Apply, Gigs.Decide,
        Hours.Log, Hours.Approve,
        Curriculum.Submit, Curriculum.Adopt, Curriculum.Vet,
        Assets.Manage,
        Field.Review,
        Surveys.Author, Surveys.ViewResponses,
        Census.Load, Transit.Load, Dashboards.Ecosystem, Dashboards.Provider,
        Research.Request, Research.Approve, Analytics.Refresh, ApiClients.Manage, Districts.Configure, Incidents.Manage, Accessibility.Respond,
        Moderation.Triage, Moderation.Remove, Moderation.SuspendUser,
        Payments.Waive,
        Reports.RunProvider,
        Badges.Define, Badges.Issue, Badges.Revoke,
        Playlists.Author, Playlists.ReviewSteps,
        Projects.Review, Skills.Endorse,
        Consent.AttestSignedForm,
        Taxonomy.Manage,
        Tenant.Settings, Tenant.FeatureFlags,
        Audit.Read,
        SubjectRequests.Fulfil,
    };
}
