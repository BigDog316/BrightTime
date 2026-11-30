using System.Globalization;
using System.Text.Json;
using BrightTime.Abstractions.Reporting;
using BrightTime.Abstractions.Screening;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Landscape.Contracts;
using BrightTime.Modules.Landscape.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Landscape.Surveys;

/// <summary>One of a choice question's options; a barriers question's are <see cref="BarrierKinds"/>, with no text.</summary>
public sealed record SurveyOption(string Key, string Text);

/// <summary>A question (D140): its key, kind (<see cref="SurveyQuestionKinds"/>), words, whether it must be answered, and its options.</summary>
public sealed record SurveyQuestion(string Key, string Kind, string Text, bool Required, IReadOnlyList<SurveyOption> Options);

/// <summary>A survey as an organiser writes it: its kind, title, introduction and when it closes.</summary>
public sealed record SurveyInput(string? Kind, string? Title, string? Intro, DateTimeOffset? ClosesAt);

/// <summary>A question as an organiser adds it; a choice question's options are one per line.</summary>
public sealed record QuestionInput(string? Kind, string? Text, bool Required, IReadOnlyList<string>? Options);

/// <summary>
/// A survey in the organisers' list, with how many have answered: hidden (null) below the county's
/// <see cref="Threshold"/>, as the results hide it, or the total would unlock a hidden cell there.
/// </summary>
public sealed record SurveyRow(Guid Id, string Kind, string Title, string Status, DateTimeOffset? ClosesAt, long? Responses, int Threshold, DateTimeOffset UpdatedAt);

/// <summary>A survey as its organisers see it.</summary>
public sealed record SurveyView(
    Guid Id, string Kind, string Audience, string Title, string? Intro, string Status, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt,
    IReadOnlyList<SurveyQuestion> Questions, long? Responses, int Threshold);

/// <summary>A neighbourhood someone answering may say they live in.</summary>
public sealed record SurveyPlace(Guid Id, string Name);

/// <summary>An open survey as someone answering it sees it, with the neighbourhoods to choose from, named in the request's language.</summary>
public sealed record SurveyForm(
    Guid Id, string Kind, string Title, string? Intro, DateTimeOffset? ClosesAt, IReadOnlyList<SurveyQuestion> Questions, IReadOnlyList<SurveyPlace> Neighbourhoods);

/// <summary>An open youth survey, and whether this young person has answered it.</summary>
public sealed record YouthSurvey(Guid Id, string Title, DateTimeOffset? ClosesAt, bool Answered);

/// <summary>One answer: the option chosen, the options chosen, a scale of 1 to 5, or words.</summary>
public sealed record AnswerInput(string? Choice, IReadOnlyList<string>? Choices, int? Scale, string? Text);

/// <summary>
/// A response: the neighbourhood and age band, each optional (a young person's band comes from their
/// account), and the answers by question key.
/// </summary>
public sealed record ResponseInput(Guid? Neighbourhood, string? AgeBand, IReadOnlyDictionary<string, AnswerInput>? Answers);

/// <summary>How many chose an option; null when it's hidden as a small count.</summary>
public sealed record OptionCount(string Key, string Text, long? Count);

/// <summary>
/// A question's results: how many answered it, counts per option (or per point of the scale), and a
/// text question's answers, listed only once the survey has as many responses as the threshold.
/// </summary>
public sealed record QuestionResult(string Key, string Kind, string Text, long? Answered, IReadOnlyList<OptionCount> Counts, IReadOnlyList<string> Texts, bool TextsHidden);

/// <summary>Barriers for one neighbourhood or age band (<see cref="Group"/> is its id or band, or empty when not given).</summary>
public sealed record BarrierRow(string Group, long? Responses, IReadOnlyList<long?> Counts);

/// <summary>
/// A survey's results (D140), every count through <see cref="SmallCells"/> at the county's survey
/// threshold, with complementary suppression where a line has a total.
/// </summary>
public sealed record SurveyResults(
    SurveyView Survey, long? Responses, int Threshold, IReadOnlyList<QuestionResult> Questions, IReadOnlyList<string> BarrierKinds,
    IReadOnlyList<BarrierRow> ByNeighbourhood, IReadOnlyList<BarrierRow> ByAgeBand, SuppressionSummary Suppression);

