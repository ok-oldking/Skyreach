# Builds a committed version of LiveAI and installs it as the daily copy, outside the repository.
# Uncommitted changes are never included, and the repository's bin and obj folders are not used.
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File <repo>\tools\refresh-daily.ps1 [-Ref <commit>]
# LiveAI can stay open during the build, but must be closed before the copy is replaced. This script
# never stops it. See tools\daily-copy.md. Keep this file ASCII: Windows PowerShell 5.1 misreads UTF-8 without a BOM.
param(
    [string]$Ref = 'HEAD',
    [string]$Root = 'E:\Apps\LiveAI-Daily'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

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
    foreach ($name in 'LiveAI.exe', 'BUILD.txt') {
        if (-not (Test-Path -LiteralPath (Join-Path $path $name) -PathType Leaf)) {
            throw "$path was not made by this script ($name is missing). Nothing was replaced."
        }
    }
}

# Windows refuses write access to a running program, also when it runs as administrator.
function Test-InUse([string]$path) {
    foreach ($name in 'LiveAI.exe', 'LiveAI.dll') {
        $file = Join-Path $path $name
        if (-not (Test-Path -LiteralPath $file)) { continue }
        try { [IO.File]::Open($file, 'Open', 'ReadWrite', 'None').Dispose() }
        catch { return $true }
    }
    return $false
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

$sha = "$(Invoke-Native 'git' @('-C', $repo, 'rev-parse', '--verify', "$Ref^{commit}"))".Trim()
if ($sha -notmatch '^[0-9a-f]{40,64}$') { throw "Could not resolve $Ref to a commit." }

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
try { $lock = [IO.File]::Open((Join-Path $Root 'refresh.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
catch { throw "Could not lock $Root. Is another refresh running? $($_.Exception.Message)" }

try {
    if ((Test-Path -LiteralPath $work) -or (Test-Path -LiteralPath $retired)) { throw "Build path already exists." }
    [void][IO.Directory]::CreateDirectory($source)
    $workCreated = $true

    Write-Host "Building $sha ($Ref) ..." -ForegroundColor Cyan
    if (Test-InUse $app) {
        Write-Host 'The daily LiveAI is running. Exit it from the tray before the build ends.' -ForegroundColor Yellow
    }

    $zip = Join-Path $work 'src.zip'
    Invoke-Native 'git' @('-C', $repo, 'archive', '--format=zip', '-o', $zip, $sha)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $source)

    # The exported global.json picks the SDK only when dotnet starts in its folder.
    Push-Location -LiteralPath $source
    try {
        Invoke-Native 'dotnet' @('publish', 'src\LiveAI.App\LiveAI.App.csproj', '-c', 'Release', '-r', 'win-x64',
            '--self-contained', 'false', "-p:SourceRevisionId=$sha", '-o', $output,
            '--disable-build-servers', '-nologo', '-v', 'minimal')
    } finally { Pop-Location }

    foreach ($name in 'LiveAI.exe', 'LiveAI.dll', 'LiveAI.runtimeconfig.json') {
        if (-not (Test-Path -LiteralPath (Join-Path $output $name) -PathType Leaf)) { throw "The build has no $name." }
    }
    [IO.File]::WriteAllLines((Join-Path $output 'BUILD.txt'),
        [string[]]@("commit $sha", "ref $Ref", "built $((Get-Date).ToString('o'))"))

    # Things may have changed during the build.
    Assert-OwnCopy $app
    Assert-OwnCopy $previous
    foreach ($copy in $app, $previous) {
        if (Test-InUse $copy) { throw "LiveAI is running from $copy, or its files are in use. Exit it from the tray and try again. Nothing was replaced." }
    }

    if (Test-Path -LiteralPath $app) { [IO.Directory]::Move($app, $retired) }
    [IO.Directory]::Move($output, $app)
    Write-Host "The daily LiveAI is now $sha" -ForegroundColor Green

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

    # Only this run's own folder is deleted. Directory.Delete does not follow links.
    try { if ($workCreated) { Assert-NotLink $work; [IO.Directory]::Delete($work, $true) } }
    catch { Write-Warning "Could not delete $work. $($_.Exception.Message)" }
    $lock.Dispose()
}
