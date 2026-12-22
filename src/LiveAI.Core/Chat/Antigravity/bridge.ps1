# Antigravity runs this beside itself while LiveAI may give work to other chats. Only a sidecar may call agentapi.
# LiveAI puts one request per file in jobs, and this passes it on. It can start a conversation or message one, nothing else.
$ErrorActionPreference = 'Stop'
$jobs = Join-Path $PSScriptRoot 'jobs'
[void][IO.Directory]::CreateDirectory($jobs)
$utf8 = New-Object Text.UTF8Encoding $false

# The batch file would let cmd change quotes, percent signs and line breaks in a message.
$exe = $env:ANTIGRAVITY_AGENTAPI_EXE
if (-not $exe -or $exe -notlike '*.exe') {
    $batch = (Get-Command agentapi -CommandType Application | Select-Object -First 1).Path
    $exe = [regex]::Match([IO.File]::ReadAllText($batch), '"([^"]+\.exe)"').Groups[1].Value
}

function ConvertTo-Argument([string]$text) {
    '"' + [regex]::Replace([regex]::Replace($text, '(\\*)"', '$1$1\"'), '(\\+)$', '$1$1') + '"'
}

function Invoke-Job($job) {
    $list = @($job.args)
    if ($list[0] -ne 'new-conversation' -and $list[0] -ne 'send-message') { return @{ code = -1; error = 'Not allowed.' } }
    $info = New-Object Diagnostics.ProcessStartInfo $exe
    $info.Arguments = 'agentapi ' + (($list | ForEach-Object { ConvertTo-Argument $_ }) -join ' ')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = $utf8
    $info.StandardErrorEncoding = $utf8
    if ($job.project) { $info.EnvironmentVariables['ANTIGRAVITY_PROJECT_ID'] = [string]$job.project }
    $process = [Diagnostics.Process]::Start($info)
    $errors = $process.StandardError.ReadToEndAsync()
    $output = $process.StandardOutput.ReadToEndAsync()
    if (-not $process.WaitForExit(40000)) { $process.Kill(); return @{ code = -1; error = 'Antigravity took too long.' } }
    @{ code = $process.ExitCode; output = $output.Result; error = $errors.Result }
}

$watcher = New-Object IO.FileSystemWatcher $jobs, '*.job'
while ($true) {
    foreach ($file in [IO.Directory]::GetFiles($jobs, '*.job')) {
        $taken = [IO.Path]::ChangeExtension($file, '.taken')
        # LiveAI takes back a request that waited too long, so only one of the two gets it.
        try { [IO.File]::Move($file, $taken) } catch { continue }
        try {
            $result = if ([IO.File]::GetLastWriteTimeUtc($taken) -lt [DateTime]::UtcNow.AddMinutes(-1)) { @{ code = -1; error = 'Too old.' } }
                else { Invoke-Job ([IO.File]::ReadAllText($taken, $utf8) | ConvertFrom-Json) }
        } catch { $result = @{ code = -1; error = $_.Exception.GetType().Name } }
        $answer = [IO.Path]::ChangeExtension($file, '.answer')
        [IO.File]::WriteAllText("$answer.tmp", ($result | ConvertTo-Json -Compress), $utf8)
        [IO.File]::Move("$answer.tmp", $answer)
        [IO.File]::Delete($taken)
    }
    # The timeout covers a file that arrived between the two steps.
    [void]$watcher.WaitForChanged('Created, Renamed', 1000)
}
