# Starts the daily Skyreach. Installs the last local commit first when the daily copy is not built from it.
# Used by the Skyreach desktop shortcut and the taskbar pin, which install-daily-shortcuts.ps1 sets up.
# A running Skyreach is left alone. When the refresh fails, the installed copy starts instead.
# Runs without administrator rights; only Skyreach itself asks for them.
# -NoStart does everything except starting Skyreach (for checking the script).
# See tools\daily-copy.md. Keep this file ASCII for Windows PowerShell 5.1.
param(
    [string]$Root = 'E:\Apps\Skyreach-Daily',
    [switch]$NoStart
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$app = Join-Path $Root 'app'
$exe = Join-Path $app 'Skyreach.exe'
$build = Join-Path $app 'BUILD.txt'

# Keeps a message readable when the script was started from a shortcut.
function Wait-Reader { if (-not $NoStart) { [void](Read-Host 'Press Enter to close this window') } }

# True only when another process has the file open, not when access is denied.
function Test-Locked([string]$path, [string]$mode) {
    try { [IO.File]::Open($path, $mode, 'ReadWrite', 'None').Dispose(); return $false }
    catch { return $_.Exception.GetBaseException() -is [IO.IOException] }
}

function Test-Running { (Test-Path -LiteralPath $exe -PathType Leaf) -and (Test-Locked $exe 'Open') }

function Get-HeadCommit {
    # In 5.1, stderr of a native program could otherwise count as a terminating error.
    $ErrorActionPreference = 'Continue'
    try { $sha = "$(& git -C $repo rev-parse --verify 'HEAD^{commit}')".Trim() } catch { return '' }
    if ($LASTEXITCODE -eq 0 -and $sha -match '^[0-9a-f]{40,64}$') { return $sha }
    return ''
}

function Get-InstalledCommit {
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf) -or -not (Test-Path -LiteralPath $build -PathType Leaf)) { return '' }
    foreach ($line in [IO.File]::ReadAllLines($build)) {
        if ($line -match '^commit ([0-9a-f]{40,64})$') { return $Matches[1] }
    }
    return ''
}

if (Test-Running) {
    Write-Host 'Skyreach is already running. To update it, exit it from the tray and start it again.' -ForegroundColor Yellow
    if (-not $NoStart) { Start-Sleep -Seconds 4 }
    exit 0
}

# A second click during the build must not start the old copy, because that would block the replacement.
$lock = $null
try {
    [void][IO.Directory]::CreateDirectory($Root)
    $lock = [IO.File]::Open((Join-Path $Root 'launch.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
} catch {
    if ($_.Exception.GetBaseException() -is [IO.IOException]) {
        Write-Host 'Skyreach is already being started.' -ForegroundColor Yellow
        if (-not $NoStart) { Start-Sleep -Seconds 4 }
        exit 0
    }
    # Without write access the refresh fails too, but the installed copy can still start.
}

try {
    $problem = ''
    $head = Get-HeadCommit
    if (-not $head) { $problem = 'Could not read the last commit, so Skyreach was not checked for an update.' }
    elseif ($head -ne (Get-InstalledCommit)) {
        Write-Host "Updating Skyreach to $head ..." -ForegroundColor Cyan
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'refresh-daily.ps1') -Ref $head -Root $Root
        if ($LASTEXITCODE -ne 0) { $problem = "The update failed (exit code $LASTEXITCODE). See the messages above." }
    }
    else { Write-Host "Skyreach is up to date ($head)." }

    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
        Write-Host "$problem There is no installed Skyreach to start in $app." -ForegroundColor Red
        Wait-Reader
        exit 1
    }
    if ($problem) { Write-Host "$problem Starting the installed copy." -ForegroundColor Yellow }

    if ($NoStart) { Write-Host "Ready to start $exe" }
    else {
        # As administrator, so hotkeys also work in games that run that way.
        try { Start-Process -FilePath $exe -WorkingDirectory $app -Verb RunAs }
        catch {
            Write-Host "Skyreach was not started. $($_.Exception.Message)" -ForegroundColor Red
            Wait-Reader
            exit 1
        }
    }
    if ($problem) { Wait-Reader }
    exit 0
} finally { if ($lock) { $lock.Dispose() } }
