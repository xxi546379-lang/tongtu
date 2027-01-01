# 打包 Linux / macOS 交付包：图形界面 + 命令行两个自包含单文件 + 默认配置 + 法务文件，输出 dist\tongtu-<版本>-<rid>.zip
# 界面与 Windows 是同一套 XAML（App.axaml / MainWindow.axaml），Avalonia 自带 X11 与 macOS 后端，不需要另写界面。
[CmdletBinding()]
param(
    [string]$Version,
    [string[]]$Rids = @("linux-x64", "linux-arm64", "osx-x64", "osx-arm64")
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root "dist"
. (Join-Path $PSScriptRoot "_pack-common.ps1")
if (-not $Version) { $Version = Get-TongtuVersion -Root $root }

$results = @()
foreach ($rid in $Rids) {
    $stage = Join-Path $dist "stage-$rid"
    $pkg = Join-Path $dist "$rid-$Version"
    Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $pkg -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $stage, $pkg | Out-Null

    # 1) 图形界面（产物名 Tongtu，没有扩展名）
    $appOut = Join-Path $stage "app"
    & dotnet publish (Join-Path $root "src\Tongtu.App\Tongtu.App.csproj") -c Release -r $rid --self-contained `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -o $appOut -v q --nologo
    if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath (Join-Path $appOut "Tongtu"))) {
        Copy-Item -LiteralPath (Join-Path $appOut "Tongtu") -Destination (Join-Path $pkg "Tongtu") -Force
    }
    else {
        Write-Warning "界面 publish 失败，本次只出命令行包：$rid"
    }

    # 2) 命令行（产物名 Tongtu.Cli，同样没有扩展名；不要用 *.Cli* 过滤，Path.GetExtension 会把它当 .Cli）
    $cliOut = Join-Path $stage "cli"
    & dotnet publish (Join-Path $root "src\Tongtu.Cli\Tongtu.Cli.csproj") -c Release -r $rid --self-contained `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -o $cliOut -v q --nologo
    if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath (Join-Path $cliOut "Tongtu.Cli"))) {
        Copy-Item -LiteralPath (Join-Path $cliOut "Tongtu.Cli") -Destination (Join-Path $pkg "Tongtu.Cli") -Force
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
# 图形界面：./Tongtu            命令行：./Tongtu.Cli --version
# Linux 缺 X11 库时（报 libX11.so / libice.so / libSM.so 找不到）：
#   Debian/Ubuntu: sudo apt install -y libx11-6 libice6 libsm6 fontconfig fonts-noto-cjk
#   Fedora:        sudo dnf install -y libX11 libICE libSM fontconfig google-noto-sans-cjk-fonts
# macOS 若提示「无法验证开发者」：xattr -d com.apple.quarantine ./Tongtu
chmod +x ./Tongtu ./Tongtu.Cli 2>/dev/null || true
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

# 与 Windows 包共用一份 SHA256SUMS，写法见 _pack-common.ps1 的 Update-Sha256Sums。
$sums = Join-Path $dist "tongtu-$Version-SHA256SUMS.txt"
foreach ($r in $results) {
    Update-Sha256Sums -Path $sums -Leaf (Split-Path -Leaf $r.Zip) -Hash $r.Sha256
}

Write-Output "SUMS: $sums"
