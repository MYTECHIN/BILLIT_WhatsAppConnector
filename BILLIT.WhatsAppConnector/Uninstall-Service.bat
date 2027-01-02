@echo off
setlocal EnableDelayedExpansion
title BILLIT Device Agent - Uninstaller

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator privileges...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process cmd.exe -ArgumentList '/c cd /d \""%~dp0\"" && \""%~f0\""' -Verb RunAs"
    exit /b
)

cd /d "%~dp0"

echo ====================================================================
echo             BILLIT DEVICE AGENT - SERVICE UNINSTALLER
echo ====================================================================
echo.

set "EXE_PATH="
if exist "%~dp0BILLIT_WhatsAppConnector.exe" (
    set "EXE_PATH=%~dp0BILLIT_WhatsAppConnector.exe"
) else if exist "%~dp0bin\Debug\net10.0\BILLIT_WhatsAppConnector.exe" (
    set "EXE_PATH=%~dp0bin\Debug\net10.0\BILLIT_WhatsAppConnector.exe"
) else if exist "%~dp0bin\Release\net10.0\publish\BILLIT_WhatsAppConnector.exe" (
    set "EXE_PATH=%~dp0bin\Release\net10.0\publish\BILLIT_WhatsAppConnector.exe"
) else if exist "%~dp0bin\Release\net10.0\BILLIT_WhatsAppConnector.exe" (
    set "EXE_PATH=%~dp0bin\Release\net10.0\BILLIT_WhatsAppConnector.exe"
)

if not "%EXE_PATH%"=="" (
    "%EXE_PATH%" --uninstall
) else (
    sc.exe stop "BILLIT_DeviceAgent"
    sc.exe delete "BILLIT_DeviceAgent"
)

if errorlevel 1 (
    echo.
    echo [ERROR] The service was not removed. See the message above.
    pause
    exit /b 1
)

echo.
echo ✓ BILLIT Device Agent has been uninstalled.
echo.
pause
