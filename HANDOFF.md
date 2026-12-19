# ScreenTimeGuardian — Session Handoff (2026-12-10 evening; upgrade bug RESOLVED)

Status snapshot for a takeover agent. Everything below was verified in the session ending 2026-12-10 unless marked PENDING or UNVERIFIED. **RESUME LOG at bottom.**

## ⚠️ Standing user preferences (updated 2026-12-10 — these OVERRIDE older lines below)
- **REPORT AND ASK BEFORE ANY CHANGE.** Verbatim: *"i want you to report and ask before you make any changes."* No edits, no installs, no builds, no commits until Bas approves the plan. (Autonomy = autonomous *investigation*; changes need a green light.) Also written into the `screen-time-guardian` skill's standing agreement.
- **Give frequent progress feedback.** Verbatim: *"running for a long time without giving any feedback on what you're actually doing or sharing your findings make it impossible for me to see if you're stuck, looping or changing so many things."* Short status every few actions; findings as they land. Long `-Wait` elevation calls caused the `[response interrupted]` spam — keep elevated launches non-blocking.
- **Caveman mode ACTIVE** (ultra-compressed replies) until he says "stop caveman" / "normal mode".
- UAC: he clicks when a plan he approved needs it (~5 clicks used 12-10). Never surprise him with elevation — propose first.
- NEVER use the timed `clarify`/question form — plain chat text, mark defaults.
- Verify package contents before handing over any file/zip.
- Git push workaround: `TOK=$(gh auth token)` → `git -c credential.helper= push "https://x-access-token:***" HEAD:<branch>` → `git remote set-url origin https://github.com/mainframecn/ScreenTimeGuardian.git`. PRs: pass `--base main` ALWAYS (see repo state), squash merge, delete branch, merge only CI-green for the exact head SHA.
- Tests use private temp dirs (`baseDir`/`stateDir` seams), never real `%ProgramData%`.
- Long jobs in background with notify (foreground waits block his chat).

## ✅ RESOLVED 2026-12-10 — upgrade bug: icacls emptied file DACLs

**Report:** upgrade install reports success, then Config Save blames "run as administrator" (while elevated) and HA settings + child name appear gone; only uninstall+reinstall "fixed" it (losing settings).

**Root cause (reproduced deterministically):** old `install.bat` ran `icacls <folder> /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" /t`. `(OI)(CI)` are container-only flags: **icacls silently drops a flagged `/grant:r` when the target is a FILE** (exit 0, "Successfully processed") while `/inheritance:r` still strips that file's inherited ACEs → **every pre-existing file ends with an empty DACL** (`D:PAI`, zero entries — not even SYSTEM can read/write). Folder keeps working (flags valid there) → folder-only verify passes → install reports success. Fresh installs unaffected (PIN prompt creates config.json AFTER lockdown → inherits folder ACEs); upgrades run lockdown over existing files. Uninstall deletes the dead files → reinstall works.
- Symptom chain: `AppConfig.Load()` swallows the denial → returns defaults → HA settings "gone"; `Save()` throws → `MainWindow.xaml.cs` catch-all blames elevation (both save texts misleading here).
- Elevation was never the issue: both shipped Config.exe embed `requireAdministrator`.

**Fix — MERGED:** PR #35 squash → `main` @ **`4a27522`** `fix(installer): stop ACL lockdown from emptying file DACLs on upgrade`. Two-pass ACL: (1) flags-free `/grant:r "*S-1-5-18:F" "*S-1-5-32-544:F" /t` over the tree (works on files AND containers, **repairs already-emptied files → upgrading a broken machine self-heals**), (2) `(OI)(CI)` grant on containers only (folder + `for /d` subfolders, no `/t`) so new files inherit; plus verify: Get-Acl over every existing file, zero-entry DACL → `:acl_fail`. CI green (run 48626483954, Build & publish 1m43s). **Never merge the passes back into one flagged command; never drop the per-file verify.**

**Verification (all passed):**
- Variant matrix in scratch: exact old cmd → empty DACL; without flags → grants land; flags-free grant repairs an emptied file → `D:PAI(A;;FA;;;SY)(A;;FA;;;BA)`.
- Live upgrade with patched installer on this PC's broken install: exit 0, "Settings folder locked to SYSTEM + Administrators only", every file `rules=2`, folder `OICI` restored, config.json readable again (service round-tripped it).
- **GUI end-to-end (Bas):** Config tool opened elevated, loaded real values (Break Duration 15 ≠ default 30 → Load read the real file), Bas clicked Save → **green "Settings saved and applied"** — his exact original symptom gone.
- New verify line exercised via cmd.exe: flags only deliberately-broken files (exit 1), healthy pass (exit 0).

