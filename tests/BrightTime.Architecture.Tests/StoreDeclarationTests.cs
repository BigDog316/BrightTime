using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BrightTime.Architecture.Tests;

/// <summary>
/// What the app tells the App Store and Google Play (D167) is declared once, in
/// <c>src/BrightTime.Mobile/Store/declarations.json</c>, and held here to what the app is: the
/// privacy manifest lists exactly the declared data, linked and never for tracking; the app asks
/// for exactly the declared permissions and none that would need a declaration nobody made; a
/// permission or device API comes with the data it collects; and the app carries only the declared
/// packages, so an analytics or advertising library can't arrive unnoticed.
/// </summary>
public sealed partial class StoreDeclarationTests
{
    private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";
    private static readonly XNamespace Tools = "http://schemas.android.com/tools";

    private static string Mobile => Path.Combine(Repository.Root, "src", "BrightTime.Mobile");

    /// <summary>Apple's collected data types for privacy manifests.</summary>
    private static readonly HashSet<string> AppleTypes = new(
        new[]
        {
            "Name", "EmailAddress", "PhoneNumber", "PhysicalAddress", "OtherUserContactInfo", "Health", "Fitness",
            "PaymentInfo", "CreditInfo", "OtherFinancialInfo", "PreciseLocation", "CoarseLocation", "SensitiveInfo",
            "Contacts", "EmailsOrTextMessages", "PhotosorVideos", "AudioData", "GameplayContent", "CustomerSupport",
            "OtherUserContent", "BrowsingHistory", "SearchHistory", "UserID", "DeviceID", "PurchaseHistory",
            "ProductInteraction", "AdvertisingData", "OtherUsageData", "CrashData", "PerformanceData",
            "OtherDiagnosticData", "EnvironmentScanning", "Hands", "Head", "OtherDataTypes",
        }.Select(t => "NSPrivacyCollectedDataType" + t),
        StringComparer.Ordinal);

    /// <summary>Google Play's Data safety data types, as "category: type".</summary>
    private static readonly HashSet<string> GoogleTypes = new(StringComparer.Ordinal)
    {
        "Location: Approximate location", "Location: Precise location",
        "Personal info: Name", "Personal info: Email address", "Personal info: User IDs", "Personal info: Address",
        "Personal info: Phone number", "Personal info: Race and ethnicity", "Personal info: Political or religious beliefs",
        "Personal info: Sexual orientation", "Personal info: Other info",
        "Financial info: User payment info", "Financial info: Purchase history", "Financial info: Credit score",
        "Financial info: Other financial info",
        "Health and fitness: Health info", "Health and fitness: Fitness info",
        "Messages: Emails", "Messages: SMS or MMS", "Messages: Other in-app messages",
        "Photos and videos: Photos", "Photos and videos: Videos",
        "Audio files: Voice or sound recordings", "Audio files: Music files", "Audio files: Other audio files",
        "Files and docs: Files and docs", "Calendar: Calendar events", "Contacts: Contacts",
        "App activity: App interactions", "App activity: In-app search history", "App activity: Installed apps",
        "App activity: Other user-generated content", "App activity: Other actions",
        "Web browsing: Web browsing history",
        "App info and performance: Crash logs", "App info and performance: Diagnostics",
        "App info and performance: Other app performance data",
        "Device or other IDs",
    };

    /// <summary>Permissions that would need a declaration or a review this app hasn't made.</summary>
    private static readonly string[] NeverAsked =
    [
        "android.permission.ACCESS_BACKGROUND_LOCATION", "android.permission.READ_CONTACTS", "android.permission.RECORD_AUDIO",
        "android.permission.READ_EXTERNAL_STORAGE", "android.permission.WRITE_EXTERNAL_STORAGE", "android.permission.READ_MEDIA_IMAGES",
        "android.permission.READ_MEDIA_VIDEO", "android.permission.MANAGE_EXTERNAL_STORAGE", "android.permission.READ_PHONE_STATE",
        "android.permission.QUERY_ALL_PACKAGES", "android.permission.SEND_SMS", "android.permission.READ_SMS",
        "android.permission.SYSTEM_ALERT_WINDOW", "com.google.android.gms.permission.AD_ID",
    ];

