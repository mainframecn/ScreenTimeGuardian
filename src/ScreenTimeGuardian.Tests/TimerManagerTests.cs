using ScreenTimeGuardian.Service;
using ScreenTimeGuardian.Shared;
using Xunit;

namespace ScreenTimeGuardian.Tests;

// TimerManager against real short timers (PLAN.md T1 gate): a restored budget
// is charged immediately, and a resumed break runs to its persisted end and
// leaves the durable record behind. Time bounds are generous - these only
// fail on real regressions, never on CI scheduling jitter.
public class TimerManagerTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "stg-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void StartPersistsFullDateUsageDeadline()
    {
        var tm = new TimerManager(null, _dir);
        try
        {
            var before = DateTime.UtcNow;
            tm.Start(new AppConfig { UsageDurationMinutes = 30, BreakDurationMinutes = 15 },
                excludeIdleTime: false);

            var state = GuardianState.Load(_dir);
            Assert.NotNull(state);
            Assert.NotNull(state!.UsageEndUtc);
            // Full date+time, not just a time-of-day: 30 min from the boot
            // moment on an exact date.
            Assert.InRange(state.UsageEndUtc!.Value, before.AddMinutes(29), before.AddMinutes(31));
            Assert.Equal(before.Date, state.UsageEndUtc.Value.Date);
        }
        finally
        {
            tm.Stop();
        }
    }

    [Fact]
    public async Task RestoredUsageIsChargedImmediately()
    {
        var tm = new TimerManager(null, _dir);
        try
        {
            var config = new AppConfig { UsageDurationMinutes = 1 }; // 60 s budget
            tm.Start(config, excludeIdleTime: false, restoredUsageSec: 55);

            // First tick lands within ~1 s; 60 - 55 = 5 s of real remaining.
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (tm.RemainingUsage.TotalSeconds <= 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }

            Assert.True(tm.RemainingUsage.TotalSeconds > 0, "usage tick never ran");
            // 5 s expected; allow generous tick slack but never a full budget.
            Assert.InRange(tm.RemainingUsage.TotalSeconds, 0, 15);
        }
        finally
        {
            tm.Stop();
        }
    }

    [Fact]
    public async Task ResumedBreakEndsAtPersistedEndAndWritesHistory()
    {
        var tm = new TimerManager(null, _dir);
        try
        {
            var ended = new TaskCompletionSource();
            tm.OnBreakTimeReached += () => ended.TrySetResult();

            // Simulates the reboot scenario: a break that started 40 s ago and
            // has ~3 s left on the wall clock when the service comes back.
            tm.ResumeBreak(DateTime.UtcNow.AddSeconds(-40), DateTime.UtcNow.AddSeconds(3),
                GuardianState.CauseUsage);

            var finished = await Task.WhenAny(ended.Task, Task.Delay(20000));
            Assert.Same(ended.Task, finished);

            // The durable record gains exactly one line for the break.
            var lines = File.ReadAllLines(GuardianState.BreaksPath(_dir));
            Assert.Single(lines);
            Assert.Contains("usage", lines[0]);

            // And the persisted state is a fresh budget with no break.
            var state = GuardianState.Load(_dir);
            Assert.NotNull(state);
            Assert.False(state!.OnBreak);
            Assert.InRange(state.UsageAccumulatedSec, 0, 5);
        }
        finally
        {
            tm.Stop();
        }
    }

    [Fact]
    public async Task ManualBreakIsPersistedWithItsCause()
    {
        var tm = new TimerManager(null, _dir);
        try
        {
            var locked = new TaskCompletionSource();
            tm.OnUsageTimeReached += () => locked.TrySetResult();

            tm.Start(new AppConfig { UsageDurationMinutes = 30, BreakDurationMinutes = 1 },
                excludeIdleTime: false);
            tm.StartBreak(GuardianState.CauseManual); // STG_LOCK: the Config utility button
            await Task.WhenAny(locked.Task, Task.Delay(5000));

            var state = GuardianState.Load(_dir);
            Assert.NotNull(state);
            Assert.True(state!.OnBreak);
            Assert.Equal(GuardianState.CauseManual, state.Cause);

            // A second STG_LOCK while the break runs must NOT extend it.
            var endBefore = state.BreakEndUtc;
            tm.StartBreak(GuardianState.CauseManual);
            var after = GuardianState.Load(_dir);
            Assert.Equal(endBefore, after!.BreakEndUtc);
        }
        finally
        {
            tm.Stop();
        }
    }

    [Fact]
    public void ParentUnlockMidBreakWritesHistoryLine()
    {
        var tm = new TimerManager(null, _dir);
        try
        {
            tm.Start(new AppConfig { UsageDurationMinutes = 30, BreakDurationMinutes = 15 },
                excludeIdleTime: false);
            tm.StartBreak(GuardianState.CauseManual);
            tm.ResetTimers(excludeIdleTime: false); // parent unlock, break cut short

            // The interrupted break still happened: one line, actual duration.
            var lines = File.ReadAllLines(GuardianState.BreaksPath(_dir));
            Assert.Single(lines);
            Assert.Contains("manual", lines[0]);

            var state = GuardianState.Load(_dir);
            Assert.NotNull(state);
            Assert.False(state!.OnBreak);
        }
        finally
        {
            tm.Stop();
        }
    }

    [Fact]
    public void ShorterBreakDurationRetimesTheRunningBreak()
    {
        var tm = new TimerManager(null, _dir);
        try
        {
            tm.Start(new AppConfig { UsageDurationMinutes = 30, BreakDurationMinutes = 15 },
                excludeIdleTime: false);
            tm.StartBreak(GuardianState.CauseManual);

            // Parent shortens the break while it runs: the timeout must apply
            // to what is on screen NOW, not only to future breaks.
            tm.UpdateConfig(new AppConfig { UsageDurationMinutes = 30, BreakDurationMinutes = 1 });

            var state = GuardianState.Load(_dir);
            Assert.NotNull(state);
            Assert.True(state!.OnBreak);
            var expected = state.BreakStartUtc!.Value.AddMinutes(1);
            Assert.True(Math.Abs((state.BreakEndUtc!.Value - expected).TotalSeconds) < 5,
                $"breakEndUtc {state.BreakEndUtc:O} not retimed to breakStart+1min");
        }
        finally
        {
            tm.Stop();
        }
    }

    [Fact]
    public async Task UsageExpiryPersistsTheBreakBeforeTheEvent()
    {
        var tm = new TimerManager(null, _dir);
        try
        {
            var locked = new TaskCompletionSource();
            tm.OnUsageTimeReached += () => locked.TrySetResult();

            var config = new AppConfig { UsageDurationMinutes = 1, BreakDurationMinutes = 1 };
            tm.Start(config, excludeIdleTime: false, restoredUsageSec: 59); // expires in ~1 s

            var finished = await Task.WhenAny(locked.Task, Task.Delay(15000));
            Assert.Same(locked.Task, finished);

            // The break is on file the moment it starts: a power cut right
            // after the lock must not lose it.
            var state = GuardianState.Load(_dir);
            Assert.NotNull(state);
            Assert.True(state!.OnBreak);
            Assert.NotNull(state.BreakEndUtc);
        }
        finally
        {
            tm.Stop();
        }
    }
}
