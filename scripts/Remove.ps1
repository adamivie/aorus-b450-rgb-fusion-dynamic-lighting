#Requires -Version 5.1
<#
.SYNOPSIS
  One-step removal: stops and removes the bridge app and task, then the WinUHid driver, its package and the
  certificate trust it added. PawnIO is left installed. Elevates itself.
#>
[CmdletBinding()]
param([switch]$Elevated)
. (Join-Path $PSScriptRoot 'Common.ps1')
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Elevated')
    return
}
$exitCode = 0
try {
    $removeData = (Read-Host 'Also delete settings, evidence and logs in ProgramData? [y/N]') -match '^(y|yes)$'
    $installedExe = Join-Path $script:InstallDir 'AorusLampBridge.exe'
    if (Test-Path -LiteralPath $installedExe) {
        & $installedExe startup-restore
        if ($LASTEXITCODE -ne 0) { throw 'Could not restore the RGB software autostart entries; nothing else was removed.' }
    }
    & (Join-Path $PSScriptRoot 'Uninstall-App.ps1') -RemoveData:$removeData
    & (Join-Path $PSScriptRoot 'Uninstall-Driver.ps1')
    if ($removeData -and (Test-Path -LiteralPath $script:DataDir) -and -not (Test-Path -LiteralPath $script:DriverReceipt)) {
        Remove-Item -LiteralPath $script:DataDir -Recurse -Force
    }
    Write-Host 'AorusLampBridge removed. PawnIO was left installed.' -ForegroundColor Green
}
catch {
    $exitCode = 1
    Write-Host "Removal stopped: $($_.Exception.Message)" -ForegroundColor Red
}
finally {
    if ($Elevated) { Read-Host 'Press Enter to close' | Out-Null }
}
exit $exitCode
