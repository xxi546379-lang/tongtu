<#
.SYNOPSIS
  发布构建：编译各 RID、组装两套打包方案、生成校验和与清单。

.DESCRIPTION
  方案 A（分 RID 精简包）：按平台一份归档，只含对应本体 + 默认配置，无脚本/调试符号。
  方案 B（通用包）：单包含 Windows 三形态 + 全部跨 RID CLI 载荷，本机运行达标后自动瘦身。

  产物全部落在 dist/，不进源码树。重新打包直接运行本脚本即可。

.PARAMETER Version
  发布版本号（默认读取 Directory.Build.props 的 Version）。

.PARAMETER KeepStaging
  保留中间编译目录 dist/staging，便于排查。

.EXAMPLE
  pwsh scripts/build-release.ps1
#>
[CmdletBinding()]
param(
    [string]$Version,
    [switch]$KeepStaging
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$staging = Join-Path $root "dist\staging"
$outDir  = Join-Path $root "dist"
$pkgDir  = Join-Path $outDir "pkg"

$projCli    = Join-Path $root "src\Tongtu.Cli\Tongtu.Cli.csproj"
$projApp    = Join-Path $root "src\Tongtu.App\Tongtu.App.csproj"
$projRes    = Join-Path $root "src\Tongtu.Resident\Tongtu.Resident.csproj"

if (-not $Version) {
    $props = Get-Content (Join-Path $root "Directory.Build.props") -Raw
    if ($props -match "<Version>([^<]+)</Version>") { $Version = $Matches[1] } else { $Version = "0.0.0" }
}

$publishCommon = @(
    "-c", "Release", "--self-contained", "true",
    "-p:PublishSingleFile=true", "-p:EnableCompressionInSingleFile=true",
    "-p:DebugType=none", "-p:DebugSymbols=false", "--nologo", "-v", "q"
)

# 状态口径：verified = 本轮实机跑通；historical = 历史轮次真机/模拟通过，本轮仅编译+格式核验；unverified = 仅编译通过。
$ridStatus = [ordered]@{
    "win-x64"        = "verified"
    "win-x86"        = "verified"
    "linux-x64"      = "verified"
    "linux-arm64"    = "historical"
    "linux-musl-x64" = "historical"
    "linux-musl-arm64" = "historical"
    "win-arm64"      = "unverified"
    "osx-x64"        = "unverified"
    "osx-arm64"      = "unverified"
}

if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
if (Test-Path $pkgDir)  { Remove-Item -Recurse -Force $pkgDir }
New-Item -ItemType Directory -Force -Path $staging, $outDir, $pkgDir | Out-Null

function Publish-Cli([string]$rid) {
    $dest = Join-Path $staging $rid
    Write-Host "[publish] CLI $rid"
    dotnet publish $projCli -r $rid @publishCommon -o $dest
    if ($LASTEXITCODE -ne 0) { throw "CLI $rid 发布失败" }
}

# 1. 各 RID CLI
$cliRids = @("win-x64", "win-x86", "win-arm64", "linux-x64", "linux-arm64", "linux-musl-x64", "linux-musl-arm64", "osx-x64", "osx-arm64")
foreach ($rid in $cliRids) { Publish-Cli $rid }

# 2. Windows 三形态（仅 win-x64）
Write-Host "[publish] GUI win-x64"
dotnet publish $projApp -r win-x64 @publishCommon -o (Join-Path $staging "win-x64\gui")
if ($LASTEXITCODE -ne 0) { throw "GUI 发布失败" }
Write-Host "[publish] Resident win-x64"
dotnet publish $projRes -r win-x64 @publishCommon -o (Join-Path $staging "win-x64\resident")
if ($LASTEXITCODE -ne 0) { throw "Resident 发布失败" }

# 3. 方案 A：分 RID 精简包
$archives = New-Object System.Collections.Generic.List[object]

function Add-Archive([string]$file, [string]$scheme, [string]$rid, [string]$kind, [string]$sourceDir) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $outDir $file) -Algorithm SHA256).Hash.ToLower()
    $size = (Get-Item -LiteralPath (Join-Path $outDir $file)).Length
    $archives.Add([ordered]@{
        file   = $file
        scheme = $scheme
        rid    = $rid
        kind   = $kind
        status = $ridStatus[$rid]
        size   = $size
        sha256 = $hash
    }) | Out-Null
}

