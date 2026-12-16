@echo off
rem Arguments go to Update-QueueCache.ps1: -Channel Stable or -Channel IncludeBeta chooses without asking.
rem Use -NonInteractive for unattended checks, even in a console.
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-QueueCache.ps1" %*
exit /b %ERRORLEVEL%
