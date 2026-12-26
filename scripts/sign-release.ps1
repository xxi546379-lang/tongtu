<#
.SYNOPSIS
  给发布产物做 Authenticode 代码签名。

.DESCRIPTION
  项目自身不携带签名证书：证书属私钥资产，不能进仓库。本脚本把签名流程固化下来，
  拿到证书后一条命令即可签完并逐文件验签。

  未提供证书时不会「假装签过」：脚本以退出码 2 直接失败，并说明缺什么。

.PARAMETER PfxPath
  .pfx 证书路径。

.PARAMETER Password
  证书密码（SecureString 或明文；明文仅在本机命令行传参，不落盘）。

.PARAMETER Path
  要签名的目录或文件，默认 dist/。

.NOTES
  没有证书时可用自签证书验证脚本可用性（见 -SelfTest）。

.EXAMPLE
  pwsh scripts/sign-release.ps1 -PfxPath D:\cert\tongtu.pfx -Password (Read-Host -AsSecureString)

.EXAMPLE
  pwsh scripts/sign-release.ps1 -SelfTest
#>
[CmdletBinding(DefaultParameterSetName = "Pfx")]
param(
    [Parameter(ParameterSetName = "Pfx", Mandatory = $true, Position = 0)]
    [string]$PfxPath,

    [Parameter(ParameterSetName = "Pfx")]
    [System.Security.SecureString]$Password,

    [Parameter(ParameterSetName = "Pfx")]
    [string]$TimestampUrl = "http://timestamp.digicert.com",

    [Parameter(ParameterSetName = "SelfTest", Mandatory = $true)]
    [switch]$SelfTest,

    [string]$Path
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if (-not $Path) { $Path = Join-Path $root "dist" }

# 只签真正需要签的：可执行文件与安装包。dll/json/txt 不在 Authenticode 的信任链上，
# 签了也不会被 SmartScreen 认，纯属给发布包增重。
$extensions = @(".exe", ".dll", ".msi", ".msix")

function Get-TargetFiles([string]$target) {
    if (Test-Path -LiteralPath $target -PathType Leaf) { return @(Get-Item -LiteralPath $target) }
    if (-not (Test-Path -LiteralPath $target -PathType Container)) {
        throw "路径不存在：$target"
    }
    return @(Get-ChildItem -LiteralPath $target -Recurse -File |
        Where-Object { $extensions -contains $_.Extension.ToLowerInvariant() })
}

function Invoke-Sign([System.Security.Cryptography.X509Certificates.X509Certificate2]$cert, [switch]$AllowUntrusted) {
    $files = Get-TargetFiles $Path
    if ($files.Count -eq 0) {
        throw "没有找到可签名的文件（$Path）"
    }

    Write-Host "待签名文件：$($files.Count) 个"
    $failed = @()
    foreach ($file in $files) {
        try {
            $result = Set-AuthenticodeSignature -LiteralPath $file.FullName -Certificate $cert `
                -TimestampServer $TimestampUrl -HashAlgorithm SHA256 -ErrorAction Stop
            if ($result.Status -ne "Valid") {
                # 自签时 Set 阶段同样报链不受信，但签名本身已写入，交给复验环节判
                if ($AllowUntrusted -and $result.SignerCertificate -and
                    $result.SignerCertificate.Thumbprint -eq $cert.Thumbprint) {
                    Write-Host "  [已签·自签] $($file.Name)"
                }
                else {
                    $failed += "$($file.Name): $($result.Status) $($result.StatusMessage)"
                    Write-Host "  [失败] $($file.Name) -> $($result.Status)"
                }
            }
            else {
                Write-Host "  [已签] $($file.Name)"
            }
        }
        catch {
            $failed += "$($file.Name): $($_.Exception.Message)"
            Write-Host "  [异常] $($file.Name) -> $($_.Exception.Message)"
        }
    }

    # 签完必须逐文件复验：Set-AuthenticodeSignature 成功不等于验签通过
    # （证书链不可信、时间戳失败都会在 Get-AuthenticodeSignature 里才现形）
    $invalid = @()
    foreach ($file in $files) {
        $check = Get-AuthenticodeSignature -LiteralPath $file.FullName
        if ($check.Status -eq "Valid") { continue }

        # 自签自测：签名确实写进去了、签名者证书就是这张，只是根不被信任——
        # 这正是自签的预期结果，不能当作「脚本坏了」。
        if ($AllowUntrusted -and $check.SignerCertificate -and
            $check.SignerCertificate.Thumbprint -eq $cert.Thumbprint) {
            Write-Host "  [自签验证通过] $($file.Name)（证书链不受信，符合自签预期）" -ForegroundColor Yellow
            continue
        }

        $invalid += "$($file.Name): $($check.Status) $($check.StatusMessage)"
    }

    if ($failed.Count -or $invalid.Count) {
        Write-Host ""
        Write-Host "签名未全部通过：" -ForegroundColor Red
        $failed | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
        $invalid | ForEach-Object { Write-Host "  复验未通过：$_" -ForegroundColor Red }
        return 1
    }

    Write-Host ""
    Write-Host "全部 $($files.Count) 个文件签名并验签通过。" -ForegroundColor Green
    return 0
}

if ($SelfTest) {
    # 自签证书只用于验证脚本链路（能否签、能否验签），不能用于正式发布：
    # 自签证书不在用户机器的信任根里，SmartScreen 仍然会拦。
    Write-Host "自签模式：仅在 CurrentUser\My 下临时生成一张代码签名证书，跑完即删。" -ForegroundColor Yellow
    $cert = New-SelfSignedCertificate -Type CodeSigningCert `
        -Subject "CN=Tongtu SelfTest (do not ship)" `
        -KeyUsage DigitalSignature `
        -KeyAlgorithm RSA -KeyLength 2048 -KeySpec Signature `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -NotAfter (Get-Date).AddDays(1)

    try {
        exit (Invoke-Sign $cert -AllowUntrusted)
    }
    finally {
        Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($cert.Thumbprint)" -Force -ErrorAction SilentlyContinue
        Write-Host "已删除临时自签证书。"
    }
}

if (-not (Test-Path -LiteralPath $PfxPath)) {
    Write-Host "找不到证书文件：$PfxPath" -ForegroundColor Red
    Write-Host "发布签名需要一张代码签名证书（EV 或 OV）。缺少证书时无法签名，本脚本不会生成假签名。" -ForegroundColor Red
    exit 2
}

if (-not $Password) {
    Write-Host "需要证书密码：-Password (Read-Host -AsSecureString)" -ForegroundColor Red
    exit 2
}

$cert = Get-PfxCertificate -FilePath $PfxPath -Password $Password
if (-not $cert) {
    Write-Host "证书读取失败：$PfxPath" -ForegroundColor Red
    exit 2
}

Write-Host "使用证书：$($cert.Subject)（指纹 $($cert.Thumbprint)）"
exit (Invoke-Sign $cert)


