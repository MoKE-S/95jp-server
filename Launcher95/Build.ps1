[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'out'))
$ErrorActionPreference = 'Stop'
$playerOutput = Join-Path $OutputDirectory 'player'
foreach ($project in @('Dfo95.Launcher.Host', 'Dfo95.Launcher')) {
    & dotnet publish (Join-Path $PSScriptRoot "src/$project/$project.csproj") -c Release -o $playerOutput --nologo -m:1
    if ($LASTEXITCODE -ne 0) { throw "构建失败：$project" }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination $playerOutput
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'SOURCE-NOTICE.md') -Destination $playerOutput
Copy-Item -Path (Join-Path $PSScriptRoot 'examples/*.example.json') -Destination $playerOutput
Write-Output "构建完成：$playerOutput；请按 README 准备实际部署配置。"
