@echo off
setlocal EnableDelayedExpansion
title BILLIT Device Agent - Live Console

cd /d "%~dp0"

set "EXE_PATH="
if exist "%~dp0BILLIT_WhatsAppConnector.exe" (
    set "EXE_PATH=%~dp0BILLIT_WhatsAppConnector.exe"
) else if exist "%~dp0bin\Debug\net8.0\BILLIT_WhatsAppConnector.exe" (
    set "EXE_PATH=%~dp0bin\Debug\net8.0\BILLIT_WhatsAppConnector.exe"
) else if exist "%~dp0bin\Release\net8.0\publish\BILLIT_WhatsAppConnector.exe" (
    set "EXE_PATH=%~dp0bin\Release\net8.0\publish\BILLIT_WhatsAppConnector.exe"
) else if exist "%~dp0bin\Release\net8.0\BILLIT_WhatsAppConnector.exe" (
    set "EXE_PATH=%~dp0bin\Release\net8.0\BILLIT_WhatsAppConnector.exe"
)

if "%EXE_PATH%"=="" (
    echo [ERROR] Could not find BILLIT_WhatsAppConnector.exe. Please build the project first.
    pause
    exit /b 1
)

echo Starting BILLIT Device Agent in Console Mode...
echo Control Panel: http://localhost:5050/
echo Production Hub: https://biservices.mytechin.com/hubs/whatsapp-connector
echo.
"%EXE_PATH%"
pause
