# Shared helpers for the AorusLampBridge scripts. Windows PowerShell 5.1 compatible.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$script:RepoRoot = Split-Path -Parent $PSScriptRoot
$script:KitVersion = '10.0.26100.6584'
$script:KitPins = [ordered]@{
    'Microsoft.Windows.SDK.CPP'     = '5D31B38205BDD9AC761B4CB39FBBC6B7209B01C11194324AFC674D7D119483A0'
    'Microsoft.Windows.SDK.CPP.x64' = 'C29CE7A4641CB37EE32EBB8078CC65CFBABC7025076BCFBA869039204B1E960D'
    'Microsoft.Windows.WDK.x64'     = 'C393D03DFB640B5C92F546B32F6770EF68CD3AAF691956E7D66D8E2C28A1B55E'
}
$script:NativeOut = Join-Path $script:RepoRoot 'artifacts\native'
$script:DriverOut = Join-Path $script:NativeOut 'driver'
$script:DataDir = Join-Path $env:ProgramData 'AorusLampBridge'
$script:DriverReceipt = Join-Path $script:DataDir 'driver-install.json'
$script:InstallDir = Join-Path $env:ProgramFiles 'AorusLampBridge'
$script:TaskName = 'AorusLampBridge'
$script:SetupHelper = Join-Path $script:DataDir 'AorusDeviceSetup.exe'
$script:ClientDll = Join-Path $script:DataDir 'WinUHid.dll'

# True when the file is owned by Administrators or SYSTEM (compared by SID, so it works on any Windows language).
function Test-TrustedOwner([string]$Path) {
    $sid = (Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier]).Value
    return $sid -in @('S-1-5-32-544', 'S-1-5-18')
}

function Assert-Administrator {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this script from an elevated (Administrator) PowerShell.'
    }
}

function Assert-NotReparsePoint([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        $item = Get-Item -LiteralPath $Path -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$Path is a reparse point; refusing." }
    }
}

# SYSTEM and Administrators: full control; Users: read/execute. Inheritance from the parent is removed.
function Set-ProtectedAcl([string]$Path) {
    Assert-NotReparsePoint $Path
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    $none = [Security.AccessControl.PropagationFlags]::None
    foreach ($entry in @(@('S-1-5-18', 'FullControl'), @('S-1-5-32-544', 'FullControl'), @('S-1-5-32-545', 'ReadAndExecute'))) {
        $sid = New-Object Security.Principal.SecurityIdentifier($entry[0])
        $rule = New-Object Security.AccessControl.FileSystemAccessRule($sid, $entry[1], $inherit, $none, 'Allow')
        $acl.AddAccessRule($rule)
    }
    $acl.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Get-KitPath([string]$Id) {
    $dir = Join-Path $script:RepoRoot "packages\$Id.$($script:KitVersion)"
    if (-not (Test-Path -LiteralPath (Join-Path $dir '.verified'))) { throw "$Id is not prepared; run scripts\Build-Native.ps1 first." }
    return $dir
}

function Get-Sha256([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }
