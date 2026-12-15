@echo off
rem Arguments go to Update-QueueCache.ps1: -Channel Stable or -Channel IncludeBeta chooses without asking.
rem Started without arguments (a double-click), the window stays open after a failure.
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-QueueCache.ps1" %*
set UpdateExitCode=%ERRORLEVEL%
if not "%UpdateExitCode%"=="0" if "%~1"=="" pause
exit /b %UpdateExitCode%
