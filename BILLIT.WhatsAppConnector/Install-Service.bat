@echo off
setlocal EnableDelayedExpansion
title BILLIT Device Agent - Single-Click Installer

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
echo             BILLIT DEVICE AGENT - 1-CLICK INSTALLER
echo ====================================================================
echo.
echo Production Backend: https://biservices.mytechin.com
echo.

:: -------------------------------------------------------------
:: 2. Locate Application Executable
:: -------------------------------------------------------------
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
:: 4. Ensure ProgramData folder and production configuration exist
:: -------------------------------------------------------------
set "DATADIR=C:\ProgramData\BILLIT\WhatsAppConnector"
if not exist "%DATADIR%" mkdir "%DATADIR%"

if not exist "%DATADIR%\connector.config.json" (
    if exist "%~dp0connector.config.json" (
        copy /y "%~dp0connector.config.json" "%DATADIR%\connector.config.json" >nul
        echo [OK] Seeded configuration from local folder to %DATADIR%
    ) else (
        (
            echo {
            echo   "Mode": "LocalBridge",
            echo   "HubUrl": "https://biservices.mytechin.com/hubs/whatsapp-connector",
            echo   "ConnectorToken": "",
            echo   "NodeExecutablePath": null,
            echo   "AllowInvalidHubCertificate": false
            echo }
        ) > "%DATADIR%\connector.config.json"
        echo [OK] Created production default configuration in %DATADIR%
    )
)

:: -------------------------------------------------------------
:: 5. Install and Start Windows Service
:: -------------------------------------------------------------
echo Installing Windows Service (BILLIT_DeviceAgent)...
"%EXE_PATH%" --install

echo.
echo ====================================================================
echo        INSTALLATION COMPLETE! SERVICE IS NOW RUNNING 24/7
echo ====================================================================
echo.
echo Control Panel: http://localhost:5050/
echo Production Hub: https://biservices.mytechin.com/hubs/whatsapp-connector
echo.
echo Opening Control Panel in your browser...
start http://localhost:5050/
echo.
pause
