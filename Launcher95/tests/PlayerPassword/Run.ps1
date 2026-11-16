$ErrorActionPreference = 'Stop'
$launcherRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
& (Join-Path $launcherRoot 'Build.ps1')
$passwordOutput = Join-Path $launcherRoot 'out/player-password'
& dotnet publish (Join-Path $PSScriptRoot 'PlayerPassword.csproj') -c Release -o $passwordOutput --nologo -m:1
if ($LASTEXITCODE -ne 0) { throw '玩家改密验证构建失败' }
Get-ChildItem -LiteralPath (Join-Path $launcherRoot 'out/player') -File -Filter 'Dfo95.*' | Copy-Item -Destination $passwordOutput
$fixtureRoot = Join-Path $launcherRoot ('out/password-fixtures/' + [guid]::NewGuid().ToString('N'))
& (Join-Path $passwordOutput 'PlayerPassword.exe') $fixtureRoot
if ($LASTEXITCODE -ne 0) { throw '玩家改密验证失败' }