    private static JsonElement Declared()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Mobile, "Store", "declarations.json")));
        return doc.RootElement.Clone();
    }

    private static HashSet<string> Strings(JsonElement array) =>
        new(array.EnumerateArray().Select(e => e.GetString()!), StringComparer.Ordinal);

    private static HashSet<string> DeclaredApple() =>
        new(Declared().GetProperty("collected").EnumerateArray().Select(c => c.GetProperty("apple").GetString()!), StringComparer.Ordinal);

    /// <summary>A plist dictionary's entries, key to value element.</summary>
    private static Dictionary<string, XElement> Entries(XElement dict)
    {
        Dictionary<string, XElement> entries = new(StringComparer.Ordinal);
        List<XElement> children = [.. dict.Elements()];
        for (int i = 0; i + 1 < children.Count; i += 2)
        {
            children[i].Name.LocalName.ShouldBe("key");
            entries.Add(children[i].Value, children[i + 1]);
        }

        return entries;
    }

    private static Dictionary<string, XElement> Plist(string path) =>
        Entries(XDocument.Load(path, LoadOptions.None).Root!.Element("dict")!);

    private static string Source(string folder) =>
        string.Join('\n', Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(File.ReadAllText));

    [Fact]
    public void The_privacy_manifest_lists_what_is_declared_linked_and_never_for_tracking()
    {
        JsonElement declared = Declared();
        declared.GetProperty("tracking").GetBoolean().ShouldBeFalse();
        declared.GetProperty("advertising").GetBoolean().ShouldBeFalse();
        declared.GetProperty("dataSold").GetBoolean().ShouldBeFalse();

        Dictionary<string, XElement> manifest = Plist(Path.Combine(Mobile, "Platforms", "iOS", "Resources", "PrivacyInfo.xcprivacy"));
        manifest["NSPrivacyTracking"].Name.LocalName.ShouldBe("false");
        manifest["NSPrivacyTrackingDomains"].Elements().ShouldBeEmpty();

        List<string> listed = [];
        foreach (XElement item in manifest["NSPrivacyCollectedDataTypes"].Elements("dict"))
        {
            Dictionary<string, XElement> entry = Entries(item);
            string type = entry["NSPrivacyCollectedDataType"].Value;
            listed.Add(type);
            entry["NSPrivacyCollectedDataTypeLinked"].Name.LocalName.ShouldBe("true", type);
            entry["NSPrivacyCollectedDataTypeTracking"].Name.LocalName.ShouldBe("false", type);
            string.Join(",", entry["NSPrivacyCollectedDataTypePurposes"].Elements("string").Select(p => p.Value))
                .ShouldBe("NSPrivacyCollectedDataTypePurposeAppFunctionality", type);
        }

        listed.Count.ShouldBe(listed.Distinct(StringComparer.Ordinal).Count());
        string.Join(",", listed.Order(StringComparer.Ordinal)).ShouldBe(string.Join(",", DeclaredApple().Order(StringComparer.Ordinal)));
    }

    [Fact]
    public void Every_declared_type_is_one_each_store_knows()
    {
        foreach (JsonElement item in Declared().GetProperty("collected").EnumerateArray())
        {
            string what = item.GetProperty("what").GetString()!;
            AppleTypes.ShouldContain(item.GetProperty("apple").GetString()!, what);
            List<string> google = [.. Strings(item.GetProperty("google"))];
            google.ShouldNotBeEmpty(what);
            google.ShouldAllBe(g => GoogleTypes.Contains(g), what);
            item.GetProperty("examples").GetString().ShouldNotBeNullOrWhiteSpace(what);
            _ = item.GetProperty("optional").GetBoolean();
        }

        foreach (JsonElement item in Declared().GetProperty("notCollected").EnumerateArray())
        {
            item.GetProperty("why").GetString().ShouldNotBeNullOrWhiteSpace(item.GetProperty("what").GetString());
        }
    }

    [Fact]
    public void The_app_asks_for_exactly_the_declared_permissions_and_no_background_ones()
    {
        JsonElement declared = Declared();
        XElement manifest = XDocument.Load(Path.Combine(Mobile, "Platforms", "Android", "AndroidManifest.xml")).Root!;
        List<XElement> uses = [.. manifest.Elements("uses-permission")];
        HashSet<string> removed = new(
            uses.Where(u => (string?)u.Attribute(Tools + "node") == "remove").Select(u => (string)u.Attribute(Android + "name")!),
            StringComparer.Ordinal);
        HashSet<string> asked = new(
            uses.Where(u => u.Attribute(Tools + "node") is null).Select(u => (string)u.Attribute(Android + "name")!),
            StringComparer.Ordinal);

        string.Join(",", asked.Order(StringComparer.Ordinal))
            .ShouldBe(string.Join(",", Strings(declared.GetProperty("android").GetProperty("permissions")).Order(StringComparer.Ordinal)));
        string.Join(",", removed.Order(StringComparer.Ordinal))
            .ShouldBe(string.Join(",", Strings(declared.GetProperty("android").GetProperty("removedPermissions")).Order(StringComparer.Ordinal)));
        foreach (string never in NeverAsked)
        {
            asked.ShouldNotContain(never);
        }

        ((string?)manifest.Element("application")!.Attribute(Android + "allowBackup")).ShouldBe("false");

        Dictionary<string, XElement> plist = Plist(Path.Combine(Mobile, "Platforms", "iOS", "Info.plist"));
        string.Join(",", plist.Keys.Where(k => k.EndsWith("UsageDescription", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            .ShouldBe(string.Join(",", Strings(declared.GetProperty("ios").GetProperty("usageDescriptions")).Order(StringComparer.Ordinal)));
        plist.ShouldNotContainKey("UIBackgroundModes");
        plist.Keys.ShouldNotContain(k => k.StartsWith("NSLocationAlways", StringComparison.Ordinal));
        plist["ITSAppUsesNonExemptEncryption"].Name.LocalName.ShouldBe("false");
        foreach (string usage in Strings(declared.GetProperty("ios").GetProperty("usageDescriptions")))
        {
            plist[usage].Value.ShouldNotBeNullOrWhiteSpace(usage);
        }
    }

    [Fact]
    public void What_the_app_can_reach_comes_with_the_data_it_collects()
    {
        HashSet<string> apple = DeclaredApple();
        HashSet<string> android = Strings(Declared().GetProperty("android").GetProperty("permissions"));
        HashSet<string> notCollected = new(
            Declared().GetProperty("notCollected").EnumerateArray().Select(n => n.GetProperty("what").GetString()!), StringComparer.Ordinal);
        string code = Source(Mobile) + Source(Path.Combine(Repository.Root, "src", "BrightTime.Ui.Shared"));

        if (code.Contains("GeolocationAccuracy.Best", StringComparison.Ordinal) || android.Contains("android.permission.ACCESS_FINE_LOCATION"))
        {
            apple.ShouldContain("NSPrivacyCollectedDataTypePreciseLocation");
        }

        if (code.Contains("GeolocationAccuracy.Low", StringComparison.Ordinal) || android.Contains("android.permission.ACCESS_COARSE_LOCATION"))
        {
            (apple.Contains("NSPrivacyCollectedDataTypeCoarseLocation") || notCollected.Contains("Coarse location"))
                .ShouldBeTrue("Coarse location is either collected or said not to be, and why.");
        }

        if (code.Contains("MediaPicker", StringComparison.Ordinal) || code.Contains("<InputFile", StringComparison.Ordinal))
        {
            apple.ShouldContain("NSPrivacyCollectedDataTypePhotosorVideos");
        }

        if (code.Contains("CapturePhotoAsync", StringComparison.Ordinal))
        {
            android.ShouldContain("android.permission.CAMERA");
        }

        foreach (string never in new[] { "Contacts.Default", "SpeechToText", "MediaPicker.Default.CaptureVideoAsync", "Clipboard.Default.GetTextAsync" })
        {
            code.ShouldNotContain(never, Case.Sensitive, $"{never} would collect what nobody declared.");
        }
    }

    [Fact]
    public void The_app_carries_only_the_declared_packages()
    {
        HashSet<string> found = new(StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> projects = new([Path.Combine(Mobile, "BrightTime.Mobile.csproj")]);
        while (projects.TryDequeue(out string? project))
        {
            if (!seen.Add(Path.GetFullPath(project)))
            {
                continue;
            }

            XDocument xml = XDocument.Load(project);
            foreach (XElement package in xml.Descendants("PackageReference"))
            {
                found.Add((string)package.Attribute("Include")!);
            }

            foreach (XElement reference in xml.Descendants("ProjectReference"))
            {
                projects.Enqueue(Path.Combine(Path.GetDirectoryName(project)!, (string)reference.Attribute("Include")!));
            }
        }

        string.Join(",", found.Order(StringComparer.Ordinal))
            .ShouldBe(string.Join(",", Strings(Declared().GetProperty("packages")).Order(StringComparer.Ordinal)),
                "A new package in the app is looked at for what it collects, then added to declarations.json.");
    }

    [Theory]
    [InlineData("deletion")]
    [InlineData("privacyPolicy")]
    public void Each_address_both_stores_ask_for_is_a_web_page(string declared)
    {
        JsonElement page = Declared().GetProperty(declared);
        string path = page.GetProperty("webPath").GetString()!;
        page.GetProperty("inApp").GetString().ShouldNotBeNullOrWhiteSpace();

        string web = Path.Combine(Repository.Root, "src", "BrightTime.Web", "Components");
        Directory.EnumerateFiles(web, "*.razor", SearchOption.AllDirectories)
            .Count(f => PageDirective().Matches(File.ReadAllText(f)).Any(m => m.Groups[1].Value == path))
            .ShouldBe(1);
    }

    [GeneratedRegex("@page \"([^\"]+)\"")]
    private static partial Regex PageDirective();
}
