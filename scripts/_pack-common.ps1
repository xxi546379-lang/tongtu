# 两个打包脚本（pack-win-x64.ps1 / pack-unix.ps1）共用的小工具，点源使用，不单独运行。
# 注意：本文件与两个打包脚本都必须带 UTF-8 BOM，否则 Windows PowerShell 5.1 解析中文注释会报 ParserError。

function Get-TongtuVersion {
    param([string]$Root)
    $props = Get-Content (Join-Path $Root "Directory.Build.props") -Raw
    if ($props -match "<Version>([^<]+)</Version>") { return $Matches[1].Trim() }
    return "0.0.0"
}

# SHA256SUMS 清单：解析已有行 → 覆盖同名 → 按名排序整体重写（ASCII）。
# 早先的「读出来 + 追加 + 写回」在 PowerShell 5.1 与 7 混跑时会粘行并丢掉已有条目（0.0.0.30 踩到过）。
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
    # 必须 LF 换行、无 BOM：Set-Content 在 Windows 上写 CRLF，Linux 下 sha256sum -c 会把 "`r" 当成文件名的一部分。
    [IO.File]::WriteAllText($Path, ($out -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
}
