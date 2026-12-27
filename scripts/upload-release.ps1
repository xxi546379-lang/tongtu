<#
.SYNOPSIS
  把 dist/ 产物挂载到 GitHub Release（按 Directory.Build.props 版本号建 tag）。

.DESCRIPTION
  鉴权复用本机 git 凭据管理器里的 GitHub 令牌，不落盘、不打印；脚本不含任何密钥。
  前提：先跑 scripts/build-release.ps1 生成 dist/ 归档与清单。
  同一 tag 已存在时：先清空旧附件，再上传新产物（避免旧包与新包并存）。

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
$tag   = "v$version"

$cred = "protocol=https`nhost=github.com`n" | git credential fill 2>$null
$token = (($cred -split "`n") | Where-Object { $_ -like 'password=*' }) -replace 'password=',''
if (-not $token) { throw "未取到 git 凭据" }
$headers = @{ Authorization = "Bearer $token"; Accept = "application/vnd.github+json" }

$body = @'
## 方案 A：分 RID 精简包（推荐）

按平台下载对应归档，只含本平台本体 + 默认配置，无打包脚本、无调试符号。

| 归档 | 平台 / 架构 | 形态 | 验证状态 |
|---|---|---|---|
| `tongtu-VER-win-x64.zip` | Windows x64 | 界面版 + CLI + 常驻版 | 已实测 |
| `tongtu-cli-VER-win-x86.zip` | Windows x86（WOW64） | CLI | 已实测 |
| `tongtu-cli-VER-win-arm64.zip` | Windows ARM64 | CLI | 已实测（CI 原生 ARM64 runner） |
| `tongtu-cli-VER-linux-x64.tar.gz` | Linux x64（glibc） | CLI | 已实测 |
| `tongtu-cli-VER-linux-arm64.tar.gz` | Linux ARM64（glibc） | CLI | 已实测（CI 原生 ARM64 runner） |
| `tongtu-cli-VER-linux-musl-x64.tar.gz` | Alpine x64（musl） | CLI | 已实测（runtime-deps Alpine 容器） |
| `tongtu-cli-VER-linux-musl-arm64.tar.gz` | Alpine ARM64（musl） | CLI | 历史轮次通过，本轮格式核验 |
| `tongtu-cli-VER-osx-x64.tar.gz` | macOS Intel | CLI | 已实测（CI 原生 Intel runner） |
| `tongtu-cli-VER-osx-arm64.tar.gz` | macOS Apple Silicon | CLI | 已实测（CI Apple Silicon runner） |

## 方案 B：通用包（已验证 / 未验证）

- **已验证通用包** `tongtu-VER-universal-verified.zip`：Windows 三形态 + 已验证/历史 RID 载荷（`win-x86`、`win-arm64`、`linux-x64`、`linux-arm64`、`linux-musl-x64`、`linux-musl-arm64`、`osx-x64`、`osx-arm64`）。本机稳定运行达标后自动清理其他架构载荷。
- **未验证通用包**：本轮所有 RID 均已实测或历史通过，不产出未验证包；后续新增未实测架构时再随版本生成。

## 自行复刻

克隆仓库后按 README「复刻源码并自行打包」：`dotnet restore` → `dotnet build` → `dotnet test` → `pwsh scripts/build-release.ps1`，即可在本机复出方案 A 全部精简包与方案 B 通用包（未验证包仅在存在未实测 RID 时产出）。

## 校验和

- `SHA256SUMS.txt`：全部归档的 SHA256 清单（`sha256sum -c` / `Get-FileHash` 比对）。
- `release-manifest.json`：机器可读清单（方案、RID、形态、状态、大小、SHA256）。

## 许可声明

各归档根目录（通用包各 `runtimes/<RID>/` 载荷目录）随附 `LICENSE`（MIT）与 `THIRD-PARTY-NOTICES.txt`（Avalonia / Yarp / DnsClient / SkiaSharp / HarfBuzzSharp / .NET 运行时许可清单）。

> 状态口径：**已实测**＝本轮在对应环境跑通自检与服务冒烟；**历史**＝过往轮次真机/模拟通过，本轮仅编译与二进制格式核验；**仅编译**＝尚未在目标系统运行。
'@
$body = $body.Replace("VER", $version)

