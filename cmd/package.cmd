@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Place this file in the project's cmd directory.
set "result=1"
set "stage="
for %%D in ("%~dp0..") do set "root=%%~fD"
set "destination=%root%\AnomicVhsTape.zip"
set "tar=%SystemRoot%\System32\tar.exe"
if exist "%SystemRoot%\Sysnative\tar.exe" set "tar=%SystemRoot%\Sysnative\tar.exe"

if not exist "%tar%" (
    echo ERROR: Windows tar.exe is missing.
    goto :finish
)
rem Use the directory attribute rather than appending a slash or dot.
set "bin_attrs="
set "exe_attrs="
set "zip_attrs="
for %%F in ("%root%\bin") do set "bin_attrs=%%~aF"
for %%F in ("%root%\AnomicVhsTape.exe") do set "exe_attrs=%%~aF"
if /i not "%bin_attrs:~0,1%"=="d" (
    echo ERROR: Missing bin directory. Run setup.cmd first.
    goto :finish
)
if not exist "%root%\AnomicVhsTape.exe" (
    echo ERROR: Missing AnomicVhsTape.exe. Run publish.cmd first.
    goto :finish
)
if /i "%exe_attrs:~0,1%"=="d" (
    echo ERROR: AnomicVhsTape.exe is a directory, not an executable.
    goto :finish
)
if exist "%destination%" for %%F in ("%destination%") do set "zip_attrs=%%~aF"
if /i "%zip_attrs:~0,1%"=="d" (
    echo ERROR: A directory exists at the intended ZIP path.
    goto :finish
)

rem Create only fresh placeholders. Never copy the local cookie or tapes.
:make_stage
set "stage=%root%\.package-%RANDOM%-%RANDOM%-%RANDOM%"
if exist "%stage%" goto :make_stage
mkdir "%stage%"
if errorlevel 1 (
    set "stage="
    goto :failed
)
mkdir "%stage%\tapes"
if errorlevel 1 goto :failed
type nul > "%stage%\ROBLOSECURITY.txt"
if errorlevel 1 goto :failed

echo Packaging AnomicVhsTape...

rem Explicitly include only the selected inputs and the empty placeholders.
"%tar%" -a -cf "%stage%\AnomicVhsTape.zip" -C "%root%" bin AnomicVhsTape.exe -C "%stage%" tapes ROBLOSECURITY.txt
if errorlevel 1 goto :failed

rem Check the new archive before replacing any existing ZIP.
"%tar%" -tf "%stage%\AnomicVhsTape.zip" >nul
if errorlevel 1 goto :failed
move /y "%stage%\AnomicVhsTape.zip" "%destination%" >nul
if errorlevel 1 goto :failed

echo Created: "%destination%"
set "result=0"
goto :cleanup

:failed
echo ERROR: Packaging failed.
goto :cleanup

:cleanup
if defined stage if exist "%stage%" rmdir /s /q "%stage%"
if defined stage if exist "%stage%" echo WARNING: Could not remove "%stage%".

:finish
echo(
pause
exit /b %result%
