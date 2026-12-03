using System.Security.Cryptography;
using System.Text;

namespace BrightTime.Modules.Identity.Consent;

/// <summary>
/// The privacy notice (D168): one current version, in English, as the terms are (D37), shown to
/// anyone at <c>/privacy</c> and linked from the app and both store listings. Counsel changes the
/// words here, in review with the code; <see cref="Version"/> moves with them.
/// </summary>
/// <remarks>
/// <para>
/// A line starting <c>## </c> is a heading; other paragraphs are separated by a blank line. The
/// tenant's facts fill <c>{name}</c>, <c>{region}</c>, <c>{contact}</c> and <c>{location}</c>
/// (<see cref="Fill"/>); <see cref="Hash"/> is of the words before that, so it names the version,
/// not the county.
/// </para>
/// <para>
/// What it says it keeps is what the app declares to the stores (<c>Store/declarations.json</c>,
/// D167): <c>PrivacyNoticeTests</c> holds each declared kind of data to a word here.
/// </para>
/// </remarks>
public static class PrivacyNotice
{
    public const string Version = "2026-12-03.draft";

    public const string Text =
        """
        {name} is run for {region}. This notice says what BrightTime keeps about you, why, who sees it, and what you can do about it. It covers this website and the BrightTime app.

        ## What we keep

        For your account: your name, your email address, your password (scrambled, so no one can read it), the month and year you were born, and the language you use. A phone number, if you give one. The device you sign in on, so you can sign it out.

        For your household: the people in it, their names and birth dates, their school and grade, their pronouns if you give them, and any support needs you choose to tell us, such as allergies or medication.

        When you apply for a program: your answers to the organisation's form. Some forms ask what a funder needs to know, such as race or ethnicity, disability, immigration status or household income. Those answers are kept out of every report and export.

        What you make and say: messages, posts, projects, pictures, reflections, challenge work and survey answers. Staff who record places for the county keep the place's precise location and a photo of it.

        Payments: what was paid, for what, and when. Card details go on the payment processor's own page and never reach us.

        From a school district, only when the county has a signed agreement with it: a student's grade and school, matched to a young person their family already added. The parents' bill of rights says more.

        Records of who did what: each time someone looks at or changes a young person's record, and what happens on the platform, for safety and security.

        We don't keep your home address. An address you type is used for one search and then dropped. "Near me" uses your phone's rough location for one search, and nothing keeps it.

        ## Why we use it

        To help you find activities, apply and sign up, take attendance and payments, keep young people safe, and let organisations run their programs. The county also looks at totals, with small numbers hidden, to plan where programs are needed.

        ## Who sees it

        The organisations you apply to, or share your household with, see what they need for that.

        A guardian sees what a young person's consent allows. A young person can see who has looked at their record.

        The county's organisers see what they need to approve organisations, keep people safe, and answer requests about data.

        Researchers get only data with names removed and grouped so that no one can be picked out, under a signed agreement.

        Companies that run parts of the service for us, such as hosting, email and the payment processor, handle data only to do that.

        ## What we never do

        We never sell your data. We show no ads, and we don't track you across other apps or websites. Student data is never used for any commercial purpose.

        ## Young people

        Anyone 13 or older can have their own account. A child under 13 is a profile their guardian looks after. A guardian chooses what a young person of 13 to 17 can do on their own.

        ## Keeping it safe

        Everything is sent encrypted. Sensitive details, such as support needs, are also encrypted where they're stored. The data is kept in {location}. Each county's data is kept apart from every other county's.

        ## How long we keep it

        We keep your account until you delete it. When you do, we wait 14 days, then delete what's about you. Some records stay with no name on them, because organisations and the county must keep them: applications, enrolments, signed forms, payments, attendance, and messages other people got from you.

        ## Your choices

        In the app, under Account, then Your data, you can get a copy of everything we keep about you, ask for a correction, or delete your account. You can also delete your account on this website, without the app.

        ## Changes

        If we change this notice, the new version goes here, with the date it changed.

        ## Contact

        Write to {contact} with any question about your data or this notice.
        """;

    /// <summary>SHA-256 of <see cref="Text"/>, before the tenant's facts are filled in.</summary>
    public static string Hash { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text)));

    /// <summary>
    /// The notice for one tenant, as headings and paragraphs: each item is (true, heading) or
    /// (false, paragraph). A missing contact or location reads as the county, never blank.
    /// </summary>
    public static IReadOnlyList<(bool Heading, string Words)> Fill(string name, string region, string? contact, string? location)
    {
        string filled = Text
            .Replace("{name}", name, StringComparison.Ordinal)
            .Replace("{region}", region, StringComparison.Ordinal)
            .Replace("{contact}", string.IsNullOrWhiteSpace(contact) ? "the county's BrightTime organisers" : contact, StringComparison.Ordinal)
            .Replace("{location}", string.IsNullOrWhiteSpace(location) ? "the place the county has chosen" : location, StringComparison.Ordinal);
        return
        [
            .. filled.Split(["\r\n\r\n", "\n\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => p.StartsWith("## ", StringComparison.Ordinal) ? (true, p[3..]) : (false, p)),
        ];
    }
}
