# Used by launch-daily.ps1 and refresh-daily.ps1 to tell which source the daily copy is, or would be, built from.
# Keep this file ASCII for Windows PowerShell 5.1.

# Runs git with an index and new objects of its own in $folder, so the repository and its staged changes stay untouched.
function Invoke-SnapshotGit([string]$repo, [string]$folder, [string[]]$arguments) {
    # In 5.1, stderr of a native program could otherwise count as a terminating error.
    $ErrorActionPreference = 'Continue'
    $objects = "$(& git -C $repo rev-parse --git-path objects)".Trim()
    if ($LASTEXITCODE -ne 0 -or -not $objects) { throw "$repo is not a readable Git repository." }
    if (-not [IO.Path]::IsPathRooted($objects)) { $objects = Join-Path $repo $objects }
    $values = @{
        GIT_INDEX_FILE = Join-Path $folder 'index'
        GIT_OBJECT_DIRECTORY = Join-Path $folder 'objects'
        GIT_ALTERNATE_OBJECT_DIRECTORIES = $objects
    }
    $before = @{}
    foreach ($name in $values.Keys) { $before[$name] = [Environment]::GetEnvironmentVariable($name) }
    try {
        foreach ($name in $values.Keys) { Set-Item -LiteralPath "Env:$name" -Value $values[$name] }
        & git -C $repo @arguments
        if ($LASTEXITCODE -ne 0) { throw "git $($arguments -join ' ') failed with exit code $LASTEXITCODE" }
    } finally {
        foreach ($name in $values.Keys) {
            if ($null -eq $before[$name]) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
            else { Set-Item -LiteralPath "Env:$name" -Value $before[$name] }
        }
    }
}

# Reads the content of the working tree: tracked and untracked files, but not ignored ones.
#   Commit  The last commit.
#   Tree    Git's hash of all paths and contents. Equal trees mean equal sources, whatever the file times are.
#   Dirty   Whether the working tree differs from the commit.
# $folder must be new. It holds the changed files, so that Invoke-SnapshotGit can export the tree until Remove-SourceSnapshot.
function New-SourceSnapshot([string]$repo, [string]$folder) {
    [void][IO.Directory]::CreateDirectory((Join-Path $folder 'objects'))
    $index = "$(& { $ErrorActionPreference = 'Continue'; & git -C $repo rev-parse --git-path index })".Trim()
    if ($LASTEXITCODE -ne 0 -or -not $index) { throw "$repo is not a readable Git repository." }
    if (-not [IO.Path]::IsPathRooted($index)) { $index = Join-Path $repo $index }
    # The copied index keeps Git from reading unchanged files again.
    if (Test-Path -LiteralPath $index) { [IO.File]::Copy($index, (Join-Path $folder 'index')) }

    $commit = "$(Invoke-SnapshotGit $repo $folder @('rev-parse', '--verify', 'HEAD^{commit}'))".Trim()
    $committed = "$(Invoke-SnapshotGit $repo $folder @('rev-parse', '--verify', 'HEAD^{tree}'))".Trim()
    [void](Invoke-SnapshotGit $repo $folder @('-c', 'core.safecrlf=false', 'add', '--all', '--', ':/'))
    $tree = "$(Invoke-SnapshotGit $repo $folder @('write-tree'))".Trim()
    foreach ($id in $commit, $committed, $tree) {
        if ($id -notmatch '^[0-9a-f]{40,64}$') { throw "Could not read the source in $repo." }
    }
    return [pscustomobject]@{ Commit = $commit; Tree = $tree; Dirty = $tree -ne $committed }
}

# Only for the folder given to New-SourceSnapshot. Git makes its objects read-only, which would stop the deletion.
function Remove-SourceSnapshot([string]$folder) {
    if (-not (Test-Path -LiteralPath $folder)) { return }
    foreach ($file in [IO.Directory]::GetFiles($folder, '*', 'AllDirectories')) { [IO.File]::SetAttributes($file, 'Normal') }
    [IO.Directory]::Delete($folder, $true)
}