# win-x64：GUI + CLI + Resident 同包
$winX64Stage = Join-Path $pkgDir "win-x64"
New-Item -ItemType Directory -Force -Path $winX64Stage | Out-Null
Copy-Item (Join-Path $staging "win-x64\gui\Tongtu.exe") $winX64Stage
Copy-Item (Join-Path $staging "win-x64\Tongtu.Cli.exe") $winX64Stage
Copy-Item (Join-Path $staging "win-x64\resident\Tongtu.Resident.exe") $winX64Stage
Copy-Item (Join-Path $staging "win-x64\appsettings.json") $winX64Stage
$zipWinX64 = "tongtu-$Version-win-x64.zip"
Compress-Archive -Path (Join-Path $winX64Stage "*") -DestinationPath (Join-Path $outDir $zipWinX64) -CompressionLevel Optimal
Add-Archive $zipWinX64 "A" "win-x64" "windows 桌面/CLI/常驻"

# Windows 其余架构：仅 CLI
foreach ($rid in @("win-x86", "win-arm64")) {
    $stage = Join-Path $pkgDir $rid
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item (Join-Path $staging "$rid\Tongtu.Cli.exe") $stage
    Copy-Item (Join-Path $staging "$rid\appsettings.json") $stage
    $zip = "tongtu-cli-$Version-$rid.zip"
    Compress-Archive -Path (Join-Path $stage "*") -DestinationPath (Join-Path $outDir $zip) -CompressionLevel Optimal
    Add-Archive $zip "A" $rid "CLI"
}

# Unix：tar.gz 单文件 CLI + 配置
foreach ($rid in @("linux-x64", "linux-arm64", "linux-musl-x64", "linux-musl-arm64", "osx-x64", "osx-arm64")) {
    $stage = Join-Path $pkgDir $rid
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item (Join-Path $staging "$rid\Tongtu.Cli") $stage
    Copy-Item (Join-Path $staging "$rid\appsettings.json") $stage
    $tgz = "tongtu-cli-$Version-$rid.tar.gz"
    tar -C $stage -czf (Join-Path $outDir $tgz) .
    Add-Archive $tgz "A" $rid "CLI"
}

# 4. 方案 B：通用包
$universal = Join-Path $pkgDir "universal"
New-Item -ItemType Directory -Force -Path $universal | Out-Null
Copy-Item (Join-Path $staging "win-x64\gui\Tongtu.exe") $universal
Copy-Item (Join-Path $staging "win-x64\Tongtu.Cli.exe") $universal
Copy-Item (Join-Path $staging "win-x64\resident\Tongtu.Resident.exe") $universal
Copy-Item (Join-Path $staging "win-x64\appsettings.json") $universal

$crossRids = @("linux-x64", "linux-arm64", "linux-musl-x64", "linux-musl-arm64", "osx-x64", "osx-arm64")
foreach ($rid in $crossRids) {
    $runtDir = Join-Path $universal "runtimes\$rid"
    New-Item -ItemType Directory -Force -Path $runtDir | Out-Null
    Copy-Item (Join-Path $staging "$rid\Tongtu.Cli") $runtDir
    Copy-Item (Join-Path $staging "$rid\appsettings.json") $runtDir
}

$manifest = [ordered]@{
    package       = "tongtu-universal"
    version       = $Version
    builtAt       = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
    winRuntimes   = @("win-x64")
    otherRuntimes = $crossRids
    runtimeStatus = $ridStatus
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $universal "bundle-manifest.json") -Encoding UTF8

$zipUniversal = "tongtu-$Version-universal.zip"
Compress-Archive -Path (Join-Path $universal "*") -DestinationPath (Join-Path $outDir $zipUniversal) -CompressionLevel Optimal
Add-Archive $zipUniversal "B" "win-x64" "通用包（Windows 三形态 + 跨 RID CLI 载荷）"

# 5. 校验和清单
$sumsPath = Join-Path $outDir "SHA256SUMS.txt"
$lines = foreach ($a in $archives) { "{0}  {1}" -f $a.sha256, $a.file }
$lines | Set-Content -LiteralPath $sumsPath -Encoding ASCII

# 6. 发布清单（供 Release 说明与更新脚本读取）
$releaseManifest = [ordered]@{
    version   = $Version
    builtAt   = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
    artifacts = $archives
}
$releaseManifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $outDir "release-manifest.json") -Encoding UTF8

if (-not $KeepStaging) { Remove-Item -Recurse -Force $staging }

Write-Host ""
Write-Host "完成：产物在 $outDir"
$archives | ForEach-Object { "{0,-42} {1,8:N1} MB  [{2}]" -f $_.file, ($_.size / 1MB), $_.status }
