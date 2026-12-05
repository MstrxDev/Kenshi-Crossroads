@echo off
rem Kenshi: Crossroads - host the shared world on this PC (the desktop) and start Player A.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0kit\Host.ps1" %*
