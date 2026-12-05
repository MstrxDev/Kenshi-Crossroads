@echo off
rem Kenshi: Crossroads acceptance-test tool (not for normal play): one NPC death and corpse removal near Player A.
rem Needs the host started with: Host-World.cmd -TestLifecycle
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Test-NpcLifecycle.ps1" %*
