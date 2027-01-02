@echo off
setlocal EnableDelayedExpansion
title BILLIT Device Agent - Developer Install

:: -------------------------------------------------------------
:: 1. Self-Elevation Check (Run as Administrator automatically)
:: -------------------------------------------------------------
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator privileges...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process cmd.exe -ArgumentList '/c cd /d \""%~dp0\"" && \""%~f0\""' -Verb RunAs"
    exit /b
)

cd /d "%~dp0"

echo ====================================================================
echo             BILLIT DEVICE AGENT - DEVELOPER INSTALL
echo ====================================================================
echo.
echo For testing the service on a developer PC. Shops get artifacts\BILLIT-Agent-Setup.exe instead
echo (build it with installer\Build-Installer.ps1).
echo.

:: -------------------------------------------------------------
:: 2. Locate Application Executable
:: -------------------------------------------------------------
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

if "%EXE_PATH%"=="" (
    echo [ERROR] Could not find BILLIT_WhatsAppConnector.exe in the current folder.
    echo Please make sure the project is built or published first.
    echo.
    pause
    exit /b 1
)

echo [OK] Found executable: "%EXE_PATH%"
echo.

:: -------------------------------------------------------------
:: 3. Check Node.js Requirement (for WhatsApp Local Bridge)
:: -------------------------------------------------------------
where node >nul 2>&1
if %errorlevel% equ 0 (
    for /f "tokens=*" %%v in ('node -v') do set "NODE_VER=%%v"
    echo [OK] Node.js is installed: !NODE_VER!
) else if exist "C:\Program Files\nodejs\node.exe" (
    echo [OK] Node.js found at C:\Program Files\nodejs\node.exe
) else (
    echo [WARNING] Node.js is not found in PATH.
    echo Attempting to install Node.js LTS via winget...
    winget install OpenJS.NodeJS.LTS -e --accept-source-agreements --accept-package-agreements --silent
    if %errorlevel% neq 0 (
        echo [INFO] You can install Node.js from https://nodejs.org/ if using WhatsApp QR Bridge.
    )
)
echo.

:: -------------------------------------------------------------
:: 4. Install and start the Windows Service
:: -------------------------------------------------------------
"%EXE_PATH%" --install
if errorlevel 1 (
    echo.
    echo [ERROR] The service was not installed correctly. See the message above.
    pause
    exit /b 1
)

start http://localhost:5050/
echo.
pause
