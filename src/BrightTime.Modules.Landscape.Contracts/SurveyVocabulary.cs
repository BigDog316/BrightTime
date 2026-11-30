namespace BrightTime.Modules.Landscape.Contracts;

/// <summary>
/// The surveys the county writes (D140): what residents need, for a public page, and young people's
/// own voice, in the app. The schema's other kinds (program feedback, quality self-assessment,
/// outcome follow-up) wait for providers' surveys.
/// </summary>
public static class SurveyKinds
{
    public const string ResidentNeeds = "resident_needs";

    public const string YouthVoice = "youth_voice";

    public static readonly string[] All = [ResidentNeeds, YouthVoice];

    /// <summary>Who a kind of survey is for: residents on the public page, young people in the app.</summary>
    public static string AudienceOf(string kind) => kind == YouthVoice ? SurveyAudiences.Youth : SurveyAudiences.Resident;
}

public static class SurveyAudiences
{
    public const string Resident = "resident";

    public const string Youth = "youth";
}

/// <summary>A survey is written as a draft, opened, and closed; it can open again.</summary>
public static class SurveyStatuses
{
    public const string Draft = "draft";

    public const string Open = "open";

    public const string Closed = "closed";
}

/// <summary>What a question asks for (D140).</summary>
public static class SurveyQuestionKinds
{
    /// <summary>One of its options.</summary>
    public const string OneChoice = "single";

    /// <summary>Any of its options.</summary>
    public const string Multiple = "multiple";

    /// <summary>1 to 5.</summary>
    public const string Scale = "scale";

    /// <summary>A few words, screened for personal information.</summary>
    public const string Text = "text";

    /// <summary>Any of <see cref="BarrierKinds"/>: each one chosen is also a <c>reported_barrier</c>. One per survey.</summary>
    public const string Barriers = "barriers";

    public static readonly string[] All = [OneChoice, Multiple, Scale, Text, Barriers];
}

/// <summary>What stops people taking part, as <c>ck_barrier_kind</c> has them.</summary>
public static class BarrierKinds
{
    public static readonly string[] All =
        ["cost", "transportation", "schedule", "awareness", "safety", "language", "accessibility", "capacity_full", "documentation", "childcare", "trust", "other"];
}

/// <summary>
/// The age bands a response may give, as <c>identity.app_user</c> has them from 13 up: nobody
/// younger answers a survey. A resident chooses one or none; a young person's comes from their account.
/// </summary>
public static class SurveyAgeBands
{
    public static readonly string[] All = ["13_14", "15_17", "18_24", "adult"];
}