**Release:** `release/ScreenTimeGuardian-20261210.zip` built (make-release.bat) and verified: 509 entries = identical file list to tested 20261205b, all root files + 3 exes present, install.bat inside carries all 4 patch markers, old broken line absent.

### Investigation history (pre-fix, kept for context)
- `install.bat` byte-identical in 20261201 vs 20261205b zips → installer edits weren't the variable; `AppConfig.cs` #31→#34 additive only.
- Both shipped Config.exe (152576 B, md5 differ) embed `requireAdministrator=True`.
- Save texts live at `src/ScreenTimeGuardian.Config/MainWindow.xaml.cs` ~line 122 ("Save did NOT stick…") and ~142 ("Save FAILED: {ex.Message}…").
- `installer/uninstall.bat` deletes `%ProgramData%\ScreenTimeGuardian` wholesale → explains "reinstall loses everything".
- Elevation-launch blocker (`.bat` via `Start-Process -File` never runs, UAC still shows) fixed with `.ps1` + `powershell -File`; scratch scripts/logs in `%TEMP%\stg_repro\`.

## Repo / CI state
- Repo `D:\Apps\vibecoding\timeout` (github.com/mainframecn/ScreenTimeGuardian), branch `main` @ **`4a27522`** (PR #35 squash) on top of `fcc03ee` (#34). Tests 46/46 green (CI run 48626483954 on head SHA).
- **Default branch WAS `fix/lockscreen-dpi`** (ancient Nov-14 branch) — made PR #35 target the wrong base (CONFLICTING) and miss CI (`branches:[main]` filter → "no checks reported"). **Switched to `main`** (`gh repo edit --default-branch main`, verified). Still pass `--base main` explicitly; fix recipe if it recurs: `gh pr edit N --base main` + close/reopen to re-fire CI (base edits don't trigger `pull_request`) — also documented in the skill.
- Release artifacts: `ScreenTimeGuardian-20261129{,f}.zip`, `-20261201.zip`, `-20261205{,b}.zip`, **`-20261210.zip` (newest, contains the fix)**. `installer/make-release.bat` stamps by date → same-day rebuild overwrites; invoke as `cmd /c 'installer\make-release.bat'` from bash (`//c` opens an interactive banner and builds nothing).
- Working tree: untracked `HANDOFF.md` (this file), `tools/` (stale, ignore), `nul` (junk from a shell redirect — delete only after asking).

