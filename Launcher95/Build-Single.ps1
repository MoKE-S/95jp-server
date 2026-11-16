[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'out/single'), [string]$DeploymentDirectory)
$ErrorActionPreference = 'Stop'
$singlePayload = Join-Path $OutputDirectory 'payload'
foreach ($project in @('Dfo95.Launcher.Host','Dfo95.Launcher')) {
    & dotnet publish (Join-Path $PSScriptRoot "src/$project/$project.csproj") -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $singlePayload --nologo -m:1
    if ($LASTEXITCODE -ne 0) { throw "单程序内核构建失败：$project" }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination $singlePayload
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'SOURCE-NOTICE.md') -Destination $singlePayload
$singleRuntime = Get-Content -LiteralPath (Join-Path $singlePayload 'Dfo95.Launcher.runtimeconfig.json') -Raw | ConvertFrom-Json
$singleAssets = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'src/Dfo95.Launcher/obj/project.assets.json') -Raw | ConvertFrom-Json
foreach ($framework in $singleRuntime.runtimeOptions.includedFrameworks) {
    $packName = $framework.name.ToLowerInvariant() + '.runtime.win-x64'
    $packRoot = $null
    foreach ($packageRoot in $singleAssets.packageFolders.PSObject.Properties.Name) {
        $possible = Join-Path $packageRoot "$packName/$($framework.version)"
        if (Test-Path -LiteralPath $possible) { $packRoot = $possible; break }
    }
    if (-not $packRoot) { throw "找不到实际运行时许可：$packName $($framework.version)" }
    $noticeTarget = Join-Path $singlePayload "licenses/$($framework.name)-$($framework.version)"
    New-Item -ItemType Directory -Path $noticeTarget -Force | Out-Null
    Get-ChildItem -LiteralPath $packRoot -File | Where-Object { $_.Name -match 'LICENSE|THIRD-PARTY' } | Copy-Item -Destination $noticeTarget
}
if ($DeploymentDirectory) {
    foreach ($name in @('launcher-settings.json','workspace-policy.json')) {
        Copy-Item -LiteralPath (Join-Path $DeploymentDirectory $name) -Destination $singlePayload
    }
}
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$singleArchive = Join-Path $OutputDirectory 'payload.zip'
if (Test-Path -LiteralPath $singleArchive) { Remove-Item -LiteralPath $singleArchive }
$zipOutput = [IO.Compression.ZipFile]::Open($singleArchive,[IO.Compression.ZipArchiveMode]::Create)
try {
    Get-ChildItem -LiteralPath $singlePayload -File -Recurse | Where-Object { $_.Extension -ne '.pdb' -and $_.Name -ne 'launcher-user.json' } | ForEach-Object {
        $memberName = [IO.Path]::GetRelativePath($singlePayload,$_.FullName).Replace('\','/')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zipOutput,$_.FullName,$memberName,[IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally { $zipOutput.Dispose() }
$singleHash = (Get-FileHash -LiteralPath $singleArchive -Algorithm SHA256).Hash.ToLowerInvariant()
$identitySource = Join-Path $OutputDirectory 'PackageIdentity.cs'
[IO.File]::WriteAllText($identitySource,('static class PackageIdentity { public const string Hash = "' + $singleHash + '"; }'),[Text.UTF8Encoding]::new($false))
$singleExe = Join-Path $OutputDirectory '魔界大战95登录器.exe'
$frameworkRoot = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
& (Join-Path $frameworkRoot 'csc.exe') /nologo /target:winexe /platform:x64 /optimize+ "/out:$singleExe" "/win32icon:$(Join-Path $PSScriptRoot 'src/Dfo95.Launcher/Assets/app.ico')" "/reference:$(Join-Path $frameworkRoot 'System.IO.Compression.dll')" "/reference:$(Join-Path $frameworkRoot 'System.IO.Compression.FileSystem.dll')" /reference:System.Windows.Forms.dll "/resource:$singleArchive,LauncherPayload.zip" (Join-Path $PSScriptRoot 'Bootstrap/Program.cs') $identitySource
if ($LASTEXITCODE -ne 0) { throw '单EXE封装失败' }
Write-Output "单程序已生成：$singleExe；缓存身份：$singleHash"
