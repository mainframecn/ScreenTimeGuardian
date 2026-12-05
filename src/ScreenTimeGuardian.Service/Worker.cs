using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ScreenTimeGuardian.Shared;

namespace ScreenTimeGuardian.Service;

public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly TimerManager _timerManager;
    private readonly LockController _lockController;
    private readonly ProcessGuardian _processGuardian;
    private readonly HaStatusClient _haStatusClient;
    private readonly HaCommandClient _haCommandClient;

    // Status-only HA phase: fire-and-forget POSTs on real transitions plus a
    // bounded heartbeat. Never awaited on the lock path - HA is informational.
    private DateTime _lastStatusHeartbeat = DateTime.MinValue;
    private int _statusInFlight;

    // Supervision (PLAN.md D): a break must have a lock screen on a real
    // desktop. At boot the service starts before any user session exists, so
    // the first launch lands nowhere - the loop below keeps retrying until a
    // session appears. Suspended while the parent released the lock on
    // purpose (Config utility open).
    private bool _parentReleased;
    private DateTime _lastSuperviseCheck = DateTime.MinValue;

    public Worker(ILogger<Worker> logger)
    {
        _logger = logger;
        _timerManager = new TimerManager(logger);
        _lockController = new LockController(logger);
        _processGuardian = new ProcessGuardian(logger);
        _haStatusClient = new HaStatusClient(logger, new AppConfig());
        // Command poller: maps validated HA commands onto the same IPC queue
        // the Config button and PIN use - no direct lock calls from HA.
        _haCommandClient = new HaCommandClient(logger, new AppConfig(),
            (command, payload) =>
            {
                if (payload == null) IpcMessages.SendCommand(command);
                else IpcMessages.SendCommandWithPayload(command, payload);
            });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("ScreenTimeGuardian service starting...");

        var config = AppConfig.Load();
        _haStatusClient.UpdateConfig(config);
        _haCommandClient.UpdateConfig(config);
        _logger.LogInformation("Config loaded: Usage={Usage}min, Break={Break}min",
            config.UsageDurationMinutes, config.BreakDurationMinutes);

        // Protection is scoped to the break window only, so any values left behind
        // by a reboot or crash mid-break are cleared before the timers run.
        _processGuardian.ClearStaleProtection();

        // Commands are queued in files on disk; drop anything left over from a
        // previous run so a stale marker cannot lock or unlock us at startup.
        IpcMessages.CleanupCommands();

        _timerManager.OnUsageTimeReached += () =>
        {
            _parentReleased = false;
            _logger.LogWarning("Usage time reached! Triggering lock screen.");
            // Kill any live countdown cards first: "locks in Ns" is false once
            // the overlay is up, and the break-start card below must not be
            // cancelled by its own cancel sentinel (timestamped comparison).
            NotificationManager.CancelCards();
            _processGuardian.StartProtection();
            NotificationManager.ShowBreakStart(config.BreakDurationMinutes, _logger);
            _lockController.Lock(config);
            ReportStatus("break_start");
        };

        _timerManager.OnBreakTimeReached += () =>
        {
            _logger.LogInformation("Break time over. Unlocking screen.");
            // Break-start card says "locked for N min" — false once unlocked.
            NotificationManager.CancelCards();
            _processGuardian.StopProtection();
            _lockController.Unlock();
            ReportStatus("break_end");
        };

        _timerManager.OnNotificationWarning += (minutes, secondsLeft) =>
        {
            _logger.LogInformation("Break in {Minutes} minutes warning sent ({Seconds}s left).", minutes, secondsLeft);
            NotificationManager.ShowWarning(minutes, secondsLeft, _logger);
        };

        // Idle exclusion relies on LASTINPUTINFO, which is per-session: a session-0
        // Windows service never sees the interactive user's keystrokes, so idle reads
        // as huge and the clock freezes forever (installed app silently never locks).
        // Exclusion therefore runs only when we can observe real input — i.e. NOT as
        // a service. Dev-run/console mode keeps it; service mode charges time always.
        var underService = !Environment.UserInteractive;

        // Reconcile persisted state (PLAN.md T1): a reboot must neither bypass
        // a break nor mint a fresh usage budget. Corrupt state falls back to a
        // fresh budget — a bad state.json must never trap the machine.
        var state = GuardianState.Load();
        var plan = GuardianState.PlanStartup(state, DateTime.UtcNow);
        switch (plan.Action)
        {
            case StartupAction.ResumeBreak:
                _logger.LogWarning("Resuming break from persisted state: {Sec}s remaining.",
                    (int)plan.Value.TotalSeconds);
                // Same teardown/tearup as a fresh break, minus the "break
                // started" card (the child is already locked) and minus the
                // OnUsageTimeReached event (we perform the re-lock right here).
                NotificationManager.CancelCards();
                _processGuardian.StartProtection();
                _lockController.Lock(config, plan.Value);
                _parentReleased = false;
                _timerManager.ResumeBreak(
                    state!.BreakStartUtc ?? DateTime.UtcNow,
                    state.BreakEndUtc!.Value,
                    state.Cause);
                break;

            case StartupAction.RestoreUsage:
                _logger.LogInformation("Restoring {Sec}s of accumulated usage from persisted state.",
                    (int)plan.Value.TotalSeconds);
                _timerManager.Start(config, excludeIdleTime: !underService,
                    restoredUsageSec: plan.Value.TotalSeconds,
                    bonusSec: state!.BonusSec);
                break;

            case StartupAction.RestoreUsageUntilDeadline:
                _logger.LogInformation("Restoring usage until persisted deadline {Deadline:O} ({Sec}s remain).",
                    state!.UsageEndUtc, (int)plan.Value.TotalSeconds);
                _timerManager.Start(config, excludeIdleTime: !underService,
                    restoredUsageEndUtc: state.UsageEndUtc!.Value,
                    restoredRemainingSec: plan.Value.TotalSeconds,
                    bonusSec: state.BonusSec);
                break;

            case StartupAction.RestoreSuspended:
                // Parent suspended the timeout before the machine went down:
                // restore the suspended condition (frozen remainder, no clock).
                _logger.LogInformation("Restoring suspended state ({Sec}s frozen).",
                    (int)plan.Value.TotalSeconds);
                _timerManager.StartSuspended(config, plan.Value.TotalSeconds);
                break;

            case StartupAction.FreshBudgetAfterElapsedBreak:
            case StartupAction.FreshBudgetAfterElapsedUsage:
                _logger.LogInformation("Persisted window ended while the machine was off; starting a fresh usage window (no lock).");
                _timerManager.Start(config, excludeIdleTime: !underService);
                break;

            default:
                _timerManager.Start(config, excludeIdleTime: !underService);
                break;
        }

        ReportStatus("startup");

        // HA command pull loop (T2a phase 2b): polls a per-child helper for
        // signed lock/unlock commands. Own task so a slow/unreachable HA never
        // delays the 100 ms IPC loop or the lock path; polling stops with the
        // service. Disabled entirely until a token is configured.
        _ = Task.Run(async () =>
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await _haCommandClient.PollOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "HA command poll crashed.");
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(_haCommandClient.PollSeconds), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Status heartbeat: once per configured interval (default 5
                // min), never tied to the 100 ms command loop. Transitions
                // report immediately; this only keeps HA's "last seen" fresh.
                var heartbeatMinutes = Math.Max(1, config.StatusHeartbeatMinutes);
                if ((DateTime.UtcNow - _lastStatusHeartbeat).TotalMinutes >= heartbeatMinutes
                    && _haStatusClient.CanSend)
                {
                    ReportStatus("heartbeat");
                }

                // Supervision: while a break is active, the lock screen must
                // actually exist. Checked every ~5 s: at boot this retries
                // until the child's session exists (the lock then appears the
                // moment they log on), and it re-launches a killed overlay.
                // Supervised by process liveness, not the IsLocked flag.
                if ((DateTime.UtcNow - _lastSuperviseCheck).TotalSeconds >= 5)
                {
                    _lastSuperviseCheck = DateTime.UtcNow;
                    if (_timerManager.IsOnBreak && !_parentReleased && !_lockController.IsOverlayAlive)
                    {
                        _logger.LogWarning("Break active but no lock screen; launching ({Sec}s remaining).",
                            (int)_timerManager.BreakRemaining.TotalSeconds);
                        _lockController.Lock(config, _timerManager.BreakRemaining);
                    }
                }

                var ipc = IpcMessages.WaitForCommandEx(500);
                var command = ipc?.Command;
                if (command == IpcMessages.PIN_REQUEST)
                {
                    // Overlay asked for the PIN; reply with a one-shot grant file.
                    // The PIN never travels on any command line, so process listings
                    // and screenshots cannot leak it.
                    try
                    {
                        Directory.CreateDirectory(Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                            "ScreenTimeGuardian", "ipc"));
                        var grantPath = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                            "ScreenTimeGuardian", "ipc",
                            $"{IpcMessages.PIN_GRANT}_{DateTime.UtcNow:yyyyMMddHHmmssfffffff}.txt");
                        File.WriteAllText(grantPath, config.ParentPin);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to write PIN grant.");
                    }
                }
                else if (command == IpcMessages.UNLOCK_SCREEN_CMD)
                {
                    _logger.LogInformation("Parent override unlock received.");
                    // Tear down any live countdown card: a running "locks in Ns"
                    // after an unlock lies to the child about being locked.
                    NotificationManager.CancelCards();
                    _processGuardian.StopProtection();
                    // Parent PIN unlock = "let the child play now": idle exclusion
                    // off, so gamepad/movie sessions cannot mint free time. The
                    // next boot or reset re-enables it.
                    _timerManager.ResetTimers(excludeIdleTime: false);
                    _lockController.Unlock();
                    ReportStatus("parent_unlock");
                }
                else if (command == IpcMessages.LOCK_SCREEN_CMD)
                {
                    // Manual lock (Config utility "Lock now" button today, the
                    // remote hub later): a real break through TimerManager, so
                    // it shares the usage break's clock and persisted state -
                    // a reboot mid-lock re-locks instead of bypassing it.
                    _logger.LogInformation("Manual lock triggered.");
                    _timerManager.StartBreak(GuardianState.CauseManual);
                    ReportStatus("manual_lock");
                }
                else if (command == IpcMessages.PARENT_RELEASE_CMD)
                {
                    // The parent opened/saved the Config utility: they are at
                    // the machine. Stop the lock screen and the protection now,
                    // but keep the timers and persisted state running - no
                    // fresh budget is minted, and a reboot mid-break re-locks.
                    // (Future overlay supervision must respect this release.)
                    _logger.LogInformation("Parent release requested (config utility).");
                    _parentReleased = true;
                    NotificationManager.CancelCards();
                    _processGuardian.StopProtection();
                    _lockController.Unlock();
                    ReportStatus("parent_release");
                }
                else if (command == IpcMessages.RELOAD_CONFIG_CMD)
                {
                    // Parent saved settings: pick up new limits, PIN and flags
                    // live. The usage day is NOT reset - charged time survives.
                    config = AppConfig.Load();
                    _timerManager.UpdateConfig(config);
                    _haStatusClient.UpdateConfig(config);
                    _haCommandClient.UpdateConfig(config);
                    ReportStatus("config_reload");
                }
                else if (command == IpcMessages.SUSPEND_CMD)
                {
                    // HA: turn the timeout off until resumed. Ends any running
                    // break (which fires the unlock path) and freezes the
                    // remaining time.
                    _logger.LogInformation("Timeout suspended by parent (HA).");
                    _timerManager.Suspend();
                    _parentReleased = false;
                    ReportStatus("suspend");
                }
                else if (command == IpcMessages.RESUME_CMD)
                {
                    // HA: turn the timeout back on with the frozen remainder.
                    _logger.LogInformation("Timeout resumed by parent (HA).");
                    _timerManager.Resume();
                    ReportStatus("resume");
                }
                else if (command == IpcMessages.BONUS_CMD)
                {
                    // HA: grant bonus minutes to the current usage window.
                    var minutes = ParseBonusMinutes(ipc?.Payload);
                    _logger.LogInformation("Bonus {Minutes} min granted (HA).", minutes);
                    _timerManager.AddBonusMinutes(minutes);
                    ReportStatus("bonus");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing IPC command.");
            }

            await Task.Delay(100, stoppingToken);
        }

        _timerManager.Stop();
        _processGuardian.StopProtection();
        _logger.LogInformation("ScreenTimeGuardian service stopped.");
    }

    // Bonus minutes from the HA command payload; clamp to a sane range and
    // default to 15 when the payload is missing or corrupt.
    private static int ParseBonusMinutes(string? payload)
        => int.TryParse(payload, out var m) && m >= 1 ? Math.Min(m, 240) : 15;

    /// <summary>
    /// Fire-and-forget status post. Interlocked guard keeps overlapping
    /// transitions from stacking HTTP calls; HA is informational and must
    /// never delay the lock path or the IPC command loop.
    /// </summary>
    private void ReportStatus(string eventName)
    {
        if (Interlocked.Exchange(ref _statusInFlight, 1) != 0)
        {
            return;
        }

        _lastStatusHeartbeat = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                var onBreak = _timerManager.IsOnBreak;
                var remaining = onBreak
                    ? _timerManager.BreakRemaining.TotalSeconds
                    : _timerManager.RemainingUsage.TotalSeconds;
                await _haStatusClient.SendAsync(
                    eventName, onBreak, remaining, _timerManager.CurrentBreakEndUtc);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "HA status report crashed.");
            }
            finally
            {
                Interlocked.Exchange(ref _statusInFlight, 0);
            }
        });
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _haStatusClient.Dispose();
        _haCommandClient.Dispose();
        await base.StopAsync(cancellationToken);
    }
}
