# Build and run the headless layout check (v2\tests\HeaderCheck.cs) against the
# current v2\WpfShell.cs. Both are compiled with the same references as
# v2\build.ps1 into tests\bin\HeaderCheck.exe (git-ignored) and the check runs:
# exit code 0 = every assertion passed. It shows nothing on screen and writes
# tests\bin\header.png (the rendered rows) and tests\bin\v2.log.
#   pwsh -File v2\tests\check.ps1
param([switch]$NoBuild)
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }
function Get-GacDll([string]$name) {
    foreach ($root in @('GAC_MSIL', 'GAC_64', 'GAC_32')) {
        $p = Join-Path 'C:\Windows\Microsoft.NET\assembly' $root
        $hit = Get-ChildItem (Join-Path $p $name) -Recurse -Filter ($name + '.dll') -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($hit) { return $hit.FullName }
    }
    throw "GAC dll not found: $name"
}
$outDir = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force $outDir | Out-Null
$out = Join-Path $outDir 'HeaderCheck.exe'
if (-not $NoBuild) {
    $refWpf = @('PresentationFramework', 'PresentationCore', 'WindowsBase', 'System.Xaml', 'WindowsFormsIntegration') |
        ForEach-Object { '/r:' + (Get-GacDll $_) }
    $cscArgs = @(
        '/nologo',
        '/target:exe',
        '/platform:x64',
        '/utf8output',
        ('/out:' + $out),
        '/main:RdpTabsV2.HeaderCheck',
        '/r:System.dll',
        '/r:System.Core.dll',
        '/r:System.Drawing.dll',
        '/r:System.Windows.Forms.dll',
        '/r:System.Security.dll',
        '/r:Microsoft.CSharp.dll'
    ) + $refWpf + @(
        (Join-Path (Split-Path -Parent $PSScriptRoot) 'WpfShell.cs'),
        (Join-Path $PSScriptRoot 'HeaderCheck.cs')
    )
    & $csc $cscArgs
    if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }
}
& $out
exit $LASTEXITCODE
