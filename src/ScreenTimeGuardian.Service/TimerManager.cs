using Microsoft.Extensions.Logging;
using ScreenTimeGuardian.Shared;

namespace ScreenTimeGuardian.Service;

public class TimerManager
{
    private readonly ILogger? _logger;
    private readonly string? _stateDir;
    private System.Threading.Timer? _usageTimer;
    private System.Threading.Timer? _breakTimer;
    private System.Threading.Timer? _activityCheckTimer;

    private AppConfig _config = new();
    private DateTime _usageStartTime;
    private DateTime? _breakStartTime;
    private DateTime _breakEndUtc;
    private string _breakCause = GuardianState.CauseUsage;
    private bool _isOnBreak;
    private bool _warning5Sent;
    private bool _warning1Sent;
    private double _usageAccumSec;
    private DateTime _lastStateSave = DateTime.MinValue;
    private TimeSpan _remainingUsage;
    private TimeSpan _remainingBreak;

    public event Action? OnUsageTimeReached;
    public event Action? OnBreakTimeReached;
    public event Action<int, int>? OnNotificationWarning; // (minutesLabel, actualSecondsLeft)

    public bool IsOnBreak => _isOnBreak;
    public TimeSpan RemainingUsage => _remainingUsage;
    public TimeSpan RemainingBreak => _remainingBreak;

    // For supervision relaunches: the real wall-clock remainder of the break,
    // computed fresh so a relaunched overlay always gets the true value.
    public TimeSpan BreakRemaining => _isOnBreak ? _breakEndUtc - DateTime.UtcNow : TimeSpan.Zero;
    public DateTime? CurrentBreakEndUtc => _isOnBreak ? _breakEndUtc : null;

    private readonly ActivityMonitor _activityMonitor;

    // Long-absence exclusion: idle beyond the threshold stops counting.
    // Per-second idle subtraction would hand out free time for movie/gamepad
    // sessions (XInput does not refresh LASTINPUTINFO), so it is deliberately
    // NOT done. Toggled via Start(excludeIdleTime:) and ResetTimers().
    private bool _excludeIdleTime = true;

    // stateDir is a test seam; null means the real %ProgramData% location.
    public TimerManager(ILogger? logger = null, string? stateDir = null)
    {
        _logger = logger;
        _stateDir = stateDir;
        _activityMonitor = new ActivityMonitor(idleThresholdSeconds: 300);
    }

