using Microsoft.Extensions.Logging;
using ScreenTimeGuardian.Shared;
using System.Diagnostics;

namespace ScreenTimeGuardian.Service;

public class LockController
{
    private readonly ILogger? _logger;
    private Process? _lockScreenProcess;

    public bool IsLocked { get; private set; }

    // Supervision (PLAN.md D): IsLocked alone lies - the process can die
    // (boot with no user session yet, killed overlay) while the flag stays
    // true. Liveness is what the Worker's supervision loop keys on.
    public bool IsOverlayAlive => _lockScreenProcess != null && !_lockScreenProcess.HasExited;

    public LockController(ILogger? logger = null)
    {
        _logger = logger;
    }

    public void Lock(AppConfig config, TimeSpan? remaining = null)
    {
        if (IsLocked && IsOverlayAlive)
        {
            _logger?.LogWarning("Already locked, ignoring lock request.");
            return;
        }

        if (IsLocked && !IsOverlayAlive)
        {
            // Previous launch died (no user session at boot, or the overlay
            // was killed): forget it and launch a fresh one below.
            _logger?.LogWarning("Lock screen process is gone; re-launching.");
            _lockScreenProcess?.Dispose();
            _lockScreenProcess = null;
            IsLocked = false;
        }

        // Never stack overlays: an orphan from a previous instance would sit
        // under the new one and survive its unlock.
        KillOrphanOverlays();

        // --seconds is the resumed-break path (PLAN.md T1): the child must see
        // the REAL remaining time, not a fresh full duration. --duration stays
        // the normal new-break path.
        var launchArgs = remaining is { TotalSeconds: > 0 } r
            ? $"--seconds {(int)Math.Ceiling(r.TotalSeconds)}"
            : $"--duration {config.BreakDurationMinutes}";

        try
        {
            var lockScreenPath = AppConfig.GetLockScreenPath();

            if (!File.Exists(lockScreenPath))
            {
                _logger?.LogError("LockScreen executable not found at {Path}", lockScreenPath);
                return;
            }

            _logger?.LogInformation("Launching lock screen: {Path}", lockScreenPath);

            // A GUI process started directly by a Windows service runs in session 0,
            // where Windows blocks the window (observed: process alive, no window
            // ever drawn on the desktop). Launch with our SYSTEM token relocated to
            // the interactive console session instead.
            _lockScreenProcess = SessionLauncher.Launch(lockScreenPath, launchArgs);
            if (_lockScreenProcess == null && Environment.UserInteractive)
            {
                // Fallback: direct launch - ONLY valid for dev-run/console
                // mode, where this process already sits in the user's session.
                // Under the service it would create a session-0 process: alive
                // but with no reachable window, which supervision would then
                // wrongly consider a locked screen.
                _logger?.LogWarning("Session launch unavailable; falling back to direct start.");
                _lockScreenProcess = Process.Start(new ProcessStartInfo
                {
                    FileName = lockScreenPath,
                    Arguments = launchArgs,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
            else if (_lockScreenProcess == null)
            {
                // No user session yet (boot before logon): leave IsLocked
                // false so supervision retries until one exists.
                _logger?.LogWarning("No user session to show the lock screen in yet; supervision will retry.");
                return;
            }

            IsLocked = true;
            _logger?.LogInformation("Lock screen activated.");

            // A GUI process started by a service runs in session 0, where Windows
            // blocks the window and the process dies within a second or two.
            // Recording the exit code here means a field test leaves evidence in
            // the event log instead of relying on someone noticing a blank screen.
            var launched = _lockScreenProcess;
            if (launched != null && launched.WaitForExit(2000))
            {
                _logger?.LogError(
                    "Lock screen exited immediately with code {ExitCode}; the window never appeared.",
                    launched.ExitCode);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to launch lock screen.");
        }
    }

    public void Unlock()
    {
        if (!IsLocked)
        {
            _logger?.LogWarning("Not locked, ignoring unlock request.");
            // Still sweep: a service restart mid-break can leave an overlay
            // alive that this instance never tracked. "Unlocked" must mean no
            // lock screen anywhere on the desktop.
            KillOrphanOverlays();
            return;
        }

        try
        {
            if (_lockScreenProcess != null && !_lockScreenProcess.HasExited)
            {
                _logger?.LogInformation("Closing lock screen process.");
                _lockScreenProcess.Kill();
                _lockScreenProcess.WaitForExit(5000);
            }
            _lockScreenProcess?.Dispose();
            _lockScreenProcess = null;
            IsLocked = false;
            _logger?.LogInformation("Lock screen deactivated.");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to close lock screen.");
            IsLocked = false;
        }
        KillOrphanOverlays();
    }

    // An overlay left alive by a PREVIOUS service instance (restart mid-break)
    // is invisible to IsOverlayAlive/IsLocked - this instance only tracks the
    // process it launched. Without a sweep, Unlock() closes the tracked child
    // and the orphan keeps the desktop locked while HA reports "Using".
    private const string OverlayProcessName = "ScreenTimeGuardian.LockScreen";

    private void KillOrphanOverlays()
    {
        var trackedId = _lockScreenProcess?.Id;
        foreach (var proc in Process.GetProcessesByName(OverlayProcessName))
        {
            if (trackedId.HasValue && proc.Id == trackedId.Value)
            {
                proc.Dispose();
                continue;
            }
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill();
                    _logger?.LogWarning("Killed orphan lock screen process {Id}.", proc.Id);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Could not kill orphan lock screen {Id}: {Reason}", proc.Id, ex.Message);
            }
            finally
            {
                proc.Dispose();
            }
        }
    }
}
