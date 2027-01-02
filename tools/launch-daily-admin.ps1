# The ordinary launcher handles updating and locking. Ask Windows to elevate only Skyreach.
param([string]$Root = 'E:\Apps\Skyreach-Daily', [switch]$NoStart)

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'launch-daily.ps1') -Root $Root -NoStart:$NoStart -Administrator
exit $LASTEXITCODE
