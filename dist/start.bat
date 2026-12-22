@echo off
setlocal
cd /d "%~dp0"
if exist "VDStream.exe" (
    start "" "VDStream.exe"
    exit /b 0
)
if exist "dist\VDStream.exe" (
    start "" "dist\VDStream.exe"
    exit /b 0
)
echo VDStream.exe not found. Run scripts\build.ps1 (or scripts\build.bat) first.
pause
