using System.Globalization;
using System.Text.Json;
using BrightTime.Localisation;
using BrightTime.SharedKernel.Primitives;
using BrightTime.Ui.Shared.Api;

namespace BrightTime.Ui.Shared;

/// <summary>The app's sentences that are built from API values, in one place.</summary>
public static class Words
{
    /// <summary>A sentence the API sent as a key and arguments (D30's "why", notices).</summary>
    public static string Phrase(Text t, Phrase phrase)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(phrase);
        if (!t.Has(phrase.Key))
        {
            // A key this build does not know yet (the API is newer): say nothing rather than a code.
            return string.Empty;
        }

        (string Name, object Value)[] arguments = [.. (phrase.Args ?? new Dictionary<string, JsonElement>()).Select(a => (a.Key, Value(a.Value)))];
        return t.Format(phrase.Key, arguments);

        static object Value(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDecimal(),
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => value.ToString(),
        };
    }

    /// <summary>
    /// What went wrong, in words: the error's own sentence when the catalogue has one, else a
    /// general one. Never the server's English title.
    /// </summary>
    public static string Problem(Text t, ApiProblem problem)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(problem);
        return problem switch
        {
            { Type: ApiProblem.OfflineType } => t["app.error.offline"],
            { Status: 401 } => t["app.error.signed_out"],
            { Status: 429 } => t["app.error.too_many"],
            { Code: ApiProblem.UnclearedCode } => Uncleared(t, problem),
            { Code: ApiProblem.RegistrationBusyCode } => t.Format("error.registration.busy", ("seconds", problem.RetryAfter(15))),
            { Code: { } code } when t.Has("error." + code) => t["error." + code],
            _ => t["site.error.body"],
        };
    }

    /// <summary>
    /// The county's clearance rules refused (D99): that this person isn't cleared here, the kinds
    /// not on file and expired, and who can record them. The console's notice, in the same words.
    /// </summary>
    private static string Uncleared(Text t, ApiProblem problem)
    {
        List<string> sentences = [t["clearances.gate.closed"]];
        if (Kinds(problem.Argument("missing")) is { Length: > 0 } missing)
        {
            sentences.Add(t.Format("clearances.missing", ("kinds", missing)) + ".");
        }

        if (Kinds(problem.Argument("expired")) is { Length: > 0 } expired)
        {
            sentences.Add(t.Format("clearances.expired", ("kinds", expired)) + ".");
        }

        sentences.Add(t["clearances.gate.ask"]);
        return string.Join(' ', sentences);

        // A kind this build doesn't know yet (the API is newer) is left out rather than shown as a code.
        string Kinds(IReadOnlyList<string> kinds) =>
            string.Join(", ", kinds.Where(k => t.Has("clearance.kind." + k)).Select(k => t["clearance.kind." + k]));
    }

    /// <summary>
    /// Why a password sign-in failed. A wrong password and an unknown address read the same (T21):
    /// the server refuses both, and a locked account, with a 400. Anything else (offline, a server or
    /// gateway failure, too many tries) is said as what it is, never as a wrong password.
    /// </summary>
    public static string SignInFailed(Text t, ApiProblem problem)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(problem);
        return problem.Status == 400 ? t["app.sign_in.failed"] : Problem(t, problem);
    }

    /// <summary>The price line of a result.</summary>
    public static string Price(Text t, Cost cost)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(cost);
        return cost switch
        {
            { IsFree: true } => t["listing.price.free"],
            { FromCents: { } cents } => t.Format("finder.results.price_from", ("price", t.Money(cents))),
            _ => t["finder.results.price_varies"],
        };
    }

    /// <summary>The ages a listing is for, or null when it does not say.</summary>
    public static string? Ages(Text t, int? min, int? max)
    {
        ArgumentNullException.ThrowIfNull(t);
        return (min, max) switch
        {
            ({ } a, { } b) => t.Format("listing.ages.range", ("min", a), ("max", b)),
            ({ } a, null) => t.Format("listing.ages.from", ("min", a)),
            (null, { } b) => t.Format("listing.ages.up_to", ("max", b)),
            _ => null,
        };
    }

    /// <summary>The <c>yyyy-MM</c> the API takes for a birth month.</summary>
    public static string BirthMonth(int year, int month) =>
        new DateOnly(year, month, 1).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether a birth month is under 13 on <paramref name="today"/>, by the server's younger
    /// reading. For the screens only; the server decides.
    /// </summary>
    public static bool IsUnder13(int year, int month, DateOnly today) =>
        Age.BandFromBirthMonth(new DateOnly(year, month, 1), today).IsCoppaProtected();

    /// <summary>How old someone is, in the app's language's digits.</summary>
    public static string YearsOld(Text t, DateOnly dateOfBirth, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(t);
        return Age.YearsOn(dateOfBirth, today).ToString(t.Culture);
    }

    /// <summary>A school grade in words: pre-K (-1), kindergarten (0), or a numbered grade.</summary>
    public static string Grade(Text t, short grade)
    {
        ArgumentNullException.ThrowIfNull(t);
        return grade switch
        {
            -1 => t["app.household.grade.prek"],
            0 => t["app.household.grade.kindergarten"],
            _ => t.Format("app.household.grade.numbered", ("grade", grade)),
        };
    }

    /// <summary>
    /// One of an activity's rules as a family reads it before applying: "Aged 8 to 14 on 1
    /// September", "In grade 3 to grade 8". Which neighbourhoods, badge or playlist isn't named:
    /// the public rules carry only their ids.
    /// </summary>
    public static string Rule(Text t, EligibilityRule rule)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(rule);
        RuleSettings c = rule.Config;
        switch (rule.Kind)
        {
            case "age_at_start" when Ages(t, c.Min, c.Max) is { } ages:
                return c.On is { } on
                    ? t.Format("app.apply.rule.age_on", ("ages", ages), ("date", t.DateShort(on)))
                    : t.Format("app.apply.rule.age", ("ages", ages));
            case "grade_range" when (c.Min, c.Max) is ({ } a, { } b):
                return t.Format("app.apply.rule.grades", ("min", Grade(t, (short)a)), ("max", Grade(t, (short)b)));
            case "grade_range" when c.Min is { } a:
                return t.Format("app.apply.rule.grade_from", ("min", Grade(t, (short)a)));
            case "grade_range" when c.Max is { } b:
                return t.Format("app.apply.rule.grade_up_to", ("max", Grade(t, (short)b)));
            default:
                return RuleKind(t, rule.Kind);
        }
    }

    /// <summary>What a rule is about, for a verdict: "Age", "School grade", "Where they live".</summary>
    public static string RuleKind(Text t, string kind)
    {
        ArgumentNullException.ThrowIfNull(t);
        return t.Has("app.apply.rule.kind." + kind) ? t["app.apply.rule.kind." + kind] : t["app.apply.rule.kind.other"];
    }

    /// <summary>A month's name in the app's language, for the age question.</summary>
    public static string MonthName(Text t, int month)
    {
        ArgumentNullException.ThrowIfNull(t);
        return t.Culture.DateTimeFormat.GetMonthName(month);
    }
}
