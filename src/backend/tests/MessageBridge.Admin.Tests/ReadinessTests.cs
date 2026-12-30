using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
        using var sink = new FailureLogTests.LogSink();
        using var logs = LoggerFactory.Create(b => b.AddProvider(sink));
        var clock = new ManualClock();
        var calls = 0;
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readiness = new Readiness(cancel =>
        {
            Interlocked.Increment(ref calls);
            started.SetResult(cancel);
            return gate.Task;
        }, clock, logs.CreateLogger<Readiness>());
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
        sink.Lines.ShouldHaveSingleItem().ShouldContain("no answer in time");
        var third = readiness.IsReadyAsync(default);
        gate.SetResult(true);
        (await third).ShouldBeTrue();
        calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_caller_that_resumes_late_does_not_silence_the_next_check()
    {
        using var sink = new FailureLogTests.LogSink();
        using var logs = LoggerFactory.Create(b => b.AddProvider(sink));
        var clock = new ManualClock();
        var checks = new[] { NewGate(), NewGate() };
        var calls = 0;
        var readiness = new Readiness(_ => checks[Interlocked.Increment(ref calls) - 1].Task, clock, logs.CreateLogger<Readiness>());

        var late = new HeldContext();
        var original = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(late);
        var first = readiness.IsReadyAsync(default);
        SynchronizationContext.SetSynchronizationContext(original);
        clock.Advance(Readiness.Limit);
        await late.Resumed.WaitAsync(TimeSpan.FromSeconds(10));
        checks[0].SetResult(true);
        (await readiness.IsReadyAsync(default)).ShouldBeTrue();
        clock.Advance(Readiness.Lifetime);

        var second = readiness.IsReadyAsync(default);
        late.Release();
        (await first).ShouldBeFalse();
        checks[1].SetException(new TimeoutException());
        (await second).ShouldBeFalse();
        calls.ShouldBe(2);
        sink.Lines.Count.ShouldBe(2);
        sink.Lines[0].ShouldContain("no answer in time");
        sink.Lines[1].ShouldContain(nameof(TimeoutException));
    }

    private static TaskCompletionSource<bool> NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Holds the caller's continuation until the test releases it.
    private sealed class HeldContext : SynchronizationContext
    {
        private readonly TaskCompletionSource<Action> _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Resumed => _held.Task;
        internal void Release() => _held.Task.Result();
        public override void Post(SendOrPostCallback d, object? state) => _held.TrySetResult(() => d(state));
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
