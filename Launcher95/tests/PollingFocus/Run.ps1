$ErrorActionPreference = 'Stop'
$launcherRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
& (Join-Path $launcherRoot 'Build.ps1')
$fixtureOutput = Join-Path $launcherRoot 'out/polling-focus'
& dotnet publish (Join-Path $PSScriptRoot 'PollingFocus.csproj') -c Release -o $fixtureOutput --nologo -m:1
if ($LASTEXITCODE -ne 0) { throw '轮询输入用例构建失败' }
Get-ChildItem -LiteralPath (Join-Path $launcherRoot 'out/player') -File -Filter 'Dfo95.*' | Copy-Item -Destination $fixtureOutput
& (Join-Path $fixtureOutput 'PollingFocus.exe')
if ($LASTEXITCODE -ne 0) { throw '轮询输入用例失败' }