# 1. 复用已有 Release 或新建；旧 Release 整体删除后重建（令牌不支持单独删附件）
$existing = $null
try { $existing = Invoke-RestMethod -Uri "https://api.github.com/repos/$owner/$repo/releases/tags/$tag" -Headers $headers -Method Get } catch { }
if ($existing) {
    Write-Host "删除旧 Release id=$($existing.id)"
    Invoke-RestMethod -Uri "https://api.github.com/repos/$owner/$repo/releases/$($existing.id)" -Headers $headers -Method Delete | Out-Null
    Start-Sleep -Seconds 2
}
$payload = @{
    tag_name   = $tag
    name       = "Tongtu $version"
    body       = $body
    # 先建成草稿：附件逐个传完再转公开。曾经因为第 8 个附件被断流中断，
    # 脚本直接中止而 Release 已经公开可见，附件停在 7/12；草稿态下同样的失败
    # 对外不可见，重跑一次即可覆盖。
    draft      = $true
    prerelease = [bool]$Prerelease
} | ConvertTo-Json -Depth 5
Write-Host "[1/3] 创建草稿 Release $tag"
$release = Invoke-RestMethod -Uri "https://api.github.com/repos/$owner/$repo/releases" -Headers $headers -Method Post -Body $payload -ContentType "application/json"
$releaseId = $release.id

# 2. 上传附件
$assets = Get-ChildItem $dist -File | Where-Object {
    $_.Name -match '\.(zip|tar\.gz)$' -or $_.Name -in @("SHA256SUMS.txt", "release-manifest.json")
}
Write-Host "[2/3] 上传 $($assets.Count) 个附件"
$failed = @()
foreach ($a in $assets) {
    $uri = "https://uploads.github.com/repos/$owner/$repo/releases/$releaseId/assets?name=$([uri]::EscapeDataString($a.Name))"
    $ctype = if ($a.Extension -eq ".gz") { "application/gzip" }
             elseif ($a.Extension -eq ".zip") { "application/zip" }
             elseif ($a.Name -eq "release-manifest.json") { "application/json" }
             else { "text/plain" }

    # 单件重试：大文件（通用包 467 MB）在国内链路上一次传完的概率不高，
    # 断流属于常态而非异常；每件最多 4 次、退避 5/15/30 秒。
    $ok = $false
    for ($attempt = 1; $attempt -le 4 -and -not $ok; $attempt++) {
        try {
            Write-Host "  -> $($a.Name) ($([math]::Round($a.Length/1MB,1)) MB) 第 $attempt 次"
            Invoke-RestMethod -Uri $uri -Headers $headers -Method Post -InFile $a.FullName -ContentType $ctype -TimeoutSec 3600 | Out-Null
            $ok = $true
        }
        catch {
            Write-Host "     失败：$($_.Exception.Message)"
            if ($attempt -lt 4) { Start-Sleep -Seconds (5 * $attempt * $attempt) }
        }
    }

    if (-not $ok) { $failed += $a.Name }
}

if ($failed.Count -gt 0) {
    # 关键：不转公开，避免外部看到一个附件不全的 Release。草稿会留在仓库里，
    # 修好网络后重跑本脚本即可（脚本会先删掉同名草稿再重建）。
    Write-Host "上传未完成：$($failed -join ', ')"
    Write-Host "Release 保持草稿态（$($release.html_url)），未对外公开；重跑本脚本重试。"
    exit 2
}

# 3. 附件齐了再转公开，并同步说明正文
Write-Host "[3/3] 附件齐全，转为公开"
$patch = @{ body = $body; draft = [bool]$Draft } | ConvertTo-Json -Depth 5
Invoke-RestMethod -Uri "https://api.github.com/repos/$owner/$repo/releases/$releaseId" -Headers $headers -Method Patch -Body $patch -ContentType "application/json" | Out-Null

$release = Invoke-RestMethod -Uri "https://api.github.com/repos/$owner/$repo/releases/$releaseId" -Headers $headers
Write-Host "完成：$($release.html_url)"
