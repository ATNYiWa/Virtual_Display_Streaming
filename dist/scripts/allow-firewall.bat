@echo off
setlocal
rem Opens VDStream's viewer port for Private/Domain networks and for the PC hotspot subnet.
set "PORT=%~1"
if "%PORT%"=="" set "PORT=8787"

net session >nul 2>&1
if errorlevel 1 (
    powershell.exe -NoProfile -Command "Start-Process -FilePath '%~f0' -ArgumentList '%PORT%' -Verb RunAs"
    exit /b
)

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0allow-firewall.ps1" -Port %PORT%
if errorlevel 1 pause