    // restoredUsageSec / restoredUsageEndUtc: what was charged before the
    // machine went down (PLAN.md T1). The deadline form is authoritative -
    // it is the full-date wall-clock moment this window was due to expire.
    public void Start(AppConfig config, bool excludeIdleTime = true,
        double restoredUsageSec = 0, DateTime? restoredUsageEndUtc = null,
        double restoredRemainingSec = -1)
    {
        _config = config;
        _excludeIdleTime = excludeIdleTime;
        if (restoredRemainingSec >= 0)
        {
            // Remaining time is authoritative when the parent changed the
            // usage limit while the machine was off (deadline came from the
            // old limit): restore exactly the real wall-clock remainder.
            _usageAccumSec = Math.Max(0,
                TimeSpan.FromMinutes(config.UsageDurationMinutes).TotalSeconds - restoredRemainingSec);
            _usageStartTime = DateTime.UtcNow - TimeSpan.FromSeconds(_usageAccumSec);
        }
        else if (restoredUsageEndUtc.HasValue)
        {
            // Derive everything from the saved deadline, never from seconds
            // alone: a machine that was off for 20 minutes inside a window
            // must come back with only the real remainder, not a fresh budget
            // and not a charge for the time it was powered down.
            _usageStartTime = restoredUsageEndUtc.Value - TimeSpan.FromMinutes(config.UsageDurationMinutes);
            _usageAccumSec = Math.Max(0, (DateTime.UtcNow - _usageStartTime).TotalSeconds);
        }
        else
        {
            _usageAccumSec = Math.Max(0, restoredUsageSec);
            _usageStartTime = DateTime.UtcNow - TimeSpan.FromSeconds(_usageAccumSec);
        }
        _isOnBreak = false;
        _warning5Sent = false;
        _warning1Sent = false;
        _remainingUsage = TimeSpan.FromMinutes(config.UsageDurationMinutes) -
                          TimeSpan.FromSeconds(_usageAccumSec);

        // Event-driven activity is dead: a session-0 service receives no input
        // events, so UpdateActivity() never fires and OnBecameIdle would freeze
        // the clock forever. Idle detection uses GetSystemIdleTime() (LASTINPUTINFO)
        // polled in OnUsageTick instead; the event plumbing stays for future
        // user-session channels but drives nothing here.

        _usageTimer = new System.Threading.Timer(OnUsageTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        _activityCheckTimer = new System.Threading.Timer(_ =>
        {
            _activityMonitor.CheckIdleStatus();
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));

        // Persist immediately: a hard power-off seconds after boot must not
        // lose the restored budget either.
        SaveState();

        _logger?.LogInformation("TimerManager started. Usage limit: {Minutes} min, restored usage: {Sec}s",
            config.UsageDurationMinutes, restoredUsageSec);
    }

    public void Stop()
    {
        // Graceful stop keeps the charged budget (a service restart must not
        // reset the usage day). Hard power-off is covered by the periodic save.
        SaveState();
        _usageTimer?.Dispose();
        _breakTimer?.Dispose();
        _activityCheckTimer?.Dispose();
    }

    public void ResetTimers(bool excludeIdleTime = true)
    {
        _logger?.LogInformation("Timers reset by parent override.");
        if (_isOnBreak && _breakStartTime != null)
        {
            // The parent unlock cut the break short, but the break happened:
            // it gets its history line (start -> now) before the state resets.
            GuardianState.AppendBreak(_breakStartTime.Value, DateTime.UtcNow, _breakCause, _stateDir);
        }
        Stop();
        Start(_config, excludeIdleTime);
    }

    // Parent saved new limits while the service kept running: adopt them in
    // place. Usage charged so far is preserved (elapsed derives from
    // _usageStartTime), totals re-evaluate on the next tick, and the warning
    // flags drop so the new thresholds fire again at the right moments.
    // A changed break duration retimes a RUNNING break too: the parent changes
    // the timeout to affect what is happening right now, not only future
    // breaks. The end is recomputed from the fixed break start and persisted
    // at once, so live and saved state still cannot disagree.
    public void UpdateConfig(AppConfig config)
    {
        var oldBreakMinutes = _config.BreakDurationMinutes;
        _config = config;
        _warning5Sent = false;
        _warning1Sent = false;

        if (_isOnBreak && _breakStartTime != null && config.BreakDurationMinutes != oldBreakMinutes)
        {
            _breakEndUtc = _breakStartTime.Value + TimeSpan.FromMinutes(config.BreakDurationMinutes);
            SaveState();
            _logger?.LogInformation("Running break retimed to {Minutes} min.", config.BreakDurationMinutes);
        }

        _logger?.LogInformation("Config reloaded. Usage limit: {Minutes} min, break: {Break} min",
            config.UsageDurationMinutes, config.BreakDurationMinutes);
    }

    private void OnUsageTick(object? state)
    {
        if (_isOnBreak) return;

        // Idle exclusion: absent user -> clock frozen, no time charged.
        // LASTINPUTINFO is system-wide, so this freezes whenever NOBODY at the
        // desk typed or moved the mouse for the full threshold (300 s).
        if (_excludeIdleTime && ActivityMonitor.GetSystemIdleTime().TotalSeconds >= 300)
        {
            _usageStartTime = DateTime.UtcNow - TimeSpan.FromSeconds(_usageAccumSec);
            return;
        }

        var elapsed = DateTime.UtcNow - _usageStartTime;
        _usageAccumSec = elapsed.TotalSeconds;
        var totalTime = TimeSpan.FromMinutes(_config.UsageDurationMinutes);
        _remainingUsage = totalTime - elapsed;

        if (_remainingUsage.TotalSeconds <= 0)
        {
            _logger?.LogInformation("Usage time expired. Starting break.");
            StartBreak();
            return;
        }

        // Wall-clock progress is what survives a pull-the-plug; write it every
        // 10 s so an unscheduled power-off loses at most one interval.
        if ((DateTime.UtcNow - _lastStateSave).TotalSeconds >= 10)
        {
            SaveState();
        }

        if (_config.NotificationsEnabled)
        {
            var remainingMinutes = (int)Math.Ceiling(_remainingUsage.TotalMinutes);
            if (!_warning5Sent && remainingMinutes <= _config.NotificationWarningMinutes && remainingMinutes > _config.NotificationUrgentMinutes)
            {
                _warning5Sent = true;
                // Title AND countdown show the REAL time to lock: with a 2-minute
                // usage limit a "Break in 5 minutes" headline next to a "locks in
                // 119s" counter is nonsense. Config thresholds only decide WHEN a
                // card fires, never what it claims.
                OnNotificationWarning?.Invoke(remainingMinutes, (int)Math.Ceiling(_remainingUsage.TotalSeconds));
            }

            if (!_warning1Sent && remainingMinutes <= _config.NotificationUrgentMinutes)
            {
                _warning1Sent = true;
                OnNotificationWarning?.Invoke(remainingMinutes, (int)Math.Ceiling(_remainingUsage.TotalSeconds));
            }
        }
    }

    // Usage expiry and manual STG_LOCK (Config utility button, remote hub
    // later) both start breaks here so they share ONE clock and ONE persisted
    // state: a reboot mid-break then re-locks for both (PLAN.md T1). A second
    // request while a break runs is ignored - it would silently extend the
    // current break.
    public void StartBreak(string cause = GuardianState.CauseUsage)
    {
        if (_isOnBreak)
        {
            _logger?.LogWarning("Break already running; ignoring break request ({Cause}).", cause);
            return;
        }

        _isOnBreak = true;
        _breakStartTime = DateTime.UtcNow;
        _breakCause = cause;
        // The end is fixed when the break starts: the persisted state and an
        // in-flight break must agree even if BreakDurationMinutes is edited
        // mid-break.
        _breakEndUtc = _breakStartTime.Value + TimeSpan.FromMinutes(_config.BreakDurationMinutes);
        _warning5Sent = false;
        _warning1Sent = false;

        _usageTimer?.Dispose();
        _breakTimer = new System.Threading.Timer(OnBreakTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        // A power cut right after the lock must not lose the break.
        SaveState();

        OnUsageTimeReached?.Invoke();
    }

    // Re-arm a break that was already running when the machine went down
    // (PLAN.md T1). Deliberately does NOT fire OnUsageTimeReached: the caller
    // performs the re-lock itself, with the remaining time it already knows.
    public void ResumeBreak(DateTime startUtc, DateTime endUtc, string cause)
    {
        _isOnBreak = true;
        _breakStartTime = startUtc;
        _breakEndUtc = endUtc;
        _breakCause = cause;
        _warning5Sent = false;
        _warning1Sent = false;

        _usageTimer?.Dispose();
        _breakTimer = new System.Threading.Timer(OnBreakTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        _logger?.LogInformation("TimerManager resumed break, {Sec}s remaining.",
            (int)Math.Max(0, (endUtc - DateTime.UtcNow).TotalSeconds));
        SaveState();
    }

    private void OnBreakTick(object? state)
    {
        if (!_isOnBreak || _breakStartTime == null) return;

        _remainingBreak = _breakEndUtc - DateTime.UtcNow;

        if (_remainingBreak.TotalSeconds <= 0)
        {
            _logger?.LogInformation("Break time expired. Resuming usage.");
            EndBreak();
        }
    }

    private void EndBreak()
    {
        var startUtc = _breakStartTime ?? DateTime.UtcNow;
        var endUtc = DateTime.UtcNow;

        _isOnBreak = false;
        _breakStartTime = null;
        _usageAccumSec = 0;
        _usageStartTime = DateTime.UtcNow;

        _breakTimer?.Dispose();
        _usageTimer = new System.Threading.Timer(OnUsageTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        // Durable "required breaks" record (PLAN.md T1): one line per break.
        GuardianState.AppendBreak(startUtc, endUtc, _breakCause, _stateDir);
        // Fresh budget, no break on file.
        SaveState();

        OnBreakTimeReached?.Invoke();
    }

    // Persisted wall-clock state. Must never throw and never break a timer:
    // both layers swallow failures (GuardianState.Save does too, this is
    // belt-and-braces for the state construction itself).
    private void SaveState()
    {
        try
        {
            var state = new GuardianState
            {
                UsageAccumulatedSec = Math.Round(_usageAccumSec, 1),
                // The absolute full-date deadline of the CURRENT usage window.
                // Derived from the fixed window start, so it stays stable
                // between the 10-second saves and survives any power cut.
                UsageEndUtc = _isOnBreak ? null :
                    _usageStartTime.Add(TimeSpan.FromMinutes(_config.UsageDurationMinutes)),
                OnBreak = _isOnBreak,
                BreakStartUtc = _breakStartTime,
                BreakEndUtc = _isOnBreak ? _breakEndUtc : null,
                Cause = _breakCause
            };
            state.Save(_stateDir);
            _lastStateSave = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to persist timer state.");
        }
    }
}
