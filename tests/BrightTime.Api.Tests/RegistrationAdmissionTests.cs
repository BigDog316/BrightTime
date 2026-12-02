using BrightTime.Api.Applications;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Api.Tests;

/// <summary>The gate on a county's application writes (D155), without a database.</summary>
public sealed class RegistrationAdmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TenantId Kettle = new(Guid.NewGuid());

    private static RegistrationAdmission Gate(int concurrent, int queue, int maxWaitSeconds = 30) =>
        new(new RegistrationAdmissionOptions { Concurrent = concurrent, Queue = queue, MaxWaitSeconds = maxWaitSeconds, RetryAfterSeconds = 7 });

    [Fact]
    public async Task Writes_run_a_few_at_a_time_and_the_rest_wait_their_turn_in_the_order_they_came()
    {
        using RegistrationAdmission gate = Gate(concurrent: 2, queue: 3);
        IDisposable first = (await gate.EnterAsync(Kettle, Ct))!;
        IDisposable second = (await gate.EnterAsync(Kettle, Ct))!;

        List<int> order = [];
        Task<IDisposable?>[] waiting = [.. Enumerable.Range(0, 3).Select(i => Waiter(i))];
        await Task.Delay(50, Ct);
        waiting.ShouldAllBe(w => !w.IsCompleted);

        // A fourth waiter finds the queue full and is told at once.
        (await gate.EnterAsync(Kettle, Ct)).ShouldBeNull();

        first.Dispose();
        first.Dispose();
        (await waiting[0]).ShouldNotBeNull();
        waiting[1].IsCompleted.ShouldBeFalse("disposing a place twice frees it once");
        second.Dispose();
        (await waiting[1]).ShouldNotBeNull();
        (await waiting[0])!.Dispose();
        (await waiting[2]).ShouldNotBeNull();
        order.ShouldBe([0, 1, 2]);
        gate.PeakRunning(Kettle).ShouldBe(2);

        async Task<IDisposable?> Waiter(int i)
        {
            IDisposable? place = await gate.EnterAsync(Kettle, Ct);
            lock (order)
            {
                order.Add(i);
            }

            return place;
        }
    }

    [Fact]
    public async Task A_write_that_waits_too_long_is_told_to_try_again_and_leaves_the_queue()
    {
        using RegistrationAdmission gate = Gate(concurrent: 1, queue: 1, maxWaitSeconds: 1);
        using IDisposable held = (await gate.EnterAsync(Kettle, Ct))!;

        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        (await gate.EnterAsync(Kettle, Ct)).ShouldBeNull();
        clock.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900));

        // It left the queue: the next one waits rather than being refused at once.
        Task<IDisposable?> next = gate.EnterAsync(Kettle, Ct).AsTask();
        await Task.Delay(50, Ct);
        next.IsCompleted.ShouldBeFalse();
        held.Dispose();
        using IDisposable? admitted = await next;
        admitted.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_family_that_gives_up_while_waiting_frees_its_place_in_the_queue()
    {
        using RegistrationAdmission gate = Gate(concurrent: 1, queue: 1);
        using IDisposable held = (await gate.EnterAsync(Kettle, Ct))!;
        using CancellationTokenSource gaveUp = new();

        Task<IDisposable?> leaving = gate.EnterAsync(Kettle, gaveUp.Token).AsTask();
        await gaveUp.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(leaving);

        Task<IDisposable?> next = gate.EnterAsync(Kettle, Ct).AsTask();
        await Task.Delay(50, Ct);
        next.IsCompleted.ShouldBeFalse("it waits in the freed place instead of being refused");
        held.Dispose();
        using IDisposable? admitted = await next;
        admitted.ShouldNotBeNull();
    }

    [Fact]
    public async Task One_countys_surge_never_holds_another_county()
    {
        using RegistrationAdmission gate = Gate(concurrent: 1, queue: 0);
        using IDisposable kettle = (await gate.EnterAsync(Kettle, Ct))!;
        (await gate.EnterAsync(Kettle, Ct)).ShouldBeNull();

        using IDisposable? other = await gate.EnterAsync(new TenantId(Guid.NewGuid()), Ct);
        other.ShouldNotBeNull();
    }

    [Fact]
    public void The_refusal_says_how_long_to_wait()
    {
        using RegistrationAdmission gate = Gate(concurrent: 1, queue: 0);
        SharedKernel.Primitives.Error busy = gate.Busy();
        busy.Code.ShouldBe("registration.busy");
        busy.Kind.ShouldBe(SharedKernel.Primitives.ErrorKind.Unavailable);
        busy.Arguments!["retryAfter"].ShouldBe(7);
        gate.RetryAfterSeconds.ShouldBe(7);
    }
}
