<#
.SYNOPSIS
    Signs and installs the vsport virtual serial port driver.

.DESCRIPTION
    The driver package (vsport.inf, vsport.dll, vsport.cat) is built by CI or by
    msbuild driver\vsport\vsport.vcxproj. Windows only installs signed driver
    packages, so this script:
      1. creates (or reuses) a local code-signing certificate "VirtualSerial Local Driver Signing",
      2. trusts it on this machine (Trusted Root + Trusted Publishers),
      3. signs vsport.dll and vsport.cat with it,
      4. stages the package with pnputil.
    Virtual ports are created later by the VirtualSerial service.

    If the ports then show "Code 52" (signature not verified) in Device Manager,
    enable test signing:   bcdedit /set testsigning on   and reboot
    (Secure Boot must be off for test signing.)

.PARAMETER DriverPath
    Folder containing vsport.inf / vsport.dll / vsport.cat. If there is no package there,
    the script downloads it from the latest successful CI run with the GitHub CLI (gh).

.PARAMETER NoDownload
    Fail instead of downloading the package from CI.
#>
[CmdletBinding()]
param(
    [string]$DriverPath = (Join-Path $PSScriptRoot '..\build\driver\x64\Release\vsport'),
    [switch]$NoDownload
)

$ErrorActionPreference = 'Stop'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated (Administrator) PowerShell.'
}

if (-not (Test-Path (Join-Path $DriverPath 'vsport.inf'))) {
    $alt = Get-ChildItem -Path (Join-Path $PSScriptRoot '..') -Recurse -Filter vsport.inf -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\obj\\' } | Select-Object -First 1
    if ($alt) { $DriverPath = $alt.DirectoryName }
}
if (-not (Test-Path (Join-Path $DriverPath 'vsport.inf'))) {
    # No local build (it needs the Windows Driver Kit): take the package from the latest green CI run.
    if ($NoDownload -or -not (Get-Command gh -ErrorAction SilentlyContinue)) {
        throw "vsport.inf not found in $DriverPath. Build the driver, or download the 'vsport-driver-x64' artifact from the latest CI run and pass its folder with -DriverPath."
    }
    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
    Push-Location $repoRoot
    try {
        $runId = & gh run list --workflow build.yml --branch main --status success --limit 1 --json databaseId --jq '.[0].databaseId'
        if ($LASTEXITCODE -ne 0 -or -not $runId) { throw 'Could not find a successful CI run (is gh signed in? run: gh auth status).' }
        $DriverPath = Join-Path $repoRoot 'build\driver\x64\Release\vsport'
        if (Test-Path $DriverPath) { Remove-Item $DriverPath -Recurse -Force }
        Write-Host "Downloading driver package from CI run $runId..."
        & gh run download $runId --name vsport-driver-x64 --dir $DriverPath | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'gh run download failed.' }
    } finally { Pop-Location }
    if (-not (Test-Path (Join-Path $DriverPath 'vsport.inf'))) { throw "The CI artifact did not contain vsport.inf ($DriverPath)." }
}
$DriverPath = (Resolve-Path $DriverPath).Path
# The build output holds the raw files and, in a subfolder, the package with the catalog: prefer that one.
if (-not (Test-Path (Join-Path $DriverPath 'vsport.cat'))) {
    $pkg = Get-ChildItem -Path $DriverPath -Recurse -Filter vsport.cat -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($pkg -and (Test-Path (Join-Path $pkg.DirectoryName 'vsport.inf'))) { $DriverPath = $pkg.DirectoryName }
}
Write-Host "Driver package: $DriverPath"

$inf = Join-Path $DriverPath 'vsport.inf'
$dll = Join-Path $DriverPath 'vsport.dll'
$cat = Join-Path $DriverPath 'vsport.cat'
foreach ($f in $inf, $dll) { if (-not (Test-Path $f)) { throw "Missing $f" } }

# ---- catalog ------------------------------------------------------------
if (-not (Test-Path $cat)) {
    $inf2cat = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x86\Inf2Cat.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $inf2cat) { throw 'vsport.cat is missing and Inf2Cat.exe (Windows Driver Kit) was not found. Use the CI artifact, which includes the catalog.' }
    & $inf2cat.FullName /driver:$DriverPath /os:10_X64,10_ARM64 | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Inf2Cat failed' }
}

# ---- certificate --------------------------------------------------------
$subject = 'CN=VirtualSerial Local Driver Signing'
$cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq $subject -and $_.NotAfter -gt (Get-Date) -and $_.HasPrivateKey } |
    Sort-Object NotAfter -Descending | Select-Object -First 1
if (-not $cert) {
    Write-Host 'Creating local code-signing certificate...'
    $cert = New-SelfSignedCertificate -Subject $subject -Type CodeSigningCert -CertStoreLocation Cert:\LocalMachine\My `
        -KeyUsage DigitalSignature -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(10)
}
foreach ($storeName in 'Root', 'TrustedPublisher') {
    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($storeName, 'LocalMachine')
    $store.Open('ReadWrite')
    if (-not ($store.Certificates | Where-Object Thumbprint -eq $cert.Thumbprint)) {
        $public = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(,$cert.Export('Cert'))
        $store.Add($public)
        Write-Host "Trusted certificate in LocalMachine\$storeName"
    }
    $store.Close()
}

# ---- sign -----------------------------------------------------------------
$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1
foreach ($file in $dll, $cat) {
    if ($signtool) {
        & $signtool.FullName sign /fd SHA256 /sm /s My /sha1 $cert.Thumbprint $file | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "signtool failed on $file" }
    } else {
        $r = Set-AuthenticodeSignature -FilePath $file -Certificate $cert -HashAlgorithm SHA256
        if ($r.Status -ne 'Valid') { throw "Signing $file failed: $($r.StatusMessage)" }
    }
    Write-Host "Signed $(Split-Path $file -Leaf)"
}

# ---- install ---------------------------------------------------------------
& pnputil.exe /add-driver $inf /install | Out-Host
if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 259) { throw "pnputil failed with exit code $LASTEXITCODE" }

$testSigning = (& bcdedit.exe /enum '{current}' 2>$null | Select-String 'testsigning\s+Yes') -ne $null
Write-Host ''
Write-Host 'Driver staged. The VirtualSerial service creates the virtual ports.' -ForegroundColor Green
if (-not $testSigning) {
    Write-Host 'Test signing is OFF. If virtual ports fail to start (Device Manager: Code 52), run:' -ForegroundColor Yellow
    Write-Host '    bcdedit /set testsigning on' -ForegroundColor Yellow
    Write-Host 'and reboot (requires Secure Boot to be disabled).' -ForegroundColor Yellow
}
