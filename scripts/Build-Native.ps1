#Requires -Version 5.1
<#
.SYNOPSIS
  Builds the native components from source: the WinUHid UMDF driver (unchanged upstream source, pinned commit),
  the WinUHid client DLL, and the AorusDeviceSetup helper.
.DESCRIPTION
  Needs only Visual Studio 2022 Build Tools with the x64 MSVC compiler. The Windows SDK and WDK headers and
  libraries come from Microsoft's official NuGet packages, pinned by version and SHA-256. Nothing is installed
  system-wide, no driver is installed and no certificate trust is changed. Output: artifacts\native.

  WPP tracing is compiled out of the driver (native\compat\WinUHid.tmh) because the WDK NuGet package has no
  tracewpp.exe. Both DLLs use the "hybrid CRT" (static VC runtime, system UCRT), so no Visual C++
  redistributable is required.
#>
[CmdletBinding()]
param(
    # Accept the Microsoft Windows SDK / WDK license (shown in the extracted packages) without prompting.
    [switch]$AcceptMicrosoftKitLicense,
    # Name Windows shows for the device (Device Manager and Settings > Dynamic Lighting).
    [ValidatePattern('^[A-Za-z0-9 ().,_-]{3,64}$')][string]$DeviceName = 'AORUS RGB Fusion (B450 AORUS M)'
)
. (Join-Path $PSScriptRoot 'Common.ps1')

function Install-Kit([string]$Id) {
    $packages = Join-Path $script:RepoRoot 'packages'
    $dir = Join-Path $packages "$Id.$($script:KitVersion)"
    if (Test-Path -LiteralPath (Join-Path $dir '.verified')) { return $dir }
    New-Item -ItemType Directory -Force -Path $packages | Out-Null
    $lower = $Id.ToLowerInvariant()
    $zip = Join-Path $packages "$Id.$($script:KitVersion).zip"
    if (-not (Test-Path -LiteralPath $zip)) {
        $uri = "https://api.nuget.org/v3-flatcontainer/$lower/$($script:KitVersion)/$lower.$($script:KitVersion).nupkg"
        Write-Host "Downloading $Id $($script:KitVersion)"
        Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $zip
    }
    $hash = Get-Sha256 $zip
    if ($hash -ne $script:KitPins[$Id]) {
        Remove-Item -LiteralPath $zip -Force
        throw "$Id SHA-256 $hash does not match the pinned $($script:KitPins[$Id])."
    }
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    Expand-KitArchive $zip $dir
    Set-Content -LiteralPath (Join-Path $dir '.verified') -Value $hash
    return $dir
}

# Extracts only what the build needs. Entry names are normalised (the WDK package contains "c/tools//..."
# entries) and any path that would escape the destination is rejected.
function Expand-KitArchive([string]$Zip, [string]$Destination) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $root = [IO.Path]::GetFullPath($Destination).TrimEnd('\') + '\'
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName -replace '\\', '/' -replace '/+', '/'
            if ($name.EndsWith('/')) { continue }
            if ($name -notmatch '^(c/(Include|Lib|bin|ucrt|um)/|LICENSE\.txt$|[^/]+\.nuspec$)') { continue }
            $target = [IO.Path]::GetFullPath((Join-Path $root ($name -replace '/', '\')))
            if (-not $target.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw "Unsafe archive entry: $($entry.FullName)" }
            New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($target)) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
        }
    } finally { $archive.Dispose() }
}

function Confirm-KitLicense([string[]]$Dirs) {
    $marker = Join-Path $script:RepoRoot 'packages\.license-accepted'
    if (Test-Path -LiteralPath $marker) { return }
    $licenses = @(foreach ($d in $Dirs) { Get-ChildItem -LiteralPath $d -Filter 'LICENSE*' -File | Select-Object -ExpandProperty FullName })
    Write-Host 'The Windows SDK and WDK NuGet packages are subject to Microsoft''s license terms:'
    $licenses | ForEach-Object { Write-Host "  $_" }
    foreach ($d in $Dirs) {
        foreach ($spec in Get-ChildItem -LiteralPath $d -Filter '*.nuspec' -File) {
            [xml]$x = Get-Content -LiteralPath $spec.FullName -Raw
            # Namespace-agnostic and strict-mode safe: only elements that exist are returned.
            $id = $x.SelectSingleNode("//*[local-name()='metadata']/*[local-name()='id']")
            $refs = @($x.SelectNodes("//*[local-name()='metadata']/*[local-name()='license' or local-name()='licenseUrl']") | ForEach-Object { $_.InnerText.Trim() })
            Write-Host "  $(if ($id) { $id.InnerText } else { $spec.Name }): $($refs -join ', ')"
        }
    }
    if (-not $AcceptMicrosoftKitLicense) {
        $answer = Read-Host 'Type YES to accept the license terms and continue'
        if ($answer -cne 'YES') { throw 'License not accepted.' }
    }
    Set-Content -LiteralPath $marker -Value (Get-Date -Format o)
}

