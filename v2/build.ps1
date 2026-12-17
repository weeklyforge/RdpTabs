# Build the v2 WPF shell (RdpTabs.exe) with the in-box compiler (no SDK).
# WPF/WFI assemblies resolve from the GAC (three roots: PresentationCore
# lives in GAC_64); everything else is framework-boxed. Version injected via
# a generated Version.cs — the same single-source-of-truth trick as v1.
param([string]$Version = '0.1.0')
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }
$outDir = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force $outDir | Out-Null
function Get-GacDll([string]$name) {
    foreach ($root in @('GAC_MSIL', 'GAC_64', 'GAC_32')) {
        $p = Join-Path 'C:\Windows\Microsoft.NET\assembly' $root
        $hit = Get-ChildItem (Join-Path $p $name) -Recurse -Filter ($name + '.dll') -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($hit) { return $hit.FullName }
    }
    throw "GAC dll not found: $name"
}
$refWpf = @('PresentationFramework', 'PresentationCore', 'WindowsBase', 'System.Xaml', 'WindowsFormsIntegration') |
    ForEach-Object { '/r:' + (Get-GacDll $_) }
$outPath = Join-Path $outDir 'RdpTabs.exe'
$manifestPath = Join-Path $PSScriptRoot 'app.manifest'
$sourcePath = Join-Path $PSScriptRoot 'WpfShell.cs'
$iconPath = Join-Path $PSScriptRoot '..\app.ico'
$versionCs = Join-Path $outDir 'Version.cs'
Set-Content -Path $versionCs -Value "[assembly: System.Reflection.AssemblyVersion(`"$Version`")]"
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
    '/r:System.Security.dll',
    '/r:Microsoft.CSharp.dll'
) + $refWpf + @(
    ('/win32manifest:' + $manifestPath),
    ('/win32icon:' + $iconPath),
    $versionCs,
    $sourcePath
)
& $csc $cscArgs
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }
Get-Item $outPath | Select-Object FullName, Length, LastWriteTime
