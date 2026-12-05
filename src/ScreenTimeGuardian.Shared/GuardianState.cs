using System;
using System.IO;
using System.Text.Json;

namespace ScreenTimeGuardian.Shared;

// Persisted timer state (PLAN.md T1): without it, a reboot during a break
// silently dropped the lock and a reboot during usage handed out a fresh
// budget. Wall-clock UTC is what gets persisted (a monotonic clock does not
// survive a reboot); in-run elapsed stays monotonic in TimerManager.
//
// INVARIANT: corrupt or unreadable state must NEVER trap the machine. Every
// read validates schema and sanity; any failure means "no state" plus one
// loud GuardLog line, and the service falls back to a fresh budget.
// Every write is atomic (temp file + replace) and must never throw: state
// persistence is never allowed to be the reason a lock or unlock fails.
public class GuardianState
{
    public const string CauseUsage = "usage";
    public const string CauseManual = "manual";
    public const string CauseRemote = "remote";

    public int Schema { get; set; } = 1;
    public string MachineId { get; set; } = Environment.MachineName;
    public double UsageAccumulatedSec { get; set; }
    // Absolute wall-clock moment this usage window was due to expire, with
    // full date (UTC). The accumulated seconds alone cannot answer "the
    // machine was off at 14:30 - should it lock now?"; the deadline can.
    // Null = legacy state file (pre-deadline), keep the old restore behavior.
    public DateTime? UsageEndUtc { get; set; }
    public bool OnBreak { get; set; }
    public DateTime? BreakStartUtc { get; set; }
    public DateTime? BreakEndUtc { get; set; }
    public string Cause { get; set; } = CauseUsage;
    // Bonus seconds granted to the CURRENT usage window (HA "+15/+30/+60
    // min", Google Family Link style). Zero for legacy files. Extends the
    // window deadline; cleared when a fresh window is minted.
    public double BonusSec { get; set; }
    // Parent suspended the timeout (HA): the usage clock is stopped and the
    // remaining time is frozen until Resume.
    public bool Suspended { get; set; }
    public double SuspendedRemainingSec { get; set; }
    public DateTime LastSavedUtc { get; set; }

