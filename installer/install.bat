@echo off
echo ============================================
echo  ScreenTime Guardian - Installation Script
echo  Run as Administrator!
echo ============================================
echo.

:: Check for admin rights
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo ERROR: This script must be run as Administrator!
    echo Right-click and select "Run as administrator"
    pause
    exit /b 1
)

echo [1/6] Getting program files...
:: Layout detection anchored at install.bat's OWN folder (%~dp0):
::   - release package: files\ sits NEXT TO install.bat (package root)
::   - source checkout: install.bat lives IN installer\, src\ is one level up
:: The old unconditional "cd %~dp0.." assumed the source shape only, so every
:: release run climbed ABOVE the extracted package - no files\, no src\ - and
:: died with MSB1009 no matter how the zip was extracted.
set "SRC1=publish\service"
set "SRC2=publish\lockscreen"
set "SRC3=publish\config"
cd /d "%~dp0"
if exist "files\ScreenTimeGuardian.Service.exe" (
    echo      Release package found next to install.bat - no build needed.
    set "SRC1=files"
    set "SRC2=files"
    set "SRC3=files"
    goto :built
)
if exist "src\ScreenTimeGuardian.Service\ScreenTimeGuardian.Service.csproj" goto :build_here
cd /d "%~dp0.."
if exist "src\ScreenTimeGuardian.Service\ScreenTimeGuardian.Service.csproj" goto :build_here

echo.
echo ERROR: could not find the program files.
echo   Looked for files\ next to install.bat, and for src\ there and one level up.
echo   install.bat folder: %~dp0
echo   Current folder:     %CD%
echo   Contents of install.bat folder:
dir /b "%~dp0"
echo.
pause
exit /b 1

:build_here
where dotnet >nul 2>&1
if %errorlevel% neq 0 (
    echo ERROR: .NET SDK not found!
    echo Please install .NET 8.0 SDK from https://dotnet.microsoft.com/download/dotnet/8.0
    pause
    exit /b 1
)

dotnet publish src\ScreenTimeGuardian.Service\ScreenTimeGuardian.Service.csproj -c Release -o publish\service
if %errorlevel% neq 0 (
    echo ERROR: Build failed!
    pause
    exit /b 1
)

dotnet publish src\ScreenTimeGuardian.LockScreen\ScreenTimeGuardian.LockScreen.csproj -c Release -o publish\lockscreen
if %errorlevel% neq 0 (
    echo ERROR: LockScreen build failed - the machine would be left with no lock window.
    pause
    exit /b 1
)

dotnet publish src\ScreenTimeGuardian.Config\ScreenTimeGuardian.Config.csproj -c Release -o publish\config
if %errorlevel% neq 0 (
    echo ERROR: Config app build failed.
    pause
    exit /b 1
)
:built

echo [2/6] Replacing installation directory...
:: Stop the watchdog BEFORE the service: it re-starts the service every minute,
:: and a publish that collides with a mid-copy restart leaves files locked (MSB3021)
:: or the install half-replaced. Watchdog is re-created at step [4/6].
schtasks /delete /tn "ScreenTimeGuardianWatchdog" /f >nul 2>&1
:: Kill every ScreenTimeGuardian process FIRST. The lock screen and Config
:: window are separate processes that survive "net stop", and a live process
:: holds its exe + the shared DLLs - which made rmdir and copy fail SILENTLY
:: and left a half-upgraded install behind (stale Config.exe = settings save
:: denied, stale Service.exe = the app keeps enforcing after 'removal').
taskkill /IM ScreenTimeGuardian.LockScreen.exe /F >nul 2>&1
taskkill /IM ScreenTimeGuardian.Config.exe /F >nul 2>&1
taskkill /IM ScreenTimeGuardian.Service.exe /F >nul 2>&1
if exist "%ProgramFiles%\ScreenTimeGuardian" (
    net stop ScreenTimeGuardian >nul 2>&1
    taskkill /IM ScreenTimeGuardian.Service.exe /F >nul 2>&1
    rmdir /s /q "%ProgramFiles%\ScreenTimeGuardian"
)
if exist "%ProgramFiles%\ScreenTimeGuardian" (
    echo.
    echo ERROR: could not remove the old installation folder. Still in it:
    dir /b "%ProgramFiles%\ScreenTimeGuardian"
    echo.
    echo A ScreenTimeGuardian process is still holding these files. Close any
    echo open ScreenTimeGuardian window, the lock screen counts too, then
    echo re-run this installer - it now stops those processes itself.
    pause
    exit /b 1
)
mkdir "%ProgramFiles%\ScreenTimeGuardian" 2>nul
copy /Y "%SRC1%\*" "%ProgramFiles%\ScreenTimeGuardian\" >nul || goto :copy_fail
copy /Y "%SRC2%\*" "%ProgramFiles%\ScreenTimeGuardian\" >nul || goto :copy_fail
copy /Y "%SRC3%\*" "%ProgramFiles%\ScreenTimeGuardian\" >nul || goto :copy_fail

