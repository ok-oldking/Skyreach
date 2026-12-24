# Used by refresh-daily.ps1. The app's side is src\Skyreach.App\Services\DailyRefresh.cs.
# Keep this file ASCII for Windows PowerShell 5.1.

# Asks a running daily copy to close as soon as no reply, task or waiting message is left. Never closes it by force.
#   exited       Skyreach took the request and closed. Start it again.
#   closed       It closed for another reason, such as the user. Leave it closed.
#   busy         The time ran out. The request is taken back, so Skyreach stays open.
#   unsupported  This build is older and cannot tell whether it is busy. Nothing was asked.
function Request-DailyExit([Diagnostics.Process]$process, [int]$seconds) {
    $id = $process.Id
    $defers = $null
    $request = $null
    if (-not [Threading.EventWaitHandle]::TryOpenExisting("Local\Skyreach.RefreshDefers.$id", [ref]$defers)) { return 'unsupported' }
    $defers.Dispose()
    if (-not [Threading.EventWaitHandle]::TryOpenExisting("Local\Skyreach.RefreshExit.$id", [ref]$request)) { return 'unsupported' }
    # Skyreach only takes the request while this exists, so it stays open when this script is killed.
    $waiting = New-Object Threading.EventWaitHandle($false, [Threading.EventResetMode]::ManualReset, "Local\Skyreach.RefreshWaiting.$id")
    try {
        [void]$request.Set()
        $until = [DateTime]::UtcNow.AddSeconds($seconds)
        while (-not $process.WaitForExit(500)) {
            if ([DateTime]::UtcNow -ge $until) { break }
        }
        # Taking the request back fails only if Skyreach has taken it. Then it is about to close.
        $untouched = $request.WaitOne(0)
        if ($process.HasExited) { if ($untouched) { return 'closed' } else { return 'exited' } }
        if ($untouched) { return 'busy' }
        if (-not $process.WaitForExit(30000)) { throw 'Skyreach did not exit. Nothing was replaced.' }
        return 'exited'
    } finally {
        # After Ctrl+C the request must not stay behind.
        [void]$request.WaitOne(0)
        $waiting.Dispose()
        $request.Dispose()
    }
}
