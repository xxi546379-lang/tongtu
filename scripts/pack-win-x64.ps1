# 打包 Windows x64 交付包：三形态单文件 exe + 默认配置 + 装卸脚本 + 法务文件，输出 dist\tongtu-<版本>-win-x64.zip
[CmdletBinding()]
param(
    [string]$Version
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root "dist"
if (-not $Version) {
    $props = Get-Content (Join-Path $root "Directory.Build.props") -Raw
    if ($props -match "<Version>([^<]+)</Version>") { $Version = $Matches[1].Trim() } else { $Version = "0.0.0" }
}

$stage = Join-Path $dist "stage-$Version"
$pkg = Join-Path $dist "win-x64-$Version"
Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $pkg -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stage, $pkg | Out-Null

$targets = @(
    @{ Proj = "src\Tongtu.App\Tongtu.App.csproj";      Out = "app" },
    @{ Proj = "src\Tongtu.Cli\Tongtu.Cli.csproj";      Out = "cli" },
    @{ Proj = "src\Tongtu.Resident\Tongtu.Resident.csproj"; Out = "resident" }
)

foreach ($t in $targets) {
    $out = Join-Path $stage $t.Out
    & dotnet publish (Join-Path $root $t.Proj) -c Release -r win-x64 --self-contained -o $out -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw "publish 失败：$($t.Proj)" }
}

foreach ($t in $targets) {
    Get-ChildItem -LiteralPath (Join-Path $stage $t.Out) -Filter *.exe | Copy-Item -Destination $pkg -Force
}

Copy-Item (Join-Path $root "config\appsettings.json") $pkg -Force
Copy-Item (Join-Path $root "scripts\install-windows.ps1") $pkg -Force
Copy-Item (Join-Path $root "scripts\uninstall-windows.ps1") $pkg -Force
Copy-Item (Join-Path $root "LICENSE") $pkg -Force
Copy-Item (Join-Path $root "THIRD-PARTY-NOTICES.txt") $pkg -Force

$zip = Join-Path $dist "tongtu-$Version-win-x64.zip"
Remove-Item -LiteralPath $zip -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $pkg '*') -DestinationPath $zip -CompressionLevel Optimal
Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue

$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
$size = (Get-Item -LiteralPath $zip).Length

# 校验和清单：README 里写了「每轮归档附 SHA256SUMS」，所以脚本必须真的产出它
$sums = Join-Path $dist "tongtu-$Version-SHA256SUMS.txt"
$line = "$($hash.ToLower())  $(Split-Path -Leaf $zip)"
if (Test-Path -LiteralPath $sums) {
    $kept = Get-Content -LiteralPath $sums | Where-Object { $_ -notmatch [regex]::Escape((Split-Path -Leaf $zip)) }
    ($kept + $line) | Set-Content -LiteralPath $sums -Encoding utf8
}
else {
    $line | Set-Content -LiteralPath $sums -Encoding utf8
}

Write-Output "ZIP: $zip"
Write-Output "SIZE: $size"
Write-Output "SHA256: $hash"
Get-ChildItem -LiteralPath $pkg | Select-Object Name, Length | Format-Table -AutoSize
