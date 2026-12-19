# ScreenTimeGuardian — Session Handoff (2026-12-11)

Status snapshot for a takeover agent. Everything below was verified in the session ending 2026-12-11 unless marked PENDING/UNVERIFIED.

## ⚠️ Standing user preferences (these OVERRIDE anything else)
- **REPORT AND ASK BEFORE ANY CHANGE.** Verbatim: *"i want you to report and ask before you make any changes."* No edits, installs, builds, commits without Bas's green light. Autonomy = autonomous *investigation*.
- **Give frequent progress feedback.** Verbatim: *"running for a long time without giving any feedback…make it impossible for me to see if you're stuck."* Short status every few actions. Keep elevated launches non-blocking (long `-Wait` calls caused `[response interrupted]` spam).
- Deploy friction (verbatim): *"I can't just copy paste what you put in here and run it on the other computer."* → ship fixes inside the installer/package, never manual steps.
- UAC: he clicks for approved plans; never surprise him with elevation. Never use the timed `clarify` form — plain chat.
- Verify deliverable contents (zip entries, markers) before handing over.
- Git push workaround: `TOK=$(gh auth token)` → `git -c credential.helper= push "https://x-access-token:***" HEAD:<branch>` → `git remote set-url origin https://github.com/mainframecn/ScreenTimeGuardian.git`. **PRs: pass `--base main` ALWAYS** (repo default branch was wrong once), squash merge, delete branch, merge only CI-green.
- Tests use private temp dirs (`baseDir`/`stateDir` seams), never real `%ProgramData%`.
- Long jobs in background with notify; blind sleeps forbidden ("the sleeps are wasting time man").

## Project at a glance
Parental screen-time control for kids **Weykhin** and **Danai**: Windows service (usage windows + break/lock overlay), Config GUI (elevated), Home Assistant ↔ Google Family Link layer for tablets. Repo `github.com/mainframecn/ScreenTimeGuardian`, clone `D:/Apps/vibecoding/timeout`. Tests: **47/47 green**.

## Shipped (GitHub `main` @ `0919048`)
| Item | What |
|---|---|
| PR #35 `4a27522` | Installer ACL fix (see root cause below) — upgrades keep settings, broken installs self-heal |
| PR #36 `78d1bf3` | Status webhook payload gains `usageMinutes` (window size) + `windowStartUtc` (null on break) |
| `0919048` | This handoff |
| `release/ScreenTimeGuardian-20261211.zip` | **THE deployable** (local only — `release/` is gitignored). Verified: 509 entries, ACL-fix markers, pool fields in Service.dll. Install on BOTH kid PCs. |

## Root cause RESOLVED — icacls emptied file DACLs on upgrade
Old `install.bat` locked `%ProgramData%\ScreenTimeGuardian` with `icacls … /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" /t`. `(OI)(CI)` = container-only flags: icacls **silently drops a flagged grant on FILE targets** (exit 0) while `/inheritance:r` still strips inherited ACEs → every pre-existing file gets an **empty DACL** (`D:PAI`, not even SYSTEM). Symptom: Config Save says "run as administrator"; HA settings "gone" (`AppConfig.Load()` swallows the denial → defaults).
Fix (merged): two-pass icacls — pass 1 flags-free `/grant:r "*S-1-5-18:F" "*S-1-5-32-544:F" /t` (works on files AND repairs emptied ones), pass 2 `(OI)(CI)` on containers only (`for /d`); per-file verify fails on empty DACL ("BROKEN DACL"). **Never merge the passes; never drop the verify.**

**All kid-PC "persistence" bugs trace to the dead state files from this bug** (state.json unwritable → boot reads stale state → fresh window / cancelled break / resumed break at random). Symptoms Bas reported: (1) boot sometimes locked, (2) shutdown during timeout cancels it, (3) kids' exploit: reboot during the "timeout in 5 minutes" warning resets the countdown. Healthy code is wall-clock correct (deadline math + tests `BootAtOrAfterUsageDeadlineStartsFresh`, "real remainder" cases) — **deploy 20261211 closes all three**; then re-test the exploit (reboot during warning must CONTINUE the countdown).

## Shared time pool (new, this session)
Concept (replaces the "quota-0 on PC lock" tablet sync Bas found overly complex, but both run together): tablet time has no timer of its own — it counts against the PC window. **pool_used = union of PC-window elapsed and tablet usage since window start** (concurrent = max, not sum). Reaching the window size (30 min default) **locks both**: PC via HA `lock` command, tablet via `familylink.set_daily_limit(0)`. Pool resets when a new PC window starts (windowStart transition).

