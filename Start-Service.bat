@echo off
setlocal EnableDelayedExpansion
title Start BILLIT Device Agent

net session >nul 2>&1
if %errorlevel% neq 0 (
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process cmd.exe -ArgumentList '/c cd /d \""%~dp0\"" && \""%~f0\""' -Verb RunAs"
    exit /b
)

echo Starting BILLIT Device Agent Service...
sc.exe start "BILLIT_DeviceAgent"
echo.
echo Status:
sc.exe query "BILLIT_DeviceAgent"
echo.
timeout /t 3 >nul
start http://localhost:5050/
pause
