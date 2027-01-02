# Installs the two user desktop shortcuts and keeps the existing Skyreach taskbar pin normal.
# Run in a normal PowerShell window. Without -Apply this only inspects the links.
# Keep this file ASCII for Windows PowerShell 5.1.
param([switch]$Apply)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$target = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$icon = (Join-Path $repo 'src\Skyreach.App\Assets\skyreach.ico') + ',0'
$shell = New-Object -ComObject WScript.Shell

# The "Run as administrator" box is a bit in the file that WScript.Shell does not show.
function Test-Admin([string]$path) { ([IO.File]::ReadAllBytes($path)[0x15] -band 0x20) -ne 0 }

# WScript.Shell can lose non-ASCII file names on an English Windows installation.
# Read and write via a temporary name, copying the exact saved bytes back for verification.
function Show-Link([string]$path) {
    $temp = Join-Path ([IO.Path]::GetTempPath()) "$([Guid]::NewGuid()).lnk"
    try {
        [IO.File]::Copy($path, $temp)
        $link = $shell.CreateShortcut($temp)
        $result = [pscustomobject]@{ Path = $path; Target = $link.TargetPath; Arguments = $link.Arguments
            StartIn = $link.WorkingDirectory; Icon = $link.IconLocation; Admin = (Test-Admin $path) }
        $result | Format-List | Out-Host
        return $result
    } finally { [IO.File]::Delete($temp) }
}

function Set-Link([string]$path, [string]$script) {
    $launcher = Join-Path $PSScriptRoot $script
    $arguments = '-NoProfile -ExecutionPolicy Bypass -File "{0}"' -f $launcher
    $temp = Join-Path ([IO.Path]::GetTempPath()) "$([Guid]::NewGuid()).lnk"
    try {
        if ([IO.File]::Exists($path)) { [IO.File]::Copy($path, $temp) }
        $link = $shell.CreateShortcut($temp)
        $keepIcon = if ($link.IconLocation -and $link.IconLocation -ne ',0') { $link.IconLocation } else { $icon }
        if ($link.TargetPath -ne $target -or $link.Arguments -ne $arguments -or $link.WorkingDirectory -ne $repo -or
            $link.IconLocation -ne $keepIcon -or (Test-Admin $temp)) {
            $link.TargetPath = $target
            $link.Arguments = $arguments
            $link.WorkingDirectory = $repo
            $link.IconLocation = $keepIcon
            $link.Save()
            # Neither PowerShell process should be elevated by the shortcut.
            $bytes = [IO.File]::ReadAllBytes($temp)
            $bytes[0x15] = $bytes[0x15] -band 0xDF
            [IO.File]::WriteAllBytes($path, $bytes)
        }
    } finally { [IO.File]::Delete($temp) }
    $saved = Show-Link $path
    if ($saved.Target -ne $target -or $saved.Arguments -ne $arguments -or $saved.StartIn -ne $repo -or
        $saved.Icon -ne $keepIcon -or $saved.Admin) {
        throw "$path was not saved as expected."
    }
}

$desktop = [Environment]::GetFolderPath('DesktopDirectory')
$taskbar = Join-Path $env:APPDATA 'Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\Skyreach.lnk'
$admin = 'Skyreach{0}{1}{2}{3}{4}.lnk' -f [char]0xff08,[char]0x7ba1,[char]0x7406,[char]0x5458,[char]0xff09
$links = [ordered]@{}
$links[(Join-Path $desktop 'Skyreach.lnk')] = 'launch-daily.ps1'
$links[(Join-Path $desktop $admin)] = 'launch-daily-admin.ps1'
if (Test-Path -LiteralPath $taskbar -PathType Leaf) { $links[$taskbar] = 'launch-daily.ps1' }
else { Write-Warning 'No Skyreach taskbar pin. To add one, pin the ordinary desktop shortcut manually.' }

$existing = @($links.Keys | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
if (-not $Apply) {
    foreach ($path in $existing) { [void](Show-Link $path) }
    Write-Host 'Nothing was changed. Run again with -Apply to install the shortcuts.'
    exit 0
}
foreach ($script in $links.Values) {
    if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot $script) -PathType Leaf)) { throw "$script is missing." }
}
if ($existing) {
    $backup = Join-Path $env:LOCALAPPDATA ('Skyreach-shortcut-backup\{0:yyyyMMdd-HHmmss-fffffff}' -f (Get-Date))
    [void][IO.Directory]::CreateDirectory($backup)
    foreach ($path in $existing) {
        $prefix = if ($path -eq $taskbar) { 'taskbar' } else { 'desktop' }
        Copy-Item -LiteralPath $path -Destination (Join-Path $backup "$prefix $(Split-Path -Leaf $path)")
    }
    Write-Host "Backup: $backup"
}
foreach ($path in $links.Keys) {
    Set-Link $path $links[$path]
}