if not exist "%ProgramFiles%\ScreenTimeGuardian\ScreenTimeGuardian.Service.exe" (
    echo ERROR: service executable missing after copy. Nothing further is installed.
    pause
    exit /b 1
)
if not exist "%ProgramFiles%\ScreenTimeGuardian\ScreenTimeGuardian.LockScreen.exe" (
    echo ERROR: lock screen executable missing after copy. Nothing further is installed.
    pause
    exit /b 1
)
if not exist "%ProgramFiles%\ScreenTimeGuardian\ScreenTimeGuardian.Config.exe" (
    echo ERROR: config executable missing after copy. Nothing further is installed.
    pause
    exit /b 1
)

echo [3/6] Installing Windows Service...
sc create ScreenTimeGuardian binPath= "%ProgramFiles%\ScreenTimeGuardian\ScreenTimeGuardian.Service.exe" start= auto DisplayName= "ScreenTime Guardian"
sc description ScreenTimeGuardian "Enforces screen time limits for children. Monitors usage and locks computer during break periods."
sc failure ScreenTimeGuardian reset= 86400 actions= restart/60000/restart/120000/restart/300000

echo [4/6] Installing watchdog...
:: Failure actions above only fire when the service exits without reporting a
:: clean SERVICE_STOPPED, so an administrator-driven "net stop" is NOT caught.
:: This SYSTEM-account task re-starts the service every minute if it is not running.
schtasks /delete /tn "ScreenTimeGuardianWatchdog" /f >nul 2>&1
schtasks /create /tn "ScreenTimeGuardianWatchdog" /tr "sc start ScreenTimeGuardian" /sc daily /ri:01 /ru SYSTEM /f >nul 2>&1
if %errorlevel% neq 0 (
    echo WARNING: Watchdog task not installed - the service can be left stopped.
)

