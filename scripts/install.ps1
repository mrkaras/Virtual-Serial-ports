<#
.SYNOPSIS
    Installs VirtualSerial: the driver (optional), the Windows service, the CLI and the GUI.

.PARAMETER AppPath
    Folder with the published applications (VirtualSerial.Service.exe, vsp.exe, VirtualSerial.Gui.exe).
    Defaults to building and publishing them from this repository.

.PARAMETER DriverPath
    Folder with the driver package. Skipped with -NoDriver.
#>
[CmdletBinding()]
param(
    [string]$AppPath,
    [string]$DriverPath,
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'VirtualSerial'),
    [switch]$NoDriver
)

$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated (Administrator) PowerShell.'
}
$repo = Resolve-Path (Join-Path $PSScriptRoot '..')

if (-not $AppPath) {
    $AppPath = Join-Path $repo 'artifacts\app'
    Write-Host 'Publishing applications...'
    foreach ($p in 'VirtualSerial.Service', 'VirtualSerial.Cli', 'VirtualSerial.Gui') {
        & dotnet publish (Join-Path $repo "src\$p") -c Release -r win-x64 --self-contained false -o $AppPath | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish $p failed" }
    }
}

if (-not $NoDriver) {
    $driverArgs = @{}
    if ($DriverPath) { $driverArgs.DriverPath = $DriverPath }
    & (Join-Path $PSScriptRoot 'install-driver.ps1') @driverArgs
}

$svc = Get-Service VirtualSerial -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -ne 'Stopped') { Stop-Service VirtualSerial -Force }

Write-Host "Copying applications to $InstallDir"
New-Item -ItemType Directory -Force $InstallDir | Out-Null
Copy-Item (Join-Path $AppPath '*') $InstallDir -Recurse -Force

$exe = Join-Path $InstallDir 'VirtualSerial.Service.exe'
if (-not $svc) {
    New-Service -Name VirtualSerial -BinaryPathName "`"$exe`"" -DisplayName 'VirtualSerial' `
        -Description 'Virtual serial ports, port sharing, TCP/UDP/pipe redirection and monitoring.' -StartupType Automatic | Out-Null
    & sc.exe failure VirtualSerial reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
}
Start-Service VirtualSerial

# Put vsp.exe on the machine PATH
$machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
if (($machinePath -split ';') -notcontains $InstallDir) {
    [Environment]::SetEnvironmentVariable('Path', "$machinePath;$InstallDir", 'Machine')
    Write-Host "Added $InstallDir to the system PATH (open a new terminal to use 'vsp')."
}

# Start menu shortcut for the GUI
$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut((Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\VirtualSerial.lnk'))
$lnk.TargetPath = Join-Path $InstallDir 'VirtualSerial.Gui.exe'
$lnk.Save()

Write-Host 'VirtualSerial installed and the service is running.' -ForegroundColor Green
