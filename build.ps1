# Build RdpTabs.exe with the in-box .NET Framework compiler (no SDK needed)
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }
New-Item -ItemType Directory -Force (Join-Path $PSScriptRoot 'bin') | Out-Null
& $csc /nologo /target:winexe /platform:x64 /utf8output `
    /out:"$PSScriptRoot\bin\RdpTabs.exe" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Microsoft.CSharp.dll /r:System.Security.dll `
    /win32manifest:"$PSScriptRoot\app.manifest" `
    /win32icon:"$PSScriptRoot\app.ico" `
    "$PSScriptRoot\RdpTabs.cs"
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }
Get-Item (Join-Path $PSScriptRoot 'bin\RdpTabs.exe') | Select-Object FullName, Length, LastWriteTime
