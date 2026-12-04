using System.Diagnostics;
using System.Globalization;

namespace BrightTime.Testing;

/// <summary>
/// Waiting for what happens after a response: an account the registration makes in the
/// background, an email the dispatcher sends, an audit row written after the send (D175).
/// </summary>
/// <remarks>
/// A wait that runs out fails there, saying what it waited for and what it last saw, rather than
/// letting the test go on and fail later at something that only looks unrelated. The patience is
/// generous because a first run on a cold database or a busy CI runner is slow; a wait that's met
/// returns as soon as it is.
/// </remarks>
internal static class Eventually
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);

    /// <summary>Reads until <paramref name="done"/> holds, then returns what it read.</summary>
    public static async Task<T> UntilAsync<T>(Func<Task<T>> read, Func<T, bool> done, string waitingFor, TimeSpan? within = null)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(done);
        TimeSpan limit = within ?? Patience;
        Stopwatch waited = Stopwatch.StartNew();
        T value = await read();
        while (!done(value))
        {
            if (waited.Elapsed >= limit)
            {
                throw new TimeoutException(string.Create(CultureInfo.InvariantCulture,
                    $"Waited {limit.TotalSeconds:0.#} s for {waitingFor}; the last read was {value?.ToString() ?? "null"}."));
            }

            await Task.Delay(Interval, TestContext.Current.CancellationToken);
            value = await read();
        }

        return value;
    }

    /// <summary>Reads until it gets something.</summary>
    public static Task<T> SomethingAsync<T>(Func<T?> read, string waitingFor, TimeSpan? within = null)
        where T : class =>
        UntilAsync(() => Task.FromResult(read()), v => v is not null, waitingFor, within)!;
}
