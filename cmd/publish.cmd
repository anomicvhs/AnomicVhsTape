@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Publish AnomicVhsTape without PowerShell.
rem Place in scripts\ or src\scripts\; all paths are relative to this file.
set "result=1"
set "staging="
set "root="
pushd "%~dp0" || goto :bad_directory

rem Walk upward from the script to find the project.
for %%D in (".") do set "root=%%~fD"
:find_root
if exist "%root%\src\AnomicVhsTape.csproj" goto :found_root
for %%D in ("%root%\..") do set "parent=%%~fD"
if /i "%root%"=="%parent%" goto :missing_project
set "root=%parent%"
goto :find_root

:found_root
set "project=%root%\src\AnomicVhsTape.csproj"
set "destination=%root%\AnomicVhsTape.exe"
set "bin=%root%\bin"
where.exe dotnet.exe >nul 2>&1
if errorlevel 1 goto :missing_sdk

rem Publish to a fresh directory on the same volume.
:make_stage
set "staging=%root%\.publish-%RANDOM%-%RANDOM%-%RANDOM%"
if exist "%staging%" goto :make_stage
mkdir "%staging%"
if errorlevel 1 goto :stage_failed
set "published=%staging%\AnomicVhsTape.exe"

echo Project: "%project%"
echo Publishing AnomicVhsTape (Release, win-x64)...
dotnet.exe publish "%project%" ^
    --configuration Release ^
    --runtime win-x64 ^
    --self-contained true ^
    -p:PublishSingleFile=true ^
    -p:IncludeNativeLibrariesForSelfExtract=true ^
    -p:DebugType=none ^
    -p:DebugSymbols=false ^
    --output "%staging%"
set "result=%ERRORLEVEL%"
if not "%result%"=="0" goto :publish_failed
set "result=1"

if not exist "%published%" goto :missing_exe
if exist "%published%\" goto :missing_exe
for /f "eol=| delims=" %%F in ('dir /b /a "%staging%"') do (
    if /i not "%%F"=="AnomicVhsTape.exe" goto :extra_files
)
if exist "%destination%\" goto :invalid_destination

rem Back up the previous executable before moving the new one into place.
rem Never delete the only backup if replacement or rollback fails.
if not exist "%destination%" goto :install
move /y "%destination%" "%staging%\previous.exe" >nul
if errorlevel 1 goto :backup_failed

:install
move /y "%published%" "%destination%" >nul
if errorlevel 1 goto :install_failed
if not exist "%destination%" goto :install_failed

echo(
for %%F in ("%destination%") do echo Built: "%%~fF" ^(%%~zF bytes^)
for %%T in (ffmpeg.exe ffprobe.exe yt-dlp.exe deno.exe) do (
    if not exist "%bin%\%%T" echo WARNING: Missing bin/%%T. AnomicVhsTape will try PATH instead.
)
set "result=0"
goto :cleanup

:missing_project
echo ERROR: Cannot find src\AnomicVhsTape.csproj above the script directory.
goto :cleanup

:missing_sdk
echo ERROR: Install the .NET 8 SDK or a compatible newer SDK to publish.
goto :cleanup

:stage_failed
echo ERROR: Unable to create a temporary publish directory.
set "staging="
goto :cleanup

:publish_failed
echo ERROR: dotnet publish failed with exit code %result%.
goto :cleanup

:missing_exe
echo ERROR: The expected executable was not produced.
goto :cleanup

:extra_files
echo ERROR: Publish produced extra files; refusing to discard them.
dir /b /a "%staging%"
goto :cleanup

:invalid_destination
echo ERROR: A directory exists at the intended executable path.
goto :cleanup

:backup_failed
echo ERROR: Unable to move the existing executable. Close AnomicVhsTape and retry.
if exist "%staging%\previous.exe" goto :recover
goto :cleanup

:install_failed
echo ERROR: Unable to install the new executable.
:recover
if not exist "%staging%\previous.exe" goto :cleanup
if exist "%destination%" goto :keep_backup
move /y "%staging%\previous.exe" "%destination%" >nul
if errorlevel 1 goto :keep_backup
echo Restored the previous executable.
goto :cleanup

:keep_backup
echo WARNING: Previous executable retained at "%staging%\previous.exe".
goto :finish

:cleanup
if not defined staging goto :finish
if exist "%staging%" rmdir /s /q "%staging%"
if exist "%staging%" echo WARNING: Unable to remove "%staging%".

:finish
popd
goto :pause

:bad_directory
echo ERROR: Cannot open the script directory.

:pause
echo(
if not "%result%"=="0" echo Publishing failed with exit code %result%.
pause
exit /b %result%
