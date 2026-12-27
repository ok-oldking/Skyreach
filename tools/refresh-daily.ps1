# Builds Skyreach and installs it as the daily copy, outside the repository.
# By default, builds the working tree (including uncommitted changes when dirty), or committed HEAD when clean.
# Pass -Ref <commit> to build a specific commit without uncommitted changes. The repository's bin and obj folders are not used.
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File <repo>\tools\refresh-daily.ps1 [-Ref <commit>]
# Leaves a running daily copy alone: exit Skyreach from the tray before the build ends, or let the desktop shortcut
# (tools\launch-daily.ps1) build and install the changes on the next start.
# See tools\daily-copy.md. Keep this file ASCII for Windows PowerShell 5.1.
[CmdletBinding()]
param(
    [string]$Ref = 'HEAD',
    [string]$Root = 'E:\Apps\Skyreach-Daily'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'daily-source.ps1')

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

# A working directory can block a rename even when both files in Test-InUse are free.
# Query the directory itself only on failure. An open handle is a clue, not proof of a lock.
function Show-DirectoryUsers([string]$path) {
    try {
        if (-not ('DailyDirectory' -as [type])) {
            Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class DailyDirectory {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string path, uint access, int share, IntPtr security,
        int disposition, int flags, IntPtr template);
    [StructLayout(LayoutKind.Sequential)]
    struct IoStatus { public IntPtr Status, Information; }
    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationFile(SafeFileHandle file, out IoStatus status,
        [Out] IntPtr[] buffer, int bytes, int informationClass);

    public static int[] Users(string path) {
        // FILE_READ_ATTRIBUTES, share all, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS
        using (var file = CreateFile(path, 128, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero)) {
            var data = new IntPtr[1024];
            IoStatus status;
            // FileProcessIdsUsingFileInformation: count followed by pointer-aligned process IDs.
            if (file.IsInvalid || NtQueryInformationFile(file, out status, data, data.Length * IntPtr.Size, 47) != 0)
                return new int[0];
            var ids = new int[unchecked((int)data[0].ToInt64())];
            for (int i = 0; i < ids.Length; i++) ids[i] = data[i + 1].ToInt32();
            return ids;
        }
    }
}
'@
        }
        foreach ($id in [DailyDirectory]::Users($path)) {
            if ($id -eq $PID) { continue }
            $process = Get-Process -Id $id -ErrorAction SilentlyContinue
            if ($process) { Write-Warning "$($process.ProcessName) (PID $id) has $path open." }
        }
    } catch { Write-Warning "Could not list processes using $path. $($_.Exception.Message)" }
}

# A surviving program can keep app itself open indefinitely. On that sharing violation
# only, rotate its contents on the same volume. Never overwrite or merge entries.
function Install-InLockedDirectory([string]$app, [string]$output, [string]$retired) {
    Assert-OwnCopy $app
    if (Test-InUse $app) { throw "Daily files in use. Nothing was replaced." }
    Write-Host "Keeping the open directory $app in place and replacing its contents."
    $old = [IO.DirectoryInfo]::new($app).GetFileSystemInfos()
    $new = [IO.DirectoryInfo]::new($output).GetFileSystemInfos()
    foreach ($entry in ($old + $new)) { Assert-NotLink $entry.FullName }

    # Take the launcher target away first and publish it last. Reverse order also
    # restores the old executable last, so fallback cannot run a partial copy.
    $moves = @(
        $old | Where-Object Name -eq 'Skyreach.exe'
        $old | Where-Object Name -ne 'Skyreach.exe'
        $new | Where-Object Name -ne 'Skyreach.exe'
        $new | Where-Object Name -eq 'Skyreach.exe'
    )
    $undo = [Collections.Generic.Stack[object]]::new()
    $installed = $false
    [void][IO.Directory]::CreateDirectory($retired)
    try {
        foreach ($entry in $moves) {
            $sourcePath = $entry.FullName
            $destination = if ($undo.Count -lt $old.Length) { $retired } else { $app }
            $target = [IO.Path]::Combine($destination, $entry.Name)
            # MoveTo updates the FileSystemInfo so the same object can move back.
            $undo.Push(@($entry, $sourcePath))
            $entry.MoveTo($target)
        }
        $installed = $true
    } catch {
        throw "Could not move $sourcePath to $target. $($_.Exception.GetBaseException().Message)"
    } finally {
        if (-not $installed) {
            try {
                while ($undo.Count) {
                    $entry, $original = $undo.Pop()
                    if ($entry.FullName -ne $original) { $entry.MoveTo($original) }
                }
                [IO.Directory]::Delete($retired)
                Write-Warning 'The replacement failed. The earlier copy was put back.'
            } catch {
                throw "Could not finish rollback. Check $app and $retired before starting Skyreach. $($_.Exception.Message)"
            }
        }
    }
}

