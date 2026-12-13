# Build RdpTabs.exe with the in-box .NET Framework compiler (no SDK needed)
# Version: single source of truth, baked into the assembly via a generated
# Version.cs (the in-box csc has no /version flag). CI passes the git tag.
param([string]$Version = '1.0.0')
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }
New-Item -ItemType Directory -Force (Join-Path $PSScriptRoot 'bin') | Out-Null
Set-Content -Path (Join-Path $PSScriptRoot 'bin\Version.cs') `
    -Value "[assembly: System.Reflection.AssemblyVersion(`"$Version`")]"
& $csc /nologo /target:winexe /platform:x64 /utf8output `
    /out:"$PSScriptRoot\bin\RdpTabs.exe" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Microsoft.CSharp.dll /r:System.Security.dll `
    /r:"$PSScriptRoot\libs\Krypton.Toolkit.dll" `
    /res:"$PSScriptRoot\libs\Krypton.Toolkit.dll","Krypton.Toolkit.dll" `
    /res:"$PSScriptRoot\libs\System.Memory.dll","System.Memory.dll" `
    /res:"$PSScriptRoot\libs\System.Buffers.dll","System.Buffers.dll" `
    /res:"$PSScriptRoot\libs\System.Runtime.CompilerServices.Unsafe.dll","System.Runtime.CompilerServices.Unsafe.dll" `
    /res:"$PSScriptRoot\libs\System.Numerics.Vectors.dll","System.Numerics.Vectors.dll" `
    /win32manifest:"$PSScriptRoot\app.manifest" `
    /win32icon:"$PSScriptRoot\app.ico" `
    "$PSScriptRoot\bin\Version.cs" `
    "$PSScriptRoot\RdpTabs.cs"
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }
Get-Item (Join-Path $PSScriptRoot 'bin\RdpTabs.exe') | Select-Object FullName, Length, LastWriteTime
