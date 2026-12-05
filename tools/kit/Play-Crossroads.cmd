@echo off
rem Kenshi: Crossroads - play: opens the game on the Crossroads main menu (singleplayer, and multiplayer worlds: create, host, join, rejoin, manage).
rem Checks this PC first (kit\Play.ps1: the kit's folder, Windows, disk space, Kenshi, Smart App Control, graphics) and explains any problem.
if not exist "%~dp0kit\Play.ps1" goto notextracted
if not exist "%~dp0client\MeitouClient.exe" goto notextracted
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0kit\Play.ps1" %*
exit /b %errorlevel%
:notextracted
echo.
echo PROBLEM: Kenshi: Crossroads is being run from inside its ZIP file, or the kit is incomplete.
echo.
echo   1. Right-click the Crossroads ZIP file and choose "Extract All...".
echo   2. Extract it to a folder such as C:\Games\Crossroads (not a OneDrive or other synchronised folder).
echo   3. Open the extracted folder and double-click Play-Crossroads.cmd there.
echo.
pause
exit /b 1
