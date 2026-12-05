using System.Text.Json;
using ScreenTimeGuardian.Shared;
using Xunit;

namespace ScreenTimeGuardian.Tests;

// PLAN.md T1 gate: state round-trips, corrupt state is never trusted (never
// traps the machine), and the startup decision is correct for every reboot
// scenario. Every test points at a private temp dir so runs never touch the
// real %ProgramData%\ScreenTimeGuardian state.
public class GuardianStateTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "stg-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static GuardianState FreshState() => new()
    {
        UsageAccumulatedSec = 1234,
        OnBreak = true,
        BreakStartUtc = DateTime.UtcNow.AddMinutes(-2),
        BreakEndUtc = DateTime.UtcNow.AddMinutes(13),
        Cause = GuardianState.CauseUsage
    };

    [Fact]
    public void SaveThenLoadRoundTrips()
    {
        var original = FreshState();
        original.Save(_dir);

        var loaded = GuardianState.Load(_dir);
        Assert.NotNull(loaded);
        Assert.Equal(1, loaded!.Schema);
        Assert.Equal(1234, loaded.UsageAccumulatedSec);
        Assert.True(loaded.OnBreak);
        Assert.Equal(original.BreakStartUtc, loaded.BreakStartUtc);
        Assert.Equal(original.BreakEndUtc, loaded.BreakEndUtc);
        Assert.Equal(GuardianState.CauseUsage, loaded.Cause);
        Assert.NotEqual(default, loaded.LastSavedUtc);
    }

    [Fact]
    public void CamelCaseStateFromPlanSchemaParses()
    {
        // The exact shape PLAN.md T1 documents - hand-written or scripted
        // state must be read just like the service writes it.
        Directory.CreateDirectory(_dir);
        var start = DateTime.UtcNow.AddMinutes(-2).ToString("o");
        var end = DateTime.UtcNow.AddMinutes(13).ToString("o");
        File.WriteAllText(GuardianState.StatePath(_dir), $$"""
            {
              "schema": 1,
              "machineId": "kid-pc",
              "usageAccumulatedSec": 1234,
              "onBreak": true,
              "breakStartUtc": "{{start}}",
              "breakEndUtc": "{{end}}",
              "lastSavedUtc": "{{DateTime.UtcNow.ToString("o")}}"
            }
            """);

        var loaded = GuardianState.Load(_dir);
        Assert.NotNull(loaded);
        Assert.True(loaded!.OnBreak);
        Assert.Equal(1234, loaded.UsageAccumulatedSec);
    }

    [Fact]
    public void LoadReturnsNullWhenFileMissing()
    {
        Assert.Null(GuardianState.Load(_dir));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{}")] // missing lastSavedUtc
    [InlineData("{\"schema\":9,\"lastSavedUtc\":\"2026-01-01T00:00:00Z\"}")] // unknown schema
    [InlineData("{\"schema\":1,\"usageAccumulatedSec\":-5,\"lastSavedUtc\":\"2026-01-01T00:00:00Z\"}")] // negative usage
    public void UntrustedStateIsIgnored(string json)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(GuardianState.StatePath(_dir), json);
        Assert.Null(GuardianState.Load(_dir));
    }

    [Fact]
    public void FutureTimestampsAreIgnored()
    {
        var state = FreshState();
        state.LastSavedUtc = DateTime.UtcNow.AddHours(1);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(GuardianState.StatePath(_dir),
            JsonSerializer.Serialize(state));
        Assert.Null(GuardianState.Load(_dir));
    }

    [Fact]
    public void OnBreakWithoutTimestampsIsIgnored()
    {
        var state = FreshState();
        state.BreakStartUtc = null;
        state.BreakEndUtc = null;
        state.Save(_dir);
        Assert.Null(GuardianState.Load(_dir));
    }

    [Fact]
    public void BreakEndBeforeStartIsIgnored()
    {
        var state = FreshState();
        state.BreakEndUtc = state.BreakStartUtc!.Value.AddMinutes(-5);
        state.Save(_dir);
        Assert.Null(GuardianState.Load(_dir));
    }

    [Fact]
    public void PlanStartupWithoutStateIsFreshBudget()
    {
        var plan = GuardianState.PlanStartup(null, DateTime.UtcNow);
        Assert.Equal(StartupAction.NoState, plan.Action);
        Assert.Equal(TimeSpan.Zero, plan.Value);
    }

    [Fact]
    public void PlanStartupResumesBreakWithRealRemaining()
    {
        var now = DateTime.UtcNow;
        var state = FreshState();
        state.BreakStartUtc = now.AddMinutes(-10);
        state.BreakEndUtc = now.AddSeconds(125);

        var plan = GuardianState.PlanStartup(state, now);
        Assert.Equal(StartupAction.ResumeBreak, plan.Action);
        Assert.InRange(plan.Value.TotalSeconds, 120, 130); // ~125 s, clock skew tolerant
    }

    [Fact]
    public void PlanStartupDoesNotLockAfterBreakElapsedWhileOff()
    {
        var now = DateTime.UtcNow;
        var state = FreshState();
        state.BreakStartUtc = now.AddMinutes(-30);
        state.BreakEndUtc = now.AddMinutes(-15);

        var plan = GuardianState.PlanStartup(state, now);
        Assert.Equal(StartupAction.FreshBudgetAfterElapsedBreak, plan.Action);
        Assert.Equal(TimeSpan.Zero, plan.Value);
    }

    [Fact]
    public void BootAtOrAfterUsageDeadlineStartsFresh_NoImmediateLock()
    {
        // The user's exact case: window started 14:00, 30-min limit -> due
        // 14:30 on a specific date. Booting at 14:30 or later must NOT lock.
        var deadline = new DateTime(2026, 11, 18, 14, 30, 0, DateTimeKind.Utc);
        var state = FreshState();
        state.OnBreak = false;
        state.BreakStartUtc = null;
        state.BreakEndUtc = null;
        state.UsageAccumulatedSec = 1800; // old code restored this and locked in ~0s
        state.UsageEndUtc = deadline;

        foreach (var boot in new[]
        {
            deadline,
            deadline.AddSeconds(1),
            deadline.AddHours(2),           // same day, later
            deadline.AddDays(1),            // next day
            deadline.AddMonths(1)           // different month/year
        })
        {
            var plan = GuardianState.PlanStartup(state, boot);
            Assert.Equal(StartupAction.FreshBudgetAfterElapsedUsage, plan.Action);
            Assert.Equal(TimeSpan.Zero, plan.Value);
        }
    }

    [Fact]
    public void BootBeforeDeadlineRestoresOnlyRealWallClockRemainder()
    {
        // Machine was on at 14:00, off until 14:20, deadline 14:30: restore
        // 10 minutes, not a fresh 30 and not the stale 25-minute charge.
        var now = new DateTime(2026, 11, 18, 14, 20, 0, DateTimeKind.Utc);
        var state = FreshState();
        state.OnBreak = false;
        state.BreakStartUtc = null;
        state.BreakEndUtc = null;
        state.UsageAccumulatedSec = 1500; // stale: from before the power cut
        state.UsageEndUtc = now.AddMinutes(10);

        var plan = GuardianState.PlanStartup(state, now);
        Assert.Equal(StartupAction.RestoreUsageUntilDeadline, plan.Action);
        Assert.InRange(plan.Value.TotalSeconds, 590, 610);
    }

    [Fact]
    public void UsageDeadlineRoundTripsWithFullDate()
    {
        var state = FreshState();
        state.OnBreak = false;
        state.BreakStartUtc = null;
        state.BreakEndUtc = null;
        state.UsageEndUtc = new DateTime(2026, 11, 18, 14, 30, 45, DateTimeKind.Utc);
        state.Save(_dir);

        var loaded = GuardianState.Load(_dir);
        Assert.NotNull(loaded);
        Assert.Equal(state.UsageEndUtc, loaded!.UsageEndUtc);
        Assert.Equal(2026, loaded.UsageEndUtc!.Value.Year);
        Assert.Equal(11, loaded.UsageEndUtc.Value.Month);
        Assert.Equal(18, loaded.UsageEndUtc.Value.Day);
    }

    [Fact]
    public void AbsurdUsageDeadlineIsIgnored()
    {
        var state = FreshState();
        state.OnBreak = false;
        state.BreakStartUtc = null;
        state.BreakEndUtc = null;
        state.UsageEndUtc = DateTime.UtcNow.AddDays(30);
        state.Save(_dir);

        Assert.Null(GuardianState.Load(_dir));
    }

    [Fact]
    public void PlanStartupRestoresAccumulatedUsage()
    {
        var now = DateTime.UtcNow;
        var state = FreshState();
        state.OnBreak = false;
        state.BreakStartUtc = null;
        state.BreakEndUtc = null;
        state.UsageAccumulatedSec = 800;
        // No UsageEndUtc: legacy state from an older build.
        state.UsageEndUtc = null;

        var plan = GuardianState.PlanStartup(state, now);
        Assert.Equal(StartupAction.RestoreUsage, plan.Action);
        Assert.Equal(800, plan.Value.TotalSeconds);
    }

    [Fact]
    public void SuspendedStateRestoresSuspendedWithFrozenRemainder()
    {
        // Parent suspended via HA, then the machine rebooted: the suspended
        // condition (not the usage deadline) must win on boot.
        var now = DateTime.UtcNow;
        var state = FreshState();
        state.OnBreak = false;
        state.BreakStartUtc = null;
        state.BreakEndUtc = null;
        state.Suspended = true;
        state.SuspendedRemainingSec = 1234;
        // A stale future deadline must NOT take precedence over suspended.
        state.UsageEndUtc = now.AddMinutes(30);

        var plan = GuardianState.PlanStartup(state, now);
        Assert.Equal(StartupAction.RestoreSuspended, plan.Action);
        Assert.Equal(1234, plan.Value.TotalSeconds);
    }

    [Fact]
    public void BonusAndSuspendedFieldsRoundTrip()
    {
        var state = FreshState();
        state.OnBreak = false;
        state.BreakStartUtc = null;
        state.BreakEndUtc = null;
        state.BonusSec = 900;
        state.Suspended = true;
        state.SuspendedRemainingSec = 456;
        state.Save(_dir);

        var loaded = GuardianState.Load(_dir);
        Assert.NotNull(loaded);
        Assert.Equal(900, loaded!.BonusSec);
        Assert.True(loaded.Suspended);
        Assert.Equal(456, loaded.SuspendedRemainingSec);
    }

    [Fact]
    public void NegativeBonusIsClampedNotRejected()
    {
        // A hand-edited / corrupt minor field must not drop the whole charged
        // day; clamp bonus to zero and keep the rest of the state.
        var state = FreshState();
        state.OnBreak = false;
        state.BreakStartUtc = null;
        state.BreakEndUtc = null;
        state.UsageEndUtc = null;
        state.BonusSec = -5;
        state.Save(_dir);

        var loaded = GuardianState.Load(_dir);
        Assert.NotNull(loaded);
        Assert.Equal(0, loaded!.BonusSec);
    }

    [Fact]
    public void AppendBreakWritesOneJsonLinePerBreak()
    {
        var start = new DateTime(2026, 11, 18, 9, 15, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 11, 18, 9, 30, 0, DateTimeKind.Utc);
        GuardianState.AppendBreak(start, end, GuardianState.CauseUsage, _dir);
        GuardianState.AppendBreak(start, end, GuardianState.CauseManual, _dir);

        var lines = File.ReadAllLines(GuardianState.BreaksPath(_dir));
        Assert.Equal(2, lines.Length);

        using var doc = JsonDocument.Parse(lines[0]);
        Assert.Equal(start.ToString("o"), doc.RootElement.GetProperty("startUtc").GetString());
        Assert.Equal(end.ToString("o"), doc.RootElement.GetProperty("endUtc").GetString());
        Assert.Equal("usage", doc.RootElement.GetProperty("cause").GetString());
        Assert.Equal(900, doc.RootElement.GetProperty("durationSec").GetDouble());
    }
}
