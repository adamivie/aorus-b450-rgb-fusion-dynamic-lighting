#Requires -Version 5.1
<#
.SYNOPSIS
  Signs the locally built WinUHid driver package with a single-use local certificate, then destroys the key.
.DESCRIPTION
  1. Creates a code-signing certificate (RSA-3072, non-exportable key) in CurrentUser\My.
  2. Signs WinUHidDriver.dll, generates the catalog with the WDK's Inf2Cat, and signs the catalog.
  3. Exports only the public certificate and writes a manifest of exact file hashes and the thumbprint.
  4. Deletes the certificate and its private key, so nothing else can ever be signed with it.
  It changes no certificate trust; Install-Driver.ps1 does that, after verifying this manifest.
#>
[CmdletBinding()]
param([ValidateRange(1, 10)][int]$ValidYears = 5)
. (Join-Path $PSScriptRoot 'Common.ps1')

$dll = Join-Path $script:DriverOut 'WinUHidDriver.dll'
$inf = Join-Path $script:DriverOut 'WinUHidDriver.inf'
$cat = Join-Path $script:DriverOut 'WinUHidDriver.cat'
$cer = Join-Path $script:NativeOut 'AorusLampBridge-DriverPublisher.cer'
$manifestPath = Join-Path $script:NativeOut 'signing-manifest.json'
foreach ($f in @($dll, $inf)) { if (-not (Test-Path -LiteralPath $f)) { throw "$f is missing; run scripts\Build-Native.ps1 first." } }
if (Test-Path -LiteralPath $cat) { throw 'The package is already signed. Rebuild with scripts\Build-Native.ps1 to sign again.' }
$build = Get-Content -LiteralPath (Join-Path $script:NativeOut 'build-manifest.json') -Raw | ConvertFrom-Json
foreach ($f in @('driver\WinUHidDriver.dll', 'driver\WinUHidDriver.inf')) {
    if ((Get-Sha256 (Join-Path $script:NativeOut $f)) -ne $build.files.$f) { throw "$f changed since it was built; rebuild." }
}
$wdk = Get-KitPath 'Microsoft.Windows.WDK.x64'
$inf2cat = Join-Path $wdk 'c\bin\10.0.26100.0\x86\Inf2Cat.exe'

function Assert-SignedBy([string]$Path, [string]$Thumbprint) {
    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    if (-not $sig.SignerCertificate -or $sig.SignerCertificate.Thumbprint -ne $Thumbprint) { throw "$Path is not signed by the local certificate." }
    # Before trust is added the only acceptable non-Valid status is the untrusted-root result.
    if ($sig.Status -notin @('Valid', 'UnknownError')) { throw "$Path signature status: $($sig.Status) - $($sig.StatusMessage)" }
}

$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=AorusLampBridge Local Driver Publisher' `
    -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 `
    -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears($ValidYears)
try {
    Write-Host "Signing with $($cert.Subject) ($($cert.Thumbprint))"
    $null = Set-AuthenticodeSignature -LiteralPath $dll -Certificate $cert -HashAlgorithm SHA256
    Assert-SignedBy $dll $cert.Thumbprint

    & $inf2cat "/driver:$($script:DriverOut)" '/os:10_CO_X64,10_NI_X64,10_GE_X64' '/verbose'
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $cat)) { throw "Inf2Cat failed ($LASTEXITCODE)." }

    $null = Set-AuthenticodeSignature -LiteralPath $cat -Certificate $cert -HashAlgorithm SHA256
    Assert-SignedBy $cat $cert.Thumbprint

    Export-Certificate -Cert $cert -FilePath $cer -Type CERT | Out-Null
    $manifest = [ordered]@{
        thumbprint = $cert.Thumbprint
        subject = $cert.Subject
        notAfter = $cert.NotAfter.ToString('o')
        files = [ordered]@{
            'driver\WinUHidDriver.dll' = Get-Sha256 $dll
            'driver\WinUHidDriver.inf' = Get-Sha256 $inf
            'driver\WinUHidDriver.cat' = Get-Sha256 $cat
            'AorusLampBridge-DriverPublisher.cer' = Get-Sha256 $cer
            'AorusDeviceSetup.exe' = Get-Sha256 (Join-Path $script:NativeOut 'AorusDeviceSetup.exe')
            'WinUHid.dll' = Get-Sha256 (Join-Path $script:NativeOut 'WinUHid.dll')
        }
    }
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath
}
finally {
    Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($cert.Thumbprint)" -DeleteKey
    if (Test-Path -LiteralPath "Cert:\CurrentUser\My\$($cert.Thumbprint)") { Write-Warning 'The temporary signing certificate could not be deleted; remove it manually from certmgr.msc.' }
}
Write-Host "Signed. The private key has been deleted. Next: scripts\Install-Driver.ps1 (elevated)."
