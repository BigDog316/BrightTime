using System.Text.RegularExpressions;

namespace BrightTime.Architecture.Tests;

/// <summary>
/// The consoles look finished (D202): every table on the website has a class that <c>app.css</c>
/// gives ruled rows, a list of filter links is a row, and a field's text boxes are styled like its
/// selects, with an edge that can be seen. A table with no class, or a class the stylesheet never
/// names, rendered as a browser's bare table: no lines between rows, a header that looks like the
/// data. The applications queue and the roster shipped that way, the queue's filter links as a
/// bulleted list, and the roster's reason as a bare browser text box.
/// Every table also scrolls inside itself, and a filter form's controls are fields (D203): the audit
/// log's table pushed the whole page sideways, and its filters were bare browser controls.
/// </summary>
public sealed partial class StylesheetTests
{
    private static readonly string Web = Path.Combine(Repository.Root, "src", "BrightTime.Web");

    [Fact]
    public void Every_table_has_a_class_the_stylesheet_rules()
    {
        HashSet<string> ruled = RuledTableClasses();
        ruled.ShouldNotBeEmpty();

        List<string> bare = [];
        foreach (string file in Pages())
        {
            string text = File.ReadAllText(file);
            foreach (Match table in Table().Matches(text))
            {
                string[] classes = table.Groups["class"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!classes.Any(ruled.Contains))
                {
                    bare.Add($"{Path.GetRelativePath(Web, file)}: <table{table.Groups["attributes"].Value}>");
                }
            }
        }

        bare.ShouldBeEmpty(
            "Give each a class from the table rule in app.css (data-table if it has none of its own): "
            + string.Join(", ", ruled.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public void Every_table_scrolls_inside_itself()
    {
        List<string> loose = [];
        foreach (string file in Pages())
        {
            string text = File.ReadAllText(file);
            foreach (Match table in Table().Matches(text))
            {
                string before = text[..table.Index].TrimEnd();
                if (!before.EndsWith("<div class=\"table-scroll\">", StringComparison.Ordinal))
                {
                    loose.Add($"{Path.GetRelativePath(Web, file)}: <table{table.Groups["attributes"].Value}>");
                }
            }
        }

        loose.ShouldBeEmpty("Put each straight inside <div class=\"table-scroll\">, so a wide one never scrolls the page sideways");
    }

    [Fact]
    public void A_filter_forms_controls_are_fields()
    {
        List<string> bare = [];
        foreach (string file in Pages())
        {
            foreach (Match form in FilterForm().Matches(File.ReadAllText(file)))
            {
                bare.AddRange(BareLabel().Matches(form.Value).Select(l => $"{Path.GetRelativePath(Web, file)}: {l.Value}"));
            }
        }

        bare.ShouldBeEmpty("Give each control a <div class=\"field\"> with a <label for>, as the other filter forms do");
    }

    [Fact]
    public void Filter_links_are_a_row_not_a_bulleted_list()
    {
        string css = Stylesheet();
        bool filterLinks = Pages().Any(f => File.ReadAllText(f).Contains("<nav class=\"filters\"", StringComparison.Ordinal));

        filterLinks.ShouldBeTrue("the applications queue filters by status with links");
        css.ShouldContain("nav.filters ul {");
        Rule(css, "nav.filters ul").ShouldContain("list-style: none");
        Rule(css, "nav.filters a[aria-current=\"page\"]").ShouldContain("font-weight");
    }

    [Fact]
    public void A_fields_text_boxes_look_like_its_selects_with_an_edge_that_can_be_seen()
    {
        string css = Stylesheet();
        Match rule = CssRule().Matches(css).First(r =>
            r.Groups["selectors"].Value.Split(',').Any(s => s.Trim() == ".field select"));
        string[] selectors = [.. rule.Groups["selectors"].Value.Split(',').Select(s => s.Trim())];

        selectors.ShouldContain(".field input:not([type])");
        selectors.ShouldContain(".field input[type=\"text\"]");
        selectors.ShouldContain(".field textarea");
        // The line colour is about 1.4:1 against the page; a control's edge needs 3:1 (WCAG 1.4.11).
        rule.Groups["body"].Value.ShouldContain("border: 1px solid var(--bt-muted)");
    }

    /// <summary>The classes in the selector lists of each rule that collapses a table's borders.</summary>
    private static HashSet<string> RuledTableClasses()
    {
        HashSet<string> classes = new(StringComparer.Ordinal);
        foreach (Match rule in CssRule().Matches(Stylesheet()))
        {
            if (!rule.Groups["body"].Value.Contains("border-collapse: collapse", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (string selector in rule.Groups["selectors"].Value.Split(','))
            {
                Match only = SingleClass().Match(selector.Trim());
                if (only.Success)
                {
                    classes.Add(only.Groups[1].Value);
                }
            }
        }

        return classes;
    }

    private static string Rule(string css, string selector)
    {
        Match rule = CssRule().Matches(css).FirstOrDefault(r =>
            r.Groups["selectors"].Value.Split(',').Any(s => s.Trim() == selector))
            ?? throw new InvalidOperationException($"app.css has no rule for {selector}.");
        return rule.Groups["body"].Value;
    }

    private static string Stylesheet() =>
        CssComment().Replace(File.ReadAllText(Path.Combine(Web, "wwwroot", "app.css")), "");

    private static IEnumerable<string> Pages() =>
        Directory.EnumerateFiles(Path.Combine(Web, "Components"), "*.razor", SearchOption.AllDirectories);

    [GeneratedRegex(@"<table(?<attributes>(?:\s+class=""(?<class>[^""]*)"")?[^>]*)>")]
    private static partial Regex Table();

    [GeneratedRegex(@"<form\b[^>]*class=""filters""[^>]*>.*?</form>", RegexOptions.Singleline)]
    private static partial Regex FilterForm();

    [GeneratedRegex(@"<label>[^<]*")]
    private static partial Regex BareLabel();

    [GeneratedRegex(@"(?<selectors>[^{}]+)\{(?<body>[^{}]*)\}")]
    private static partial Regex CssRule();

    [GeneratedRegex(@"^\.([A-Za-z][\w-]*)$")]
    private static partial Regex SingleClass();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CssComment();
}
