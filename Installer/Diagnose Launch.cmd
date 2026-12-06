@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "folder=%LOCALAPPDATA%\X360GameHack"
if not defined LOCALAPPDATA set "folder=%TEMP%\X360GameHack"
if not exist "%folder%\." mkdir "%folder%" 2>nul
set "log=%folder%\launch-diagnostic.log"
>"%log%" echo X360GameHack launch diagnostic
if errorlevel 1 (
    echo Could not write the launch diagnostic log.
    exit /b 1
)
>>"%log%" ver
set "release="
for /f "tokens=3" %%R in ('call "%SystemRoot%\System32\reg.exe" query "HKLM\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" /v Release /reg:32 2^>nul') do set "release=%%R"
if not defined release for /f "tokens=3" %%R in ('call "%SystemRoot%\System32\reg.exe" query "HKLM\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" /v Release /reg:64 2^>nul') do set "release=%%R"
if not defined release (
    >>"%log%" echo .NET Framework v4 Full release key is missing.
    goto missing
)
set /a release=%release% >nul
>>"%log%" echo .NET Framework release: %release% ^(required: 533320 or higher^)
if %release% LSS 533320 goto missing
if not exist "%~dp0X360GameHack.exe" (
    >>"%log%" echo X360GameHack.exe is missing beside this diagnostic.
    set "result=2"
    goto done
)
if not exist "%~dp0Newtonsoft.Json.dll" (
    >>"%log%" echo Newtonsoft.Json.dll is missing beside X360GameHack.exe. Extract the entire portable archive or repair the installed application.
    set "result=4"
    goto done
)
if /i "%~1"=="--check" (
    >>"%log%" echo Required runtime and application file are present.
    set "result=0"
    goto done
)
start "" /wait /d "%~dp0" "%~dp0X360GameHack.exe"
set "result=%errorlevel%"
>>"%log%" echo Application exit code: %result%
if "%result%"=="5" >>"%log%" echo Start the application from a standard Windows session or a non-elevated terminal.
if exist "%folder%\startup-error.log" >>"%log%" echo A managed startup log is also available in the same folder.
goto done
:missing
>>"%log%" echo Install or repair Microsoft .NET Framework 4.8.1, then try again.
set "result=3"
:done
type "%log%"
echo Log: "%log%"
if /i not "%~1"=="--check" pause
exit /b %result%
