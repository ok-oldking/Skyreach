# Points the Skyreach desktop shortcut and taskbar pin at launch-daily.ps1 and removes the "Refresh Skyreach" shortcut.
# Windows has no way for a script to add a pin. Without one, pin the desktop shortcut by hand afterwards.
# Without -Apply it only shows the current shortcuts. With -Apply it first copies them to a backup folder.
# Run it from a normal PowerShell window, not from the Claude desktop app, which can see a private copy of %APPDATA%.
# Keep this file ASCII for Windows PowerShell 5.1.
param([switch]$Apply)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$launcher = Join-Path $PSScriptRoot 'launch-daily.ps1'
$target = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$launcher`""
$icon = (Join-Path $repo 'src\Skyreach.App\Assets\skyreach.ico') + ',0'
$shell = New-Object -ComObject WScript.Shell

# The "Run as administrator" box is a bit in the file that WScript.Shell does not show.
function Test-Admin([string]$path) { ([IO.File]::ReadAllBytes($path)[0x15] -band 0x20) -ne 0 }

function Show-Link([string]$path) {
    $link = $shell.CreateShortcut($path)
    [pscustomobject]@{ Path = $path; Target = $link.TargetPath; Arguments = $link.Arguments
        StartIn = $link.WorkingDirectory; Icon = $link.IconLocation; Admin = (Test-Admin $path) } | Format-List | Out-Host
}

function Set-Link([string]$path) {
    $link = $shell.CreateShortcut($path)
    $link.TargetPath = $target
    $link.Arguments = $arguments
    $link.WorkingDirectory = $repo
    $link.IconLocation = $icon
    $link.Description = 'Update Skyreach if needed and start it'
    $link.WindowStyle = 1
    $link.Save()
    # The launcher builds without administrator rights and starts Skyreach with them.
    $bytes = [IO.File]::ReadAllBytes($path)
    $bytes[0x15] = $bytes[0x15] -band 0xDF
    [IO.File]::WriteAllBytes($path, $bytes)

    $saved = $shell.CreateShortcut($path)
    if ($saved.TargetPath -ne $target -or $saved.Arguments -ne $arguments -or (Test-Admin $path)) {
        throw "$path was not saved as expected."
    }
}

$desktops = @([Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('CommonDesktopDirectory')) | Where-Object { $_ }
$taskbar = Join-Path $env:APPDATA 'Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar'
$entries = @($desktops | ForEach-Object { Join-Path $_ 'Skyreach.lnk' } | Where-Object { Test-Path -LiteralPath $_ })
# The pin keeps its file name, because Windows finds a pin by it.
$pins = @('Skyreach.lnk', 'Skyreach (Dev).lnk' | ForEach-Object { Join-Path $taskbar $_ } | Where-Object { Test-Path -LiteralPath $_ })
$refresh = @($desktops | ForEach-Object { Join-Path $_ 'Refresh Skyreach.lnk' } | Where-Object { Test-Path -LiteralPath $_ })

foreach ($path in $entries + $pins + $refresh) { Show-Link $path }
if (-not $entries) { Write-Warning 'No Skyreach shortcut on the desktop.' }
if (-not $pins) { Write-Warning 'Skyreach is not pinned to the taskbar. After -Apply, right-click the desktop shortcut and choose "Pin to taskbar" (under "Show more options").' }
if (-not $Apply) { Write-Host 'Nothing was changed. Run again with -Apply to replace these shortcuts.'; exit 0 }

if (-not (Test-Path -LiteralPath $launcher)) { throw "$launcher is missing." }
if (-not $entries) { throw 'Expected a Skyreach shortcut on the desktop. Nothing was changed.' }
foreach ($path in $refresh) {
    if ($shell.CreateShortcut($path).Arguments -notmatch 'refresh-daily\.ps1') { throw "$path does not start refresh-daily.ps1. Nothing was changed." }
}

$backup = Join-Path $env:LOCALAPPDATA ('Skyreach-shortcut-backup\{0:yyyyMMdd-HHmmss}' -f (Get-Date))
[void][IO.Directory]::CreateDirectory($backup)
$number = 0
foreach ($path in $entries + $pins + $refresh) {
    $number++
    Copy-Item -LiteralPath $path -Destination (Join-Path $backup "$number $(Split-Path -Leaf $path)")
}
Write-Host "Backup: $backup"

foreach ($path in $entries + $pins) { Set-Link $path }
# Only reached when every replacement was read back correctly.
foreach ($path in $refresh) { Remove-Item -LiteralPath $path }

Write-Host 'Installed:' -ForegroundColor Green
foreach ($path in $entries + $pins) { Show-Link $path }
foreach ($path in $refresh) { Write-Host "Removed: $path" }
