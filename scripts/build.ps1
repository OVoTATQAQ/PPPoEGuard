[CmdletBinding()]
param(
    [switch]$SkipTests,
    [ValidateNotNullOrEmpty()]
    [string]$OutDir = "dist"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not [IO.Path]::IsPathRooted($OutDir)) {
    $OutDir = Join-Path $root $OutDir
}
$OutDir = [IO.Path]::GetFullPath($OutDir)
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $csc -PathType Leaf)) {
    throw 'Cannot find the .NET Framework 4.x C# compiler.'
}

$source = Join-Path $root 'src\PPPoEGuard.cs'
$tests = Join-Path $root 'tests\Verify.cs'
$icon = Join-Path $root 'assets\pppoe-guard.ico'
$exe = Join-Path $OutDir 'PPPoEGuard.exe'
$common = @(
    '/nologo', '/codepage:65001', '/platform:anycpu', '/optimize+', '/warn:4',
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll'
)
[void][IO.Directory]::CreateDirectory($OutDir)
if (-not $SkipTests -and (Test-Path -LiteralPath $tests -PathType Leaf)) {
    $verify = Join-Path $OutDir ("PPPoEGuard-Verify-{0}.exe" -f [Guid]::NewGuid())
    try {
        & $csc @common /target:exe /main:Verify "/out:$verify" $source $tests
        if ($LASTEXITCODE -ne 0) { throw "Test compilation failed ($LASTEXITCODE)." }
        & $verify
        if ($LASTEXITCODE -ne 0) { throw "Verification failed ($LASTEXITCODE)." }
    } finally {
        if (Test-Path -LiteralPath $verify -PathType Leaf) {
            Remove-Item -LiteralPath $verify -Force
        }
    }
}

& $csc @common /target:winexe "/win32icon:$icon" "/out:$exe" $source
if ($LASTEXITCODE -ne 0) { throw "Application compilation failed ($LASTEXITCODE)." }
Write-Output "Built $exe ($((Get-Item -LiteralPath $exe).Length) bytes)"
Write-Output "SHA256 $((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash)"
