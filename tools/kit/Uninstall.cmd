@echo off
rem Kenshi: Crossroads - remove this kit from this PC (never touches Kenshi or its saves).
set "KIT=%~dp0"
cd /d "%TEMP%"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%KIT%kit\Uninstall.ps1" %*
