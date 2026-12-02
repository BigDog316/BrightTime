using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Privacy;

namespace BrightTime.Api.Applications;

/// <summary>How many of a county's application writes run at once, and how many wait (D155).</summary>
public sealed class RegistrationAdmissionOptions
{
    public const string SectionName = "Registration:Admission";

    /// <summary>Writes running at once per tenant: below the database pool, so reads keep connections.</summary>
    public int Concurrent { get; set; } = 32;

    /// <summary>Writes waiting their turn per tenant; past that, a family is told to try again.</summary>
    public int Queue { get; set; } = 256;

    /// <summary>The longest a write waits for its turn before the family is told to try again.</summary>
    public int MaxWaitSeconds { get; set; } = 10;

    /// <summary>What <c>Retry-After</c> says, and the app tells the family.</summary>
    public int RetryAfterSeconds { get; set; } = 15;
}

/// <summary>
/// Admission control on a family's application writes (D155): the August opening, when a county's
/// families all apply in the same evening. Each tenant has its own gate, so one county's surge
/// never holds another's. A write runs at once if a place is free, else waits its turn, first
/// come first served, for a few seconds; a full queue or a long wait refuses it with
/// <c>registration.busy</c> and <c>Retry-After</c>. Nothing is lost: answers are saved as they
/// are typed, the app keeps the Idempotency-Key it retries with, and the order applications
/// arrive in decides no seats (a lottery or a provider's review does).
/// </summary>
public sealed class RegistrationAdmission : IDisposable
{
    public const string MeterName = "BrightTime.Registration";
    public const string BusyCode = "registration.busy";

    private readonly RegistrationAdmissionOptions _options;
    private readonly ConcurrentDictionary<TenantId, Gate> _gates = new();
    private readonly Meter _meter;
    private readonly Counter<long> _refused;

    public RegistrationAdmission(RegistrationAdmissionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = new RegistrationAdmissionOptions
        {
            Concurrent = Math.Max(1, options.Concurrent),
            Queue = Math.Max(0, options.Queue),
            MaxWaitSeconds = Math.Max(0, options.MaxWaitSeconds),
            RetryAfterSeconds = Math.Max(1, options.RetryAfterSeconds),
        };
        _meter = new Meter(MeterName);
        _refused = _meter.CreateCounter<long>("brighttime.registration.refused", description: "Application writes told to try again.");
        _meter.CreateObservableGauge("brighttime.registration.running", () => _gates.Values.Sum(g => g.Running), description: "Application writes running.");
        _meter.CreateObservableGauge("brighttime.registration.waiting", () => _gates.Values.Sum(g => g.Waiting), description: "Application writes waiting their turn.");
    }

    public int RetryAfterSeconds => _options.RetryAfterSeconds;

    /// <summary>
    /// A place for one write, released when disposed; or null when the family should try again.
    /// </summary>
    public async ValueTask<IDisposable?> EnterAsync(TenantId tenant, CancellationToken ct)
    {
        Gate gate = _gates.GetOrAdd(tenant, _ => new Gate(_options.Concurrent));
        if (gate.Places.Wait(0, CancellationToken.None))
        {
            return gate.Admit();
        }

        if (Interlocked.Increment(ref gate.WaitingCount) > _options.Queue)
        {
            Interlocked.Decrement(ref gate.WaitingCount);
            _refused.Add(1, new KeyValuePair<string, object?>("reason", "queue_full"));
            return null;
        }

        bool admitted;
        try
        {
            // SemaphoreSlim hands places to waiters in the order they began to wait.
            admitted = await gate.Places.WaitAsync(TimeSpan.FromSeconds(_options.MaxWaitSeconds), ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref gate.WaitingCount);
        }

        if (!admitted)
        {
            _refused.Add(1, new KeyValuePair<string, object?>("reason", "waited_too_long"));
            return null;
        }

        return gate.Admit();
    }

    /// <summary>The most writes that have run at once for <paramref name="tenant"/> since the host started.</summary>
    public int PeakRunning(TenantId tenant) => _gates.TryGetValue(tenant, out Gate? gate) ? Volatile.Read(ref gate.PeakCount) : 0;

    public void Dispose()
    {
        _meter.Dispose();
        foreach (Gate gate in _gates.Values)
        {
            gate.Dispose();
        }
    }

    /// <summary>The problem a refused write gets: 503, with how long to wait.</summary>
    public Error Busy() => new(
        ErrorKind.Unavailable,
        BusyCode,
        "Lots of families are applying right now. Nothing is lost; try again in a moment.",
        Arguments: new Dictionary<string, object>(StringComparer.Ordinal) { ["retryAfter"] = _options.RetryAfterSeconds });

    private sealed class Gate(int places) : IDisposable
    {
        public readonly SemaphoreSlim Places = new(places, places);
        public int RunningCount;
        public int WaitingCount;
        public int PeakCount;

        public int Running => Volatile.Read(ref RunningCount);

        public int Waiting => Volatile.Read(ref WaitingCount);

        public Place Admit()
        {
            int running = Interlocked.Increment(ref RunningCount);
            int peak;
            while (running > (peak = Volatile.Read(ref PeakCount)) && Interlocked.CompareExchange(ref PeakCount, running, peak) != peak)
            {
            }

            return new Place(this);
        }

        public void Leave()
        {
            Interlocked.Decrement(ref RunningCount);
            Places.Release();
        }

        public void Dispose() => Places.Dispose();
    }

    private sealed class Place(Gate gate) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                gate.Leave();
            }
        }
    }
}

public static class RegistrationAdmissionEndpoints
{
    /// <summary>
    /// Runs the write only once <see cref="RegistrationAdmission"/> admits it; otherwise 503
    /// <c>registration.busy</c> with <c>Retry-After</c>, audited as a refusal of
    /// <paramref name="action"/> (the endpoint's youth-record promise holds for a refusal too).
    /// </summary>
    public static RouteHandlerBuilder Admitted(this RouteHandlerBuilder builder, string action)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .AddEndpointFilter(async (context, next) =>
            {
                HttpContext http = context.HttpContext;
                RegistrationAdmission admission = http.RequestServices.GetRequiredService<RegistrationAdmission>();
                TenantId tenant = http.RequestServices.GetRequiredService<ITenantContext>().TenantId;
                using IDisposable? place = await admission.EnterAsync(tenant, http.RequestAborted).ConfigureAwait(false);
                if (place is null)
                {
                    Error busy = admission.Busy();
                    http.RequestServices.GetRequiredService<AuditTrail>().Record(new AuditAccess
                    {
                        Action = action,
                        Outcome = AuditOutcome.Deny,
                        SubjectKind = "application",
                        Reason = busy.Code,
                    });
                    http.Response.Headers.RetryAfter = admission.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return ApiProblems.From(busy);
                }

                return await next(context).ConfigureAwait(false);
            })
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }
}
