param([string]$ReadOnlyClientDirectory)
$ErrorActionPreference='Stop'
$launcherRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
& (Join-Path $launcherRoot 'Build.ps1')
$fixtureOutput=Join-Path $launcherRoot 'out/client-binding'
& dotnet publish (Join-Path $PSScriptRoot 'ClientBinding.csproj') -c Release -o $fixtureOutput --nologo -m:1
if($LASTEXITCODE -ne 0){throw '客户端绑定用例构建失败'}
Get-ChildItem -LiteralPath (Join-Path $launcherRoot 'out/player') -File -Filter 'Dfo95.*'|Copy-Item -Destination $fixtureOutput
Copy-Item -LiteralPath (Join-Path $launcherRoot 'out/player/launcher-news.json') -Destination $fixtureOutput
Copy-Item -LiteralPath (Join-Path $launcherRoot 'out/player/launcher-settings.json') -Destination $fixtureOutput
$fixtureRoot=Join-Path $launcherRoot ('out/bindings/'+[guid]::NewGuid().ToString('N'))
if($ReadOnlyClientDirectory){& (Join-Path $fixtureOutput 'ClientBinding.exe') $fixtureRoot $ReadOnlyClientDirectory}
else{& (Join-Path $fixtureOutput 'ClientBinding.exe') $fixtureRoot}
if($LASTEXITCODE -ne 0){throw '客户端绑定验证失败'}
