# Builds Skyreach and installs it as the daily copy, outside the repository.
# By default, builds the working tree (including uncommitted changes when dirty), or committed HEAD when clean.
# Pass -Ref <commit> to build a specific commit without uncommitted changes. The repository's bin and obj folders are not used.
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File <repo>\tools\refresh-daily.ps1 [-Ref <commit>]
# Manual runs leave running copies alone. -RestartIfRunning is for the post-task workflow. It waits up to
# -IdleTimeoutSeconds until Skyreach has no open reply, task or message, and otherwise replaces nothing (exit code 3).
# See tools\daily-copy.md. Keep this file ASCII for Windows PowerShell 5.1.
param(
    [string]$Ref = 'HEAD',
    [string]$Root = 'E:\Apps\Skyreach-Daily',
    [switch]$RestartIfRunning,
    [ValidateRange(0, 86400)][int]$IdleTimeoutSeconds = 300
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'daily-exit.ps1')

function Invoke-Native([string]$exe, [string[]]$arguments) {
    # In 5.1, redirected stderr of a native program would otherwise count as a terminating error.
    $ErrorActionPreference = 'Continue'
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$exe $($arguments[0]) failed with exit code $LASTEXITCODE" }
}

# A link could lead the script to replace files somewhere else.
function Assert-NotLink([string]$path) {
    if ((Test-Path -LiteralPath $path) -and
        ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint)) {
        throw "$path is a link. Nothing was replaced."
    }
}

# Only folders this script made may be moved or deleted.
function Assert-OwnCopy([string]$path) {
    Assert-NotLink $path
    if (-not (Test-Path -LiteralPath $path)) { return }
    foreach ($name in 'Skyreach.exe', 'BUILD.txt') {
        if (-not (Test-Path -LiteralPath (Join-Path $path $name) -PathType Leaf)) {
            throw "$path was not made by this script ($name is missing). Nothing was replaced."
        }
    }
}

# Windows refuses write access to a running program, also when it runs as administrator.
function Test-InUse([string]$path) {
    foreach ($name in 'Skyreach.exe', 'Skyreach.dll') {
        $file = Join-Path $path $name
        if (-not (Test-Path -LiteralPath $file)) { continue }
        try { [IO.File]::Open($file, 'Open', 'ReadWrite', 'None').Dispose() }
        catch { return $true }
    }
    return $false
}

function Start-DailyCopy([string]$folder) {
    $exe = Join-Path $folder 'Skyreach.exe'
    $started = Start-Process -FilePath $exe -WorkingDirectory $folder -PassThru
    if ($started.WaitForExit(3500)) {
        throw "Skyreach exited during startup (exit code $($started.ExitCode))."
    }
    Write-Host "Skyreach started from $exe (pid $($started.Id))."
}

