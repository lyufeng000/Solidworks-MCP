@echo off
setlocal EnableDelayedExpansion
chcp 65001 >nul 2>&1

set "PS_EXE="
where pwsh.exe >nul 2>&1
if !ERRORLEVEL!==0 (
    set "PS_EXE=pwsh.exe"
) else if exist "%SystemRoot%\SysNative\WindowsPowerShell\v1.0\powershell.exe" (
    set "PS_EXE=%SystemRoot%\SysNative\WindowsPowerShell\v1.0\powershell.exe"
) else (
    set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
)

set "SCRIPT_PATH=%~dp0install.ps1"
"!PS_EXE!" -NoProfile -ExecutionPolicy Bypass -File "!SCRIPT_PATH!" %*
set "RC=!ERRORLEVEL!"

set "NO_PAUSE=0"
:parse_args
if "%~1"=="" goto done_args
if /I "%~1"=="-NoPause" set "NO_PAUSE=1"
if /I "%~1"=="--no-pause" set "NO_PAUSE=1"
shift
goto parse_args
:done_args

if "!NO_PAUSE!"=="0" (
    echo.
    if !RC!==0 (
        echo [OK] Solidworks CLI + Skill install succeeded.
    ) else (
        echo [FAILED] Install exited with code !RC!.
    )
    pause
)
exit /b !RC!
