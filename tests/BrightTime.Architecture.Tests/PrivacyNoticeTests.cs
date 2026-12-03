using System.Text.Json;
using BrightTime.Modules.Identity.Consent;
using BrightTime.Modules.Integrations.Districts;

namespace BrightTime.Architecture.Tests;

/// <summary>
/// The privacy notice (D168) says what the app declares to the stores (D167): each kind of data
/// declared collected is named in it, each declared not collected is said not to be kept, and what
/// the declarations promise (no tracking, no ads, nothing sold, the wait before deletion, the
/// youngest account) is in its words. A new kind in <c>declarations.json</c> fails here until the
/// notice says it too.
/// </summary>
public sealed class PrivacyNoticeTests
{
    /// <summary>Each declared kind, to words the notice uses for it.</summary>
    private static readonly Dictionary<string, string[]> Collected = new(StringComparer.Ordinal)
    {
        ["Name"] = ["your name"],
        ["Email address"] = ["your email address"],
        ["Phone number"] = ["A phone number"],
        ["User ID"] = ["For your account"],
        ["Device ID"] = ["The device you sign in on"],
        ["Health"] = ["support needs", "allergies or medication"],
        ["Sensitive info"] = ["race or ethnicity", "disability", "immigration status"],
        ["Other financial info"] = ["household income"],
        ["Purchase history"] = ["what was paid, for what, and when"],
        ["Precise location"] = ["precise location"],
        ["Photos"] = ["pictures", "a photo"],
        ["Other user content"] = ["messages, posts, projects"],
        ["Product interaction"] = ["each time someone looks at or changes a young person's record"],
        ["Other data"] = ["the month and year you were born", "their school and grade", "their pronouns"],
    };

    /// <summary>Each kind declared not collected, to the notice's words that say so.</summary>
    private static readonly Dictionary<string, string[]> NotCollected = new(StringComparer.Ordinal)
    {
        ["Coarse location"] = ["rough location for one search, and nothing keeps it"],
        ["Physical address"] = ["We don't keep your home address"],
        ["Payment card details"] = ["Card details go on the payment processor's own page and never reach us"],
        ["Crash and performance data"] = [],
    };

    private static JsonElement Declared()
    {
        string path = Path.Combine(Repository.Root, "src", "BrightTime.Mobile", "Store", "declarations.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }

    [Fact]
    public void Each_kind_declared_collected_is_named_in_the_notice()
    {
        string[] declared = [.. Declared().GetProperty("collected").EnumerateArray().Select(c => c.GetProperty("what").GetString()!)];

        declared.Order(StringComparer.Ordinal).ShouldBe(Collected.Keys.Order(StringComparer.Ordinal),
            "A kind declared to the stores is named in the privacy notice, and this map says where.");
        foreach ((string kind, string[] words) in Collected)
        {
            foreach (string word in words)
            {
                PrivacyNotice.Text.ShouldContain(word, Case.Sensitive, kind);
            }
        }
    }

    [Fact]
    public void Each_kind_declared_not_collected_is_said_not_to_be_kept()
    {
        string[] declared = [.. Declared().GetProperty("notCollected").EnumerateArray().Select(c => c.GetProperty("what").GetString()!)];

        declared.Order(StringComparer.Ordinal).ShouldBe(NotCollected.Keys.Order(StringComparer.Ordinal));
        foreach ((string kind, string[] words) in NotCollected)
        {
            foreach (string word in words)
            {
                PrivacyNotice.Text.ShouldContain(word, Case.Sensitive, kind);
            }
        }
    }

    [Fact]
    public void What_the_declarations_promise_is_in_the_notice()
    {
        JsonElement declared = Declared();
        declared.GetProperty("tracking").GetBoolean().ShouldBeFalse();
        declared.GetProperty("advertising").GetBoolean().ShouldBeFalse();
        declared.GetProperty("dataSold").GetBoolean().ShouldBeFalse();

        PrivacyNotice.Text.ShouldContain("we don't track you across other apps or websites");
        PrivacyNotice.Text.ShouldContain("We show no ads");
        PrivacyNotice.Text.ShouldContain("We never sell your data");
        PrivacyNotice.Text.ShouldContain("Everything is sent encrypted");
        PrivacyNotice.Text.ShouldContain($"we wait {declared.GetProperty("deletion").GetProperty("waitDays").GetInt32()} days");
        PrivacyNotice.Text.ShouldContain($"Anyone {declared.GetProperty("audience").GetProperty("minimumAge").GetInt32()} or older");
    }

    [Fact]
    public void Fill_puts_in_the_county_and_never_leaves_a_blank()
    {
        IReadOnlyList<(bool Heading, string Words)> filled =
            PrivacyNotice.Fill("BrightTime Kettle", "Kettle County", "privacy@kettle.example.org", "the United States");

        string all = string.Join("\n", filled.Select(p => p.Words));
        all.ShouldNotContain("{");
        all.ShouldStartWith("BrightTime Kettle is run for Kettle County.");
        all.ShouldContain("Write to privacy@kettle.example.org");
        all.ShouldContain("The data is kept in the United States.");
        filled.Count(p => p.Heading).ShouldBe(10);
        filled.Where(p => p.Heading).Select(p => p.Words).ShouldAllBe(h => !h.StartsWith('#'));

        string bare = string.Join("\n", PrivacyNotice.Fill("BrightTime Kettle", "Kettle County", null, " ").Select(p => p.Words));
        bare.ShouldContain("Write to the county's BrightTime organisers");
        bare.ShouldContain("The data is kept in the place the county has chosen.");
    }

    [Fact]
    public void The_hash_is_of_the_words_before_the_county_is_filled_in()
    {
        PrivacyNotice.Text.ShouldContain("{name}");
        PrivacyNotice.Hash.ShouldBe(Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(PrivacyNotice.Text))));
        PrivacyNotice.Version.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void The_bill_of_rights_handling_reads_for_any_tenant()
    {
        ParentsBillOfRights.Rights.Count.ShouldBe(8);
        ParentsBillOfRights.Handling.Select(h => h.Label)
            .ShouldBe(["subcontractors", "when_it_ends", "accuracy", "storage", "encryption"]);
        ParentsBillOfRights.Fill(ParentsBillOfRights.Handling[3].Words, "the United States").ShouldContain("kept in the United States,");
        ParentsBillOfRights.Fill(ParentsBillOfRights.Handling[3].Words, null).ShouldNotContain("{");
    }
}
