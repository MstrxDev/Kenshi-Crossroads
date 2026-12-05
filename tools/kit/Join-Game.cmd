@echo off
rem Kenshi: Crossroads - join the shared world as the player named in your invitation file.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0kit\Join.ps1" %*
