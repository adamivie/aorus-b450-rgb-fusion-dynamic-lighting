#Requires -Version 5.1
<#
.SYNOPSIS
  One-step install or update of AorusLampBridge. Safe to re-run: every step is skipped when already done.
.DESCRIPTION
  Elevates itself, then: checks for the MSVC Build Tools (offers to install them with winget), builds and
  signs the WinUHid driver if needed, installs the driver if needed, closes RGB Fusion with your consent, and
  installs or updates the bridge app and its SYSTEM startup task.
#>
[CmdletBinding()]
param([switch]$Elevated)
. (Join-Path $PSScriptRoot 'Common.ps1')

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'Requesting administrator rights...'
    Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Elevated')
    return
}

function Step([string]$Text) { Write-Host ''; Write-Host "==> $Text" -ForegroundColor Cyan }
function Ask([string]$Question) { (Read-Host "$Question [Y/n]") -notmatch '^(n|no)$' }

function Test-BuildTools {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere)) { return $false }
    return [bool](& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
}

function Get-RgbFusionProcesses {
    Get-CimInstance Win32_Process | Where-Object {
        $_.Name -match '^(RGBFusion|RGBFusion2|GvLedServices|SelLed|SelLedV2|RunLed|GigabyteControlCenter|OpenRGB|SignalRgb|SignalRgbLauncher)\.exe$' -or
        "$($_.ExecutablePath)" -match '(?i)\\GIGABYTE\\(RGBFusion|Control Center)\\'
    }
}

$exitCode = 0
try {
    Get-ChildItem -LiteralPath $script:RepoRoot -Recurse -File | Unblock-File

    $signed = Test-Path -LiteralPath (Join-Path $script:NativeOut 'signing-manifest.json')
    $driverInstalled = Test-Path -LiteralPath $script:DriverReceipt
    if (-not $driverInstalled -and -not $signed) {
        Step 'Checking for the Visual Studio 2022 Build Tools (C++ compiler, needed once to build the driver)'
        if (-not (Test-BuildTools)) {
            if (-not (Ask 'The C++ Build Tools are not installed. Install them now with winget (about 2 GB)?')) { throw 'Build Tools are required to build the driver.' }
            & winget install --id Microsoft.VisualStudio.2022.BuildTools --accept-package-agreements --accept-source-agreements `
                --override '--quiet --wait --add Microsoft.VisualStudio.Component.VC.Tools.x86.x64'
            if (-not (Test-BuildTools)) { throw 'Build Tools installation did not complete; re-run Setup after it finishes.' }
        }
        Step 'Building the WinUHid driver from source'
        & (Join-Path $PSScriptRoot 'Build-Native.ps1')
        Step 'Signing the driver with a one-off local certificate'
        & (Join-Path $PSScriptRoot 'Sign-Driver.ps1')
    }

    if (-not $driverInstalled) {
        Step 'Installing the virtual HID driver'
        & (Join-Path $PSScriptRoot 'Install-Driver.ps1')
    } else {
        $receipt = Get-Content -LiteralPath $script:DriverReceipt -Raw | ConvertFrom-Json
        $device = if ($receipt.instanceId) { Get-PnpDevice -InstanceId $receipt.instanceId -ErrorAction SilentlyContinue }
        if (-not $device) { throw "The recorded WinUHid device ($($receipt.instanceId)) is missing. Run Uninstall.cmd, then Setup.cmd again." }
        Write-Host "Driver already installed: $($device.InstanceId) ($($device.Status))"
    }

    $rgb = @(Get-RgbFusionProcesses)
    if ($rgb.Count -gt 0) {
        Step 'Competing RGB software is running'
        $rgb | ForEach-Object { Write-Host "  $($_.Name) (PID $($_.ProcessId))" }
        if (-not (Ask 'Close it now so the bridge can verify the controller?')) { throw 'Close RGB Fusion / GCC / OpenRGB / SignalRGB and run Setup again.' }
        $rgb | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
        Start-Sleep -Seconds 2
        if (@(Get-RgbFusionProcesses).Count -gt 0) { throw 'RGB software is still running (it may be restarted by a service). Stop it and run Setup again.' }
    }

    if (Get-ScheduledTask -TaskName $script:TaskName -ErrorAction SilentlyContinue) {
        Step 'Updating the installed bridge (settings and logs are kept)'
        & (Join-Path $PSScriptRoot 'Uninstall-App.ps1')
    } else {
        Step 'Installing the bridge'
    }
    & (Join-Path $PSScriptRoot 'Install-App.ps1')

    $installedExe = Join-Path $script:InstallDir 'AorusLampBridge.exe'
    Step 'RGB software that starts with Windows'
    & $installedExe startup-scan
    if (Ask 'Disable RGB Fusion / GCC / OpenRGB / SignalRGB autostart? (reversible; undone by Uninstall.cmd)') {
        & $installedExe startup-disable
        if ($LASTEXITCODE -ne 0) { Write-Warning 'Some entries could not be disabled; see the output above.' }
    }

    Step 'Done'
    Write-Host 'The bridge starts automatically at every boot (SYSTEM task "AorusLampBridge").'
    Write-Host 'Choose effects in Settings > Personalization > Dynamic Lighting. Check health any time with Status.cmd.'
}
catch {
    $exitCode = 1
    Write-Host ''
    Write-Host "Setup stopped: $($_.Exception.Message)" -ForegroundColor Red
}
finally {
    if ($Elevated) { Read-Host 'Press Enter to close' | Out-Null }
}
exit $exitCode