function Copy-WorkingTree([string]$repoPath, [string]$destPath) {
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = 'git'
    $psi.Arguments = "-C `"$repoPath`" -c core.quotepath=false ls-files -z --cached --others --exclude-standard"
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $proc = [Diagnostics.Process]::Start($psi)
    $stdout = $proc.StandardOutput.ReadToEnd()
    $stderr = $proc.StandardError.ReadToEnd()
    $proc.WaitForExit()
    if ($proc.ExitCode -ne 0) { throw "git ls-files failed with exit code $($proc.ExitCode): $stderr" }

    foreach ($rel in ($stdout -split "`0")) {
        if (-not $rel) { continue }
        $srcFile = Join-Path $repoPath ($rel -replace '/', '\')
        if (-not (Test-Path -LiteralPath $srcFile -PathType Leaf)) { continue }
        $dstFile = Join-Path $destPath ($rel -replace '/', '\')
        $dstDir = [IO.Path]::GetDirectoryName($dstFile)
        if ($dstDir) { [void][IO.Directory]::CreateDirectory($dstDir) }
        [IO.File]::Copy($srcFile, $dstFile, $true)
    }
}

if (-not [IO.Path]::IsPathRooted($Root)) { throw "-Root must be a full path: $Root" }
$Root = [IO.Path]::GetFullPath($Root).TrimEnd('\')
$rootPrefix = "$Root\"
$repoPrefix = [IO.Path]::GetFullPath($repo).TrimEnd('\') + '\'
if ($rootPrefix -eq [IO.Path]::GetPathRoot($rootPrefix) -or
    $rootPrefix.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase) -or
    $repoPrefix.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "-Root must be a folder of its own, outside the repository: $Root"
}
if ($Ref.StartsWith('-')) { throw "Invalid -Ref: $Ref" }

$explicitRef = $PSBoundParameters.ContainsKey('Ref')
$sha = "$(Invoke-Native 'git' @('-C', $repo, 'rev-parse', '--verify', "$Ref^{commit}"))".Trim()
if ($sha -notmatch '^[0-9a-f]{40,64}$') { throw "Could not resolve $Ref to a commit." }
$dirty = $false
if (-not $explicitRef) {
    $status = Invoke-Native 'git' @('-C', $repo, 'status', '--porcelain')
    $dirty = ($null -ne $status) -and (($status | Out-String).Trim().Length -gt 0)
}
$revision = if ($dirty) { "$sha-dirty" } else { $sha }

$app = Join-Path $Root 'app'
$previous = Join-Path $Root 'previous'
$builds = Join-Path $Root 'build'
Assert-NotLink $Root
Assert-NotLink $builds
Assert-OwnCopy $app
Assert-OwnCopy $previous
[void][IO.Directory]::CreateDirectory($builds)

$stamp = [Guid]::NewGuid().ToString('N')
$work = Join-Path $builds $stamp
$source = Join-Path $work 'src'
$output = Join-Path $work 'out'
$retired = Join-Path $Root "retired-$stamp"

$workCreated = $false
$restart = $false
try { $lock = [IO.File]::Open((Join-Path $Root 'refresh.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
catch { throw "Could not lock $Root. Is another refresh running? $($_.Exception.Message)" }

try {
    if ((Test-Path -LiteralPath $work) -or (Test-Path -LiteralPath $retired)) { throw "Build path already exists." }
    [void][IO.Directory]::CreateDirectory($source)
    $workCreated = $true

    if ($dirty) { Write-Host "Building $sha (working tree with uncommitted changes) ..." -ForegroundColor Cyan }
    else { Write-Host "Building $sha ($Ref) ..." -ForegroundColor Cyan }
    if (-not $RestartIfRunning -and (Test-InUse $app)) {
        Write-Host 'The daily Skyreach is running. Exit it from the tray before the build ends.' -ForegroundColor Yellow
    }

    if ($dirty) {
        Copy-WorkingTree $repo $source
    } else {
        $zip = Join-Path $work 'src.zip'
        Invoke-Native 'git' @('-C', $repo, 'archive', '--format=zip', '-o', $zip, $sha)
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $source)
    }

    # The exported global.json picks the SDK only when dotnet starts in its folder.
    Push-Location -LiteralPath $source
    try {
        Invoke-Native 'dotnet' @('publish', 'src\Skyreach.App\Skyreach.App.csproj', '-c', 'Release', '-r', 'win-x64',
            '--self-contained', 'false', "-p:SourceRevisionId=$revision", '-o', $output,
            '--disable-build-servers', '-nologo', '-v', 'minimal')
    } finally { Pop-Location }

    foreach ($name in 'Skyreach.exe', 'Skyreach.dll', 'Skyreach.runtimeconfig.json') {
        if (-not (Test-Path -LiteralPath (Join-Path $output $name) -PathType Leaf)) { throw "The build has no $name." }
    }
    $buildLines = if ($dirty) {
        [string[]]@("commit $sha", 'ref working-tree', 'dirty true', "built $((Get-Date).ToString('o'))")
    } else {
        [string[]]@("commit $sha", "ref $Ref", "built $((Get-Date).ToString('o'))")
    }
    [IO.File]::WriteAllLines((Join-Path $output 'BUILD.txt'), $buildLines)

    # Things may have changed during the build.
    Assert-OwnCopy $app
    Assert-OwnCopy $previous
    if (Test-InUse $previous) { throw "The previous copy is in use. Nothing was replaced." }
    if ($RestartIfRunning) {
        $exe = Join-Path $app 'Skyreach.exe'
        $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
        $matchesByPath = @(Get-Process -Name Skyreach -ErrorAction SilentlyContinue |
            Where-Object { $_.SessionId -eq $session -and $_.Path -eq $exe })
        if ($matchesByPath.Count -gt 1) { throw "Several processes are using $exe. Nothing was replaced." }
        if ($matchesByPath.Count -eq 1) {
            $running = $matchesByPath[0]
            $info = Get-CimInstance Win32_Process -Filter "ProcessId=$($running.Id)"
            if ($info.ExecutablePath -ne $exe -or !$info.CommandLine -or
                $info.CommandLine -match '--(config-dir|demo|snapshot)\b') {
                throw 'Cannot verify a normal daily instance. Nothing was replaced.'
            }
            # Retain the handle so a recycled PID cannot target another process.
            [void]$running.Handle
            if ($running.Path -ne $exe -or $running.HasExited) { throw 'Daily process changed. Retry.' }
            Write-Host "Waiting up to $IdleTimeoutSeconds s until $exe (pid $($running.Id)) is idle, then restarting it."
            $answer = Request-DailyExit $running $IdleTimeoutSeconds
            if ($answer -eq 'busy') {
                Write-Host 'POSTPONED: Skyreach is still busy with a reply, task, message or draft. Nothing was replaced.' -ForegroundColor Yellow
                exit 3
            }
            if ($answer -eq 'unsupported') {
                Write-Host 'POSTPONED: the running Skyreach is an older build that cannot tell whether it is busy. Nothing was replaced.' -ForegroundColor Yellow
                Write-Host 'Exit it from the tray when it is idle, then run this again.' -ForegroundColor Yellow
                exit 3
            }
            # The user closed it meanwhile, so it stays closed.
            $restart = $answer -eq 'exited'
        }
    }
    if (Test-InUse $app) { throw "Daily files in use. Check permissions or exit Skyreach and retry. Nothing was replaced." }

    if (Test-Path -LiteralPath $app) { [IO.Directory]::Move($app, $retired) }
    [IO.Directory]::Move($output, $app)
    if ($restart) {
        try { Start-DailyCopy $app }
        catch {
            [IO.Directory]::Move($app, $output)
            throw
        }
        $restart = $false
    }
    if ($dirty) { Write-Host "The daily Skyreach is now $sha (with uncommitted changes)" -ForegroundColor Green }
    else { Write-Host "The daily Skyreach is now $sha" -ForegroundColor Green }

    if (Test-Path -LiteralPath $retired) {
        try {
            if (Test-Path -LiteralPath $previous) { [IO.Directory]::Move($previous, (Join-Path $work 'old-previous')) }
            [IO.Directory]::Move($retired, $previous)
        } catch {
            Write-Warning "The new copy is installed, but the replaced one stayed in $retired. $($_.Exception.Message)"
        }
    }
} finally {
    # Also runs after Ctrl+C: never leave the shortcut without an app.
    try {
        if ($workCreated -and (Test-Path -LiteralPath $retired) -and -not (Test-Path -LiteralPath $app)) {
            [IO.Directory]::Move($retired, $app)
            Write-Warning 'The replacement failed. The earlier copy was put back.'
        }
    } catch { Write-Warning "Could not put the earlier copy back. Rename $retired to $app. $($_.Exception.Message)" }

    if ($restart -and (Test-Path -LiteralPath $app)) {
        try { Start-DailyCopy $app }
        catch { Write-Warning "Failed to restart the earlier copy. $($_.Exception.Message)" }
    }

    # Only this run's own folder is deleted. Directory.Delete does not follow links.
    try { if ($workCreated) { Assert-NotLink $work; [IO.Directory]::Delete($work, $true) } }
    catch { Write-Warning "Could not delete $work. $($_.Exception.Message)" }
    $lock.Dispose()
}