Implementation:
- STG: `HaStatusClient` posts `usageMinutes` + `windowStartUtc` (PR #36).
- HA automation `1764600000001` ("STG - PC status webhook", webhook id `stg-status-<secret>`): on `Using` → compute `pool_now = max(pc elapsed from windowStartUtc, tablet sensor − tablet_base)` into `input_number.stg_<child>_pool_used`; `pool_now >= usageMinutes` + today's quota > 0 → quota 0 + write `{"action":"lock",…}` to `input_text.stg_<child>_command` (nonce/expiry/UTC-Z timestamps); guard `q|int(-1) > 0` on the lock branch so a pool-zeroed quota is never re-backed-up as 0 (would corrupt unlock restore). New window → `tablet_base = sensor`, `pool_used = 0`. Baselines seeded 2026-12-11 (73.1/115.9) to avoid spurious fires.
- Helpers: `input_number.stg_{weykhin,danai}_{tablet_base,pool_used}`. Dashboard `stg-status` → "Shared pool" section with tiles (backup `scratch/ll_2.json`).
- Pre-20261211 builds: pool works tablet-only (no windowStartUtc → pc elapsed 0; window reset on lock→unlock transition).
- Old backup scheme kept: `input_number.stg_<child>_tablet_quota_backup` = `weekday×10000+quota`, >0 means "PC locked"; unlock restores it.

## HA live state (verified 2026-12-11)
- Child ids: weykhin `112088016071921200383`, danai `102418328265062130553`.
- Quota entities `number.huis_generiek_<slug>_family_link_<weekday>_limit`; screen-time sensor `sensor.huis_generiek_<slug>_family_link_<slug>_daily_screen_time` (resets local midnight).
- `switch…<child>_daily_limit` = ON both (enforcement armed).
- **OPEN ANOMALY:** 2026-12-11 kids used 73/115 min despite `friday_limit=0` + switches ON (danai's tablet WAS blocked the evening before). Suspect `set_daily_limit(day=X)` one-shot / Google day-boundary semantics. Investigate before trusting tablet enforcement.
- Services available: 28 `familylink.*` — **no device lock/unlock** (integration never wired Google's `timeLimitOverrides:batchCreate` action 1=LOCK/4=UNLOCK); `set_daily_limit(0)` = "disable for the day without fully locking".

## Machine state
- Local PC (this dev box): ScreenTimeGuardian service **STOPPED + DISABLED**, watchdog scheduled task deleted, `C:\ProgramData\ScreenTimeGuardian\` ACLs healed. Re-enable (`sc config ScreenTimeGuardian start= auto` + `sc start`) before any local enforcement test.
- Kid PCs: on pre-fix builds until 20261211 is installed (Bas deploys).

## Open items (priority order)
1. **Deploy 20261211 to both kid PCs** → re-test: reboot during warning countdown must continue (exploit closed), boot after window end must be fresh, shutdown during break must resume remaining break.
2. **Family Link enforcement anomaly** (usage despite quota 0) — dig Google day-boundary/one-shot semantics.
3. **Boot-lock evidence**: one `guardian.log` startup line from an affected PC ("Resuming break…"/"Restoring Xs…"/"Persisted window ended…") after deploy, if any boot oddity remains.
4. **Remote update feature** (design delivered, awaiting Bas's go): tag → CI attaches zip to GitHub Release; `update` command `{url, sha256}` restricted to this repo's releases; service (SYSTEM) downloads → verifies → `install.bat /silent` (add silent flag: skip pause prompts; PIN prompt already auto-skips on upgrades); report `version` in status payload + dashboard tile; rollback = update with older URL. v1 manual (HA button per PC), v2 auto-notify.
5. Optional hardening PR: legacy pre-#29 `state.json` (no `UsageEndUtc`) treated as elapsed window instead of restoring accumulated seconds (kills the last instant-break quirk).

## Repo facts / commands
- Branch hygiene: `main` only; always `--base main` on `gh pr create`. CI = "Build & publish" on PR→main and push main.
- Release: `cmd /c installer\make-release.bat` → `release/ScreenTimeGuardian-YYYYMMDD.zip` (never overwrite; use suffix `b`). Verify: zip entries 509, `files/` has Service/LockScreen/Config exes + Shared.dll, install.bat contains "TWO PASSES" + "BROKEN DACL", Service.dll contains `usageMinutes`/`windowStartUtc` (UTF-16).
- HA API: REST `GET/POST /api/config/automation/config/<numeric-id>` (POST=update, 405 on PUT); helpers need WS (`input_number/create`, `input_number/set_value` via POST to `/api/states/<entity>` also works); dashboards via WS `lovelace/config` with `url_path:"stg-status"` (REST 404s). Python: `asyncio.run()` (no bare `get_event_loop`).
- Service webhook payload keys: `status, syncId, childKey, machineLabel, nowLocal, usageEndLocal, isBreak, breakEndLocal, breakReason, usageMinutes, windowStartUtc`.

## Verification guide (post-deploy test list for Bas)
1. Config Save → green "Settings saved and applied" (also on a second upgrade).
2. Window expiry → lock; unlock via PIN → fresh window, HA unlock restores tablet quota.
3. **Pool:** use tablet ≥30 min inside a PC window → PC locks AND tablet quota 0; tile "Shared pool" tracks usage; using both devices simultaneously counts once.
4. Exploit re-test: reboot during warning countdown → countdown continues; reboot during break → break resumes; PC off past window end → boots unlocked.
5. HA remote buttons (+15/+30/+60, Suspend/Resume, Lock/Unlock) per child.
