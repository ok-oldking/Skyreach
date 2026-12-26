# Run in a VS 2022 x64 developer PowerShell. Build only, never install or load the DLL.
$ErrorActionPreference = 'Stop'
$out = [IO.Path]::GetFullPath("$PSScriptRoot\..\..\.cache\obs-scale")
New-Item -ItemType Directory -Force -Path $out | Out-Null
$source = "$PSScriptRoot\skyreach-scale.cpp"
$imports = Select-String -Path $source -Pattern '^__declspec\(dllimport\) .+?(\w+)\(' |
    ForEach-Object { $_.Matches[0].Groups[1].Value }
Push-Location $out
try {
    @('LIBRARY obs.dll', 'EXPORTS') + $imports | Set-Content -Encoding ascii obs.def
    lib.exe /nologo /machine:x64 /def:obs.def /out:obs.lib
    if ($LASTEXITCODE) { throw 'Could not create OBS import library.' }
    cl.exe /nologo /std:c++20 /W4 /WX /O2 /MT /LD $source obs.lib /link /out:skyreach-scale.dll
    if ($LASTEXITCODE) { throw 'Could not build the OBS module.' }
    Get-Item skyreach-scale.dll
} finally {
    Pop-Location
}
