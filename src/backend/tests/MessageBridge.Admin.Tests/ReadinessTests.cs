using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class ReadinessTests
{
    [Fact]
    public async Task Concurrent_requests_share_one_check_and_its_answer_until_it_expires()
    {
        var clock = new ManualClock();
        var calls = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readiness = new Readiness(_ =>
        {
            Interlocked.Increment(ref calls);
            return gate.Task;
        }, clock);
        await using var admin = new AdminHost();
        await using var host = admin.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(readiness)));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        var requests = Enumerable.Range(0, 50).Select(_ => client.GetAsync("/health/ready")).ToArray();
        gate.SetResult(true);
        foreach (var response in await Task.WhenAll(requests))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        calls.ShouldBe(1);

        clock.Advance(Readiness.Lifetime - TimeSpan.FromTicks(1));
        (await readiness.IsReadyAsync(default)).ShouldBeTrue();
        calls.ShouldBe(1);
        clock.Advance(TimeSpan.FromTicks(1));
        (await readiness.IsReadyAsync(default)).ShouldBeTrue();
        calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_stop_the_check_for_the_others()
    {
        var calls = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readiness = new Readiness(cancel =>
        {
            Interlocked.Increment(ref calls);
            return gate.Task.WaitAsync(cancel);
        }, new ManualClock());
        using var gone = new CancellationTokenSource();
        var first = readiness.IsReadyAsync(gone.Token);
        var second = readiness.IsReadyAsync(default);
        await gone.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => first);
        gate.SetResult(true);
        (await second).ShouldBeTrue();
        calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_failure_is_remembered_too()
    {
        var calls = 0;
        var failing = new Readiness(_ =>
        {
            Interlocked.Increment(ref calls);
            throw new TimeoutException();
        }, new ManualClock());
        (await failing.IsReadyAsync(default)).ShouldBeFalse();
        (await failing.IsReadyAsync(default)).ShouldBeFalse();
        calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_check_that_hangs_is_cancelled_and_nobody_waits_for_one_that_ignores_it()
    {
        var clock = new ManualClock();
        var calls = 0;
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readiness = new Readiness(cancel =>
        {
            Interlocked.Increment(ref calls);
            started.SetResult(cancel);
            return gate.Task;
        }, clock);
        var first = readiness.IsReadyAsync(default);
        var limit = await started.Task;
        clock.Advance(Readiness.Limit - TimeSpan.FromTicks(1));
        limit.IsCancellationRequested.ShouldBeFalse();
        first.IsCompleted.ShouldBeFalse();
        clock.Advance(TimeSpan.FromTicks(1));
        limit.IsCancellationRequested.ShouldBeTrue();
        (await first).ShouldBeFalse();

        var second = readiness.IsReadyAsync(default);
        clock.Advance(Readiness.Limit);
        (await second).ShouldBeFalse();
        var third = readiness.IsReadyAsync(default);
        gate.SetResult(true);
        (await third).ShouldBeTrue();
        calls.ShouldBe(1);
    }

    // Time only passes in Advance, so nothing here depends on how fast the machine is.
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _now);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, () => callback(state));
            timer.Change(dueTime, period);
            lock (_timers)
            {
                _timers.Add(timer);
            }
            return timer;
        }

        internal void Advance(TimeSpan by)
        {
            var now = Interlocked.Add(ref _now, by.Ticks);
            ManualTimer[] timers;
            lock (_timers)
            {
                timers = [.. _timers];
            }
            foreach (var timer in timers)
            {
                timer.FireIfDue(now);
            }
        }
    }

    private sealed class ManualTimer(ManualClock clock, Action fire) : ITimer
    {
        private long _due = long.MaxValue;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Exchange(ref _due, dueTime < TimeSpan.Zero ? long.MaxValue : clock.GetTimestamp() + dueTime.Ticks);
            return true;
        }

        internal void FireIfDue(long now)
        {
            if (Interlocked.Read(ref _due) <= now)
            {
                Interlocked.Exchange(ref _due, long.MaxValue);
                fire();
            }
        }

        public void Dispose() => Interlocked.Exchange(ref _due, long.MaxValue);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
