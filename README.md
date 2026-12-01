# ScreenTime Guardian

A Windows parental control application that forces kids to take breaks from computer use.

## Features

- **Duration-based timer** - Allow X minutes of use, then force Y minute break
- **Full screen lockdown** - Custom lock screen that blocks all input
- **6-digit PIN** - Parent can unlock early with PIN
- **Pre-break notifications** - On-screen countdown cards at the configured
  warning thresholds (5 min and 1 min by default)
- **Anti-bypass** - Task Manager and shutdown menu disabled during breaks; the
  fullscreen overlay blocks Alt+F4, Ctrl+Alt+Del and Win-key escape combos
- **Service-based** - Runs as Windows service, starts at boot
- **Reboot-safe** - Wall-clock usage/break deadlines and break history are
  persisted; a reboot mid-break resumes it, while a boot after the deadline
  starts a fresh window instead of trapping the machine
- **HA-ready design** - Home Assistant status reporting ships in the 2026-12-01
  build (PC state to a webhook; HAFamilyLink tablets shown beside it in HA).
  HA-driven lock/unlock is designed in `PLAN.md` T2a but not yet shipped. See
  `installer\HA_STATUS.txt` for the PC-side setup.

## Requirements

- Windows 10 or 11 (x64)
- Administrator account for installation
- Nothing else for the release zip: it is self-contained (no .NET install needed)
- Building from source requires the .NET 8 SDK

## Installation