function Import-MsvcEnvironment {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere)) {
        throw "Visual Studio 2022 Build Tools not found. Install them with:`n  winget install --id Microsoft.VisualStudio.2022.BuildTools --override `"--quiet --wait --add Microsoft.VisualStudio.Component.VC.Tools.x86.x64`""
    }
    $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vs) { throw 'No Visual Studio installation with the x64 MSVC tools (Microsoft.VisualStudio.Component.VC.Tools.x86.x64).' }
    $vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
    $lines = & cmd.exe /d /c "`"$vcvars`" >nul 2>&1 && set"
    if ($LASTEXITCODE -ne 0) { throw "vcvars64.bat failed ($LASTEXITCODE)." }
    foreach ($line in $lines) { if ($line -match '^([^=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2], 'Process') } }
    if (-not $env:VCToolsInstallDir) { throw 'MSVC environment did not provide VCToolsInstallDir.' }
}

function Invoke-Tool([string]$Exe, [string[]]$Arguments) {
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($Exe)) failed with exit code $LASTEXITCODE." }
}

$sdk = Install-Kit 'Microsoft.Windows.SDK.CPP'
$sdk64 = Install-Kit 'Microsoft.Windows.SDK.CPP.x64'
$wdk = Install-Kit 'Microsoft.Windows.WDK.x64'
Confirm-KitLicense @($sdk, $sdk64, $wdk)
Import-MsvcEnvironment

$kitInc = '10.0.26100.0'
$msvc = $env:VCToolsInstallDir.TrimEnd('\')
$upstream = Join-Path $script:RepoRoot 'third_party\WinUHid'
$compat = Join-Path $script:RepoRoot 'native\compat'
$obj = Join-Path $script:RepoRoot 'artifacts\obj'
foreach ($d in @($obj, $script:NativeOut, $script:DriverOut)) {
    if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}

# Pinned SDK/WDK only: never pick up a system-installed Windows SDK.
$env:INCLUDE = (@(
    "$msvc\include",
    "$sdk\c\Include\$kitInc\ucrt", "$sdk\c\Include\$kitInc\shared", "$sdk\c\Include\$kitInc\um", "$sdk\c\Include\$kitInc\winrt",
    "$wdk\c\Include\$kitInc\shared", "$wdk\c\Include\$kitInc\um"
) -join ';')
$env:LIB = (@(
    "$msvc\lib\x64", "$sdk64\c\ucrt\x64", "$sdk64\c\um\x64",
    "$wdk\c\Lib\wdf\umdf\x64\2.33", "$wdk\c\Lib\$kitInc\um\x64"
) -join ';')

$cl = Join-Path $msvc 'bin\Hostx64\x64\cl.exe'
$link = Join-Path $msvc 'bin\Hostx64\x64\link.exe'
$clCommon = @('/nologo', '/c', '/O2', '/GL', '/Gy', '/Gw', '/W3', '/GS', '/guard:cf', '/guard:ehcont', '/Zi', '/FS',
              '/MT', '/Zc:wchar_t', '/Zc:inline', '/DNDEBUG', '/D_WIN64', '/D_AMD64_', '/DAMD64', '/D_UNICODE', '/DUNICODE')
# Hybrid CRT: static vcruntime, dynamic system UCRT (ucrtbase.dll); no redistributable needed.
$linkCommon = @('/nologo', '/LTCG', '/DEBUG', '/OPT:REF', '/OPT:ICF', '/GUARD:CF', '/guard:ehcont', '/CETCOMPAT',
                '/DYNAMICBASE', '/NXCOMPAT', '/NODEFAULTLIB:libucrt.lib', 'ucrt.lib')

Write-Host 'Compiling WinUHid UMDF driver (upstream source, WPP compiled out)'
$drvSrc = Join-Path $upstream 'WinUHid Driver'
Invoke-Tool $cl ($clCommon + @('/TC', '/DUMDF_VERSION_MAJOR=2', '/DUMDF_VERSION_MINOR=33', '/DUMDF_USING_NTSTATUS',
    "/I$compat", "/I$drvSrc", "/I$wdk\c\Include\wdf\umdf\2.33", "/Fo$obj\WinUHidDriver.obj", "/Fd$obj\WinUHidDriver.pdb",
    (Join-Path $drvSrc 'WinUHid.c')))
Invoke-Tool $link ($linkCommon + @('/DLL', '/SUBSYSTEM:WINDOWS', "/OUT:$($script:DriverOut)\WinUHidDriver.dll",
    "/PDB:$($script:NativeOut)\WinUHidDriver.pdb", "$obj\WinUHidDriver.obj",
    'WdfDriverStubUm.lib', 'ntdll.lib', 'OneCoreUAP.lib', 'VhfUm.lib'))

Write-Host 'Compiling WinUHid client DLL'
$cliSrc = Join-Path $upstream 'WinUHid'
Invoke-Tool $cl ($clCommon + @('/TP', '/EHsc', '/std:c++17', '/DWINUHID_EXPORTS', '/D_WINDOWS', '/D_USRDLL',
    "/I$cliSrc", "/Fo$obj\WinUHid.obj", "/Fd$obj\WinUHid.pdb", (Join-Path $cliSrc 'WinUHid.cpp')))
Invoke-Tool $link ($linkCommon + @('/DLL', '/SUBSYSTEM:WINDOWS', "/OUT:$($script:NativeOut)\WinUHid.dll",
    "/PDB:$($script:NativeOut)\WinUHid.pdb", "$obj\WinUHid.obj", 'kernel32.lib'))

Write-Host 'Compiling AorusDeviceSetup'
$setupSrc = Join-Path $script:RepoRoot 'native\DeviceSetup\AorusDeviceSetup.cpp'
Invoke-Tool $cl ($clCommon + @('/TP', '/EHsc', '/std:c++17', "/Fo$obj\AorusDeviceSetup.obj", "/Fd$obj\AorusDeviceSetup.pdb", $setupSrc))
Invoke-Tool $link ($linkCommon + @('/SUBSYSTEM:CONSOLE', "/OUT:$($script:NativeOut)\AorusDeviceSetup.exe",
    "/PDB:$($script:NativeOut)\AorusDeviceSetup.pdb", "$obj\AorusDeviceSetup.obj", 'setupapi.lib', 'newdev.lib', 'kernel32.lib'))

Write-Host 'Stamping INF'
$inf = Join-Path $script:DriverOut 'WinUHidDriver.inf'
Copy-Item -LiteralPath (Join-Path $drvSrc 'WinUHidDriver.inf') -Destination $inf
# Brand the stamped copy only (the upstream INF in third_party stays unmodified). The INF is UTF-16.
$infText = [IO.File]::ReadAllText($inf)
$branded = [regex]::Replace($infText, '(?m)^(\s*DeviceName\s*=\s*)"WinUHid Virtual HID Enumerator"', ('${1}"' + $DeviceName + '"'))
if ($branded -eq $infText) { throw 'Could not find the DeviceName string in WinUHidDriver.inf.' }
[IO.File]::WriteAllText($inf, $branded, [Text.Encoding]::Unicode)
$version = '1.0.' + (Get-Date -Format 'yyMM') + '.' + (Get-Date -Format 'ddHH')
Invoke-Tool (Join-Path $wdk "c\bin\$kitInc\x64\stampinf.exe") @('-f', $inf, '-d', '*', '-a', 'amd64', '-u', '2.33.0', '-v', $version)

$manifest = [ordered]@{
    upstreamCommit = (Get-Content -LiteralPath (Join-Path $upstream 'UPSTREAM_COMMIT')).Trim()
    kitVersion = $script:KitVersion
    msvc = $msvc
    driverVersion = $version
    files = [ordered]@{}
}
foreach ($f in @('driver\WinUHidDriver.dll', 'driver\WinUHidDriver.inf', 'WinUHid.dll', 'AorusDeviceSetup.exe')) {
    $manifest.files[$f] = Get-Sha256 (Join-Path $script:NativeOut $f)
}
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $script:NativeOut 'build-manifest.json')
Write-Host "Native build complete: $($script:NativeOut) (unsigned; run scripts\Sign-Driver.ps1 next)"
