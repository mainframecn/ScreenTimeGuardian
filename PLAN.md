# ScreenTime Guardian — Development Plan

Created: 2026-11-13 · Status: **awaiting acceptance — nothing executed yet**

This plan was produced from a full read of the source (Service, LockScreen,
Config, Shared, installer, README) plus live inspection of the installed
state on this machine. Every "verified" claim below was checked with a tool
run, not assumed.

---

## 1. Current state (verified today)

| Fact | Evidence |
|---|---|
| **Build is RED** — 4 errors, all in `LockScreen/App.xaml.cs` | `dotnet build`: `GetDisplayDpi` undefined (L51), `scaleY` undefined (L62), `Screen.DpiX/DpiY` do not exist (L73–74). WinForms `Screen` has no DPI members — the file is a half-finished refactor. |
| **No git repository** | `git rev-parse` → `fatal: not a git repository`. One bad edit from unrecoverable. |
| **ACL lockdown is NOT in effect on this machine** | `icacls %ProgramData%\ScreenTimeGuardian` shows inherited ACEs incl. `BUILTIN\Users:(CI)(WD,AD,WEA,WA)` on the folder and `Users:(RX)` on `config.json`. install.bat's `/inheritance:r` lockdown (SYSTEM+Administrators only) did not apply here → **a standard user can read the PIN and can write files into `ipc/` — i.e. queue their own `STG_UNLOCK` and self-unlock.** |
| Dev-test config still live | `config.json` has `UsageDurationMinutes: 2` (must return to 30 when testing ends). |
| Dead / unfinished code | `ActivityMonitor.UpdateActivity()` never called; `GetSystemIdleTime()` never used; `IpcMessages.STATUS_REQUEST/RESPONSE` defined but never dispatched; `Win32.BlockInput` P/Invoke unused; mouse-hook callback reads the struct and does nothing. |
| README over-claims | "Blocks Ctrl+Alt+Del" — impossible: the SAS is handled by winlogon on a secure desktop; no user-mode hook ever sees it. (Task Manager *is* covered, but by the HKLM policy, not the hook.) |

---

## 2. Challenge analysis — current choices vs. problems

### A. Architecture

