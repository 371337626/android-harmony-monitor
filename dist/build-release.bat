@echo off
setlocal enabledelayedexpansion
cd /d "%~dp0"

REM All comments in this file are ASCII on purpose: cmd reads .bat with the OEM
REM codepage (936 here), so non-ASCII comments get mis-decoded and can break
REM block parsing (an if (...) block silently swallowed the next lines before).
REM
REM Args: /auto or /quiet  -> no pause at the end (for scripted calls).
set "AUTO=0"
for %%a in (%*) do if /i "%%a"=="/auto" set "AUTO=1"
for %%a in (%*) do if /i "%%a"=="/quiet" set "AUTO=1"

echo ==============================================
echo   AdbMonitor release build script
echo   Output to dist\ ; same version+date auto-numbers, never overwrites
echo ==============================================
echo.

set "CSPROJ=..\src\AdbMonitor.App\AdbMonitor.App.csproj"

REM ---- 1. read version from csproj ----
set "VERSION="
for /f "usebackq tokens=3 delims=^<^>" %%a in (`findstr /r /c:"<Version>[0-9]" "%CSPROJ%"`) do set "VERSION=%%a"
if not defined VERSION (
    echo [ERROR] Cannot read version from csproj.
    exit /b 1
)
echo [1/4] Version: %VERSION%

REM ---- 2. date stamp ----
for /f %%d in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd"') do set "DATE=%%d"
echo [2/4] Date: %DATE%

REM ---- 3. publish to temp dir ----
REM Do NOT name this variable TMP: that is a system env var dotnet uses to
REM extract single-file payloads; overwriting it redirects the build.
set "PUBTMP=%~dp0_publish_tmp"
if exist "%PUBTMP%" rmdir /s /q "%PUBTMP%"
echo [3/4] Publishing Release win-x64 self-contained single-file (30~90 sec)...
REM Compression cuts the self-contained bundle from ~157 MB to ~64.5 MB (measured
REM on this project). Cost: the first launch extracts to %TEMP%\.net\ and takes a
REM few seconds longer; later launches reuse that cache.
REM DebugType=none / DebugSymbols=false keep the .pdb out of the single file.
dotnet publish "%CSPROJ%" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o "%PUBTMP%"
if errorlevel 1 (
    echo [ERROR] Publish failed. See output above.
    exit /b 1
)

REM ---- locate generated exe ----
set "SRC="
for /f "delims=" %%f in ('dir /b /s "%PUBTMP%\*.exe"') do if not defined SRC set "SRC=%%f"
if not defined SRC (
    echo [ERROR] No exe file found.
    exit /b 1
)

REM ---- 4. naming: same version+date auto-numbers, no overwrite ----
REM Old bug: every loop pass reset TARGET back to the unsuffixed name, so the
REM numbered candidates were never tested. If BASE.exe already existed the loop
REM spun forever and the copy below never ran -> "publish seemed fine but no new
REM package appeared in dist".
set "BASE=AdbMonitor-v%VERSION%-%DATE%"
set "TARGET=%~dp0%BASE%.exe"
set "N=0"
:pick
if not exist "%TARGET%" goto gotname
set /a N+=1
set "TARGET=%~dp0%BASE%-!N!.exe"
goto pick
:gotname

copy /y "%SRC%" "%TARGET%" >nul
if errorlevel 1 (
    echo [ERROR] Copy failed.
    exit /b 1
)
if not exist "%TARGET%" (
    echo [ERROR] Copy reported success but the file is missing.
    exit /b 1
)

echo [4/4] Done!
echo.
echo ==============================================
echo   Package generated:
echo    %TARGET%
for %%F in ("%TARGET%") do (
    set /a "SIZEMB=%%~zF / 1048576"
    echo   Size ~!SIZEMB! MB
)
echo ==============================================

rmdir /s /q "%PUBTMP%" 2>nul

if "%AUTO%"=="1" exit /b 0
pause
