# Builds Skyreach (Debug) and then starts it elevated (UAC).
# To launch the development copy manually:
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File <repo>\tools\run-dev.ps1
# -NoStart builds without launching (for checking the script).
# Settings and logs go to .cache\dev-config, so the daily copy (tools\daily-copy.md) can stay open.
param([switch]$NoStart)

$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'src\Skyreach.App\bin\Debug\net10.0-windows10.0.19041.0\Skyreach.exe'
$Host.UI.RawUI.WindowTitle = 'Skyreach - 编译中'

function Wait-AndExit([int]$code) {
    Read-Host '按回车键关闭此窗口'
    exit $code
}

# A running Debug build locks its files, so the build would fail. Skyreach running from another folder does not matter.
if (Test-Path -LiteralPath $exe) {
    try { [IO.File]::Open($exe, 'Open', 'ReadWrite', 'None').Dispose() }
    catch {
        Write-Host 'Skyreach 开发版正在运行。请先从托盘菜单退出它，再从快捷方式启动以重新编译。' -ForegroundColor Yellow
        Wait-AndExit 1
    }
}

Write-Host "正在编译 $repo ..." -ForegroundColor Cyan
& dotnet build (Join-Path $repo 'Skyreach.slnx') -c Debug -nologo -v minimal
if ($LASTEXITCODE -ne 0) {
    Write-Host ''
    Write-Host '编译失败，未启动 Skyreach。请查看上面的错误信息。' -ForegroundColor Red
    Wait-AndExit $LASTEXITCODE
}

if ($NoStart) {
    Write-Host '编译成功（-NoStart，未启动）。' -ForegroundColor Green
    exit 0
}

# New settings start with the update check off, as routine work must not contact the release services.
$config = Join-Path $repo '.cache\dev-config'
$configFile = Join-Path $config 'config.json'
if (-not (Test-Path -LiteralPath $configFile)) {
    [void][IO.Directory]::CreateDirectory($config)
    [IO.File]::WriteAllText($configFile, '{ "check_updates": false }')
}

Start-Process -FilePath $exe -ArgumentList "--config-dir `"$config`"" -WorkingDirectory (Split-Path -Parent $exe) -Verb RunAs
