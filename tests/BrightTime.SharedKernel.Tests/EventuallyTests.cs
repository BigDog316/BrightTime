namespace BrightTime.SharedKernel.Tests;

/// <summary>D175: a wait returns as soon as it's met, and one that runs out says what it waited for.</summary>
public sealed class EventuallyTests
{
    [Fact]
    public async Task A_wait_returns_as_soon_as_it_is_met()
    {
        int reads = 0;
        (await Eventually.UntilAsync(() => Task.FromResult(++reads), n => n >= 3, "three reads")).ShouldBe(3);
    }

    [Fact]
    public async Task A_wait_that_runs_out_fails_saying_what_it_waited_for_and_last_saw()
    {
        TimeoutException failed = await Should.ThrowAsync<TimeoutException>(
            () => Eventually.UntilAsync(() => Task.FromResult(7), n => n > 7, "more than seven", TimeSpan.FromMilliseconds(200)));
        failed.Message.ShouldBe("Waited 0.2 s for more than seven; the last read was 7.");
        (await Should.ThrowAsync<TimeoutException>(() => Eventually.SomethingAsync<string>(() => null, "a name", TimeSpan.FromMilliseconds(100))))
            .Message.ShouldEndWith("for a name; the last read was null.");
    }
}
