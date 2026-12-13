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

# UI framework DLLs are vendored under libs/, referenced at compile time and
# embedded into the exe as managed resources (the AssemblyResolve hook in
# RdpTabs.cs materializes them at runtime, keeping the release a single file).
# Every csc argument is pre-built as a plain string and splatted as one array:
# quoted tokens like /res:"a","b" are parsed differently by Windows PowerShell
# 5.1 and pwsh 7, and the pwsh 7 parse handed csc an unexpanded literal path
# (CS1566). Inside array literals a comma also binds tighter than '+', so every
# concatenation is parenthesized and paths are resolved into variables first.
$libDir = Join-Path $PSScriptRoot 'libs'
$outPath = Join-Path $PSScriptRoot 'bin\RdpTabs.exe'
$manifestPath = Join-Path $PSScriptRoot 'app.manifest'
$iconPath = Join-Path $PSScriptRoot 'app.ico'
$versionCs = Join-Path $PSScriptRoot 'bin\Version.cs'
$sourceCs = Join-Path $PSScriptRoot 'RdpTabs.cs'
$kryptonDll = Join-Path $libDir 'Krypton.Toolkit.dll'

$embeddedDlls = @(
    'Krypton.Toolkit.dll',
    'System.Memory.dll',
    'System.Buffers.dll',
    'System.Runtime.CompilerServices.Unsafe.dll',
    'System.Numerics.Vectors.dll'
)

$cscArgs = @(
    '/nologo',
    '/target:winexe',
    '/platform:x64',
    '/utf8output',
    ('/out:' + $outPath),
    '/r:System.dll',
    '/r:System.Core.dll',
    '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll',
    '/r:Microsoft.CSharp.dll',
    '/r:System.Security.dll',
    ('/r:' + $kryptonDll)
)
foreach ($dll in $embeddedDlls) {
    $cscArgs += ('/res:' + (Join-Path $libDir $dll) + ',' + $dll)
}
$cscArgs += @(
    ('/win32manifest:' + $manifestPath),
    ('/win32icon:' + $iconPath),
    $versionCs,
    $sourceCs
)
& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }
Get-Item $outPath | Select-Object FullName, Length, LastWriteTime
