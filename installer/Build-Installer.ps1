<#
.SYNOPSIS
  Builds the one file you give to a shop: artifacts\BILLIT-Agent-Setup-<version>.exe

.DESCRIPTION
  The setup contains everything (.NET, Node.js, WhatsApp bridge, PDF printing), so the shop PC
  needs nothing installed beforehand. Needs on this PC: .NET SDK 10 or later, Node.js/npm, internet.
  The version comes from <Version> in the .csproj; raise it for every release.

.EXAMPLE
  .\installer\Build-Installer.ps1
.EXAMPLE
  .\installer\Build-Installer.ps1 -CertificateThumbprint 0123ABCD...   # signed release
#>
param([string]$CertificateThumbprint)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = 'Tls12'

# Pinned downloads. To update Node.js: take the hash of win-x64/node.exe from
# https://nodejs.org/dist/v<version>/SHASUMS256.txt
$NodeVersion = '24.24.0'
$NodeSha256  = '48d1892809ac34d21aed7b21b3fbf6d6a4273b34a6637215e02f2d8fcefcb38e'
$InnoVersion = '6.7.3'

$root    = Split-Path $PSScriptRoot
$project = Join-Path $root 'BILLIT.WhatsAppConnector'
$csproj  = Join-Path $project 'BILLIT_WhatsAppConnector.csproj'
$out     = Join-Path $root 'artifacts'
$stage   = Join-Path $out 'app'
$cache   = Join-Path $out 'cache'
$version = ([xml](Get-Content $csproj -Raw)).SelectSingleNode('//Version').InnerText

function Invoke-Tool([string]$What, [scriptblock]$Command) {
    Write-Host "==> $What"
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
}

function Set-Signature([string]$File) {
    if (-not $CertificateThumbprint) { return }
    $cert = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My |
        Where-Object Thumbprint -eq $CertificateThumbprint | Select-Object -First 1
    if (-not $cert) { throw "No certificate with thumbprint $CertificateThumbprint." }
    $result = Set-AuthenticodeSignature $File -Certificate $cert -HashAlgorithm SHA256 -TimestampServer 'http://timestamp.digicert.com'
    if ($result.Status -ne 'Valid') { throw "Signing $File failed: $($result.StatusMessage)" }
}

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage, $cache | Out-Null

Invoke-Tool "Publishing agent $version" {
    dotnet publish $csproj -c Release -r win-x64 --self-contained true -o $stage --nologo -v q -p:DebugType=none
}

# Install the bridge from the lock file, never from whatever is in the developer's node_modules.
$bridge = Join-Path $stage 'bridge'
Remove-Item (Join-Path $bridge 'node_modules') -Recurse -Force -ErrorAction SilentlyContinue
Push-Location $bridge
try { Invoke-Tool 'Installing WhatsApp bridge packages' { npm ci --omit=dev --no-audit --no-fund --loglevel=error } }
finally { Pop-Location }

$node = Join-Path $cache "node-$NodeVersion.exe"
if (-not (Test-Path $node)) {
    Write-Host "==> Downloading Node.js $NodeVersion"
    Invoke-WebRequest "https://nodejs.org/dist/v$NodeVersion/win-x64/node.exe" -OutFile $node -UseBasicParsing
}
if ((Get-FileHash $node -Algorithm SHA256).Hash -ne $NodeSha256) {
    Remove-Item $node
    throw 'node.exe does not match its published checksum. Nothing was built.'
}
New-Item -ItemType Directory -Force (Join-Path $stage 'tools\node') | Out-Null
Copy-Item $node (Join-Path $stage 'tools\node\node.exe')

# A release must never carry somebody's pairing token or development settings.
$shipped = Get-Content (Join-Path $stage 'connector.config.json') -Raw | ConvertFrom-Json
if ($shipped.ConnectorToken -or $shipped.CloudApiAccessToken) { throw 'connector.config.json contains a token. Remove it before building a release.' }
if ($shipped.HubUrl -notmatch '^https://(?!localhost|127\.)') { throw "connector.config.json points at $($shipped.HubUrl), not at production." }
if (Test-Path (Join-Path $stage 'connector.config.Development.json')) { throw 'Development settings were published.' }

Set-Signature (Join-Path $stage 'BILLIT_WhatsAppConnector.exe')

# The Inno Setup compiler comes from NuGet, so it does not have to be installed.
$inno = Join-Path $cache "innosetup-$InnoVersion"
$iscc = Join-Path $inno 'tools\ISCC.exe'
if (-not (Test-Path $iscc)) {
    Write-Host "==> Downloading Inno Setup $InnoVersion"
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/tools.innosetup/$InnoVersion/tools.innosetup.$InnoVersion.nupkg" -OutFile "$inno.zip" -UseBasicParsing
    Expand-Archive "$inno.zip" $inno -Force
}
Invoke-Tool 'Building setup' {
    & $iscc /Qp "/DAppVersion=$version" "/DStage=$stage" "/O$out" (Join-Path $PSScriptRoot 'BillitAgent.iss')
}

$setup = Join-Path $out "BILLIT-Agent-Setup-$version.exe"
Set-Signature $setup
if (-not $CertificateThumbprint) {
    Write-Warning 'Not signed: Windows SmartScreen will warn shops. Use -CertificateThumbprint for customer releases.'
}
Write-Host ("Done: {0} ({1:N0} MB)" -f $setup, ((Get-Item $setup).Length / 1MB))
