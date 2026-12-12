# Installs RdpTabs.exe into a machine directory and grants the Users group
# modify rights on it. The grant is mandatory, not cosmetic: the app's
# self-update downloads RdpTabs.exe.new next to the exe and the logging
# creates rdptabs.log there — both need file-creation rights, and a
# directory created by an elevated shell defaults to admin-only creation.
# Run from an elevated PowerShell.
param(
    [string]$Exe = "$PSScriptRoot\bin\RdpTabs.exe",
    [string]$InstallDir = 'D:\Program Files\RdpTabs',
    [switch]$AddPath
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Exe)) { Write-Error "exe not found: $Exe"; exit 1 }
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
icacls.exe $InstallDir /grant '*S-1-5-32-545:(OI)(CI)M' /T | Out-Null
Copy-Item $Exe (Join-Path $InstallDir 'RdpTabs.exe') -Force
if ($AddPath) {
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    if ($userPath -notlike "*$InstallDir*") {
        [Environment]::SetEnvironmentVariable('Path', "$userPath;$InstallDir", 'User')
    }
}
Write-Host "Installed: $InstallDir (directory writable for self-update and logging)"
