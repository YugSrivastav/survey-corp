param(
  [Parameter(Mandatory = $true)]
  [string]$ExtensionId,
  [string]$HostExePath = (Resolve-Path "$PSScriptRoot\..\publish\phase5-complete\native-host\SurveyCorp.NativeHost.exe").Path
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path $HostExePath)) {
  throw "Native host executable not found at: $HostExePath"
}

$manifestDir = Join-Path $env:LOCALAPPDATA "SurveyCorp\NativeHost"
New-Item -ItemType Directory -Force -Path $manifestDir | Out-Null
$manifestPath = Join-Path $manifestDir "com.surveycorp.bridge.json"

$manifest = @{
  name = "com.surveycorp.bridge"
  description = "Survey Corp local-only active-tab context bridge"
  path = $HostExePath
  type = "stdio"
  allowed_origins = @("chrome-extension://$ExtensionId/")
} | ConvertTo-Json -Depth 4

Set-Content -Path $manifestPath -Value $manifest -Encoding UTF8

# Register per-user for Chrome and Edge only (never HKLM, never silent install).
$keys = @(
  "HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.surveycorp.bridge",
  "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\com.surveycorp.bridge"
)
foreach ($k in $keys) {
  New-Item -Path $k -Force | Out-Null
  Set-ItemProperty -Path $k -Name "(Default)" -Value $manifestPath
}

Write-Host "Registered com.surveycorp.bridge for extension ID: $ExtensionId"
Write-Host "Manifest: $manifestPath"
Write-Host "To remove later, run: .\browser-extension\remove.ps1"