## ⚠️ Local machine state (this PC = Bas's daily driver)
- STG **installed but INERT**: service `start= DISABLED` + STOPPED, watchdog task deleted, no LockScreen process. Program Files = 20261205b binaries (from the live-test upgrade). `%ProgramData%\ScreenTimeGuardian` files all ACL-healed; config.json valid (generated SyncId, empty HA fields — local test config).
- Bas's call: keep disabled / uninstall locally (`installer/uninstall.bat`) / re-enable. Do NOT re-enable without asking — the service enforces screen time on his PC (a repro install briefly threatened to lock his screen mid-session; stopped via `net stop` + watchdog delete).
- Repro scratch: `%TEMP%\stg_repro\` (ps1 wrappers + logs: repro/diag1-3/livetest/guittest/disable) — pruned after 24h idle.

## What shipped in PR #34 (STG side — inert until new build is installed on kid PCs)
- Orphan-overlay unlock fix: `LockController.Unlock()` kills ALL `ScreenTimeGuardian.LockScreen` processes (also on `!IsLocked` early-return); `Lock()` sweeps before launching. Addresses 2026-12-05 weykhin incident. **NOT field-confirmed.**
- Bonus time: IPC `STG_BONUS <minutes> <iso>` (clamp 1–240, default 15); persists in `state.json` (`BonusSec`); survives reboot via deadline math.
- Suspend/resume: IPC `STG_SUSPEND` / `STG_RESUME`; freezes usage clock + remaining (`Suspended`, `SuspendedRemainingSec`); boot action `RestoreSuspended` (wins over stale deadlines); resume re-grants excess over limit as bonus; zero remainder → fresh window (never a trap).
- `HaCommandClient` accepts 5 actions: `lock`, `unlock`, `bonus` (optional `minutes`), `suspend`, `resume`. Old builds (20261205 installed) reject bonus/suspend/resume and clear the helper — harmless.

## HA live state (http://homeassistant.local:8123, HA 2026.12.0)
Token: `HASS_TOKEN` in `C:\Users\mainf\AppData\Local\hermes\.env`. Probes in `C:\Users\mainf\AppData\Local\hermes\cache\scratch\` (`ha_stg_probe7..16.py`, `ha_stg_tablet_experiment.py`, `tablet_experiment.out`).

### Done & verified (session 2026-12-06)
1. **10 input_buttons created** via WS `input_button/create` ({type,name} → slugified id): `stg_{weykhin,danai}_{bonus_15,bonus_30,bonus_60,suspend,resume}`. Stray `probe`, `probe_2`, `stg_weykhin_bonus_15_min` deleted via `input_button/delete` with key `input_button_id` (the slug). Helpers `input_number/create` / `input_number/delete` (`input_number_id`) also exist; create requires `name`,`min`,`max` (+`step`).
2. **Writer automation updated** (`automation` id `1764600000002`, "STG - HA lock/unlock command writer"): 14 triggers, 14 choose-branches, command expiry raised 2→5 min. Live press test: `input_button.stg_weykhin_bonus_15` wrote correct bonus JSON to `input_text.stg_weykhin_command` (stale test command cleared afterwards; danai helper empty).
3. **Tablet sync automation applied** to status-webhook automation (id `1764600000001`, "STG - PC status webhook", webhook path `stg-status-0358a58e466741be`, mode queued/max 10). Per child, before existing set_value steps: capture `old_status`/`new_status` →
   - Lock transition (`Using→Locked`): weekday-encoded backup `input_number.stg_<child>_tablet_quota_backup` = `now().strftime('%w')*10000 + <today's weekday quota number>`, then `familylink.set_daily_limit` (child, 0 min) → disables tablet for that weekday.
   - Unlock transition (`Locked→Using`, backup>0): `familylink.set_daily_limit` with `day` decoded from backup (`7 if b//10000==0 else b//10000`; 1=Mon..7=Sun), `daily_minutes = b % 10000`, then reset backup to 0.
   - Backup helpers recreated min 0 / max 99999 / step 5 (encoding needs headroom).
   - **Live end-to-end test on danai PASSED**: webhook LOCK → within 12 s backup=60060, Saturday quota 60→0; webhook UNLOCK → quota back to 60, backup 0. Danai's status/remaining/last_seen/health helpers restored to pre-test snapshot values afterwards.
4. **Mechanism experiment (weykhin)**: `familylink.set_daily_limit(child_id, 0)` → weekday quota number flipped 60→0 in ≤40 s; restore to 60 verified (sat_limit=60 now). `binary_sensor...._daily_limit_reached` stayed `off` the whole time — see PENDING.
5. **RESUME (00:15): Zip re-verified** — `release/ScreenTimeGuardian-20261205b.zip`, 509 files, root installers present, all 4 UTF-16LE markers FOUND in Service.dll. Handed to Bas for install.
6. **RESUME: Dashboard "Screen Time" (`url_path: stg-status`) extended** — sections `Bonus / Suspend` (10 tiles: +15/+30/+60/suspend/resume per child, `input_button.press` tap_action matching existing style) and `Tablet sync` (markdown + 2 quota-backup tiles, >0 = sync engaged). Save verified by re-read. Backup: `scratch/lovelace_stg_backup_20261206_001113.json`, final: `scratch/lovelace_stg_final.json`.
7. **RESUME: bug #4a RESOLVED — NOT a bug.** `sensor.stg_<child>_pc` flips `Offline` at first minute boundary >15 min after last heartbeat (weykhin: beat 20:13:59 → Offline 20:29:00 = 15m01s; danai: 19:46:03 → 20:02:00, 20:01:00 still under). It is a **liveness** sensor; `input_text..._pc_status` holds **last-known** state (`Using`/`Locked`). Offline + `Using` = PC off >15 min. No fix needed.