**Release zip (other machines):** extract the whole zip — keep `install.bat`
and the `files\` folder together — then right-click `install.bat` -> **Run as
administrator**. On a first install it asks for the 6-digit parent PIN and
writes the settings before starting the service. Re-running the installer
upgrades in place and keeps the existing PIN/settings.

**From source:** run `installer\make-release.bat` to build the zip, or
right-click `installer\install.bat` -> Run as administrator to build and install
locally with the .NET 8 SDK.

Then run `ScreenTimeGuardian.Config.exe` (it requests administrator approval)
to change PIN, durations and notification thresholds.

## Configuration

Open `ScreenTimeGuardian.Config.exe` to configure. Settings live in
`C:\ProgramData\ScreenTimeGuardian\config.json`; the window title shows the exact
path, and a failed save now says why instead of silently doing nothing.

| Setting | Default | Description |
|---------|---------|-------------|
| Usage Duration | 30 min | How long the child can use the computer |
| Break Duration | 15 min | How long the computer is locked |
| Parent PIN | set at install (built-in fallback: 123456) | 6-digit PIN to unlock early |
| Notifications | Enabled | Show on-screen countdown cards before lockout |
| Warning Time | 5 min | When to show the first warning card |

## Uninstallation

Right-click `uninstall.bat` (release zip root) or `installer\uninstall.bat`
(source tree) and select "Run as administrator". It stops/removes the service,
watchdog task, Program Files and ProgramData folders.

## Project Structure

```
ScreenTimeGuardian/
├── src/
│   ├── ScreenTimeGuardian.Shared/       # Shared models and Win32 API
│   ├── ScreenTimeGuardian.Service/      # Windows Service (background)
│   ├── ScreenTimeGuardian.LockScreen/   # Fullscreen lock overlay
│   └── ScreenTimeGuardian.Config/       # Parent configuration UI
├── installer/
│   ├── install.bat                      # Installation script (source tree)
│   ├── uninstall.bat                    # Uninstall script
│   ├── make-release.bat                 # Builds the self-contained release zip
│   ├── INSTALL.txt                      # End-user instructions shipped in the zip
│   ├── HA_STATUS.txt                    # Home Assistant status setup
│   └── dev-run.cmd                      # Publish + run the service in a console
├── src/ScreenTimeGuardian.Tests/        # xUnit tests (30, run in CI)
├── .github/workflows/ci.yml             # Build + test on windows-latest
├── PLAN.md                              # Design, decisions and staged work
└── README.md
```

## How It Works

1. **Service** starts at boot. Usage windows are wall-clock aware: the state
   file records the absolute deadline (with date) when the current window is
   due to expire. A boot at or after that deadline starts a fresh window; a
   boot mid-break resumes the real remaining time. In installed service mode
   all active time counts (a session-0 service cannot see the child's idle
   input); the >5 min idle-exclusion rule applies only to console/dev runs.
2. At the configured warning thresholds, countdown cards appear on screen with
   the real remaining time (these are windows from the lock-screen program, not
   Windows Toast notifications).
3. At the time limit, the fullscreen lock overlay appears on every display.
4. The child cannot use the computer during the break. Task Manager and the
   shutdown menu are disabled machine-wide only for that window.
5. The parent can enter the 6-digit PIN to unlock early; the shortened break is
   still written to `breaks.jsonl`.
6. After the break duration, the computer unlocks automatically. Changing a
   setting in Config applies to the running service without a reboot.
7. Logs: `%ProgramData%\ScreenTimeGuardian\logs\guardian.log`; break history:
   `%ProgramData%\ScreenTimeGuardian\breaks.jsonl`.

## Security Features

- Service runs as LocalSystem (highest privilege)
- Task Manager and the shutdown menu are disabled only **while a break is active**, via the machine-level policy (`HKLM`), and restored when the break ends or the service stops
- A SYSTEM-account scheduled task re-starts the service every minute if it is not running
- Keyboard hooks block escape combinations while the lock screen is up
- Leftover policy from an interrupted break is cleared at service startup

**Limits worth knowing.** A Windows service that runs an ordinary executable can always be stopped by an account with administrator rights on that machine; only kernel-mode drivers are immune, and this tool is not one. Recovery actions fire only on a crash, not on a deliberate stop - which is why the watchdog task exists. Anyone on that PC who can open an elevated command prompt can undo every software measure here, including deleting the watchdog.

## Field Test Checklist

Run this on one child's machine, not the development machine. The whole point is
to find out what a service running as LocalSystem is actually allowed to do to
the signed-in child's desktop.

1. Install, sign the child in, and set `UsageDurationMinutes` low (2-3 minutes)
   through the Config app so a break starts quickly.
2. Watch the desktop when the break begins. Does the lock window appear over the
   child's desktop, and does the countdown run down?
3. Read the log at `%ProgramData%\ScreenTimeGuardian\logs\guardian.log`. A line
   saying the lock screen "exited immediately with code N" means the window
   never appeared, which points at Windows session isolation rather than a bug
   in the timer.
4. A/B the same build in a console: stop the service, then run
   `installer\dev-run.cmd`, which publishes all three programs into one folder
   and starts the service in that console while you watch it. If the window
   appears there but not under the service, session isolation is confirmed and
   the lock screen has to be launched into the child's own session instead.
5. While a break is running, check Task Manager and the shutdown menu are gone,
   and that they come back when the break ends.

Do not leave a machine sitting on step 5 unattended: the registry values that
hide those dialogs are machine-wide for the duration of a break.

## Troubleshooting

**Service won't start:**
- Ensure you ran install.bat as Administrator
- Check Windows Event Viewer for errors

**Task Manager still accessible:**
- Protection applies only while a break is active, so check during a lockout
- Check registry: `HKLM\Software\Microsoft\Windows\CurrentVersion\Policies\System\DisableTaskMgr` should be 1
- Both hives are read by Task Manager, but a service running as LocalSystem cannot see the signed-in user's HKCU, so the machine-level value is the one that works

**Notifications not appearing:**
- Ensure notifications/thresholds are enabled in the Config app
- These are on-screen countdown cards (lock-screen program windows), not
  Windows Notification Center toasts — there is nothing to enable in Windows
  notification settings
- Look in `guardian.log` for card launch lines, and check whether the warning
  threshold is above the configured usage duration

## License

MIT
