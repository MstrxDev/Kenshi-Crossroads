@echo off
rem Kenshi: Crossroads - make a problem report (a ZIP file) for the Crossroads team. Works even when the game does not start.
rem Nothing is sent anywhere; invitation codes, your user name, PC name and personal folder paths are removed; you see the files before saving.
if not exist "%~dp0kit\Report-Problem.ps1" (
  echo PROBLEM: run this from the extracted kit folder, not from inside the ZIP file.
  pause
  exit /b 1
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0kit\Report-Problem.ps1" %*
