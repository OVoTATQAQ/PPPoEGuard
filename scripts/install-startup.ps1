[CmdletBinding()]
param(
    [string]$ExePath,
    [string]$Args = "--tray",
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$startup = [Environment]::GetFolderPath([Environment+SpecialFolder]::Startup)
$link = Join-Path $startup 'PPPoEGuard.lnk'
if ($Uninstall) {
    if (Test-Path -LiteralPath $link -PathType Leaf) {
        Remove-Item -LiteralPath $link
        Write-Output "Removed $link"
    } else {
        Write-Output "No startup shortcut found at $link"
    }
    return
}

if (-not $ExePath) {
    $ExePath = Join-Path (Split-Path -Parent $PSScriptRoot) 'dist\PPPoEGuard.exe'
}
if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
    throw "Executable not found: $ExePath"
}
$target = (Get-Item -LiteralPath $ExePath).FullName
[void][IO.Directory]::CreateDirectory($startup)
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($link)
$shortcut.TargetPath = $target
$shortcut.WorkingDirectory = [IO.Path]::GetDirectoryName($target)
$shortcut.Arguments = $Args
$shortcut.Save()
Write-Output "Installed $link"