**A1. GUI launched from a Windows service (session 0).**
*Current:* `LockController` `Process.Start`s the WPF overlay from the service.
*Problem:* session 0 has no interactive desktop — the window almost certainly
never appears (README's own field checklist anticipates "exited immediately
with code N"). The same applies to the PowerShell/NotifyIcon **notifications**:
a balloon raised in session 0 is invisible to the signed-in child, so the
5-min/1-min warnings are also presumed dead when running as a service.
*Challenge:* this is not a bug to patch around — it invalidates the core
delivery mechanism. Two viable shapes:
1. **CreateProcessAsUser** (recommended first spike): LocalSystem holds
   `SeTcbPrivilege`, so it can call `WTSQueryUserToken` for the active
   session and spawn the overlay (and a toast helper) directly into the
   child's session. No extra installed component, IPC model unchanged.
2. **Logon agent**: a small process started at user logon (scheduled task
   `/it` or Run key) that the service signals. More moving parts, but it also
   hosts notifications and survives being the natural place for future UI.
*Spike decides; both are cheap to test with the existing `dev-run.cmd` A/B.*

**A2. Two independent clocks for one break.**
*Current:* service `TimerManager` counts the break AND `LockMainWindow` runs
its own `DispatcherTimer` countdown that sends `STG_UNLOCK` at zero.
*Problem:* after a service restart mid-break the two disagree; states like
"service thinks usage, overlay thinks break" are reachable. They mostly
cancel out today only by luck (each side tolerates the other's unlock).
*Recommendation:* the service is the single source of truth; the overlay
renders remaining time it is *told* (the unused `STATUS_*` IPC is the natural
channel). Keep the overlay's own countdown only as a dead-man fallback if the
service goes silent.

**A3. `DateTime.UtcNow` as the timer.**
*Problem:* subject to clock steps (NTP, manual changes); elapsed can jump or
go negative. *Recommendation:* monotonic (`Stopwatch`/`Environment.TickCount64`)
for in-run elapsed; wall clock only when reading/writing persisted state.

**A4. No state persistence — reboot/restart is a full bypass.**
*Current:* `Start()` sets `_usageStartTime = UtcNow`; startup runs
`ClearStaleProtection()` and drops everything.
*Problem:* (1) child reboots during a break → break gone; (2) child reboots
after 25 min of usage → fresh 30 min. A watchdog that restarts the service
also silently resets the budget.
*Recommendation:* persist `{usageAccumulated, breakEndUtc}` to an ACL'd state
file; on startup restore it — resume an **active** break (re-lock), keep
clearing only *stale/expired* protection. Trade-off (corrupt state must never
trap the machine) is handled by: state file is validated, any parse failure ⇒
treat as no-state and log loudly.

### B. Enforcement / security

**B1. PIN passed on the command line** (`--pin`).
*Problem:* visible to any process via WMI `Win32_Process.CommandLine` —
readable by a standard user even for SYSTEM processes. The overlay could read
`config.json` itself (it runs as SYSTEM and the file is SYSTEM-readable).
*Recommendation:* drop `--pin`; overlay loads `AppConfig.Load()`.

**B2. No rate limiting on PIN attempts.**
*Problem:* 6 digits, unlimited tries, instant feedback. A pre-running
auto-typer could brute-force during a break.
*Recommendation:* 5 wrong → 30 s lockout + `GuardLog` entry.

**B3. Config app has no elevation requirement.**
*Problem:* once B-fix lands and the folder is genuinely locked to
SYSTEM+Administrators, a non-admin parent can no longer save settings — and
today's *unlocked* ACL is what makes the config app work at all. The two must
change together or the app breaks in one direction or the other.
*Recommendation:* `requireAdministrator` manifest on Config.exe, README step
updated, and install.bat must **verify** the lockdown (echo `icacls`, fail
loudly) using SID grants (`*S-1-5-18`, `*S-1-5-32-544`) so non-English
Windows can't silently skip it — the script already warns this can happen;
on this machine it evidently did.

**B4. Config file I/O is neither guarded nor atomic.**
*Problem:* `AppConfig.Load()` has no try/catch — a half-written
`config.json` (write is a bare `File.WriteAllText`) throws at service
startup → crash loop with the watchdog dutifully restarting it every minute.
This violates the project's own "GuardLog never throws / logging must never
break lock/unlock" invariant, extended to config.
*Recommendation:* load → try/catch → defaults + loud log; save → temp file +
`File.Replace`.

**B5. `ProcessGuardian.StopProtection` blindly deletes `DisableTaskMgr`.**
*Problem:* if the machine had that policy set for another reason (domain /
other software), a completed break destroys it. Also a tiny race: a
`GuardianTick` already past its `_isProtecting` check can re-set the policy
*after* `StopProtection` cleared it, leaving Task Manager disabled with no
timer left to fix it.
*Recommendation:* remember whether *we* set the value (or its prior value)
and restore that; guard tick/stop with a lock or re-check inside the tick.

### C. Usage accounting

**C1. Idle detection is dead code — and its design can't work anyway.**
*Current:* `ActivityMonitor` is event-driven (`UpdateActivity()` must be
called on input) — but a service in session 0 never receives input events,
so `_lastActivityTime` freezes at construction and after 5 minutes the monitor
permanently reports "idle" while doing nothing useful. The *stateless*
`GetSystemIdleTime()` (`GetLastInputInfo`) exists but is never called.
*Challenge:* before wiring anything, **spike whether `GetLastInputInfo` from
session 0 reflects the user's session at all.** If it doesn't, idle detection
needs a user-session helper anyway (see A1 — the same agent solves it).

**C2. What should count as "usage"? — the semantic decision behind C1.**
*Current:* every wall-clock second counts (README documents this as
deliberate).
*Challenge to the obvious fix:* naively subtracting input-idle time means a
child watching a 2-hour movie or using a **gamepad** (XInput doesn't refresh
`GetLastInputInfo`) burns zero usage — unlimited video/gaming through the
"smart" version of this feature. Per-second input sampling is the wrong
metric for screen time.
*Recommendation (default unless you choose otherwise):* **long-absence
exclusion** — count every second, except stretches where the system has been
idle longer than a threshold (e.g. >5 min, configurable). That kills the
"reboot/AFK to farm time" problem without turning passive media into free
time. The alternative (subtract all idle) is available but should be an
explicit parent-facing setting, not the silent default.

**C3. Timer thread-safety.**
*Problem:* `TimerManager` state is touched from timer callbacks and the IPC
loop with no synchronization; `ResetTimers()` re-subscribes
`ActivityMonitor.OnBecameActive` each call (handler accumulates).
*Recommendation:* one lock around transitions; subscribe once in the
constructor.

### D. Product completeness

- **Settings don't apply until service restart** — `Worker` loads config once
  and closures capture it; `TimerManager._config` is set only in `Start()`.
  Add `STG_CONFIG_CHANGED` (or a `FileSystemWatcher`) + reload.
- **No status surface** — `STATUS_REQUEST/RESPONSE` are defined, never used.
  Config app could show service-alive / usage remaining / break remaining.
- **Overlay death mid-break = break unenforced** — if the lock process exits
  while on break, nothing relaunches it; policy stays on but the child has a
  usable desktop. Add supervision: on unexpected exit while `_isOnBreak`,
  relaunch with backoff and log.
- **Notifications** fall out of A1; simplest fallback is rendering the
  5-min/1-min warnings *inside the overlay* is impossible (it doesn't exist
  yet at warning time) — so they move to whatever user-session channel A1
  selects.
- **Dead code**: `BlockInput` (considered — rejected: a stuck-block on
  process death locks the kid out with no recovery path), no-op mouse hook,
  unused STATUS constants (implement in D or delete).

---

## 3. Staged plan

Each stage has an acceptance gate; no stage starts until the previous gate is
met. (Git init in Stage 0 makes every later stage recoverable.)

### Stage 0 — Safety net + green build  *(small, first)*
1. `git init`, `.gitignore` (`bin/`, `obj/`, `publish/`), initial commit.
2. Fix `App.xaml.cs` **in one edit batch** (define `GetDisplayDpi` via
   `GetDpiForMonitor`/shcore, fix `scaleY`, rewrite `BoundsInWindowUnits`
   without `Screen.DpiX/DpiY`), rebuild.
3. Reset `config.json` `UsageDurationMinutes` 2 → 30.
- **Gate:** `dotnet build -c Debug` green; repo committed.

### Stage 1 — Session-0 viability spikes  *(highest risk — do next)*
1. Spike A: spawn the overlay into the active user session
   (`WTSQueryUserToken` + `CreateProcessAsUserW`); A/B against current
   behavior using `installer/dev-run.cmd` per the README checklist.
2. Spike B: from the service context, read `GetLastInputInfo` while moving
   the real mouse — does it track the user session?
3. Decide A1 shape (in-process token spawn vs. logon agent) from evidence.
- **Gate:** overlay window observed on the child desktop from the installed
  service; written verdict on idle-readout viability.

### Stage 2 — Security hardening  *(code-level, parallel-safe with Stage 1)*
1. PIN off the command line (overlay reads config itself).
2. PIN attempt rate limiting (5 → 30 s lockout).
3. install.bat: SID-based ACL grants, `icacls` verification that fails the
   install loudly; Config.exe `requireAdministrator` manifest — shipped
   together (B3 dependency).
4. `AppConfig` load-guard + atomic save.
5. `ProcessGuardian` prior-value save/restore + tick/stop race fix.
- **Gate:** standard-user probe cannot read `config.json` nor create a file
  in `ipc/` (run `icacls` + an actual write attempt); corrupt-config startup
  test lands on defaults instead of crash-looping.

### Stage 3 — Timer & anti-bypass core
1. Monotonic clock for elapsed.
2. Persist/restore usage + break state; resume an active break after
   restart/reboot; only stale protection is cleared.
3. C2 decision implemented (default: long-absence exclusion), README kept
   honest.
4. `TimerManager` locking + one-time event subscription.
5. Overlay supervision: relaunch on unexpected exit mid-break.
- **Gate:** scripted tests: reboot mid-break re-locks; reboot mid-usage
   keeps accumulated usage; overlay kill → relaunch ≤ a few seconds.

### Stage 4 — Product completeness
1. Live config reload (IPC or file watch).
2. Status view in Config app via `STATUS_*`.
3. Notifications on the Stage-1 channel (or drop to overlay-independent
   toast helper).
4. Dead-code sweep.
- **Gate:** change a setting while running → next tick uses it; status panel
   shows live remaining time.

### Stage 5 — Tests, docs, field test
1. Test project: `TimerManager` state machine (injected fake clock),
   `IpcMessages` ordering invariants (the `LastIndexOf('_')` rule — subtle,
   must not regress), `AppConfig` validation + corrupt-file fallback.
2. README corrections: Ctrl+Alt+Del claim, "Toast" → actual mechanism, idle
   semantics, PIN default warning.
3. Field test on the child's machine (README checklist), **not** the dev
   machine.
- **Gate:** CI-able `dotnet test` green; checklist executed with evidence
   lines from `guardian.log`.

---

## 4. Decisions I made with recommended defaults (override any)

1. **Idle semantics:** long-absence exclusion (>5 min idle doesn't count),
   NOT per-second input subtraction. → C2
2. **Break after reboot:** resume the break if `breakEndUtc` is still in the
   future; never resume if state is unreadable. → A4
3. **Session-0 fix:** try `CreateProcessAsUser` first; logon agent only if
   the spike fails. → A1
4. **Config elevation:** Config.exe becomes admin-only in the same change
   that tightens ACLs. → B3

## 5. Explicitly out of scope (for now)

- Multi-session / RDP enforcement (single console session assumption).
- Kernel-level anti-bypass (README already states the honest limits).
- Daily budgets / schedules / per-app limits — new features, after the core
  is trustworthy.

---

## 6. New work items (logged 2026-11-18) — DESIGN ONLY, nothing executed yet

Two items from the parent. Both are designs to be staged into the plan above;
no code has been written for either. Each gets its own acceptance gate before
implementation starts.

### T1 — Robust break-state memory (survives shutdown without trapping the machine)

**STATUS: IMPLEMENTED 2026-11-29.** Landed as designed (`GuardianState` in
Shared, reconciliation in `Worker`, persistence in `TimerManager`, `--seconds`
resume path in LockScreen) with these notes:
- `state.json` is written camelCase (the schema below) and read
  case-insensitively; saves are atomic and every 10 s + on each transition.
- Manual locks (`Worker` `LOCK_SCREEN_CMD` — the Config utility's Lock-now
  button) ARE persisted since the second update: they start a real `cause:
  "manual"` break sharing the same clock and state, so a reboot mid-manual-lock
  re-locks too, and a parent unlock cut short still writes its history line.
- Overlay supervision IS implemented now (2026-11-29): while a break is
  active the Worker checks every 5 s that a live lock screen exists and
  re-launches it with the true remaining time. SessionLauncher refuses to
  launch until a real user token exists for the console session
  (WTSQueryUserToken) — boot-before-logon retries until the child logs on
  instead of leaving an invisible zombie on the winlogon desktop — and the
  direct-start fallback is console-only. Verified: 8 relaunches at 5 s
  cadence with correctly decreasing `--seconds`, supervision stops at break
  end. Field test on the child's machine is the remaining gate.
- Tests: `src/ScreenTimeGuardian.Tests` (20, run in CI) + console e2e on
  2026-11-29: reboot mid-break re-locked with the exact remaining seconds
  (19 s), reboot after break end did NOT lock, corrupt `state.json` logged
  loudly and booted to a fresh budget, `breaks.jsonl` gained one line, and a
  manual `STG_LOCK` survived a simulated power cycle (898 s remaining).

**Reported symptom:** a computer that boots and goes straight to the lock
screen, suspected stale state from a previous timeout moment. Root cause is not
yet confirmed on the affected machine — first step is reading its `guardian.log`
around boot + checking for leftover `ipc/STG_CMD_*LOCK*` files and the watchdog
task. Do NOT assume; get evidence (debug-before-redeploy gate).

**Why it happens class-wise:** today there is *no* persisted timer state, so a
reboot either silently resets the budget (bypass) or — if any lock marker / IPC
file / short usage window survives — produces an unexplained immediate lock.
Both are wrong. We need explicit, validated, wall-clock break memory.

**Design:**
1. **State file** `%ProgramData%\ScreenTimeGuardian\state.json`, ACL'd to the
   same SYSTEM+Administrators lockdown as `config.json` (SID grants). Schema:
   ```json
   { "schema": 1,
     "machineId": "<stable id>",
     "usageAccumulatedSec": 1234,
     "onBreak": true,
     "breakStartUtc": "2026-11-18T09:15:00Z",
     "breakEndUtc":   "2026-11-18T09:30:00Z",
     "lastSavedUtc":  "2026-11-18T09:17:02Z" }
   ```
   Wall-clock UTC is persisted (monotonic clocks do not survive reboot); the
   in-run elapsed still uses a monotonic source per A3.
2. **Atomic + validated writes:** temp file + `File.Replace` (B4 pattern). On
   load: parse → validate schema + sanity (`breakEndUtc >= breakStartUtc`,
   `now` not more than 5 min *before* `lastSavedUtc`). Any failure ⇒ treat as
   NO-STATE, log loudly, and fall back to fresh budget. **Corrupt state must
   never trap the machine** — this is the invariant that fixes the boot-lock.
3. **Startup reconciliation (the actual memory logic):**
   - `onBreak && breakEndUtc > now` → resume: re-apply protection + re-lock,
     remaining = `breakEndUtc - now`. Closes the reboot-mid-break bypass.
   - `onBreak && breakEndUtc <= now` → break already elapsed while off: clear
     stale protection, start a fresh usage window. Do NOT lock.
   - `!onBreak` → restore `usageAccumulatedSec`, continue counting. A reboot no
     longer mints a full new budget (closes the reboot-mid-usage bypass).
4. **Break history log** `%ProgramData%\...\breaks.jsonl` — append-only, one
   line per break: `{startUtc, endUtc, cause: usage|manual|remote, durationSec}`.
   This is the durable "date/time of required breaks" record and feeds T2's
   status/history view. Never truncated by normal operation; capped by size with
   oldest-first rollover only if a parent enables it.

**Gate:** scripted tests — reboot mid-break re-locks for the correct remaining
seconds; reboot after break-end does NOT lock; corrupt `state.json` boots to a
fresh budget and logs loudly; `breaks.jsonl` gains one line per real break.

### T2 — Remote control & status hub (server/client)

**Goal:** a central point that can remotely lock/unlock any STG client and see
each client's live status + break history, without the parent sitting at each
machine. Design only.

**Shape (recommended): outbound-only hub-and-spoke.**
- **Hub** = a small .NET service on the parent's machine (or NAS). Holds a
  client registry + an audit/history store. Exposes an authenticated API.
- **Clients** = existing STG services, each given a per-client token. They
  connect OUTBOUND to the hub (HTTPS long-poll or gRPC stream) so no inbound
  firewall hole is opened on the child's machine and it works behind NAT.
- **Command set** reuses the existing IPC vocabulary so enforcement logic is
  unchanged: `LOCK`, `UNLOCK`, `STATUS_QUERY`, later `CONFIG_PUSH`. The hub does
  not reimplement locking — it tells the client service to run the same
  `LockController`/`TimerManager` path a local PIN unlock already uses. Commands
  are signed; the client verifies before acting (reuse the one-shot grant
  pattern, never a standing credential).
- **Status/history:** each client already writes `guardian.log` and will write
  `breaks.jsonl` (T1). The hub aggregates: last-seen timestamp, current state
  (usage remaining / on-break / offline), recent breaks, service health. Clients
  not heard from within N minutes are flagged **offline**, not assumed unlocked.

**Why outbound-only:** the child machines are the ones we must keep locked down;
opening an inbound listener there is a new bypass surface. Outbound polling keeps
the existing ACL/lockdown story intact and matches how the app already reaches
out (it has zero inbound listeners today).

**Security invariants:** per-client token + TLS; every remote action appended to
an audit log with timestamp + operator + client; a hub outage must degrade to
"client enforces its local schedule" — never to "client unlocks". Remote unlock
is an explicit, logged parent action, not a heartbeat.

**Phasing (each gated):** (1) status-only read channel first — safe, proves the
transport and history aggregation; (2) remote LOCK/UNLOCK with audit once reads
are trusted; (3) config push last. Do not build unlock before the status path is
demonstrably reliable on a real second machine.

**Gate:** from the hub, lock a second machine and observe the overlay appear;
unlock it and observe release + an audit line; kill the hub mid-break and confirm
the client still enforces its local break to the end.

### T2a — Family Link cross-device sync via Home Assistant (chosen direction, 2026-11-29)

**STATUS: PHASE 1 + 2b IMPLEMENTED 2026-12-05.** Status reporting (webhook ->
helpers -> tiles) shipped as PR #31; HA -> PC lock/unlock shipped as the
command-pull described below (PR following). The tablet-lock-on-break trigger
(status -> HAFamilyLink) is still design-only pending the latency gate.
Implementation notes: webhook automations cannot return response bodies (tested
2026-12-05), so commands use the token pull, not a response channel; HA input_text
caps at 255 chars (command JSON is ~210); input_button entities land in the
`input_button` domain as `input_button.stg_<child>_<action>_pc`; HMAC is not
possible in HA templates, so authenticity = HA token + per-child helper + nonce
+ 2-minute expiry (documented deviation from the HMAC sketch below).

**Decision:** use Home Assistant as the bridge, but keep the *trigger* in STG
(parent preference: "the trigger can come directly from the app"). HAFamilyLink
owns the Google session (Playwright auth container, cookie refresh, per-child
`child_id` + device list); STG never sees Google credentials or private-family
endpoints. This replaces the direct-private-API client idea for now: without HA
we would have to handle SAPISIDHASH/session cookies and the same identity mapping
inside the Windows service, with no benefit to local enforcement.

**Identity (which PC / which child):** every install gets a stable `SyncId`
(GUID generated on first install, persisted in `config.json`), a `MachineLabel`
(default host name, for humans), and a `ChildKey` (parent-chosen label such as
`sam`). The HA automation owns the mapping `ChildKey -> Family Link child_id ->
device_ids`; STG only sends its key. An unknown `SyncId`/`ChildKey` is ignored
and logged — never a lock action on an unregistered machine. Machine name alone
is not the identity (renames/reinstalls), hence the persisted GUID.

**Trigger path:** TimerManager break start/end (and manual `STG_LOCK` /
parent-unlock) raises a sync event. A new outbound `ISyncClient` in the Service
does a fire-and-forget HTTPS POST to a configured HA webhook with
`{syncId, childKey, event, startedUtc, endsUtc, secondsRemaining, machineLabel}`.
Bounded timeout (~5 s) + at most two retries, on a background task: a slow or
dead HA must never delay the local overlay. Failures go to `guardian.log` and a
non-secret "sync: unreachable" status in Config. No inbound listener, no
inbound firewall hole; the only new credential is the HA webhook URL/secret.

**HA side:** an automation (edited in the HA web editor, per the standing HA
workflow — never by direct REST write) receives the webhook and calls
`familylink.lock_device` / `unlock_device` for the devices mapped to that
`ChildKey`. STG remains the authority for the Windows PC; HAFamilyLink's
two-way sync only keeps HA's view of the tablets current.

**Invariants:** HA outage or webhook failure => local timers and lock still run
to the end; never unlock because sync failed. Every remote action is audited in
the HA logbook and `guardian.log`. Unregistered clients cannot trigger a lock.
Google's private endpoints are unofficial and ToS-risky: a cookie-expiry or
schema change can silently break tablet locks, so surface sync health in Config.

**Latency gate BEFORE wiring break windows:** Google documents ~5 min / on-connect
for app limit changes; device-lock push timing is not documented. Measure
lock command -> visibly locked on a real supervised tablet. If latency exceeds
a short break, sync only long breaks or fire an early pre-lock.

**Phasing (each gated):** (1) status-only POST + HA logbook entry proves
identity/transport; (2) lock/unlock on break transitions after the latency gate;
(3) optional shared budget: HA sums HAFamilyLink daily screen-time sensors plus
STG's periodic usage heartbeat and locks both when the combined budget is gone.
**No code yet** — this is a logged todo, not an implementation.

#### HA → PC lock and unlock (parent request, 2026-11-29)

**Requirement:** the parent must be able to lock AND unlock a kid's PC from
Home Assistant, not just have STG drive the tablets. Both must remain explicit
parent actions — no automatic lock/unlock from a sensor, heartbeat, or tablet
state.

**Command channel (preserves outbound-only):** the PC opens NO inbound port.
STG polls an HA command entity over HTTPS (outbound REST, per-client token
stored in the ACL-locked `config.json`), keyed by its `SyncId`. A command is a
one-shot JSON payload:
`{syncId, action, nonce, issuedUtc, expiresUtc, operator, hmac}`.
HA's automation writes it to the per-client helper only when a parent invokes
the lock/unlock service or button. A new `HAClient` background task in the
Service GETs that entity over HTTPS with the HA token from `config.json` every
`PollSeconds` (default 60 s, configurable 30-300 s), verifies `SyncId`, HMAC,
expiry and an unspent nonce, then calls `IpcMessages.SendCommand(STG_LOCK /
STG_UNLOCK)` — the same file-drop queue the Config button and PIN unlock use —
and clears the HA helper. The Worker's existing ~100 ms IPC loop picks up the
marker and runs the proven `Worker` branch. No direct method call from the
poller: every HA action goes through the same state/history/protection path as a
local action.

Why this shape: no inbound port or firewall hole on the child's machine, and
the command queue is already ordered and single-consumer. A write-then-clear
crash window is harmless because consumed nonces are persisted in `state.json`
(last N, pruned by age); a replayed command is rejected. If the clear fails,
the helper stays for retry until `expiresUtc`. Config adds `HaBaseUrl`,
`HaToken`, `HaCommandEntity`, `HmacSecret`, `SyncId`, `ChildKey`, `PollSeconds`
(all in the ACL-locked config; token/HMAC never logged).

**Do not spam HA (parent constraint):** one conditional GET per PC per poll —
send `If-None-Match`/`If-Modified-Since` from the previous response and treat
`304 Not Modified` as "no command", so an unchanged entity transfers ~0 bytes.
Randomise each client's phase (e.g. hash of `SyncId` mod `PollSeconds`) so
multiple PCs do not hit HA on the same second. On connection failure or 5xx,
use exponential backoff (60 s -> 2 -> 4 -> 8 min cap) before the next attempt;
a 401/403 (bad token/HMAC) pauses polling until config is fixed and reports
"sync: auth error" in Config — never a tight retry loop. One `HttpClient`
with a bounded timeout (~5 s), no parallel polls, no status/heartbeat traffic
except the existing break-event POST. Local timers/overlay are completely
independent of this task; HA load must never change lock behaviour.

**Unlock semantics — reuse the proven path:** HA `unlock` maps to the existing
`STG_UNLOCK` command (`Worker` parent-override branch): cancel countdown cards,
stop Task Manager protection, `ResetTimers(excludeIdleTime:false)` — the same
"let them play now" effect as the 6-digit PIN — and call `LockController.Unlock`.
It writes the shortened break to `breaks.jsonl`, so a remote unlock is visible
in local history and cannot erase the charged day. A second HA action,
`release` (= current `STG_PARENT_RELEASE`), is available later for
"dismiss the overlay but keep the break clock"; it is not in phase 1.

**Lock semantics — also reuse the proven path:** HA `lock` maps to the existing
`STG_LOCK` command (`Worker` manual-lock branch): `TimerManager.StartBreak(
GuardianState.CauseManual)` — a real break on the same clock/state as a usage
break, so a reboot mid-lock still re-locks and `breaks.jsonl` gains a
`cause: "manual"` line. It must not mint a fresh usage budget or a cosmetic
overlay that can be dismissed without touching the timer. A second HA `lock`
while a break is already running must NOT extend it (current behavior).

**Audit note:** remote-origin lock/unlock is distinguished from a local PIN or
Config-button action in the audit line (`source: ha`, plus operator), while the
local state cause stays the existing `manual`/usage vocabulary.

**Security invariants:** lock and unlock each require a valid signed command
with a fresh nonce (replay of a captured command does nothing); the HMAC secret
and HA token never enter logs. Every remote action appends an audit line to BOTH
`guardian.log` (with SyncId, operator, timestamp, `source: ha`) and the HA
logbook. HA outage or an unreadable command = local state unchanged: a lock
continues to its scheduled end, a normal usage window continues counting. Never
change lock state on failure. The child cannot forge a command from the PC:
the command entity lives in HA and the config/state folders are SYSTEM/Admin
locked. A compromised HA can lock/unlock by design; keep its parent account
MFA'd.

**Phasing:** adds phase (2b) after status-only transport is trusted: one test
machine, HA `lock` -> overlay appears + `breaks.jsonl` line + HA logbook;
HA `unlock` -> overlay disappears + audit line; replay an old command and
confirm no effect; kill HA mid-break and confirm the PC stays locked.

#### HA status tile — PC + tablet per child (parent request, 2026-12-01)

**Requirement:** HA shows current status for each child (two children in this
family) in a tile: the child's PC state from STG and the child's supervised
tablet(s) from HAFamilyLink, side by side. This is the FIRST implementation
phase — read-only, no remote commands yet.

**PC status source:** STG posts a status event to its HA webhook on every
transition (usage → break, break → usage, parent unlock, config reload,
service start/stop) plus a bounded heartbeat (default 5 min, same no-spam
rules as command polling). Payload:
`{syncId, childKey, machineLabel, event, timestampUtc, onBreak,
remainingSec, breakEndUtc, serviceHealth}`. HA maps `childKey` to the child
and stores the fields in per-child helper entities. "Offline" is derived from
a stale `timestampUtc` (N × heartbeat) — never from a missing lock state.

**Tablet status source:** HAFamilyLink already exposes per-device lock state,
screen time and remaining time; the tile reads those entities directly. No
Google polling or auth is added to STG for this.

**Tile shape:** one tile per child (or one tile with two rows): child name ->
PC: `Locked / Using (mm:ss left) / Offline`, tablet(s): `Locked / Unlocked /
screen time`, last update time, and a sync-health indicator. HA automation in
the web editor assembles the entities; no code in STG renders the tile.

**Gate:** in HA, force a short break on one PC and observe the tile flip to
Locked with the real countdown; let it end and observe Using; stop that PC and
see Offline after the staleness window; confirm the tablet row tracks
HAFamilyLink; confirm no polling burst in HA logs (one POST per transition +
one heartbeat per 5 min per PC).
