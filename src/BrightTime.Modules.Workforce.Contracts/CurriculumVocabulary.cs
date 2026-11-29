namespace BrightTime.Modules.Workforce.Contracts;

/// <summary>Where a curriculum is in the county's vetting (<c>ck_curriculum_review</c>), as D134 uses them.</summary>
public static class CurriculumReviewStates
{
    /// <summary>Being written: only its authors see it.</summary>
    public const string Draft = "draft";

    /// <summary>Sent to the county, waiting for an organiser. Fixed while it waits.</summary>
    public const string Submitted = "submitted";

    /// <summary>Kept by the schema for an organiser taking one on; D134 decides from submitted.</summary>
    public const string InReview = "in_review";

    /// <summary>Vetted, and so published. Its content is fixed from now on.</summary>
    public const string Vetted = "vetted";

    /// <summary>Sent back with a note: the authors change it and submit it again.</summary>
    public const string ChangesRequested = "changes_requested";

    /// <summary>Refused with a note. It can't be submitted again; its authors can delete it.</summary>
    public const string Rejected = "rejected";
}

/// <summary>Whether a curriculum is in the library (<c>ck_curriculum_status</c>).</summary>
public static class CurriculumStatuses
{
    public const string Draft = "draft";

    /// <summary>In the library: vetted, for organisations to read and adopt.</summary>
    public const string Published = "published";

    /// <summary>Out of the library. Adoptions stay on record, but listings no longer show it.</summary>
    public const string Archived = "archived";
}

/// <summary>The licences a curriculum is shared under (<c>ck_curriculum_licence</c>).</summary>
public static class CurriculumLicences
{
    public const string Default = "cc-by-nc-sa-4.0";

    public static readonly string[] All = ["cc-by-4.0", "cc-by-sa-4.0", "cc-by-nc-4.0", "cc-by-nc-sa-4.0"];
}

/// <summary>What a resource is (<c>ck_curriculum_resource_kind</c>).</summary>
public static class CurriculumResourceKinds
{
    public const string Handout = "handout";

    public static readonly string[] All = [Handout, "slides", "video", "worksheet", "other"];
}

/// <summary>An organiser's decisions on a submitted curriculum (D134).</summary>
public static class CurriculumDecisions
{
    /// <summary>Vetted: it's published in the library.</summary>
    public const string Vet = "vet";

    /// <summary>Sent back with a note for its authors to change.</summary>
    public const string Changes = "changes";

    /// <summary>Refused with a note.</summary>
    public const string Reject = "reject";

    public static readonly string[] All = [Vet, Changes, Reject];
}
