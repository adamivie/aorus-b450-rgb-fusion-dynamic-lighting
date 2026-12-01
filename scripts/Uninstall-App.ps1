#Requires -Version 5.1
<#
.SYNOPSIS
  Stops the bridge, removes its scheduled task and program files. Keeps %ProgramData%\AorusLampBridge
  (logs, config, evidence, driver receipt) unless -RemoveData is given. Elevated.
#>
[CmdletBinding()]
param([switch]$RemoveData)
. (Join-Path $PSScriptRoot 'Common.ps1')
Assert-Administrator
$task = Get-ScheduledTask -TaskName $script:TaskName -ErrorAction SilentlyContinue
if ($task) { Disable-ScheduledTask -TaskName $script:TaskName | Out-Null }

$exe = Join-Path $script:InstallDir 'AorusLampBridge.exe'
if (Test-Path -LiteralPath $exe) {
    & $exe stop | Out-Null
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Process -Name 'AorusLampBridge' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    if (Get-Process -Name 'AorusLampBridge' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
        throw 'The bridge did not stop within 30 s. The task is disabled; files were left in place.'
    }
}
if ($task) { Unregister-ScheduledTask -TaskName $script:TaskName -Confirm:$false }
if (Test-Path -LiteralPath $script:InstallDir) { Assert-NotReparsePoint $script:InstallDir; Remove-Item -LiteralPath $script:InstallDir -Recurse -Force }
if ($RemoveData) {
    if (Test-Path -LiteralPath $script:DriverReceipt) { Write-Warning 'Driver still installed; keeping its receipt.' }
    if (Test-Path -LiteralPath $script:DataDir) {
        Assert-NotReparsePoint $script:DataDir
        $keep = @('driver-install.json', 'AorusDeviceSetup.exe', 'WinUHid.dll')
        Get-ChildItem -LiteralPath $script:DataDir -Force | Where-Object { $keep -notcontains $_.Name } | Remove-Item -Recurse -Force
    }
}
Write-Host 'Bridge removed. (The driver is separate: scripts\Uninstall-Driver.ps1.)'