echo [5/6] Locking down settings and command queue...
:: The service (LocalSystem) writes config.json and the ipc queue; the child's
:: session must not be able to, or they can self-unlock or reset their own PIN.
:: SIDs, not names: SYSTEM/Administrators are localized on non-English Windows
:: and an unresolvable name makes icacls skip the grant silently.
:: /inheritance:r drops the inherited read/write entries for ordinary users.
mkdir "%ProgramData%\ScreenTimeGuardian" 2>nul
:: TWO PASSES - do not merge them back into one. (OI)(CI) are container-only
:: flags: icacls silently drops a grant carrying them when the target is a
:: FILE (exit 0, "success"), while /inheritance:r still strips that file's
:: inherited ACEs. A single flagged /t pass therefore left every PRE-EXISTING
:: file (config.json, state.json, ...) with an empty DACL after an upgrade -
:: nobody, not even SYSTEM, could read or write it: the config tool showed
:: default settings and failed every save. Fresh installs were unaffected
:: because their files are created after this step and inherit the folder ACEs.
:: Pass 1: flags-free grant on everything - works on files AND folders, and
:: repairs files already left empty by older installers.
icacls "%ProgramData%\ScreenTimeGuardian" /inheritance:r /grant:r "*S-1-5-18:F" "*S-1-5-32-544:F" /t
if %errorlevel% neq 0 goto :acl_fail
:: Pass 2: containers only (no /t) - restore the (OI)(CI) grant on the folder
:: and its subfolders so files created later keep inheriting the lockdown.
icacls "%ProgramData%\ScreenTimeGuardian" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F"
if %errorlevel% neq 0 goto :acl_fail
for /d %%D in ("%ProgramData%\ScreenTimeGuardian\*") do icacls "%%~fD" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F"
if %errorlevel% neq 0 goto :acl_fail
:: Verify it took: no inherited ACE may remain on the root (locale-independent
:: check - the (I) flag is a literal, unlike account names). find.exe is called
:: by absolute path: a machine with unix tools (Git usr\bin) earlier on PATH
:: resolves bare "find" to GNU find, which silently breaks this check.
for /f "delims=" %%A in ('icacls "%ProgramData%\ScreenTimeGuardian" ^| "%SystemRoot%\System32\find.exe" /c "(I)"') do set "acl_inherited=%%A"
if not "%acl_inherited%"=="0" goto :acl_fail
:: Verify every existing FILE too: an empty DACL means the grant was silently
:: skipped (see above) and the app could no longer touch its own settings.
powershell -NoProfile -Command "$bad=@(); Get-ChildItem '%ProgramData%\ScreenTimeGuardian' -Recurse -File -Force | ForEach-Object { if ((Get-Acl $_.FullName).Access.Count -eq 0) { $bad += $_.FullName } }; if ($bad.Count) { $bad | ForEach-Object { Write-Output ('BROKEN DACL: ' + $_) }; exit 1 }"
if %errorlevel% neq 0 goto :acl_fail
echo      Settings folder locked to SYSTEM + Administrators only.
goto :acl_ok

:acl_fail
echo.
echo ERROR: could not lock down %ProgramData%\ScreenTimeGuardian.
echo Without the lockdown a child can read the parent PIN and queue their
echo own STG_UNLOCK command - the app would enforce nothing.
echo Fix: as Administrator run icacls on that folder granting only SIDs
echo *S-1-5-18 (SYSTEM) and *S-1-5-32-544 (Administrators), then re-run
echo this installer.
pause
exit /b 1

:acl_ok

:: Fresh machine: no settings file yet. Create it HERE with a PIN the parent
:: picks now - the code default is "123456", and shipping that to a child's
:: machine would let anyone unlock. Upgrades keep the existing file.
if exist "%ProgramData%\ScreenTimeGuardian\config.json" goto :pin_ok
echo.
echo  First install - choose the parent PIN.
:askpin
set "PARENT_PIN="
set /p PARENT_PIN=  Parent PIN (exactly 6 digits):
echo(%PARENT_PIN%| findstr /r /c:"^[0-9][0-9][0-9][0-9][0-9][0-9]$" >nul
if errorlevel 1 (
    echo      PIN must be exactly 6 digits, digits only.
    goto :askpin
)
set "STGPIN=%PARENT_PIN%"
powershell -NoProfile -Command "Set-Content -Path \"$env:ProgramData\ScreenTimeGuardian\config.json\" -Value ('{\"UsageDurationMinutes\": 30, \"BreakDurationMinutes\": 30, \"ParentPin\": \"' + $env:STGPIN + '\", \"NotificationsEnabled\": true, \"NotificationWarningMinutes\": 5, \"NotificationUrgentMinutes\": 1}')"
if not exist "%ProgramData%\ScreenTimeGuardian\config.json" (
    echo ERROR: could not create %ProgramData%\ScreenTimeGuardian\config.json.
    pause
    exit /b 1
)
echo      Settings created: 30 min usage, 30 min break, warnings at 5 and 1 min.
echo      Change them any time in the Config app.
:pin_ok

echo [6/6] Starting service...
net start ScreenTimeGuardian

echo.
echo ============================================
echo  Installation complete!
echo.
echo  Service installed: ScreenTimeGuardian
echo  Config app: %ProgramFiles%\ScreenTimeGuardian\ScreenTimeGuardian.Config.exe
echo.
echo  IMPORTANT: Run the Config app to set your
echo  parent PIN and usage duration!
echo ============================================
echo.
pause
goto :eof

:copy_fail
echo.
echo ERROR: copying the program files failed. The old installation was
echo removed but the new one is incomplete - re-run this installer.
pause
exit /b 1
