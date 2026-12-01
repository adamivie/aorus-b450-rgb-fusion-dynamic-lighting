#Requires -Version 5.1
<#
.SYNOPSIS
  Stages the signed native package and the published app, then compiles AorusLampBridge-Setup-<version>.exe.
.DESCRIPTION
  Prerequisites: artifacts\AorusLampBridge (dotnet publish) and a signed artifacts\native
  (Build-Native.ps1 + Sign-Driver.ps1). Requires Inno Setup 6.3+ (ISCC.exe). Writes artifacts\installer.
#>
[CmdletBinding()]
param(
    [string]$Version = '0.0.0-dev',
    [string]$Iscc
)
. (Join-Path $PSScriptRoot 'Common.ps1')

$app = Join-Path $script:RepoRoot 'artifacts\AorusLampBridge'
if (-not (Test-Path -LiteralPath (Join-Path $app 'AorusLampBridge.exe'))) { throw "Published app not found in $app (dotnet publish)." }
$tray = Join-Path $script:RepoRoot 'artifacts\AorusLampBridgeTray\AorusLampBridgeTray.exe'
if (-not (Test-Path -LiteralPath $tray)) { throw "Published tray app not found at $tray (dotnet publish src\AorusLampBridge.Tray)." }
$manifestPath = Join-Path $script:NativeOut 'signing-manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { throw 'Signed native package not found (Build-Native.ps1, then Sign-Driver.ps1).' }
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
foreach ($p in $manifest.files.PSObject.Properties) {
    if ((Get-Sha256 (Join-Path $script:NativeOut $p.Name)) -ne $p.Value) { throw "$($p.Name) does not match the signing manifest." }
}

if (-not $Iscc) {
    $Iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
              "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $Iscc) { throw 'Inno Setup 6 (ISCC.exe) not found. Install it: winget install --id JRSoftware.InnoSetup' }
}

$stage = Join-Path $script:RepoRoot 'artifacts\stage'
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'app'), (Join-Path $stage 'native\driver') | Out-Null
Copy-Item -Path (Join-Path $app '*') -Destination (Join-Path $stage 'app') -Recurse
Get-ChildItem -LiteralPath (Join-Path $stage 'app') -Filter '*.pdb' -Recurse | Remove-Item
Copy-Item -LiteralPath (Join-Path $script:NativeOut 'WinUHid.dll'), (Join-Path $script:NativeOut 'AorusDeviceSetup.exe'), $tray -Destination (Join-Path $stage 'app')
foreach ($f in @('driver\WinUHidDriver.dll', 'driver\WinUHidDriver.inf', 'driver\WinUHidDriver.cat', 'WinUHid.dll',
                 'AorusDeviceSetup.exe', 'AorusLampBridge-DriverPublisher.cer', 'signing-manifest.json', 'build-manifest.json')) {
    Copy-Item -LiteralPath (Join-Path $script:NativeOut $f) -Destination (Join-Path $stage "native\$f")
}

$out = Join-Path $script:RepoRoot 'artifacts\installer'
New-Item -ItemType Directory -Force -Path $out | Out-Null
& $Iscc "/DStage=$stage" "/DAppVersion=$Version" (Join-Path $script:RepoRoot 'installer\AorusLampBridge.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)." }
$setup = Join-Path $out "AorusLampBridge-Setup-$Version.exe"
"$(Get-Sha256 $setup)  $(Split-Path -Leaf $setup)" | Set-Content -LiteralPath "$setup.sha256" -Encoding ascii
Write-Host "Installer: $setup"
