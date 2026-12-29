$ErrorActionPreference = 'Stop'
$keys = @(
  "HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.surveycorp.bridge",
  "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\com.surveycorp.bridge"
)
foreach ($k in $keys) {
  if (Test-Path $k) {
    Remove-Item -Path $k -Recurse -Force
    Write-Host "Removed $k"
  }
}

$manifestPath = Join-Path $env:LOCALAPPDATA "SurveyCorp\NativeHost\com.surveycorp.bridge.json"
if (Test-Path $manifestPath) {
  Remove-Item -Path $manifestPath -Force
  Write-Host "Removed $manifestPath"
}