/// <summary>
/// Surveys (M7, D140): the county's organisers write resident and youth surveys; residents answer on
/// a public page without an account, young people in the app; organisers read the results with
/// small counts hidden.
/// </summary>
/// <remarks>
/// <para>
/// <b>Anonymous.</b> A response never names who gave it. A young person's carries only a keyed hash
/// of the survey and their account (<see cref="IBlindIndexer"/>), so they answer once. Nothing about
/// a response is audited, logged with the person, or screened through the audited
/// <c>WritingScreen</c>: any of those would record who answered. Every response is written through
/// <c>landscape.submit_survey_response</c>, which also lets a visitor with no session answer.
/// </para>
/// <para>
/// <b>Screened.</b> Words written in answers go through the platform's screen (D117): personal
/// information refuses the response, saying what to take out, so the answers stay anonymous. A
/// screen that errs refuses too.
/// </para>
/// <para>
/// <b>Results</b> hide small counts at the county's <c>survey</c> threshold (plan/07, T17), and
/// text answers are listed only when at least that many have answered, without their neighbourhood
/// or age band, in alphabetical order rather than the order they came.
/// </para>
/// </remarks>
public sealed class Surveying(
    LandscapeDbContext db,
    ITenantContext tenant,
    AuditTrail audit,
    IClock clock,
    IGeographyQueries geography,
    IIdentityQueries identity,
    IBlindIndexer blind,
    IScreeningService screener)
{
    public const string Saved = "landscape.survey.saved";
    public const string Moved = "landscape.survey.status";

    public const int MaxTitle = 200;
    public const int MaxIntro = 4000;
    public const int MaxQuestions = 30;
    public const int MaxQuestionText = 500;
    public const int MaxOptions = 12;
    public const int MaxOptionText = 200;
    public const int MaxAnswerText = 1000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---- organisers ----------------------------------------------------------------------------

    /// <summary>Every survey, the open ones first, then the newest.</summary>
    public Task<IReadOnlyList<SurveyRow>> SurveysAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<SurveyRow>>(async ct =>
        {
            List<SurveyRecord> rows = await db.Surveys.AsNoTracking().Where(s => s.OrgId == null)
                .OrderBy(s => s.Status == SurveyStatuses.Open ? 0 : s.Status == SurveyStatuses.Draft ? 1 : 2).ThenByDescending(s => s.UpdatedAt)
                .ToListAsync(ct).ConfigureAwait(false);
            Dictionary<Guid, int> counts = await CountsAsync([.. rows.Select(r => r.Id)], ct).ConfigureAwait(false);
            int threshold = await ThresholdAsync(ct).ConfigureAwait(false);
            return [.. rows.Select(r => new SurveyRow(r.Id, r.SurveyKind, r.Title, r.Status, r.ClosesAt,
                SmallCells.Suppress(counts.GetValueOrDefault(r.Id), threshold), threshold, r.UpdatedAt))];
        }, cancellationToken);

    public Task<SurveyView?> SurveyAsync(Guid surveyId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            SurveyRecord? s = await db.Surveys.AsNoTracking().FirstOrDefaultAsync(x => x.Id == surveyId && x.OrgId == null, ct).ConfigureAwait(false);
            return s is null ? null : View(s, (await CountsAsync([s.Id], ct).ConfigureAwait(false)).GetValueOrDefault(s.Id), await ThresholdAsync(ct).ConfigureAwait(false));
        }, cancellationToken);

    /// <summary>
    /// Begins a survey (a draft) when <paramref name="surveyId"/> is null, or changes one. Its kind
    /// changes only while it's a draft; a closing time must be in the future.
    /// </summary>
    public Task<Result<Guid>> SaveAsync(Guid? surveyId, SurveyInput input, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(input);
            string? title = Optional(input.Title);
            string? intro = Optional(input.Intro);
            if (title is null or { Length: > MaxTitle } || intro is { Length: > MaxIntro })
            {
                return Result<Guid>.Failure(Error.Validation("surveys.text", $"A title of up to {MaxTitle} characters, and an introduction of up to {MaxIntro}."));
            }

            if (!SurveyKinds.All.Contains(input.Kind, StringComparer.Ordinal))
            {
                return Result<Guid>.Failure(Error.Validation("surveys.kind", "Choose what the survey is: residents' needs, or young people's voice."));
            }

            DateTimeOffset now = clock.StoredNow();
            if (input.ClosesAt is { } closes && closes <= now)
            {
                return Result<Guid>.Failure(Error.Validation("surveys.closes_at", "A survey closes in the future."));
            }

            SurveyRecord s;
            if (surveyId is { } id)
            {
                SurveyRecord? found = await db.Surveys.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == null, ct).ConfigureAwait(false);
                if (found is null)
                {
                    return Result<Guid>.Failure(NoSurvey());
                }

                if (found.Status != SurveyStatuses.Draft && found.SurveyKind != input.Kind)
                {
                    return Result<Guid>.Failure(Error.Conflict("surveys.not_draft", "Only a draft survey's questions and kind change."));
                }

                s = found;
            }
            else
            {
                s = new SurveyRecord
                {
                    Id = UuidV7.NewId(),
                    TenantId = tenant.TenantId.Value,
                    Status = SurveyStatuses.Draft,
                    IsAnonymous = true,
                    CreatedBy = actor.Value,
                    CreatedAt = now,
                };
                db.Surveys.Add(s);
            }

            s.SurveyKind = input.Kind!;
            s.TargetAudience = SurveyKinds.AudienceOf(input.Kind!);
            s.Title = title;
            s.IntroMd = intro;
            s.ClosesAt = input.ClosesAt?.ToUniversalTime();
            s.UpdatedAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Saved, s.Id, ct).ConfigureAwait(false);
            return Result<Guid>.Success(s.Id);
        }, cancellationToken);

    /// <summary>Adds a question at the end of a draft: a choice question with 2 to 12 options, one barriers question at most.</summary>
    public Task<Result> AddQuestionAsync(Guid surveyId, QuestionInput input, CancellationToken cancellationToken = default) =>
        ChangeQuestionsAsync(surveyId, questions =>
        {
            ArgumentNullException.ThrowIfNull(input);
            string? text = Optional(input.Text);
            if (!SurveyQuestionKinds.All.Contains(input.Kind, StringComparer.Ordinal))
            {
                return Error.Validation("surveys.question_kind", "Choose what kind of question it is.");
            }

            if (text is null or { Length: > MaxQuestionText })
            {
                return Error.Validation("surveys.question_text", $"Write the question, in up to {MaxQuestionText} characters.");
            }

            if (questions.Count >= MaxQuestions)
            {
                return Error.Validation("surveys.too_many", $"A survey has up to {MaxQuestions} questions.");
            }

            List<SurveyOption> options = [];
            if (input.Kind is SurveyQuestionKinds.OneChoice or SurveyQuestionKinds.Multiple)
            {
                List<string> lines = [.. (input.Options ?? []).Select(Optional).OfType<string>().Distinct(StringComparer.Ordinal)];
                if (lines.Count is < 2 or > MaxOptions || lines.Any(l => l.Length > MaxOptionText))
                {
                    return Error.Validation("surveys.options", $"Give 2 to {MaxOptions} different options, one per line, each up to {MaxOptionText} characters.");
                }

                options = [.. lines.Select((l, i) => new SurveyOption("o" + (i + 1).ToString(CultureInfo.InvariantCulture), l))];
            }
            else if (input.Kind == SurveyQuestionKinds.Barriers && questions.Any(q => q.Kind == SurveyQuestionKinds.Barriers))
            {
                return Error.Validation("surveys.one_barriers", "A survey asks about barriers once.");
            }

            int next = questions.Select(q => int.TryParse(q.Key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
            questions.Add(new SurveyQuestion("q" + next.ToString(CultureInfo.InvariantCulture), input.Kind!, text, input.Required, options));
            return null;
        }, cancellationToken);

    /// <summary>Takes a question out of a draft.</summary>
    public Task<Result> RemoveQuestionAsync(Guid surveyId, string key, CancellationToken cancellationToken = default) =>
        ChangeQuestionsAsync(surveyId, questions =>
            questions.RemoveAll(q => q.Key == key) == 0 ? Error.NotFound("surveys.no_question", "There's no such question.") : null, cancellationToken);

    /// <summary>Moves a draft's question one place up, or down.</summary>
    public Task<Result> MoveQuestionAsync(Guid surveyId, string key, bool up, CancellationToken cancellationToken = default) =>
        ChangeQuestionsAsync(surveyId, questions =>
        {
            int at = questions.FindIndex(q => q.Key == key);
            if (at < 0)
            {
                return Error.NotFound("surveys.no_question", "There's no such question.");
            }

            int to = up ? at - 1 : at + 1;
            if (to >= 0 && to < questions.Count)
            {
                (questions[at], questions[to]) = (questions[to], questions[at]);
            }

            return null;
        }, cancellationToken);

    /// <summary>
    /// Opens a draft (it needs a question, and its questions are then fixed), closes an open survey,
    /// or opens a closed one again.
    /// </summary>
    public Task<Result> MoveAsync(Guid surveyId, string status, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            SurveyRecord? s = await db.Surveys.FirstOrDefaultAsync(x => x.Id == surveyId && x.OrgId == null, ct).ConfigureAwait(false);
            if (s is null)
            {
                return Result.Failure(NoSurvey());
            }

            bool allowed = (s.Status, status) is (SurveyStatuses.Draft, SurveyStatuses.Open) or (SurveyStatuses.Open, SurveyStatuses.Closed) or (SurveyStatuses.Closed, SurveyStatuses.Open);
            if (!allowed)
            {
                return Result.Failure(Error.Conflict("surveys.move", "The survey can't move to that state from where it is."));
            }

            DateTimeOffset now = clock.StoredNow();
            if (status == SurveyStatuses.Open)
            {
                if (Questions(s).Count == 0)
                {
                    return Result.Failure(Error.Validation("surveys.no_questions", "Add a question before opening the survey."));
                }

                if (s.ClosesAt is { } closes && closes <= now)
                {
                    return Result.Failure(Error.Validation("surveys.closes_at", "A survey closes in the future."));
                }

                s.OpensAt ??= now;
            }

            s.Status = status;
            s.UpdatedAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Moved, s.Id, ct, ("status", status)).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>A survey's results, small counts hidden. Null when there's no such survey.</summary>
    public Task<SurveyResults?> ResultsAsync(Guid surveyId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            SurveyRecord? s = await db.Surveys.AsNoTracking().FirstOrDefaultAsync(x => x.Id == surveyId && x.OrgId == null, ct).ConfigureAwait(false);
            if (s is null)
            {
                return null;
            }

            int threshold = await ThresholdAsync(ct).ConfigureAwait(false);
            var responses = await db.SurveyResponses.AsNoTracking().Where(r => r.SurveyId == surveyId && r.SubmittedAt != null)
                .Select(r => new { r.Id, r.NeighbourhoodId, r.AgeBand }).ToListAsync(ct).ConfigureAwait(false);
            List<Guid> ids = [.. responses.Select(r => r.Id)];
            List<SurveyAnswerRecord> answers = await db.SurveyAnswers.AsNoTracking().Where(a => ids.Contains(a.ResponseId)).ToListAsync(ct).ConfigureAwait(false);
            List<ReportedBarrierRecord> barriers = await db.ReportedBarriers.AsNoTracking().Where(b => b.ResponseId != null && ids.Contains(b.ResponseId.Value))
                .ToListAsync(ct).ConfigureAwait(false);

            int hidden = 0;
            long total = responses.Count;
            long? shownTotal = SmallCells.Suppress(total, threshold);
            hidden += shownTotal is null ? 1 : 0;

            List<QuestionResult> results = [];
            foreach (SurveyQuestion q in Questions(s))
            {
                List<SurveyAnswerRecord> mine = [.. answers.Where(a => a.QuestionKey == q.Key)];
                long answered = mine.Count;
                if (q.Kind == SurveyQuestionKinds.Text)
                {
                    bool show = total >= threshold;
                    long? shownAnswered = SmallCells.Suppress(answered, threshold);
                    hidden += shownAnswered is null ? 1 : 0;
                    results.Add(new QuestionResult(q.Key, q.Kind, q.Text, shownAnswered, [],
                        show ? [.. mine.Select(a => a.ValueText).OfType<string>().Order(StringComparer.Ordinal)] : [], !show && answered > 0));
                    continue;
                }

                List<SurveyOption> options = q.Kind == SurveyQuestionKinds.Scale
                    ? [.. Enumerable.Range(1, 5).Select(i => new SurveyOption(i.ToString(CultureInfo.InvariantCulture), ""))]
                    : [.. q.Options];
                List<long> counts = [.. options.Select(o => q.Kind == SurveyQuestionKinds.Scale
                    ? (long)mine.Count(a => a.ValueNumber == decimal.Parse(o.Key, CultureInfo.InvariantCulture))
                    : mine.Count(a => a.ValueChoices?.Contains(o.Key) == true))];
                // One answer each: the cells add up to the total, so a lone hidden cell needs a partner.
                bool single = q.Kind is SurveyQuestionKinds.OneChoice or SurveyQuestionKinds.Scale;
                (long?[] cells, long? shownAnswered2, int h) = SmallCells.Column(counts, answered, threshold, complementary: single);
                hidden += h;
                results.Add(new QuestionResult(q.Key, q.Kind, q.Text, shownAnswered2,
                    [.. options.Select((o, i) => new OptionCount(o.Key, o.Text, cells[i]))], [], false));
            }

            // Barriers by neighbourhood and by age band. Each kind's column is suppressed against its
            // county-wide count (shown with the barriers question), so no hidden cell can be found by
            // subtracting; the responses per group likewise against the total.
            (List<BarrierRow> byHood, int hoodHidden) = BarrierTable(
                [.. responses.Select(r => (r.Id, r.NeighbourhoodId?.ToString() ?? ""))], barriers, total, threshold);
            (List<BarrierRow> byBand, int bandHidden) = BarrierTable(
                [.. responses.Select(r => (r.Id, r.AgeBand ?? ""))], barriers, total, threshold);
            hidden += hoodHidden + bandHidden;

            return new SurveyResults(View(s, responses.Count, threshold), shownTotal, threshold, results, BarrierKinds.All, byHood, byBand,
                new SuppressionSummary(threshold, hidden, Complementary: true, Policy: "survey"));
        }, cancellationToken);

    // ---- answering ------------------------------------------------------------------------------

    /// <summary>An open resident survey, for the public page; null when there's none open by that id.</summary>
    public Task<SurveyForm?> PublicFormAsync(Guid surveyId, CancellationToken cancellationToken = default) =>
        FormAsync(surveyId, SurveyAudiences.Resident, cancellationToken);

    /// <summary>An open youth survey, for the app.</summary>
    public Task<SurveyForm?> YouthFormAsync(Guid surveyId, CancellationToken cancellationToken = default) =>
        FormAsync(surveyId, SurveyAudiences.Youth, cancellationToken);

    /// <summary>The youth surveys open now, for a young person (13 to 17), each marked when they've answered; none for anyone else.</summary>
    public async Task<IReadOnlyList<YouthSurvey>> OpenForYouthAsync(UserId youth, CancellationToken cancellationToken = default)
    {
        if (await YouthBandAsync(youth, cancellationToken).ConfigureAwait(false) is null)
        {
            return [];
        }

        return await db.InTransactionAsync<IReadOnlyList<YouthSurvey>>(async ct =>
        {
            DateTimeOffset now = clock.StoredNow();
            List<SurveyRecord> open = await db.Surveys.AsNoTracking().Where(s => s.OrgId == null && s.Status == SurveyStatuses.Open
                    && s.TargetAudience == SurveyAudiences.Youth && (s.OpensAt == null || s.OpensAt <= now) && (s.ClosesAt == null || s.ClosesAt > now))
                .OrderBy(s => s.ClosesAt == null).ThenBy(s => s.ClosesAt).ThenBy(s => s.Title).ToListAsync(ct).ConfigureAwait(false);
            List<YouthSurvey> list = [];
            foreach (SurveyRecord s in open)
            {
                byte[] token = await TokenAsync(s.Id, youth, ct).ConfigureAwait(false);
                bool answered = await db.SurveyResponses.AnyAsync(r => r.SurveyId == s.Id && r.RespondentTokenHash == token, ct).ConfigureAwait(false);
                list.Add(new YouthSurvey(s.Id, s.Title, s.ClosesAt, answered));
            }

            return list;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A resident's response on the public page, with no account. Their age band is theirs to give, or not.</summary>
    public Task<Result> RespondAsResidentAsync(Guid surveyId, ResponseInput input, string? locale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return input.AgeBand is { } band && !SurveyAgeBands.All.Contains(band, StringComparer.Ordinal)
            ? Task.FromResult(Result.Failure(Error.Validation("surveys.age_band", "Choose an age band from the list, or none.")))
            : RespondAsync(surveyId, SurveyAudiences.Resident, null, input.AgeBand, input, locale, cancellationToken);
    }

    /// <summary>
    /// A young person's response in the app: they must be 13 to 17; their age band comes from their
    /// account; the response holds only a keyed hash of the survey and account, so a second is refused.
    /// </summary>
    public async Task<Result> RespondAsYouthAsync(UserId youth, Guid surveyId, ResponseInput input, string? locale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (await YouthBandAsync(youth, cancellationToken).ConfigureAwait(false) is not { } band)
        {
            return Result.Failure(Error.Forbidden("surveys.not_for_you", "This survey is for young people aged 13 to 17."));
        }

        byte[] token = await TokenAsync(surveyId, youth, cancellationToken).ConfigureAwait(false);
        return await RespondAsync(surveyId, SurveyAudiences.Youth, token, band, input, locale, cancellationToken).ConfigureAwait(false);
    }

    // ---- inside --------------------------------------------------------------------------------

    private async Task<Result> RespondAsync(
        Guid surveyId, string audience, byte[]? token, string? band, ResponseInput input, string? locale, CancellationToken cancellationToken)
    {
        if (await FormAsync(surveyId, audience, cancellationToken).ConfigureAwait(false) is not { } form)
        {
            return Result.Failure(Closed());
        }

        if (input.Neighbourhood is { } hood && form.Neighbourhoods.All(n => n.Id != hood))
        {
            return Result.Failure(Error.Validation("surveys.neighbourhood", "Choose a neighbourhood from the list, or none."));
        }

        List<(string Key, string? Text, decimal? Number, string[]? Choices)> rows = [];
        List<string> barriers = [];
        IReadOnlyDictionary<string, AnswerInput> given = input.Answers ?? new Dictionary<string, AnswerInput>(StringComparer.Ordinal);
        if (given.Keys.Any(k => form.Questions.All(q => q.Key != k)))
        {
            return Result.Failure(NotAnAnswer());
        }

        foreach (SurveyQuestion q in form.Questions)
        {
            AnswerInput? a = given.GetValueOrDefault(q.Key);
            (string? text, decimal? number, string[]? choices, bool ok) = Read(q, a);
            if (!ok)
            {
                return Result.Failure(NotAnAnswer());
            }

            if (text is null && number is null && choices is null)
            {
                if (q.Required)
                {
                    return Result.Failure(Error.Validation("surveys.required", "Answer every question marked as needing an answer."));
                }

                continue;
            }

            rows.Add((q.Key, text, number, choices));
            if (q.Kind == SurveyQuestionKinds.Barriers)
            {
                barriers.AddRange(choices!);
            }
        }

        string written = string.Join("\n", rows.Select(r => r.Text).OfType<string>());
        if (written.Length > 0)
        {
            ScreeningOutcome outcome;
            try
            {
                outcome = await screener.ScreenTextAsync(written, new ScreeningContext(
                    AuthorIsMinor: band is "13_14" or "15_17", AudienceIncludesMinor: false, AuthorIsAdultAddressingMinor: false, Surface: "survey"), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                outcome = new ScreeningOutcome(ScreeningDecision.Error, [], new Dictionary<string, double>(StringComparer.Ordinal), null, e.GetType().Name);
            }

            if (outcome.Decision != ScreeningDecision.Pass)
            {
                return Result.Failure(Error.Validation("screening.personal_information",
                    "Take out any phone number, email or home address, social media handle or link before sending this: they can't be shared here."));
            }
        }

        string answers = JsonSerializer.Serialize(rows.Select(r => new { key = r.Key, text = r.Text, number = r.Number, choices = r.Choices }));
        string? language = locale is { Length: > 0 and <= 20 } ? locale : null;
        string[] barrierKinds = [.. barriers.Distinct(StringComparer.Ordinal)];
        Guid responseId = UuidV7.NewId();
        Guid tenantId = tenant.TenantId.Value;
        string outcomeCode = await db.InTransactionAsync(async ct =>
            (await db.Database.SqlQuery<string>(
                    $"select landscape.submit_survey_response({tenantId}::uuid, {surveyId}::uuid, {responseId}::uuid, {audience}::text, {token}::bytea, {input.Neighbourhood}::uuid, {band}::text, {language}::text, {answers}::jsonb, {barrierKinds}::text[]) as \"Value\"")
                .ToListAsync(ct).ConfigureAwait(false)).Single(), cancellationToken).ConfigureAwait(false);
        return outcomeCode switch
        {
            "ok" => Result.Success(),
            "answered" => Result.Failure(Error.Conflict("surveys.answered", "You've answered this survey.")),
            _ => Result.Failure(Closed()),
        };
    }

    /// <summary>Reads one answer against its question: the stored values, or not ok when it doesn't fit.</summary>
    private static (string? Text, decimal? Number, string[]? Choices, bool Ok) Read(SurveyQuestion q, AnswerInput? a)
    {
        if (a is null)
        {
            return (null, null, null, true);
        }

        HashSet<string> keys = q.Kind == SurveyQuestionKinds.Barriers ? [.. BarrierKinds.All] : [.. q.Options.Select(o => o.Key)];
        switch (q.Kind)
        {
            case SurveyQuestionKinds.OneChoice:
                return a.Choice is null ? (null, null, null, true) : keys.Contains(a.Choice) ? (null, null, [a.Choice], true) : (null, null, null, false);
            case SurveyQuestionKinds.Multiple or SurveyQuestionKinds.Barriers:
                List<string> chosen = [.. (a.Choices ?? []).Distinct(StringComparer.Ordinal)];
                return chosen.Count == 0 ? (null, null, null, true) : chosen.All(keys.Contains) ? (null, null, [.. chosen], true) : (null, null, null, false);
            case SurveyQuestionKinds.Scale:
                return a.Scale is null ? (null, null, null, true) : a.Scale is >= 1 and <= 5 ? (null, a.Scale, null, true) : (null, null, null, false);
            default:
                string? text = Optional(a.Text);
                return text is { Length: > MaxAnswerText } ? (null, null, null, false) : (text, null, null, true);
        }
    }

    private async Task<SurveyForm?> FormAsync(Guid surveyId, string audience, CancellationToken cancellationToken)
    {
        SurveyRecord? s = await db.InTransactionAsync(async ct =>
        {
            DateTimeOffset now = clock.StoredNow();
            return await db.Surveys.AsNoTracking().FirstOrDefaultAsync(x => x.Id == surveyId && x.OrgId == null && x.Status == SurveyStatuses.Open
                && x.TargetAudience == audience && (x.OpensAt == null || x.OpensAt <= now) && (x.ClosesAt == null || x.ClosesAt > now), ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        if (s is null)
        {
            return null;
        }

        IReadOnlyList<NeighbourhoodShape> hoods = await geography.GetNeighbourhoodsAsync(tenant.Locale.Code, cancellationToken).ConfigureAwait(false);
        return new SurveyForm(s.Id, s.SurveyKind, s.Title, s.IntroMd, s.ClosesAt, Questions(s),
            [.. hoods.Select(h => new SurveyPlace(h.Id, h.Name)).OrderBy(h => h.Name, StringComparer.CurrentCulture)]);
    }

    private Task<Result> ChangeQuestionsAsync(Guid surveyId, Func<List<SurveyQuestion>, Error?> change, CancellationToken cancellationToken) =>
        db.InTransactionAsync(async ct =>
        {
            SurveyRecord? s = await db.Surveys.FirstOrDefaultAsync(x => x.Id == surveyId && x.OrgId == null, ct).ConfigureAwait(false);
            if (s is null)
            {
                return Result.Failure(NoSurvey());
            }

            if (s.Status != SurveyStatuses.Draft)
            {
                return Result.Failure(Error.Conflict("surveys.not_draft", "Only a draft survey's questions and kind change."));
            }

            List<SurveyQuestion> questions = [.. Questions(s)];
            if (change(questions) is { } refused)
            {
                return Result.Failure(refused);
            }

            s.Definition = JsonSerializer.Serialize(new Definition(questions), Json);
            s.UpdatedAt = clock.StoredNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Saved, s.Id, ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>A barriers table: per group, its responses and each kind's count, suppressed column by column.</summary>
    private static (List<BarrierRow> Rows, int Hidden) BarrierTable(
        IReadOnlyList<(Guid Response, string Group)> responses, IReadOnlyList<ReportedBarrierRecord> barriers, long total, int threshold)
    {
        List<string> groups = [.. responses.Select(r => r.Group).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        Dictionary<Guid, string> groupOf = responses.ToDictionary(r => r.Response, r => r.Group);
        int hidden = 0;
        (long?[] people, _, int h) = SmallCells.Column([.. groups.Select(g => (long)responses.Count(r => r.Group == g))], total, threshold);
        hidden += h;
        long?[][] columns = new long?[BarrierKinds.All.Length][];
        for (int k = 0; k < BarrierKinds.All.Length; k++)
        {
            string kind = BarrierKinds.All[k];
            List<long> cells = [.. groups.Select(g => (long)barriers.Count(b => b.BarrierKind == kind && groupOf.GetValueOrDefault(b.ResponseId!.Value) == g))];
            (columns[k], _, int hk) = SmallCells.Column(cells, cells.Sum(), threshold);
            hidden += hk;
        }

        return ([.. groups.Select((g, i) => new BarrierRow(g, people[i], [.. columns.Select(c => c[i])]))], hidden);
    }

    /// <summary>A young person's age band from their account (13 to 17); null for anyone else.</summary>
    private async Task<string?> YouthBandAsync(UserId youth, CancellationToken ct)
    {
        int? age = await identity.GetLeastAgeOnAsync(youth, DateOnly.FromDateTime(clock.StoredNow().UtcDateTime), ct).ConfigureAwait(false);
        return age switch
        {
            >= 13 and <= 14 => "13_14",
            >= 15 and <= 17 => "15_17",
            _ => null,
        };
    }

    private async Task<byte[]> TokenAsync(Guid surveyId, UserId youth, CancellationToken ct) =>
        await blind.ComputeAsync(tenant.TenantId, $"survey-response:{surveyId:N}:{youth.Value:N}", ct).ConfigureAwait(false);

    private async Task<Dictionary<Guid, int>> CountsAsync(List<Guid> ids, CancellationToken ct) =>
        await db.SurveyResponses.AsNoTracking().Where(r => ids.Contains(r.SurveyId) && r.SubmittedAt != null)
            .GroupBy(r => r.SurveyId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct).ConfigureAwait(false);

    private async Task<int> ThresholdAsync(CancellationToken ct)
    {
        Guid id = tenant.TenantId.Value;
        List<short> found = await db.Database.SqlQuery<short>($"select analytics.min_cell({id}, 'survey') as \"Value\"").ToListAsync(ct).ConfigureAwait(false);
        return found.Count == 0 ? 10 : Math.Max((int)found[0], 5);
    }

    private static SurveyView View(SurveyRecord s, long responses, int threshold) =>
        new(s.Id, s.SurveyKind, s.TargetAudience, s.Title, s.IntroMd, s.Status, s.OpensAt, s.ClosesAt, Questions(s), SmallCells.Suppress(responses, threshold), threshold);

    /// <summary>The questions, a barriers question's options filled in as the barrier kinds.</summary>
    private static List<SurveyQuestion> Questions(SurveyRecord s)
    {
        Definition? d = JsonSerializer.Deserialize<Definition>(s.Definition, Json);
        return [.. (d?.Questions ?? []).Select(q => q.Kind == SurveyQuestionKinds.Barriers
            ? q with { Options = [.. BarrierKinds.All.Select(k => new SurveyOption(k, ""))] }
            : q with { Options = q.Options ?? [] })];
    }

    private Task AuditAsync(string action, Guid subject, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "survey",
            SubjectIds = [subject],
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private static string? Optional(string? text) => text?.Trim() is { Length: > 0 } t ? t : null;

    private static Error NoSurvey() => Error.NotFound("surveys.no_survey", "There's no such survey.");

    private static Error Closed() => Error.NotFound("surveys.closed", "This survey isn't open.");

    private static Error NotAnAnswer() => Error.Validation("surveys.answer", "An answer doesn't fit its question.");

    /// <summary>The stored definition: <c>{ "questions": [...] }</c>.</summary>
    private sealed record Definition(IReadOnlyList<SurveyQuestion>? Questions);
}
