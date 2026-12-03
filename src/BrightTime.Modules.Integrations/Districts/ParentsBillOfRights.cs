namespace BrightTime.Modules.Integrations.Districts;

/// <summary>
/// The parents' bill of rights for data privacy and security that New York's Education Law 2-d
/// and Part 121 ask for (D168), shown at <c>/privacy/student-data</c> to tenants on the
/// <c>ny-ed-law-2d</c> pack, with the supplemental information a third-party contractor gives
/// for each agreement. In English, for counsel to review; <see cref="Version"/> moves with the
/// words.
/// </summary>
/// <remarks>
/// The rights are the statute's, in plain words. The supplement is filled in for each agreement
/// in force (<see cref="DistrictConnections.InForceAsync"/>): what it's for and what it reads come
/// from the agreement as recorded; the rest is how BrightTime handles every district's data
/// (D158 to D161).
/// </remarks>
public static class ParentsBillOfRights
{
    public const string Version = "2026-12-03.draft";

    /// <summary>The rights, one paragraph each.</summary>
    public static IReadOnlyList<string> Rights { get; } =
    [
        "A student's personally identifiable information cannot be sold or released for any commercial purpose.",
        "Parents have the right to inspect and review the complete contents of their child's education record, which the child's school district keeps.",
        "State and federal laws, such as New York Education Law 2-d and the Family Educational Rights and Privacy Act, protect the confidentiality of a student's personally identifiable information. Safeguards that meet industry standards and best practices, such as encryption, firewalls and password protection, must be in place when the data is stored or transferred.",
        "A complete list of the student data elements New York State collects is available for public review from the New York State Education Department.",
        "Parents have the right to have complaints about possible breaches and unauthorised releases of student data addressed. A complaint can be made to the child's school district, or to the State Education Department's Chief Privacy Officer.",
        "Parents have the right to be told, as the law requires, when their child's data is breached or released without authorisation.",
        "Everyone at an educational agency who handles students' personally identifiable information is trained each year in the laws, policies and safeguards that protect it.",
        "A contract with a third-party contractor that receives students' data includes supplemental information about how the data is used and protected. For BrightTime, it follows for each agreement in force.",
    ];

    /// <summary>
    /// How BrightTime handles every district's data, the same for each agreement:
    /// (label key, words). <c>{location}</c> is where the tenant keeps its data.
    /// </summary>
    public static IReadOnlyList<(string Label, string Words)> Handling { get; } =
    [
        ("subcontractors",
            "BrightTime gives a district's data to no one else. Companies that host the service handle it only to run it, under the same obligations, and the county checks that they do."),
        ("when_it_ends",
            "When the agreement ends or is not renewed, the connection is switched off that night. BrightTime then forgets the district's students and puts back what families had entered themselves. Nothing the district sent is kept."),
        ("accuracy",
            "A parent, or a student of 18 or over, can challenge the accuracy of data the district sent by asking the district. They can also ask for a correction in the BrightTime app, under Account, then Your data, and the county answers within 30 days."),
        ("storage",
            "The data is kept in {location}, in the county's own database, apart from every other county's. A student's district ID is kept only in a scrambled form that can't be turned back into the ID. Only grade and school are kept from what a district sends; everything else is dropped as it arrives."),
        ("encryption",
            "The data is encrypted whenever it is sent, and where it is stored: the database's disks and its backups are encrypted, and the most sensitive details are encrypted again, one by one. Only the county's organisers and the platform's administrators can change a connection, and every change is recorded."),
    ];

    /// <summary><see cref="Handling"/>'s words for one tenant.</summary>
    public static string Fill(string words, string? location)
    {
        ArgumentNullException.ThrowIfNull(words);
        return words.Replace("{location}", string.IsNullOrWhiteSpace(location) ? "the place the county has chosen" : location, StringComparison.Ordinal);
    }
}
