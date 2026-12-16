@echo off
rem Builds ZeroHook.exe from ZeroHook.ps1 (see Build-ZeroHook.ps1). Close ZeroHook before building.
cd /d "%~dp0"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build-ZeroHook.ps1" %*
echo.
pause
