param(
  [string]$PipeName = "SurveyCorp.BrowserBridge.v1"
)

$ErrorActionPreference = "Continue"
$manifestPath = Join-Path $env:LOCALAPPDATA "SurveyCorp\NativeHost\com.surveycorp.bridge.json"
$keys = @(
  @{ Browser = "Chrome"; Path = "HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.surveycorp.bridge" },
  @{ Browser = "Edge";   Path = "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\com.surveycorp.bridge" }
)

Write-Host "=== Survey Corp Native Bridge Check ==="
foreach ($k in $keys) {
  if (Test-Path $k.Path) {
    $val = (Get-ItemProperty -Path $k.Path)."(default)"
    Write-Host "[OK] $($k.Browser) registry key -> $val"
  } else {
    Write-Host "[MISSING] $($k.Browser) registry key not registered."
  }
}

if (-not (Test-Path $manifestPath)) {
  Write-Host "[MISSING] Manifest not found at $manifestPath"
  exit 1
}

$manifest = Get-Content -Raw -Path $manifestPath | ConvertFrom-Json
Write-Host "[OK] Manifest host path: $($manifest.path)"
if (-not (Test-Path $manifest.path)) {
  Write-Host "[ERROR] Host executable does not exist at $($manifest.path)"
  exit 1
}

$ver = & $manifest.path --version
Write-Host "[OK] Host version: $ver"
$chk = & $manifest.path --check --pipe $PipeName
Write-Host "[INFO] Pipe check ($PipeName): $chk"
exit 0
