@echo off
rem Kenshi: Crossroads acceptance-test session only: hosts the world with the NPC lifecycle test commands enabled
rem (kit\Test-NpcLifecycle.cmd). For normal play use Host-World.cmd in the kit folder.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Host.ps1" -TestLifecycle %*
