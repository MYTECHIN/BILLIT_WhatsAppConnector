# BILLIT Device Agent (WhatsApp & POS Hardware Connector)

A high-performance, offline-first Windows background service for retail and POS counters.

## Key Features
- **Independent POS Printing (Primary Engine)**:
  - 100% offline-ready. Starts on port `5050` with zero cloud or WhatsApp dependencies.
  - Silent thermal PDF printing via SumatraPDF (`80mm` and `58mm` roll optimization).
  - Raw ESC/POS Windows Spooler integration: cash drawer kick (`\x1Bp\x00`) and paper cut (`\x1DVA\x03`).
  - Concurrency queue (`SemaphoreSlim`) preventing spooler collisions during rapid cashier billing.
  - Allowed Frontend Origins: Development (`http://localhost:4200`) and Production (`https://bistore.online`).

- **WhatsApp Engine: DEAD by Default (On-Demand Activation)**:
  - **Dead State on Startup**: No Node.js process runs on boot (`WhatsAppMode.Disabled`), consuming 0% CPU and 0MB memory.
  - **On-Demand Awakening**: Activated exclusively when commanded by the frontend UI or backend (`/api/whatsapp/start` or SignalR `StartSession`).
  - **Clean Termination**: Disconnecting kills the Node.js bridge process immediately and returns the agent to the dead state.
  - **Supported Modes**:
    - **Disabled (Default)**: POS printing only. 0 Node.js processes.
    - **LocalBridge**: Managed Baileys bridge for WhatsApp Web linking via live QR streaming with self-healing 401 session recovery.
    - **CloudApi**: Direct Meta WhatsApp Business Cloud API integration.

- **Embedded Diagnostic Dashboard**:
  - Open `http://localhost:5050/` in any browser to inspect printers, click "Print Test Page", "Open Drawer", awaken/kill WhatsApp, and view live streaming logs.

- **Windows Service CLI** (run as administrator): `--install`, `--uninstall`, `--start`, `--stop`, `--status`, `--setup`

## Install on a shop PC (Windows 10 1809+ or Windows 11, 64-bit)

1. Run `BILLIT-Agent-Setup-<version>.exe` and accept the administrator prompt. Nothing else has to be installed.
2. In the control panel that opens, paste the setup key from BILLIT -> Settings -> WhatsApp -> **Generate Connector Setup Key**.
3. Print a test page, and scan the WhatsApp QR code if the shop uses WhatsApp.

To upgrade, run the newer setup; pairing and the WhatsApp login are kept. For a rollout without screens: `BILLIT-Agent-Setup-<version>.exe /VERYSILENT` (exit code 20 means the service did not start).

## Build the setup

Needs the .NET 10 SDK or later (Visual Studio 2026) and Node.js. Raise `<Version>` in the `.csproj`, then:

```powershell
powershell -ExecutionPolicy Bypass -File installer\Build-Installer.ps1
# signed, for customers:
powershell -ExecutionPolicy Bypass -File installer\Build-Installer.ps1 -CertificateThumbprint <thumbprint>
```

The result is `artifacts\BILLIT-Agent-Setup-<version>.exe`. Do not hand out the old `Publish` folder.

## Development and production

| | Development | Production |
| :--- | :--- | :--- |
| Chosen by | F5 or `dotnet run` (sets `ASPNETCORE_ENVIRONMENT=Development`) | Everything else, including the installed service |
| Default settings | `connector.config.Development.json` | `connector.config.json` |
| Settings, login, logs | `%LOCALAPPDATA%\BILLIT\WhatsAppConnector-Dev` | `C:\ProgramData\BILLIT\WhatsAppConnector` (administrators only) |
| BILLIT server | `https://localhost:7237`, self-signed certificate accepted | HTTPS with a valid certificate; localhost refused |
| Web pages that may call the agent | Any localhost port and the BILLIT domains | `https://` on `bistore.online` and `mytechin.com`, and the control panel |

Run `npm ci` in `BILLIT.WhatsAppConnector\bridge` once before the first F5. Both use port 5050, so stop the installed service while developing.

Tokens are encrypted with Windows DPAPI when saved. Never commit a real token; the default files must keep `"ConnectorToken": ""`.

## Phones, tablets and other systems

The agent runs on the Windows PC that has the printer. Phones do not install it: they use BILLIT in the browser, and the server passes the print or WhatsApp job to the shop's PC, which must be on and connected.

For complete developer integration guides:
- [INTEGRATION_GUIDE.md](INTEGRATION_GUIDE.md): Complete guide for Frontend (`BILLITUI`) & Backend (`BILLIT_API`).
- [DEPLOYMENT_GUIDE.md](DEPLOYMENT_GUIDE.md): Architecture, SignalR contracts, and deployment runbook.
