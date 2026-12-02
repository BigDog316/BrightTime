using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BrightTime.Architecture.Tests;

/// <summary>
/// The supply chain's rules, kept where a change to them shows (D157): NuGet audits every
/// package from low severity up; an accepted risk, in NuGet's audit or Trivy's scan, says why
/// and until when, and lapses on that day; every third-party action runs from a commit, never
/// a tag that can be moved; and the pinned Trivy is past the known holes in Trivy itself.
/// </summary>
public sealed partial class SupplyChainTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private static XDocument BuildProps() => XDocument.Load(Path.Combine(Repository.Root, "Directory.Build.props"));

    [Fact]
    public void Every_restore_audits_every_package_from_low_severity()
    {
        XDocument props = BuildProps();
        string? Property(string name) => props.Descendants(name).SingleOrDefault()?.Value;

        Property("NuGetAudit").ShouldBe("true");
        Property("NuGetAuditMode").ShouldBe("all");
        Property("NuGetAuditLevel").ShouldBe("low");
        Property("TreatWarningsAsErrors").ShouldBe("true");
    }

    [Fact]
    public void An_accepted_nuget_advisory_says_why_and_until_when()
    {
        foreach (XElement suppressed in BuildProps().Descendants("NuGetAuditSuppress"))
        {
            string advisory = (string?)suppressed.Attribute("Include") ?? "(no Include)";
            ((string?)suppressed.Attribute("Reason")).ShouldNotBeNullOrWhiteSpace($"{advisory} has no Reason.");
            DateOnly until = DateOnly.ParseExact(
                (string?)suppressed.Attribute("Until") ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture);
            until.ShouldBeGreaterThanOrEqualTo(Today, $"{advisory} lapsed on {until}: fix it, or look again and move the date.");
        }
    }

    [Fact]
    public void An_accepted_image_finding_says_why_and_until_when()
    {
        List<Dictionary<string, string>> entries = TrivyIgnoreEntries(
            File.ReadAllLines(Path.Combine(Repository.Root, ".trivyignore.yaml")));

        foreach (Dictionary<string, string> entry in entries)
        {
            string id = entry.GetValueOrDefault("id", "(no id)");
            entry.GetValueOrDefault("statement").ShouldNotBeNullOrWhiteSpace($"{id} has no statement.");
            entry.ContainsKey("expired_at").ShouldBeTrue($"{id} has no expired_at.");
            DateOnly until = DateOnly.ParseExact(entry["expired_at"], "yyyy-MM-dd", CultureInfo.InvariantCulture);
            until.ShouldBeGreaterThanOrEqualTo(Today, $"{id} lapsed on {until}: fix it, or look again and move the date.");
        }
    }

    [Fact]
    public void The_ignore_file_reader_sees_every_entry()
    {
        // The reader is the test's own; check it on a file that has entries.
        string[] lines =
        [
            "# a comment",
            "vulnerabilities:",
            "  - id: CVE-2026-1",
            "    paths: [\"usr/lib/x\"]",
            "    statement: Not reached.",
            "    expired_at: 2027-01-31",
            "  - id: CVE-2026-2",
            "misconfigurations:",
            "  - id: AVD-DS-0002",
            "    statement: \"Quoted: yes\"",
        ];

        List<Dictionary<string, string>> entries = TrivyIgnoreEntries(lines);

        entries.Select(e => e["id"]).ShouldBe(["CVE-2026-1", "CVE-2026-2", "AVD-DS-0002"]);
        entries[0]["expired_at"].ShouldBe("2027-01-31");
        entries[1].ContainsKey("statement").ShouldBeFalse();
        entries[2]["statement"].ShouldBe("Quoted: yes");
    }

    [Fact]
    public void Every_third_party_action_is_pinned_to_a_commit()
    {
        List<string> unpinned = [];
        foreach (string workflow in Directory.EnumerateFiles(Path.Combine(Repository.Root, ".github", "workflows"), "*.yml"))
        {
            foreach (Match uses in UsesPattern().Matches(File.ReadAllText(workflow)))
            {
                string action = uses.Groups["action"].Value;
                string reference = uses.Groups["ref"].Value;

                // GitHub's own actions are trusted at a tag; everyone else's run from a commit.
                if (!action.StartsWith("actions/", StringComparison.Ordinal) && !CommitPattern().IsMatch(reference))
                {
                    unpinned.Add($"{Path.GetFileName(workflow)}: {action}@{reference}");
                }
            }
        }

        unpinned.ShouldBeEmpty();
    }

    [Fact]
    public void The_pinned_trivy_is_past_its_own_advisories()
    {
        // 0.69.4 to 0.69.6 were malicious builds (GHSA-69fq-xp46-6x23); below 0.71.1 a crafted
        // vulnerability database can write outside its directory (GHSA-mcj4-mphf-j9ff).
        string workflow = File.ReadAllText(Path.Combine(Repository.Root, ".github", "workflows", "supply-chain.yml"));
        List<Version> versions = [.. TrivyVersionPattern().Matches(workflow).Select(m => Version.Parse(m.Groups["v"].Value))];

        versions.ShouldNotBeEmpty();
        versions.ShouldAllBe(v => v >= new Version(0, 71, 1));
    }

    /// <summary>The entries of Trivy's YAML ignore file, each as its keys and plain values.</summary>
    private static List<Dictionary<string, string>> TrivyIgnoreEntries(IEnumerable<string> lines)
    {
        List<Dictionary<string, string>> entries = [];
        Dictionary<string, string>? current = null;
        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            if (line.TrimStart().StartsWith('#') || line.Length == 0)
            {
                continue;
            }

            // A top-level key (vulnerabilities:, misconfigurations:) ends the entry before it.
            if (!char.IsWhiteSpace(line[0]))
            {
                current = null;
                continue;
            }

            string trimmed = line.TrimStart();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                current = [];
                entries.Add(current);
                trimmed = trimmed[2..];
            }

            int colon = trimmed.IndexOf(':', StringComparison.Ordinal);
            if (current is null || colon <= 0)
            {
                continue;
            }

            string value = trimmed[(colon + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1];
            }

            current[trimmed[..colon].Trim()] = value;
        }

        return entries;
    }

    [GeneratedRegex(@"^\s*-?\s*uses:\s*(?<action>[^@\s]+)@(?<ref>[^\s#]+)", RegexOptions.Multiline)]
    private static partial Regex UsesPattern();

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex CommitPattern();

    [GeneratedRegex(@"^\s*version:\s*v(?<v>\d+\.\d+\.\d+)\s*$", RegexOptions.Multiline)]
    private static partial Regex TrivyVersionPattern();
}
