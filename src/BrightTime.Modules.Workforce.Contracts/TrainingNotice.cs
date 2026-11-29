namespace BrightTime.Modules.Workforce.Contracts;

/// <summary>
/// An email to an adult that their completion of a county course runs out soon, or has run out
/// (D136). Workforce's nightly notice sweep books it as a job; the host that can word and send mail
/// runs it. The course's title and address are the county's, not anyone's record.
/// </summary>
/// <param name="UserId">Whose completion it is: the person told.</param>
/// <param name="CourseId">The course.</param>
/// <param name="CourseTitle">Its title, as the sweep found it.</param>
/// <param name="CourseSlug">Its address, for the link to take it again.</param>
/// <param name="ExpiresOn">The last day the completion counts, in the county's days.</param>
/// <param name="Notice"><see cref="Expiring"/> or <see cref="Lapsed"/>.</param>
public sealed record TrainingNotice(Guid UserId, Guid CourseId, string CourseTitle, string CourseSlug, DateOnly ExpiresOn, string Notice)
{
    public const string JobType = "workforce.training_email";

    public const string Expiring = "expiring";

    public const string Lapsed = "lapsed";

    /// <summary>One email per person, course, expiry and notice, however often the sweep is retried.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string UniqueKey => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{JobType}:{UserId:N}:{CourseId:N}:{ExpiresOn:yyyyMMdd}:{Notice}");
}
