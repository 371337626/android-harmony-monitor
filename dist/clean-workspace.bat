@echo off
REM ============================================================================
REM  clean-workspace.bat  -  Delete only regenerable build output.
REM                          Never touches source code or evidence files.
REM
REM  Usage:
REM    clean-workspace.bat            DRY-RUN: list what would be deleted
REM    clean-workspace.bat /run       delete, asks for "yes" first
REM    clean-workspace.bat /run /y    delete without prompting (automation)
REM    clean-workspace.bat /help
REM
REM  Deleted (all rebuildable):
REM    src\<proj>\bin , obj          tests\<proj>\bin , obj
REM    .vs   TestResults
REM    dist\_publish_tmp
REM    artifacts\<phase>\publish*    full publish output (.log files kept)
REM    ..\_verify_*\bin obj *_pub    verifier output (.cs/.csproj/.txt kept)
REM
REM  NEVER deleted: *.cs *.xaml *.csproj *.before *.after *.diff validation.md
REM                 src-snapshot\  *.log  *.txt  dist\*.exe (release packages)
REM  Release packages are only listed; deleting them stays a human decision.
REM
REM  Implementation notes (both bit us once, don't "simplify" them away):
REM   1. Keep this file ASCII + CRLF. cmd parses a .bat with the OEM codepage,
REM      so UTF-8 Chinese in the file corrupts line parsing.
REM   2. `for /d %%X in (root\*\bin)` matches NOTHING: cmd only expands
REM      wildcards in the LAST path component. Hence the two-level :addsub.
REM ============================================================================

setlocal enabledelayedexpansion

set "RUN=0"
set "ASSUME_YES=0"
if /i "%~1"=="/help" goto :usage
if /i "%~1"=="/?"    goto :usage
if /i "%~1"=="/run"  set "RUN=1"
if /i "%~2"=="/y"    set "ASSUME_YES=1"

for %%I in ("%~dp0..")   do set "ROOT=%%~fI"
for %%I in ("%ROOT%\..") do set "WS=%%~fI"

set "LIST=%TEMP%\adbmon_clean_list.txt"
if exist "%LIST%" del /q "%LIST%"

set "MODE=DRY-RUN - nothing is deleted"
if "%RUN%"=="1" set "MODE=RUN - will delete"
echo ============================================================================
echo  adb-monitor workspace cleanup       %DATE% %TIME%
echo  MODE: !MODE!
echo  Project root: %ROOT%
echo ============================================================================
echo.
echo --- candidates ---

call :addsub "%ROOT%\src"      "bin"
call :addsub "%ROOT%\src"      "obj"
call :addsub "%ROOT%\tests"    "bin"
call :addsub "%ROOT%\tests"    "obj"
call :addsub "%ROOT%\artifacts" "publish*"
call :addverify
call :addone "%ROOT%\.vs"
call :addone "%ROOT%\TestResults"
call :addone "%ROOT%\dist\_publish_tmp"

set "COUNT=0"
if exist "%LIST%" for /f "usebackq delims=" %%D in ("%LIST%") do set /a COUNT+=1

if "%COUNT%"=="0" (
  echo   nothing to clean - workspace already tidy
  goto :report
)

echo.
echo --- size per directory ---
powershell -NoProfile -Command "$t=0; foreach($d in (Get-Content -LiteralPath '%LIST%')){ if(Test-Path -LiteralPath $d){ $s=(Get-ChildItem -LiteralPath $d -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum; $t+=$s; '{0,8:N0} MB  {1}' -f ($s/1MB), $d } }; ''; 'TOTAL RECOVERABLE: {0:N0} MB   dirs: {1}' -f ($t/1MB), (Get-Content -LiteralPath '%LIST%').Count"

:report
echo.
echo --- release packages in dist (listed only, never deleted) ---
powershell -NoProfile -Command "Get-ChildItem -LiteralPath '%ROOT%\dist' -Filter *.exe -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | ForEach-Object { '  {0}  {1,7:N0} MB  {2}' -f $_.LastWriteTime.ToString('MM-dd HH:mm'), ($_.Length/1MB), $_.Name }"

if "%RUN%"=="0" (
  echo.
  echo DRY-RUN done. To actually delete:  clean-workspace.bat /run
  goto :end
)

if "%ASSUME_YES%"=="1" goto :do_delete
echo.
set "ANSWER="
set /p "ANSWER=Delete the %COUNT% directories above? type yes (anything else cancels): "
if /i not "!ANSWER!"=="yes" (
  echo Cancelled. No file was deleted.
  goto :end
)

:do_delete
echo.
echo --- deleting ---
for /f "usebackq delims=" %%D in ("%LIST%") do (
  if exist "%%D" (
    rd /s /q "%%D" 2>nul
    if exist "%%D" (echo   in use, skipped: %%D) else (echo   deleted: %%D)
  )
)
echo.
echo Done. Rebuild:  dotnet restore AdbMonitor.sln   then   dotnet build AdbMonitor.sln -c Release
goto :end

REM ---- workspace-level scratch verifiers: ..\_verify_*\{bin,obj,*_pub} ----
:addverify
for /d %%D in ("%WS%\_verify_*") do (
  for %%N in (bin obj) do (
    if exist "%%~fD\%%N\" (
      >>"%LIST%" echo %%~fD\%%N
      echo   %%~fD\%%N
    )
  )
  for /d %%S in ("%%~fD\*_pub") do (
    if exist "%%~fS\" (
      >>"%LIST%" echo %%~fS
      echo   %%~fS
    )
  )
)
goto :eof

REM ---- parent dir + last-component pattern (cmd cannot glob middle components) ----
:addsub
for /d %%D in ("%~1\*") do (
  for /d %%S in ("%%~fD\%~2") do (
    if exist "%%~fS\" (
      >>"%LIST%" echo %%~fS
      echo   %%~fS
    )
  )
)
goto :eof

:addone
if exist "%~1\" (
  >>"%LIST%" echo %~1
  echo   %~1
)
goto :eof

:usage
echo Usage: clean-workspace.bat [/run [/y]]   -  see the header comment in this file
echo   No arguments = DRY-RUN: lists candidates, deletes nothing.

:end
if exist "%LIST%" del /q "%LIST%"
endlocal
