# Starts the daily Skyreach. Builds and installs the working tree first, including uncommitted changes, when the daily
# copy was built from another commit or other files. Nothing needs to be committed.
# Used by the Skyreach desktop shortcut and the taskbar pin, which install-daily-shortcuts.ps1 sets up.
# A running Skyreach is left alone. When the refresh fails, the installed copy starts instead.
# From Explorer both launchers build normally. Only launch-daily-admin.ps1 requests elevation for the app.
# -NoStart does everything except starting Skyreach (for checking the script).
# See tools\daily-copy.md. Keep this file ASCII for Windows PowerShell 5.1.
param(
    [string]$Root = 'E:\Apps\Skyreach-Daily',
    [switch]$NoStart,
    [switch]$Administrator
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$app = Join-Path $Root 'app'
$exe = Join-Path $app 'Skyreach.exe'
$build = Join-Path $app 'BUILD.txt'
. (Join-Path $PSScriptRoot 'daily-source.ps1')

# Keeps a message readable when the script was started from a shortcut. Releases the lock first: a window left open
# must not stop the next start.
function Wait-Reader {
    if ($lock) { $lock.Dispose() }
    if (-not $NoStart) { [void](Read-Host 'Press Enter to close this window') }
}

# True only when another process has the file open, not when access is denied.
function Test-Locked([string]$path, [string]$mode) {
    try { [IO.File]::Open($path, $mode, 'ReadWrite', 'None').Dispose(); return $false }
    catch { return $_.Exception.GetBaseException() -is [IO.IOException] }
}

function Test-Running { (Test-Path -LiteralPath $exe -PathType Leaf) -and (Test-Locked $exe 'Open') }

# The commit and tree of the working tree, as BUILD.txt names them. Empty when Git cannot read it.
function Get-CurrentSource {
    $folder = Join-Path ([IO.Path]::GetTempPath()) "skyreach-source-$([Guid]::NewGuid().ToString('N'))"
    try { return New-SourceSnapshot $repo $folder }
    catch { Write-Host $_.Exception.Message -ForegroundColor Yellow; return $null }
    finally {
        try { Remove-SourceSnapshot $folder }
        catch { Write-Host "Could not delete $folder. $($_.Exception.Message)" -ForegroundColor Yellow }
    }
}

# Copies from before BUILD.txt had a tree count as outdated.
function Test-Installed($source) {
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf) -or -not (Test-Path -LiteralPath $build -PathType Leaf)) { return $false }
    $lines = [IO.File]::ReadAllLines($build)
    return ($lines -ccontains "commit $($source.Commit)") -and ($lines -ccontains "tree $($source.Tree)")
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
    $source = Get-CurrentSource
    if (-not $source) { $problem = 'Could not read the source, so Skyreach was not checked for an update.' }
    else {
        $name = if ($source.Dirty) { "$($source.Commit) with uncommitted changes" } else { $source.Commit }
        if (Test-Installed $source) { Write-Host "Skyreach is up to date ($name)." }
        else {
            Write-Host "Updating Skyreach to $name ..." -ForegroundColor Cyan
            # Without -Ref, it builds the working tree.
            & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'refresh-daily.ps1') -Root $Root
            if ($LASTEXITCODE -ne 0) { $problem = "The update failed (exit code $LASTEXITCODE). See the messages above." }
        }
    }

    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
        Write-Host "$problem There is no installed Skyreach to start in $app." -ForegroundColor Red
        Wait-Reader
        exit 1
    }
    if ($problem) { Write-Host "$problem Starting the installed copy." -ForegroundColor Yellow }

    if ($NoStart) { Write-Host "Ready to start $exe" }
    else {
        # A child can outlive Skyreach. Its inherited working directory must survive the next swap.
        $start = @{ FilePath = $exe; WorkingDirectory = $Root }
        if ($Administrator) { $start.Verb = 'RunAs' }
        try { Start-Process @start }
        catch {
            Write-Host "Skyreach was not started. $($_.Exception.Message)" -ForegroundColor Red
            Wait-Reader
            exit 1
        }
    }
    if ($problem) { Wait-Reader }
    exit 0
} finally { if ($lock) { $lock.Dispose() } }
