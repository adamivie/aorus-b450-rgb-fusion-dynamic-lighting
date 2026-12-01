#Requires -Version 5.1
<#
.SYNOPSIS
  Installs the locally signed WinUHid driver and creates its Root\WinUHid device. Elevated.
.DESCRIPTION
  Verifies the exact signed files against signing-manifest.json, adds the public certificate to
  LocalMachine\Root and LocalMachine\TrustedPublisher (its private key no longer exists), then uses
  AorusDeviceSetup.exe to create the single Root\WinUHid device and install the package. Every change is
  recorded in %ProgramData%\AorusLampBridge\driver-install.json for Uninstall-Driver.ps1.
  It does not change Secure Boot, memory integrity, driver signature enforcement or test-signing.
#>
[CmdletBinding()]
param()
. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-Administrator
if (Test-Path -LiteralPath $script:DriverReceipt) { throw "A driver installation is already recorded ($($script:DriverReceipt)). Run Uninstall-Driver.ps1 first." }

$manifest = Get-Content -LiteralPath (Join-Path $script:NativeOut 'signing-manifest.json') -Raw | ConvertFrom-Json
foreach ($p in $manifest.files.PSObject.Properties) {
    $path = Join-Path $script:NativeOut $p.Name
    if ((Get-Sha256 $path) -ne $p.Value) { throw "$($p.Name) does not match the signing manifest." }
}
$cerPath = Join-Path $script:NativeOut 'AorusLampBridge-DriverPublisher.cer'
$cert = New-Object Security.Cryptography.X509Certificates.X509Certificate2($cerPath)
if ($cert.Thumbprint -ne $manifest.thumbprint) { throw 'Certificate thumbprint does not match the manifest.' }
if ($cert.HasPrivateKey) { throw 'The exported certificate unexpectedly contains a private key.' }
foreach ($f in @('driver\WinUHidDriver.dll', 'driver\WinUHidDriver.cat')) {
    $sig = Get-AuthenticodeSignature -LiteralPath (Join-Path $script:NativeOut $f)
    if (-not $sig.SignerCertificate -or $sig.SignerCertificate.Thumbprint -ne $cert.Thumbprint) { throw "$f is not signed by the expected certificate." }
    if ($sig.Status -notin @('Valid', 'UnknownError')) { throw "$f signature status: $($sig.Status)" }
}

New-Item -ItemType Directory -Force -Path $script:DataDir | Out-Null
Set-ProtectedAcl $script:DataDir
$receipt = [ordered]@{ thumbprint = $cert.Thumbprint; trustAdded = @(); publishedInf = $null; packageAdded = $false; instanceId = $null; rebootRequired = $false }
function Save-Receipt { $receipt | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $script:DriverReceipt }

try {
    foreach ($storeName in @('Root', 'TrustedPublisher')) {
        $store = New-Object Security.Cryptography.X509Certificates.X509Store($storeName, 'LocalMachine')
        $store.Open('ReadWrite')
        try {
            if (-not ($store.Certificates | Where-Object Thumbprint -eq $cert.Thumbprint)) {
                $store.Add($cert)
                $receipt.trustAdded += $storeName
                Save-Receipt
            }
        } finally { $store.Close() }
    }
    foreach ($f in @('driver\WinUHidDriver.dll', 'driver\WinUHidDriver.cat')) {
        $sig = Get-AuthenticodeSignature -LiteralPath (Join-Path $script:NativeOut $f)
        if ($sig.Status -ne 'Valid') { throw "$f is not trusted after adding the certificate: $($sig.StatusMessage)" }
    }

    # Keep the helper in the protected data folder so removal never depends on the download folder.
    Copy-Item -LiteralPath (Join-Path $script:NativeOut 'AorusDeviceSetup.exe') -Destination $script:SetupHelper -Force
    if ((Get-Sha256 $script:SetupHelper) -ne $manifest.files.'AorusDeviceSetup.exe') { throw 'Helper copy does not match the manifest.' }
    Copy-Item -LiteralPath (Join-Path $script:NativeOut 'WinUHid.dll') -Destination $script:ClientDll -Force
    if ((Get-Sha256 $script:ClientDll) -ne $manifest.files.'WinUHid.dll') { throw 'Client DLL copy does not match the manifest.' }
    $setup = $script:SetupHelper
    $inf = (Resolve-Path -LiteralPath (Join-Path $script:DriverOut 'WinUHidDriver.inf')).Path
    $output = & $setup install $inf 2>&1
    $code = $LASTEXITCODE
    $output | ForEach-Object { Write-Host "  $_" }
    foreach ($line in $output) {
        $text = "$line"
        if ($text -match '^PublishedInf=(.+)$') { $receipt.publishedInf = $Matches[1]; $receipt.packageAdded = $false }
        if ($text -match '^PackageAdded=1$') { $receipt.packageAdded = $true }
        if ($text -match '^(Created|Installed)InstanceId=(.+)$') { $receipt.instanceId = $Matches[2] }
        if ($text -match '^RebootRequired=1$') { $receipt.rebootRequired = $true }
    }
    Save-Receipt
    if ($code -ne 0 -and $code -ne 3010) { throw "AorusDeviceSetup failed with exit code $code." }
    Write-Host "Driver installed: $($receipt.instanceId) ($($receipt.publishedInf))."
    if ($receipt.rebootRequired) { Write-Warning 'Windows requests a restart to finish the driver installation.' }
}
catch {
    Write-Warning "Installation failed: $($_.Exception.Message)"
    if (-not $receipt.instanceId) {
        # No device was created: undo the certificate trust and any newly staged package.
        if ($receipt.packageAdded -and $receipt.publishedInf) { & pnputil.exe /delete-driver $receipt.publishedInf | Out-Null }
        foreach ($storeName in $receipt.trustAdded) {
            $store = New-Object Security.Cryptography.X509Certificates.X509Store($storeName, 'LocalMachine')
            $store.Open('ReadWrite'); try { $store.Remove($cert) } finally { $store.Close() }
        }
        Remove-Item -LiteralPath $script:DriverReceipt -Force -ErrorAction SilentlyContinue
        Write-Warning 'Rolled back certificate trust; nothing remains installed.'
    } else {
        Write-Warning "A device was created; its record is kept in $($script:DriverReceipt). Run Uninstall-Driver.ps1 to remove it."
    }
    throw
}
