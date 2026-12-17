@echo off
setlocal EnableDelayedExpansion
title Stop BILLIT Device Agent

net session >nul 2>&1
if %errorlevel% neq 0 (
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process cmd.exe -ArgumentList '/c cd /d \""%~dp0\"" && \""%~f0\""' -Verb RunAs"
    exit /b
)

echo Stopping BILLIT Device Agent Service...
sc.exe stop "BILLIT_DeviceAgent"
echo.
sc.exe query "BILLIT_DeviceAgent"
echo.
pause
