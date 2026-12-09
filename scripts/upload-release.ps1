<#
.SYNOPSIS
  把 dist/ 产物挂载到 GitHub Release（按 Directory.Build.props 版本号建 tag）。

.DESCRIPTION
  鉴权复用本机 git 凭据管理器里的 GitHub 令牌，不落盘、不打印；脚本不含任何密钥。
  前提：先跑 scripts/build-release.ps1 生成 dist/ 归档与清单。

.EXAMPLE
  pwsh scripts/upload-release.ps1
#>
[CmdletBinding()]
param(
    [switch]$Draft,
    [switch]$Prerelease
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root "dist"

$props = Get-Content (Join-Path $root "Directory.Build.props") -Raw
if ($props -match "<Version>([^<]+)</Version>") { $version = $Matches[1] } else { $version = "0.0.0" }

$owner = "xxi546379-lang"
$repo  = "tongtu"

$cred = "protocol=https`nhost=github.com`n" | git credential fill 2>$null
$token = (($cred -split "`n") | Where-Object { $_ -like 'password=*' }) -replace 'password=',''
if (-not $token) { throw "未取到 git 凭据" }
$headers = @{ Authorization = "Bearer $token"; Accept = "application/vnd.github+json" }

$manifestPath = Join-Path $dist "release-manifest.json"
$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json

$body = @'
## 方案 A：分 RID 精简包（推荐）

按平台下载对应归档，只含本平台本体 + 默认配置，无打包脚本、无调试符号。

| 归档 | 平台 / 架构 | 形态 | 验证状态 |
|---|---|---|---|
| `tongtu-VER-win-x64.zip` | Windows x64 | 界面版 + CLI + 常驻版 | 已实测 |
| `tongtu-cli-VER-win-x86.zip` | Windows x86（WOW64） | CLI | 已实测 |
| `tongtu-cli-VER-win-arm64.zip` | Windows ARM64 | CLI | 仅编译，未真机验证 |
| `tongtu-cli-VER-linux-x64.tar.gz` | Linux x64（glibc） | CLI | 已实测 |
| `tongtu-cli-VER-linux-arm64.tar.gz` | Linux ARM64（glibc） | CLI | 历史轮次通过，本轮格式核验 |
| `tongtu-cli-VER-linux-musl-x64.tar.gz` | Alpine x64（musl） | CLI | 历史轮次通过，本轮格式核验 |
| `tongtu-cli-VER-linux-musl-arm64.tar.gz` | Alpine ARM64（musl） | CLI | 历史轮次通过，本轮格式核验 |
| `tongtu-cli-VER-osx-x64.tar.gz` | macOS Intel | CLI | 仅编译，未真机验证 |
| `tongtu-cli-VER-osx-arm64.tar.gz` | macOS Apple Silicon | CLI | 仅编译，未真机验证 |

## 方案 B：通用包

`tongtu-VER-universal.zip`：Windows 三形态 + 全部跨 RID CLI 载荷（`runtimes/<RID>/`）。本机稳定运行达到阈值后，自动清理其他架构载荷，只保留本机本体。

## 校验和

- `SHA256SUMS.txt`：全部归档的 SHA256 清单（`sha256sum -c` / `Get-FileHash` 比对）。
- `release-manifest.json`：机器可读清单（方案、RID、形态、状态、大小、SHA256）。

> 状态口径：**已实测**＝本轮在对应环境跑通自检与服务冒烟；**历史**＝过往轮次真机/模拟通过，本轮仅编译与二进制格式核验；**仅编译**＝尚未在目标系统运行。
'@
$body = $body.Replace("VER", $version)

$payload = @{
    tag_name   = "v$version"
    name       = "Tongtu $version"
    body       = $body
    draft      = [bool]$Draft
    prerelease = [bool]$Prerelease
} | ConvertTo-Json -Depth 5

Write-Host "[1/2] 创建 Release v$version"
$release = Invoke-RestMethod -Uri "https://api.github.com/repos/$owner/$repo/releases" -Headers $headers -Method Post -Body $payload -ContentType "application/json"
$releaseId = $release.id
Write-Host "Release id=$releaseId  url=$($release.html_url)"

$assets = Get-ChildItem $dist -File | Where-Object {
    $_.Name -match '\.(zip|tar\.gz)$' -or $_.Name -in @("SHA256SUMS.txt", "release-manifest.json")
}

Write-Host "[2/2] 上传 $($assets.Count) 个附件"
foreach ($a in $assets) {
    Write-Host "  -> $($a.Name) ($([math]::Round($a.Length/1MB,1)) MB)"
    $uri = "https://uploads.github.com/repos/$owner/$repo/releases/$releaseId/assets?name=$([uri]::EscapeDataString($a.Name))"
    $ctype = if ($a.Extension -eq ".gz") { "application/gzip" }
             elseif ($a.Extension -eq ".zip") { "application/zip" }
             elseif ($a.Name -eq "release-manifest.json") { "application/json" }
             else { "text/plain" }
    Invoke-RestMethod -Uri $uri -Headers $headers -Method Post -InFile $a.FullName -ContentType $ctype -TimeoutSec 600 | Out-Null
}

Write-Host "完成：$($release.html_url)"
