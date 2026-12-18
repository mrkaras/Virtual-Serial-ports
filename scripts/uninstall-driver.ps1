<#
.SYNOPSIS
    Removes all VirtualSerial virtual port devices and the vsport driver package.
#>
[CmdletBinding()]
param([switch]$RemoveCertificate)

$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated (Administrator) PowerShell.'
}

# Devices
Get-PnpDevice -Class Ports -ErrorAction SilentlyContinue |
    Where-Object { $_.HardwareID -contains 'VirtualSerial\VSPort' } |
    ForEach-Object {
        Write-Host "Removing $($_.FriendlyName) [$($_.InstanceId)]"
        & pnputil.exe /remove-device $_.InstanceId | Out-Null
    }

# Driver packages
$drivers = Get-WindowsDriver -Online -ErrorAction SilentlyContinue | Where-Object { $_.OriginalFileName -like '*\vsport.inf' }
foreach ($d in $drivers) {
    Write-Host "Deleting driver package $($d.Driver)"
    & pnputil.exe /delete-driver $d.Driver /uninstall /force | Out-Host
}

if ($RemoveCertificate) {
    $subject = 'CN=VirtualSerial Local Driver Signing'
    foreach ($store in 'My', 'Root', 'TrustedPublisher') {
        Get-ChildItem "Cert:\LocalMachine\$store" | Where-Object Subject -eq $subject | ForEach-Object {
            Write-Host "Removing certificate from LocalMachine\$store"
            Remove-Item $_.PSPath
        }
    }
}
Write-Host 'Done.' -ForegroundColor Green
