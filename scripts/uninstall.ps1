<#
.SYNOPSIS
    Removes the VirtualSerial service, applications and (optionally) the driver.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'VirtualSerial'),
    [switch]$KeepDriver,
    [switch]$KeepConfig
)

$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated (Administrator) PowerShell.'
}

if (Get-Service VirtualSerial -ErrorAction SilentlyContinue) {
    Stop-Service VirtualSerial -Force -ErrorAction SilentlyContinue
    & sc.exe delete VirtualSerial | Out-Null
    Write-Host 'Service removed.'
}
if (-not $KeepDriver) { & (Join-Path $PSScriptRoot 'uninstall-driver.ps1') }

$machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$parts = ($machinePath -split ';') | Where-Object { $_ -and $_ -ne $InstallDir }
[Environment]::SetEnvironmentVariable('Path', ($parts -join ';'), 'Machine')
Remove-Item (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\VirtualSerial.lnk') -ErrorAction SilentlyContinue
if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force }
if (-not $KeepConfig) { Remove-Item (Join-Path $env:ProgramData 'VirtualSerial') -Recurse -Force -ErrorAction SilentlyContinue }
Write-Host 'VirtualSerial removed.' -ForegroundColor Green
