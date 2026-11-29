using System.Globalization;
using BrightTime.Modules.Workforce.Curriculum;
using Microsoft.AspNetCore.Http;

namespace BrightTime.Web.Components.Console.Forms;

/// <summary>
/// The curriculum editor's form (D134), read back into a <see cref="CurriculumInput"/>: the details,
/// then numbered rows of sessions and resources. A row the form doesn't carry is skipped, and a
/// blank one is dropped by the library.
/// </summary>
public static class CurriculumForm
{
    /// <summary>The rows written, and three empty ones for more, up to the most allowed.</summary>
    public static int Rows(int written, int most) => Math.Min(most, written + 3);

    public static CurriculumInput Read(IFormCollection form)
    {
        ArgumentNullException.ThrowIfNull(form);
        List<CurriculumSessionInput> sessions = [];
        for (int i = 0; i < CurriculumLibrary.MaxSessions; i++)
        {
            if (form.ContainsKey("session-title-" + i))
            {
                sessions.Add(new CurriculumSessionInput(Value(form, "session-title-" + i), Value(form, "session-objectives-" + i),
                    Value(form, "session-plan-" + i), Whole(form, "session-minutes-" + i)));
            }
        }

        // A resource names its session by number among the sessions kept, so blank rows don't shift it.
        List<int> kept = [.. Enumerable.Range(0, CurriculumLibrary.MaxSessions).Where(i => form.ContainsKey("session-title-" + i)
            && !string.IsNullOrWhiteSpace(Value(form, "session-title-" + i) + Value(form, "session-objectives-" + i) + Value(form, "session-plan-" + i) + Value(form, "session-minutes-" + i)))];
        List<CurriculumResourceInput> resources = [];
        for (int i = 0; i < CurriculumLibrary.MaxResources; i++)
        {
            if (form.ContainsKey("resource-label-" + i))
            {
                int? row = Whole(form, "resource-session-" + i);
                int? session = row is { } r && kept.IndexOf(r - 1) is >= 0 and int at ? at + 1 : row is null ? null : 0;
                resources.Add(new CurriculumResourceInput(Value(form, "resource-label-" + i), Value(form, "resource-link-" + i),
                    Value(form, "resource-kind-" + i), session));
            }
        }

        return new CurriculumInput(Value(form, "slug"), Value(form, "title"), Value(form, "summary"), Whole(form, "age-min"), Whole(form, "age-max"),
            Value(form, "licence"), sessions, resources);
    }

    /// <summary>
    /// What was posted, laid over the curriculum, so a save that's refused shows what the author
    /// typed rather than what's stored. Sessions get stand-in ids for resources to point at.
    /// </summary>
    public static CurriculumView Posted(CurriculumView stored, CurriculumInput input)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(input);
        List<CurriculumSessionView> sessions = [.. (input.Sessions ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Title + s.Objectives + s.Plan) || s.Minutes is not null)
            .Select((s, i) => new CurriculumSessionView(Guid.NewGuid(), i + 1, s.Title ?? "", s.Objectives, s.Plan, s.Minutes))];
        List<CurriculumResourceView> resources = [.. (input.Resources ?? []).Where(r => !string.IsNullOrWhiteSpace(r.Label + r.Link))
            .Select(r => new CurriculumResourceView(Guid.NewGuid(), r.Label ?? "", r.Link ?? "", r.Kind ?? "",
                r.Session is { } n && n >= 1 && n <= sessions.Count ? sessions[n - 1].Id : null))];
        return stored with
        {
            Slug = input.Slug ?? stored.Slug,
            Title = input.Title ?? stored.Title,
            Summary = input.Summary,
            AgeMin = input.AgeMin,
            AgeMax = input.AgeMax,
            Licence = input.Licence ?? stored.Licence,
            Sessions = sessions,
            Resources = resources,
        };
    }

    private static string Value(IFormCollection form, string name) => form[name].ToString();

    private static int? Whole(IFormCollection form, string name) =>
        int.TryParse(form[name].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : null;
}