    // baseDir is a test seam: production code always uses the shared
    // %ProgramData%\ScreenTimeGuardian folder, tests point at a temp dir.
    private static string Dir(string? baseDir) => baseDir ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "ScreenTimeGuardian");

    // The documented schema (PLAN.md T1) is camelCase; read it case-insensit-
    // ively too so a hand-written or tool-written state.json parses.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static string StatePath(string? baseDir = null) => Path.Combine(Dir(baseDir), "state.json");
    public static string BreaksPath(string? baseDir = null) => Path.Combine(Dir(baseDir), "breaks.jsonl");

    // Returns null when there is no state yet (first run) OR when the file
    // cannot be trusted (see invariant above).
    public static GuardianState? Load(string? baseDir = null)
    {
        var path = StatePath(baseDir);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var state = JsonSerializer.Deserialize<GuardianState>(File.ReadAllText(path), JsonOptions);
            if (state == null)
            {
                throw new InvalidDataException("state.json deserialized to null");
            }

            var now = DateTime.UtcNow;
            if (state.Schema != 1)
            {
                throw new InvalidDataException($"unknown schema {state.Schema}");
            }
            if (state.LastSavedUtc == default)
            {
                throw new InvalidDataException("missing lastSavedUtc");
            }
            // A state file written "in the future" means the clock stepped
            // backwards or the file travelled between machines. Trusting it
            // could hold the lock until a phantom deadline - drop it.
            if (state.LastSavedUtc > now.AddMinutes(5))
            {
                throw new InvalidDataException("lastSavedUtc is in the future");
            }
            if (state.UsageAccumulatedSec < 0 || double.IsNaN(state.UsageAccumulatedSec))
            {
                throw new InvalidDataException("usageAccumulatedSec is negative or NaN");
            }
            // A negative bonus / frozen remainder cannot come from our writes;
            // if present the file is hand-edited or corrupt. Clamp to zero
            // rather than drop the whole charged day over a minor field.
            if (state.BonusSec < 0 || double.IsNaN(state.BonusSec))
            {
                state.BonusSec = 0;
            }
            if (state.SuspendedRemainingSec < 0 || double.IsNaN(state.SuspendedRemainingSec))
            {
                state.SuspendedRemainingSec = 0;
            }
            // A deadline absurdly far beyond the last save is a corrupt or
            // transplanted file: trusting it could suppress the lock forever.
            if (state.UsageEndUtc.HasValue &&
                state.UsageEndUtc.Value > state.LastSavedUtc.AddDays(2))
            {
                throw new InvalidDataException("usageEndUtc too far in the future");
            }
            if (state.OnBreak)
            {
                if (state.BreakStartUtc == null || state.BreakEndUtc == null)
                {
                    throw new InvalidDataException("onBreak without break timestamps");
                }
                if (state.BreakEndUtc < state.BreakStartUtc)
                {
                    throw new InvalidDataException("breakEndUtc before breakStartUtc");
                }
            }

            return state;
        }
        catch (Exception ex)
        {
            GuardLog.Error($"state invalid, ignoring ({path})", ex);
            return null;
        }
    }

    public void Save(string? baseDir = null)
    {
        try
        {
            var dir = Dir(baseDir);
            Directory.CreateDirectory(dir);
            LastSavedUtc = DateTime.UtcNow;
            var json = JsonSerializer.Serialize(this, JsonOptions);
            // Write-temp-then-rename: a crash mid-write must leave either the
            // old file or the new one, never a truncated one.
            var path = StatePath(baseDir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(path))
            {
                File.Replace(tmp, path, null);
            }
            else
            {
                File.Move(tmp, path);
            }
        }
        catch (Exception ex)
        {
            GuardLog.Error("state save failed", ex);
        }
    }

    // Durable "required breaks" record (PLAN.md T1): one JSON line per break.
    // Append-only; a size cap with rollover exists only behind a parent
    // setting and is deliberately not implemented here.
    public static void AppendBreak(DateTime startUtc, DateTime endUtc, string cause, string? baseDir = null)
    {
        try
        {
            Directory.CreateDirectory(Dir(baseDir));
            var line = JsonSerializer.Serialize(new
            {
                startUtc = startUtc.ToUniversalTime().ToString("o"),
                endUtc = endUtc.ToUniversalTime().ToString("o"),
                cause,
                durationSec = Math.Round((endUtc - startUtc).TotalSeconds, 1)
            });
            File.AppendAllText(BreaksPath(baseDir), line + Environment.NewLine);
        }
        catch (Exception ex)
        {
            GuardLog.Error("breaks.jsonl append failed", ex);
        }
    }

    // What the service should do with persisted state at startup. Pure so the
    // reboot scenarios are testable without a reboot (PLAN.md T1 gate).
    public static StartupPlan PlanStartup(GuardianState? state, DateTime nowUtc)
    {
        if (state == null)
        {
            return new StartupPlan(StartupAction.NoState, TimeSpan.Zero);
        }

        // Parent suspended the timeout: restore the suspended condition (no
        // usage clock, frozen remainder) regardless of any deadline on file.
        if (state.Suspended)
        {
            return new StartupPlan(StartupAction.RestoreSuspended,
                TimeSpan.FromSeconds(state.SuspendedRemainingSec));
        }

        if (state.OnBreak)
        {
            if (state.BreakEndUtc > nowUtc)
            {
                return new StartupPlan(StartupAction.ResumeBreak, state.BreakEndUtc!.Value - nowUtc);
            }

            // The break elapsed while the machine was off: stale protection is
            // cleared at startup anyway; do NOT lock, start a fresh window.
            return new StartupPlan(StartupAction.FreshBudgetAfterElapsedBreak, TimeSpan.Zero);
        }

        // No active break: the USAGE deadline decides what happens on boot.
        // Accumulated seconds alone cannot tell us whether the machine was
        // off when the window expired - the full-date UTC deadline can.
        if (state.UsageEndUtc.HasValue)
        {
            if (nowUtc >= state.UsageEndUtc.Value)
            {
                // 14:00 start, 30-min limit => deadline 14:30. Booting at
                // 14:30+ means the window elapsed while the machine was off:
                // NO immediate lock, start a fresh budget.
                return new StartupPlan(StartupAction.FreshBudgetAfterElapsedUsage, TimeSpan.Zero);
            }

            // Still inside the window: restore the REAL wall-clock remainder
            // (not accumulated seconds - the machine may have been off for a
            // while inside the window).
            return new StartupPlan(StartupAction.RestoreUsageUntilDeadline,
                state.UsageEndUtc.Value - nowUtc);
        }

        // Legacy state without a deadline (older app version): keep the old
        // accumulated-seconds restore - never lose a charged day on upgrade.
        return new StartupPlan(StartupAction.RestoreUsage, TimeSpan.FromSeconds(state.UsageAccumulatedSec));
    }
}

public enum StartupAction
{
    NoState,
    ResumeBreak,
    FreshBudgetAfterElapsedBreak,
    FreshBudgetAfterElapsedUsage,
    RestoreUsage,
    RestoreUsageUntilDeadline,
    RestoreSuspended
}

// Value: remaining break time for ResumeBreak, remaining usage time for
// RestoreUsageUntilDeadline, accumulated usage for RestoreUsage, zero otherwise.
public readonly record struct StartupPlan(StartupAction Action, TimeSpan Value);