### Key IDs / conventions
- child_ids: weykhin `112088016071921200383`, danai `102418328265062130553` (third child Araya Juntvee `106528666811184356406`, no STG integration). Device slugs: weykhin=`weykhin_maas` (tablet sm_x210), danai=`danai_maas` (tablet m50mini), plus `cph2591` (Araya?).
- Weekly quota numbers: `number.huis_generiek_<slug>_family_link_<weekday>_limit` (weykhin 60, danai 60, araya 120, all weekdays). `set_daily_limit` `day`: 1=Mon..7=Sun, default today; 0 = "disable the device for the day without fully locking it".
- Command helper JSON (≤255 chars): `{"action":"bonus","minutes":15,"childKey":"weykhin","nonce":...,"issuedUtc":...,"expiresUtc":...,"operator":"ha"}`; expiry now 5 min; STG polls `input_text.stg_<child>_command` every 15 s, clears after consume/reject.
- Status helpers: `input_text.stg_<child>_pc_{status,remaining,last_seen,health}`; webhook payload fields: `childKey`, `onBreak`, `remainingSec`, `timestampUtc`, `serviceHealth`. Statuses: `Using` / `Locked`.
- Automation editing: `GET/POST /api/config/automation/config/<id>` (POST works; PUT 405; no restart needed). Automation list endpoint: none (404); automations are NOT config entries (`config_entries/get` domain=automation returns 0) — ids are legacy numeric (`1764600000001/2`).
- STG data dir: `%ProgramData%\ScreenTimeGuardian\` — `config.json`, `state.json`, `breaks.jsonl`, `ipc\`, `logs\guardian.log` (1 MB rotation). ACL = two-pass (see RESOLVED above); folder verify = `(I)` count 0 via absolute `%SystemRoot%\System32\find.exe`.
- Save failure texts (for diagnosing other machines): `"Save did NOT stick - config.json still has the old settings."` / `"Save FAILED:"` / `"Write blocked ("` / `"config load failed"`.

## PENDING / next steps (priority order)
1. **Hand `release/ScreenTimeGuardian-20261210.zip` to Bas** → install on weykhin's + danai's PCs (upgrade path — self-heals their dead config/state/logs files). After upgrade: open Config and CHECK whether old HA settings (ChildKey/webhook) reappear from disk before assuming they need re-entering — the fix restores read access; the values were never deleted.
2. **Field tests:** HA bonus/suspend/resume buttons (need new build on kid PCs); tablet sync e2e (quota 0 → does tablet actually refuse? fallbacks `enable_bedtime` / `block_device_for_school`); weykhin orphan-overlay unlock; 5-min command expiry feel.
3. Known edges (unverified): manual quota change during lock overwritten by backup restore on unlock; midnight lock restores weekday-of-zeroing; PC off at lock time → quota stays 0 until it reports (self-heals on boot).
4. Housekeeping (only if asked): delete junk `nul`; `tools/session-spike` stale since Nov 14; local STG uninstall-or-keep decision (see machine state).

## Session health note (2026-12-10)
`[response interrupted]` spam = Bas's messages arriving while long `-Wait` elevation calls blocked mid-turn. Rules that fixed it: non-blocking elevated launches, log-file readback, report between steps. Also: in PowerShell scripts use `sc.exe` not `sc` (alias = Set-Content — silently no-oped a service-disable line); launch elevated scripts via `powershell -File <ps1>` (`Start-Process -File x.bat` runs nothing, exit 0, UAC still shows); bash `cmd //c` opens an interactive banner (use `cmd /c` — MSYS conversion disabled here); mixed-encoding logs (PS `Set-Content` UTF8 + native `*>>` UTF16) are undecodable — one encoding per file.

## RESUME LOG
- 2026-12-10 evening: **bug root-caused, fixed, merged, released.** Reproduced empty-DACL locally (icacls `(OI)(CI)`-on-files silent drop), patched `installer/install.bat` two-pass + per-file verify → PR #35 → CI green → squash `4a27522`. Switched repo default branch `fix/lockscreen-dpi` → `main`. Built + verified `release/ScreenTimeGuardian-20261210.zip`. Live-upgrade test healed this PC's broken install; Bas's GUI Save = green "Settings saved and applied". Local service now DISABLED + STOPPED, watchdog gone (repro leftovers — his call to uninstall/keep). Repo/zip/machine claims above re-verified this session.
- Prior: 2026-12-06 ~00:15 resumed and verified zip + dashboard save (folded into Done/Key IDs above).
