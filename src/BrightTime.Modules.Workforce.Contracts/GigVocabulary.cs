namespace BrightTime.Modules.Workforce.Contracts;

/// <summary>A gig's states (<c>ck_gig_status</c>), as D131 uses them.</summary>
public static class GigStatuses
{
    /// <summary>Being written: only the organisation sees it.</summary>
    public const string Draft = "draft";

    /// <summary>On the board: mentors find it and apply, until it closes.</summary>
    public const string Open = "open";

    /// <summary>Off the board for now; applications stay.</summary>
    public const string Paused = "paused";

    /// <summary>Every opening taken by an accepted offer.</summary>
    public const string Filled = "filled";

    /// <summary>Finished with. Applications stay on record.</summary>
    public const string Closed = "closed";
}

/// <summary>How a gig pays (<c>ck_gig_compensation</c>).</summary>
public static class GigCompensation
{
    public const string Hourly = "hourly";
    public const string Stipend = "stipend";
    public const string Volunteer = "volunteer";
    public const string CourseCredit = "course_credit";

    public static readonly string[] All = [Volunteer, Hourly, Stipend, CourseCredit];

    /// <summary>What a stipend is paid per (<c>ck_gig_pay_unit</c>, less the hour an hourly rate takes).</summary>
    public static readonly string[] StipendUnits = ["session", "week", "month", "project"];
}

/// <summary>An application's states (<c>ck_gig_application_state</c>), as D131 uses them.</summary>
public static class GigApplicationStates
{
    public const string Submitted = "submitted";
    public const string Shortlisted = "shortlisted";
    public const string Offered = "offered";
    public const string Accepted = "accepted";
    public const string Declined = "declined";
    public const string Withdrawn = "withdrawn";
    public const string Rejected = "rejected";

    /// <summary>Still to be settled: the organisation or the mentor can act on it.</summary>
    public static readonly string[] Live = [Submitted, Shortlisted, Offered];
}

/// <summary>What an organisation decides about an application (D131).</summary>
public static class GigDecisions
{
    public const string Shortlist = "shortlist";
    public const string Offer = "offer";
    public const string Reject = "reject";

    public static readonly string[] All = [Shortlist, Offer, Reject];
}

/// <summary>An assignment's statuses (<c>ck_gig_assignment_status</c>, D132).</summary>
public static class GigAssignmentStatuses
{
    public const string Active = "active";
    public const string Suspended = "suspended";
    public const string Completed = "completed";
    public const string EndedEarly = "ended_early";

    /// <summary>Running: the mentor is on the gig, or would be but for a gate that stopped holding.</summary>
    public static readonly string[] Running = [Active, Suspended];

    /// <summary>How an organisation ends an assignment.</summary>
    public static readonly string[] Endings = [Completed, EndedEarly];
}

/// <summary>The two gates an assignment passes to go active (<c>ck_gig_assignment_gates</c>, D132), and what a suspension names.</summary>
public static class AssignmentGates
{
    public const string Clearance = "clearance";
    public const string Training = "training";
}

/// <summary>Where an hours entry stands (D133): waiting for the organisation, approved, or rejected with a reason.</summary>
public static class HoursStatuses
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
}
