# 打包 Linux / macOS CLI 交付包：自包含单文件 CLI + 默认配置 + 法务文件，输出 dist\tongtu-<版本>-<rid>.zip
# 只打 CLI：界面（Avalonia）目前只落了 Windows 宿主，跨平台界面还没有。
[CmdletBinding()]
param(
    [string]$Version,
    [string[]]$Rids = @("linux-x64", "linux-arm64", "osx-x64", "osx-arm64")
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root "dist"
if (-not $Version) {
    $props = Get-Content (Join-Path $root "Directory.Build.props") -Raw
    if ($props -match "<Version>([^<]+)</Version>") { $Version = $Matches[1].Trim() } else { $Version = "0.0.0" }
}

$results = @()
foreach ($rid in $Rids) {
    $stage = Join-Path $dist "stage-$rid"
    $pkg = Join-Path $dist "$rid-$Version"
    Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $pkg -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $stage, $pkg | Out-Null

    & dotnet publish (Join-Path $root "src\Tongtu.Cli\Tongtu.Cli.csproj") -c Release -r $rid --self-contained `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -o $stage -v q --nologo
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "publish 失败，跳过：$rid"
        continue
    }

    # 注意：产物名是 `Tongtu.Cli`（没有扩展名，Path.GetExtension 会把它当成 `.Cli`），
    # 所以按确切文件名拷贝，不要用 *.Cli* 这类后缀过滤——第一版就是这么漏掉可执行文件的。
    foreach ($name in @("Tongtu.Cli", "Tongtu.Cli.exe")) {
        $src = Join-Path $stage $name
        if (Test-Path -LiteralPath $src) {
            Copy-Item -LiteralPath $src -Destination (Join-Path $pkg $name) -Force
        }
    }

    if (-not (Test-Path -LiteralPath (Join-Path $pkg "Tongtu.Cli"))) {
        Write-Warning "publish 成功但没找到可执行文件，跳过：$rid"
        continue
    }
    Copy-Item (Join-Path $root "config\appsettings.json") $pkg -Force
    Copy-Item (Join-Path $root "LICENSE") $pkg -Force
    Copy-Item (Join-Path $root "THIRD-PARTY-NOTICES.txt") $pkg -Force

    # zip 里保留可执行权限靠解压端自己 chmod；附一份一键脚本免得用户去查
    @"
#!/bin/sh
# 解压后执行：chmod +x Tongtu.Cli && ./Tongtu.Cli --selftest
chmod +x ./Tongtu.Cli 2>/dev/null || true
./Tongtu.Cli --version
"@ | Set-Content -LiteralPath (Join-Path $pkg "run.sh") -Encoding utf8 -NoNewline

    $zip = Join-Path $dist "tongtu-$Version-$rid.zip"
    Remove-Item -LiteralPath $zip -ErrorAction SilentlyContinue
    Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath $zip -CompressionLevel Optimal
    Remove-Item -LiteralPath $stage, $pkg -Recurse -Force -ErrorAction SilentlyContinue

    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
    $size = (Get-Item -LiteralPath $zip).Length
    $results += [pscustomobject]@{ Rid = $rid; Zip = $zip; Size = $size; Sha256 = $hash }
}

$results | Format-Table -AutoSize

# 与 Windows 包共用一份 SHA256SUMS：解析已有行 → 覆盖同名 → 整体重写。
# 早先的追写方式在 PowerShell 5.1 与 7 混跑时会粘行并丢掉 Windows 那一条（0.0.0.30 踩到过）。
function Update-Sha256Sums {
    param([string]$Path, [string]$Leaf, [string]$Hash)
    $map = [ordered]@{}
    if (Test-Path -LiteralPath $Path) {
        foreach ($line in Get-Content -LiteralPath $Path) {
            if ($line -match '^([0-9a-fA-F]{64})\s+\*?(.+?)\s*$') {
                $map[$matches[2]] = $matches[1].ToLowerInvariant()
            }
        }
    }
    $map[$Leaf] = $Hash.ToLowerInvariant()
    $out = @($map.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Value)  $($_.Name)" })
    Set-Content -LiteralPath $Path -Value $out -Encoding ASCII
}

$sums = Join-Path $dist "tongtu-$Version-SHA256SUMS.txt"
foreach ($r in $results) {
    Update-Sha256Sums -Path $sums -Leaf (Split-Path -Leaf $r.Zip) -Hash $r.Sha256
}

Write-Output "SUMS: $sums"
