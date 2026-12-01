#Requires -Version 5.1
<#
.SYNOPSIS
  Installs the bridge to %ProgramFiles%\AorusLampBridge and registers it as a SYSTEM scheduled task at startup.
.DESCRIPTION
  Requires the driver (Install-Driver.ps1). Copies the published application, WinUHid.dll and AorusDeviceSetup.exe,
  protects the folder (SYSTEM/Administrators write, Users read), runs `AorusLampBridge.exe verify` from the
  installed copy (all safety gates + firmware read; RGB Fusion must be closed), then creates and starts the task.
#>
[CmdletBinding()]
param([string]$AppDir)
. (Join-Path $PSScriptRoot 'Common.ps1')
# Windows PowerShell 5.1 does not populate $PSScriptRoot while parameter defaults are evaluated.
if (-not $AppDir) { $AppDir = Join-Path $script:RepoRoot 'artifacts\AorusLampBridge' }
Assert-Administrator
if (-not (Test-Path -LiteralPath $script:DriverReceipt)) { throw 'The WinUHid driver is not installed (scripts\Install-Driver.ps1).' }
if (Get-ScheduledTask -TaskName $script:TaskName -ErrorAction SilentlyContinue) { throw 'Already installed. Run scripts\Uninstall-App.ps1 first to reinstall.' }
$exe = Join-Path $AppDir 'AorusLampBridge.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "Published application not found at $AppDir." }
# The WinUHid client must come from the same build as the installed driver: the build output (hash-checked
# against its signing manifest) or the protected copy Install-Driver keeps in ProgramData.
$signingPath = Join-Path $script:NativeOut 'signing-manifest.json'
if (Test-Path -LiteralPath $signingPath) {
    $client = Join-Path $script:NativeOut 'WinUHid.dll'
    $signing = Get-Content -LiteralPath $signingPath -Raw | ConvertFrom-Json
    if ((Get-Sha256 $client) -ne $signing.files.'WinUHid.dll') { throw 'WinUHid.dll does not match the build that was signed.' }
} elseif ((Test-Path -LiteralPath $script:ClientDll) -and (Test-TrustedOwner $script:ClientDll)) {
    $client = $script:ClientDll
} else {
    throw 'WinUHid.dll not found: run Setup from the folder the driver was built in, or reinstall the driver.'
}

Assert-NotReparsePoint $script:InstallDir
New-Item -ItemType Directory -Force -Path $script:InstallDir | Out-Null
Set-ProtectedAcl $script:InstallDir
Copy-Item -Path (Join-Path $AppDir '*') -Destination $script:InstallDir -Recurse -Force
Copy-Item -LiteralPath $client -Destination $script:InstallDir -Force
Get-ChildItem -LiteralPath $script:InstallDir -Recurse -File | Unblock-File
$installedExe = Join-Path $script:InstallDir 'AorusLampBridge.exe'

Write-Host 'Verifying from the installed copy (safety gates + IT8295 firmware read)...'
& $installedExe verify
if ($LASTEXITCODE -ne 0) { throw "verify refused (exit $LASTEXITCODE); the task was not created. Files remain in $($script:InstallDir)." }

$action = New-ScheduledTaskAction -Execute $installedExe -Argument 'run' -WorkingDirectory $script:InstallDir
$trigger = New-ScheduledTaskTrigger -AtStartup
$trigger.Delay = 'PT20S'
$principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $script:TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
    -Description 'Windows Dynamic Lighting bridge for the B450 AORUS M RGB Fusion 2 controller (AorusLampBridge).' | Out-Null
Start-ScheduledTask -TaskName $script:TaskName
Start-Sleep -Seconds 5
$info = Get-ScheduledTaskInfo -TaskName $script:TaskName
Write-Host "Task '$($script:TaskName)' registered and started (last result $($info.LastTaskResult); 267009 = running)."
$log = Get-ChildItem -LiteralPath (Join-Path $script:DataDir 'logs') -Filter '*-run.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($log) { Write-Host "Bridge log: $($log.FullName)"; Get-Content -LiteralPath $log.FullName -Tail 15 }

$fusionRun = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run', 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue |
    ForEach-Object { $_.PSObject.Properties | Where-Object { "$($_.Value)" -match '(?i)\\GIGABYTE\\(RGBFusion|Control Center)|SignalRgb|OpenRGB' } })
if ($fusionRun.Count -gt 0) {
    Write-Warning ('Competing RGB software starts with Windows (' + (($fusionRun | ForEach-Object Name) -join ', ') + '). The bridge pauses while it runs; disable its startup entry or uninstall it.')
}
Write-Host 'Open Settings > Personalization > Dynamic Lighting to choose effects.'
