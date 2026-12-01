#Requires -Version 5.1
<#
.SYNOPSIS
  Removes exactly what Install-Driver.ps1 recorded: the Root\WinUHid device, the driver package it staged,
  and the certificate trust entries it added. Elevated.
#>
[CmdletBinding()]
param()
. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-Administrator
if (Get-ScheduledTask -TaskName $script:TaskName -ErrorAction SilentlyContinue) { throw 'Uninstall the app first (scripts\Uninstall-App.ps1).' }
if (-not (Test-Path -LiteralPath $script:DriverReceipt)) { Write-Host 'No driver installation is recorded.'; return }
Assert-NotReparsePoint $script:DriverReceipt
$owner = (Get-Acl -LiteralPath $script:DriverReceipt).Owner
if ($owner -notmatch '(BUILTIN\\Administrators|NT AUTHORITY\\SYSTEM)$') { throw "Receipt owner '$owner' is not Administrators/SYSTEM; refusing to act on it." }
$receipt = Get-Content -LiteralPath $script:DriverReceipt -Raw | ConvertFrom-Json

if ($receipt.instanceId) {
    $setup = Join-Path $script:InstallDir 'AorusDeviceSetup.exe'
    if (-not (Test-Path -LiteralPath $setup)) { $setup = Join-Path $script:NativeOut 'AorusDeviceSetup.exe' }
    & $setup remove $receipt.instanceId
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 3010) { throw "Device removal failed ($LASTEXITCODE); receipt kept for retry." }
    $receipt.instanceId = $null
    $receipt | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $script:DriverReceipt
}
if ($receipt.packageAdded -and $receipt.publishedInf) {
    & pnputil.exe /delete-driver $receipt.publishedInf /uninstall
    if ($LASTEXITCODE -ne 0) { throw "pnputil could not remove $($receipt.publishedInf) ($LASTEXITCODE); receipt kept for retry." }
    $receipt.packageAdded = $false
    $receipt | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $script:DriverReceipt
}
foreach ($storeName in @($receipt.trustAdded)) {
    $store = New-Object Security.Cryptography.X509Certificates.X509Store($storeName, 'LocalMachine')
    $store.Open('ReadWrite')
    try { $store.Certificates | Where-Object Thumbprint -eq $receipt.thumbprint | ForEach-Object { $store.Remove($_) } }
    finally { $store.Close() }
}
Remove-Item -LiteralPath $script:DriverReceipt -Force
Write-Host 'Driver, package and certificate trust removed.'