function Move-DailyDirectory([string]$from, [string]$to, [string]$replacement) {
    for ($attempt = 0; ; $attempt++) {
        try { [IO.Directory]::Move($from, $to); return }
        catch {
            $errorDetail = $_.Exception.GetBaseException()
            $code = $errorDetail.HResult -band 0xffff
            # Brief sharing violations during shutdown or scanning. Never force a replacement.
            if ($code -in 5, 32, 33) {
                if ($attempt -lt 8) { Start-Sleep -Milliseconds 250; continue }
                Show-DirectoryUsers $from
                if ($code -eq 32 -and $replacement) {
                    Install-InLockedDirectory $from $replacement $to
                    return $true
                }
            }
            throw "Could not move $from to $to (error $code). $($errorDetail.Message)"
        }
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
$snapshot = Join-Path $work 'git'
$retired = Join-Path $Root "retired-$stamp"

$workCreated = $false
try { $lock = [IO.File]::Open((Join-Path $Root 'refresh.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
catch { throw "Could not lock $Root. Is another refresh running? $($_.Exception.Message)" }

try {
    if ((Test-Path -LiteralPath $work) -or (Test-Path -LiteralPath $retired)) { throw "Build path already exists." }
    [void][IO.Directory]::CreateDirectory($source)
    $workCreated = $true

    # The build uses this snapshot, so BUILD.txt stays right when files change during the build.
    $dirty = $false
    if ($explicitRef) {
        $tree = "$(Invoke-Native 'git' @('-C', $repo, 'rev-parse', '--verify', "$sha^{tree}"))".Trim()
        [void][IO.Directory]::CreateDirectory((Join-Path $snapshot 'objects'))
    } else {
        $current = New-SourceSnapshot $repo $snapshot
        $sha = $current.Commit
        $tree = $current.Tree
        $dirty = $current.Dirty
    }
    $revision = if ($dirty) { "$sha-dirty" } else { $sha }

    if ($dirty) { Write-Host "Building $sha (working tree with uncommitted changes) ..." -ForegroundColor Cyan }
    else { Write-Host "Building $sha ($Ref) ..." -ForegroundColor Cyan }
    if (Test-InUse $app) {
        Write-Host 'The daily Skyreach is running. Exit it from the tray before the build ends.' -ForegroundColor Yellow
    }

    $zip = Join-Path $work 'src.zip'
    Invoke-SnapshotGit $repo $snapshot @('archive', '--format=zip', '-o', $zip, $tree)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $source)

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
        [string[]]@("commit $sha", "tree $tree", 'ref working-tree', 'dirty true', "built $((Get-Date).ToString('o'))")
    } else {
        [string[]]@("commit $sha", "tree $tree", "ref $Ref", "built $((Get-Date).ToString('o'))")
    }
    [IO.File]::WriteAllLines((Join-Path $output 'BUILD.txt'), $buildLines)

    # Things may have changed during the build.
    Assert-OwnCopy $app
    Assert-OwnCopy $previous
    if (Test-InUse $previous) { throw "The previous copy is in use. Nothing was replaced." }
    if (Test-InUse $app) { throw "Daily files in use. Check permissions or exit Skyreach and retry. Nothing was replaced." }

    $installedInPlace = $false
    if (Test-Path -LiteralPath $app) { $installedInPlace = Move-DailyDirectory $app $retired -replacement $output }
    if (-not $installedInPlace) { Move-DailyDirectory $output $app }
    if ($dirty) { Write-Host "The daily Skyreach is now $sha (with uncommitted changes)" -ForegroundColor Green }
    else { Write-Host "The daily Skyreach is now $sha" -ForegroundColor Green }

    if (Test-Path -LiteralPath $retired) {
        try {
            if (Test-Path -LiteralPath $previous) { Move-DailyDirectory $previous (Join-Path $work 'old-previous') }
            Move-DailyDirectory $retired $previous
        } catch {
            Write-Warning "The new copy is installed, but the replaced one stayed in $retired. $($_.Exception.Message)"
        }
    }
} finally {
    # Also runs after Ctrl+C: never leave the shortcut without an app.
    try {
        if ($workCreated -and (Test-Path -LiteralPath $retired) -and -not (Test-Path -LiteralPath $app)) {
            Move-DailyDirectory $retired $app
            Write-Warning 'The replacement failed. The earlier copy was put back.'
        }
    } catch { Write-Warning "Could not put the earlier copy back. Rename $retired to $app. $($_.Exception.Message)" }

    # Only this run's own folder is deleted. Directory.Delete does not follow links.
    try { if ($workCreated) { Assert-NotLink $work; Remove-SourceSnapshot $snapshot; [IO.Directory]::Delete($work, $true) } }
    catch { Write-Warning "Could not delete $work. $($_.Exception.Message)" }
    $lock.Dispose()
}
