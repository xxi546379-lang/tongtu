<#
.SYNOPSIS
  发布构建：编译各 RID、组装两套打包方案、生成校验和与清单。

.DESCRIPTION
  方案 A（分 RID 精简包）：按平台一份归档，只含对应本体 + 默认配置，无脚本/调试符号。
  方案 B（通用包）：拆「已验证」「未验证」两个包；已验证包含 Windows 三形态 + 已验证/历史 RID 载荷，未验证包仅含仅编译通过的 RID 载荷。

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
$licenseFile = Join-Path $root "LICENSE"
$noticesFile = Join-Path $root "THIRD-PARTY-NOTICES.txt"

function Copy-LegalDocs([string]$dir) {
    Copy-Item $licenseFile $dir
    Copy-Item $noticesFile $dir
}

if (-not $Version) {
    $props = Get-Content (Join-Path $root "Directory.Build.props") -Raw
    if ($props -match "<Version>([^<]+)</Version>") { $Version = $Matches[1] } else { $Version = "0.0.0" }
}

$publishCommon = @(
    "-c", "Release", "--self-contained", "true",
    "-p:PublishSingleFile=true", "-p:EnableCompressionInSingleFile=true",
    "-p:DebugType=none", "-p:DebugSymbols=false", "--nologo", "-v", "q"
)

# 状态口径：verified = 本轮 CI 原生 runner / 实机跑通；historical = 历史轮次真机/模拟通过，本轮仅编译+格式核验；unverified = 仅编译通过。
$ridStatus = [ordered]@{
    "win-x64"          = "verified"
    "win-x86"          = "verified"
    "win-arm64"        = "verified"
    "linux-x64"        = "verified"
    "linux-arm64"      = "verified"
    "linux-musl-x64"   = "verified"
    "linux-musl-arm64" = "historical"
    "osx-x64"          = "verified"
    "osx-arm64"        = "verified"
}

if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
if (Test-Path $pkgDir)  { Remove-Item -Recurse -Force $pkgDir }
Get-ChildItem $outDir -File -ErrorAction SilentlyContinue | Where-Object {
    $_.Name -match '\.(zip|tar\.gz)$' -or $_.Name -in @("SHA256SUMS.txt", "release-manifest.json")
} | Remove-Item -Force
New-Item -ItemType Directory -Force -Path $staging, $outDir, $pkgDir | Out-Null

function Publish-Cli([string]$rid) {
    $dest = Join-Path $staging $rid
    Write-Host "[publish] CLI $rid"
    dotnet publish $projCli -r $rid @publishCommon -o $dest
    if ($LASTEXITCODE -ne 0) { throw "CLI $rid 发布失败" }
    Copy-LegalDocs $dest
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
Copy-LegalDocs $winX64Stage
$zipWinX64 = "tongtu-$Version-win-x64.zip"
Compress-Archive -Path (Join-Path $winX64Stage "*") -DestinationPath (Join-Path $outDir $zipWinX64) -CompressionLevel Optimal
Add-Archive $zipWinX64 "A" "win-x64" "windows 桌面/CLI/常驻"

# Windows 其余架构：仅 CLI
foreach ($rid in @("win-x86", "win-arm64")) {
    $stage = Join-Path $pkgDir $rid
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item (Join-Path $staging "$rid\Tongtu.Cli.exe") $stage
    Copy-Item (Join-Path $staging "$rid\appsettings.json") $stage
    Copy-LegalDocs $stage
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
    Copy-LegalDocs $stage
    $tgz = "tongtu-cli-$Version-$rid.tar.gz"
    tar -C $stage -czf (Join-Path $outDir $tgz) .
    Add-Archive $tgz "A" $rid "CLI"
}

# 4. 方案 B：通用包（已验证 / 未验证 两个）
# 已验证包：本轮实机跑通 + 历史轮次真机/模拟通过的 RID 载荷；未验证包：仅编译通过的 RID 载荷，不保证可运行。
# 本轮无未验证 RID 时，跳过未验证包（不产出空归档）。
$verifiedRuntimeRids   = @("win-x86", "win-arm64", "linux-x64", "linux-arm64", "linux-musl-x64", "linux-musl-arm64", "osx-x64", "osx-arm64")
$unverifiedRuntimeRids  = @()

function Add-RuntimePayload([string]$baseDir, [string]$rid) {
    $runtDir = Join-Path $baseDir "runtimes\$rid"
    New-Item -ItemType Directory -Force -Path $runtDir | Out-Null
    $exeName = if ($rid.StartsWith("win")) { "Tongtu.Cli.exe" } else { "Tongtu.Cli" }
    Copy-Item (Join-Path $staging "$rid\$exeName") $runtDir
    Copy-Item (Join-Path $staging "$rid\appsettings.json") $runtDir
    Copy-LegalDocs $runtDir
}

# 4.1 已验证通用包
$verified = Join-Path $pkgDir "universal-verified"
New-Item -ItemType Directory -Force -Path $verified | Out-Null
Copy-Item (Join-Path $staging "win-x64\gui\Tongtu.exe") $verified
Copy-Item (Join-Path $staging "win-x64\Tongtu.Cli.exe") $verified
Copy-Item (Join-Path $staging "win-x64\resident\Tongtu.Resident.exe") $verified
Copy-Item (Join-Path $staging "win-x64\appsettings.json") $verified
Copy-LegalDocs $verified
foreach ($rid in $verifiedRuntimeRids) { Add-RuntimePayload $verified $rid }

$verifiedManifest = [ordered]@{
    package       = "tongtu-universal-verified"
    version       = $Version
    builtAt       = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
    winRuntimes   = @("win-x64")
    otherRuntimes = $verifiedRuntimeRids
    runtimeStatus = $ridStatus
    note          = "已验证/历史轮次通过的 RID；本机稳定运行达标后自动清理其他架构载荷。"
}
$verifiedManifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $verified "bundle-manifest.json") -Encoding UTF8

$zipVerified = "tongtu-$Version-universal-verified.zip"
Compress-Archive -Path (Join-Path $verified "*") -DestinationPath (Join-Path $outDir $zipVerified) -CompressionLevel Optimal
Add-Archive $zipVerified "B" "win-x64" "已验证通用包（Windows 三形态 + 已验证/历史 RID CLI 载荷）"

# 4.2 未验证通用包（仅跨 RID 载荷，无 Windows 本体；无未验证 RID 时跳过）
if ($unverifiedRuntimeRids.Count -gt 0) {
    $unverified = Join-Path $pkgDir "universal-unverified"
    New-Item -ItemType Directory -Force -Path $unverified | Out-Null
    foreach ($rid in $unverifiedRuntimeRids) { Add-RuntimePayload $unverified $rid }

    $unverifiedManifest = [ordered]@{
        package       = "tongtu-universal-unverified"
        version       = $Version
        builtAt       = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
        otherRuntimes = $unverifiedRuntimeRids
        runtimeStatus = $ridStatus
        note          = "仅编译通过、未在目标系统真机运行，不保证可运行；仅供对应平台用户自测。"
    }
    $unverifiedManifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $unverified "bundle-manifest.json") -Encoding UTF8

    $zipUnverified = "tongtu-cli-$Version-unverified-runtimes.zip"
    Compress-Archive -Path (Join-Path $unverified "*") -DestinationPath (Join-Path $outDir $zipUnverified) -CompressionLevel Optimal
    Add-Archive $zipUnverified "B" "win-arm64" "未验证通用包（仅未真机验证 RID 的 CLI 载荷）"
}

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
