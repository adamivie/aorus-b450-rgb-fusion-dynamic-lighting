#Requires -Version 5.1
<#
.SYNOPSIS
  Read-only health check: task state, bridge process, virtual device, recorded evidence vs current BIOS,
  competing RGB software and autostart entries, and the end of the latest bridge log.
#>
[CmdletBinding()]
param([switch]$Pause)
. (Join-Path $PSScriptRoot 'Common.ps1')
function Line([string]$Label, [string]$Value, [bool]$Ok) {
    Write-Host ('{0,-22}' -f $Label) -NoNewline
    Write-Host $Value -ForegroundColor $(if ($Ok) { 'Green' } else { 'Yellow' })
}
try {
    $task = Get-ScheduledTask -TaskName $script:TaskName -ErrorAction SilentlyContinue
    if ($task) {
        $info = Get-ScheduledTaskInfo -TaskName $script:TaskName
        Line 'Startup task' "$($task.State); last run $($info.LastRunTime); result $($info.LastTaskResult)" ($task.State -eq 'Running')
    } else { Line 'Startup task' 'not installed' $false }

    $proc = @(Get-Process -Name 'AorusLampBridge' -ErrorAction SilentlyContinue)
    Line 'Bridge process' $(if ($proc.Count) { "running (PID $($proc.Id -join ', '))" } else { 'not running' }) ($proc.Count -gt 0)

    if (Test-Path -LiteralPath $script:DriverReceipt) {
        $receipt = Get-Content -LiteralPath $script:DriverReceipt -Raw | ConvertFrom-Json
        $dev = if ($receipt.instanceId) { Get-PnpDevice -InstanceId $receipt.instanceId -ErrorAction SilentlyContinue }
        Line 'WinUHid driver' $(if ($dev) { "$($dev.Status) ($($dev.InstanceId))" } else { 'recorded but device missing' }) ([bool]$dev -and $dev.Status -eq 'OK')
    } else { Line 'WinUHid driver' 'not installed' $false }

    # VHF publishes no VID/PID: the virtual LampArray is HID\HID_DEVICE_SYSTEM_VHF with the LampArray usage (page 0x59, usage 1).
    $lamp = @(Get-PnpDevice -PresentOnly -Class HIDClass -ErrorAction SilentlyContinue | Where-Object {
        $ids = @($_.HardwareID); ($ids -contains 'HID\HID_DEVICE_SYSTEM_VHF') -and ($ids -contains 'HID_DEVICE_UP:0059_U:0001') })
    Line 'Virtual LampArray' $(if ($lamp.Count) { "present ($($lamp[0].FriendlyName))" } else { 'not present (bridge not running?)' }) ($lamp.Count -gt 0)

    $bios = (Get-CimInstance Win32_BIOS).SMBIOSBIOSVersion
    $evidencePath = Join-Path $script:DataDir 'evidence.json'
    if (Test-Path -LiteralPath $evidencePath) {
        $e = Get-Content -LiteralPath $evidencePath -Raw | ConvertFrom-Json
        Line 'Verified evidence' ("BIOS $($e.biosVersion), firmware 0x{0:X8}" -f [uint32]$e.firmware) ($e.biosVersion -eq $bios)
        if ($e.biosVersion -ne $bios) { Write-Host "  BIOS is now ${bios}: run Setup.cmd again (it re-verifies)." -ForegroundColor Yellow }
    } else { Line 'Verified evidence' 'none (run Setup.cmd)' $false }

    $rgb = @(Get-CimInstance Win32_Process | Where-Object { "$($_.ExecutablePath)" -match '(?i)\\GIGABYTE\\(RGBFusion|Control Center)\\|\\OpenRGB\\|SignalRgb' -or $_.Name -match '^(OpenRGB|SignalRgb)\.exe$' })
    Line 'Competing RGB apps' $(if ($rgb.Count) { (($rgb.Name | Sort-Object -Unique) -join ', ') + ' (bridge paused)' } else { 'none running' }) ($rgb.Count -eq 0)
    $autostart = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run', 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue |
        ForEach-Object { $_.PSObject.Properties | Where-Object { "$($_.Value)" -match '(?i)\\GIGABYTE\\(RGBFusion|Control Center)|SignalRgb|OpenRGB' } })
    Line 'RGB app autostart' $(if ($autostart.Count) { (($autostart | ForEach-Object Name) -join ', ') + ' - disable in Task Manager > Startup apps' } else { 'none found' }) ($autostart.Count -eq 0)

    $logDir = Join-Path $script:DataDir 'logs'
    $log = if (Test-Path -LiteralPath $logDir) { Get-ChildItem -LiteralPath $logDir -Filter '*-run.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1 }
    if ($log) { Write-Host ''; Write-Host "Latest bridge log: $($log.FullName)"; Get-Content -LiteralPath $log.FullName -Tail 20 }
}
finally { if ($Pause) { Read-Host 'Press Enter to close' | Out-Null } }
