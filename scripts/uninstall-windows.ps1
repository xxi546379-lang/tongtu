<#
.SYNOPSIS
    通途 Tongtu 的 Windows 用户级卸载脚本（对应 install-windows.ps1，不需要管理员权限）。

.DESCRIPTION
    删掉快捷方式、卸载项与安装目录。**默认保留**数据目录（%LOCALAPPDATA%\Tongtu）——
    里面是用户的配置、规则包与日志，重装时还能接着用；只有显式加 -PurgeData 才一起删。

.PARAMETER InstallDir
    安装目录。默认 %LOCALAPPDATA%\Programs\Tongtu。

.PARAMETER PurgeData
    连同数据目录一起删除（配置、规则包、日志全没），不可恢复。

.PARAMETER Quiet
    不打印过程、不等确认，供「应用和功能」的静默卸载调用。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\uninstall-windows.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\uninstall-windows.ps1 -PurgeData -Quiet
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\Tongtu'),
    [switch]$PurgeData,
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'

# 注意：本脚本装好后会留在安装目录里被「应用和功能」调用，
# 删自己所在目录前先把自己复制到临时目录，再从临时目录继续删。
$selfInInstallDir = $PSScriptRoot -and
    (Test-Path -LiteralPath $InstallDir) -and
    ((Resolve-Path $PSScriptRoot).Path.TrimEnd('\') -eq (Resolve-Path $InstallDir).Path.TrimEnd('\'))
if ($selfInInstallDir -and -not $env:TONGTU_UNINSTALL_RELOCATED) {
    $temp = Join-Path $env:TEMP 'tongtu-uninstall-relocated.ps1'
    Copy-Item -LiteralPath $PSCommandPath -Destination $temp -Force
    $env:TONGTU_UNINSTALL_RELOCATED = '1'
    $cliArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $temp, '-InstallDir', $InstallDir)
    if ($PurgeData) { $cliArgs += '-PurgeData' }
    if ($Quiet) { $cliArgs += '-Quiet' }
    & pwsh @cliArgs
    exit $LASTEXITCODE
}

function Write-Step([string]$Text) { if (-not $Quiet) { Write-Host "==> $Text" } }

# ---- 1. 停进程 -------------------------------------------------------------
foreach ($name in 'Tongtu', 'Tongtu.Resident') {
    Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object {
        Write-Step "停止 $name (PID $($_.Id))"
        Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
    }
}
Start-Sleep -Milliseconds 500

# ---- 1.5 还原系统改动 ------------------------------------------------------
# 顺序很重要：进程停了以后，hosts 里那几行 127.0.0.1 就指向一个没人监听的端口，
# 这些域名对**整台机器上所有软件**都是打不开的状态；系统代理（PAC）同理。
# 卸载不清就等于给用户留一颗「GitHub 全站失效」的雷，所以先还原再删文件。
$dataDir = Join-Path $env:LOCALAPPDATA 'Tongtu'
$hostsPath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$proxyKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'

function Get-TongtuConnectPort {
    $config = Join-Path $dataDir 'config.json'
    if (Test-Path -LiteralPath $config) {
        try {
            $json = Get-Content -LiteralPath $config -Raw | ConvertFrom-Json
            if ($json.Tongtu.ConnectProxyPort) { return [int]$json.Tongtu.ConnectProxyPort }
        } catch { }
    }
    return 38457
}

$connectPort = Get-TongtuConnectPort

# hosts：只删 Tongtu 标记块，用户自己写的条目一行不动
if (Test-Path -LiteralPath $hostsPath) {
    $lines = @(Get-Content -LiteralPath $hostsPath -ErrorAction SilentlyContinue)
    $begin = -1; $end = -1
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($begin -lt 0 -and $lines[$i] -eq '# ==== Tongtu BEGIN ====') { $begin = $i; continue }
        if ($begin -ge 0 -and $lines[$i] -eq '# ==== Tongtu END ====') { $end = $i; break }
    }

    if ($begin -ge 0 -and $end -gt $begin) {
        $kept = @()
        $kept += $lines[0..($begin - 1)]
        if ($end + 1 -le $lines.Count - 1) { $kept += $lines[($end + 1)..($lines.Count - 1)] }
        $kept = @($kept | Where-Object { $_ -ne $null })

        $restored = $false
        try {
            # 用 .NET 直写：Windows PowerShell 5.1 的 -Encoding utf8 会带 BOM，
            # hosts 带 BOM 有的解析器会认不出第一行，用户手写的条目就白丢了。
            $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
            [System.IO.File]::WriteAllLines($hostsPath, [string[]]$kept, $utf8NoBom)
            $restored = $true
        } catch {
            # 改 hosts 需要管理员：非提权卸载是常态，这里只提示，不弹 UAC 打断静默卸载
            Write-Step "hosts 未能还原（需要管理员权限）：$($_.Exception.Message)"
            Write-Step "请以管理员身份运行一次「通途」后点「还原 hosts」，或手工删除 hosts 里 Tongtu BEGIN/END 之间的行"
        }

        if ($restored) {
            Write-Step '已还原 hosts（仅删除 Tongtu 标记块）'
            & "$env:SystemRoot\System32\ipconfig.exe" /flushdns | Out-Null
        }
    } elseif ($begin -ge 0) {
        Write-Step 'hosts 里的 Tongtu 标记块不完整（缺 END），未自动清理，请手工检查'
    }
}

# 系统代理：只还原「确实指向本程序」的那份，用户的其它代理设置一律不动
try {
    $autoConfig = (Get-ItemProperty -LiteralPath $proxyKey -Name 'AutoConfigURL' -ErrorAction SilentlyContinue).AutoConfigURL
    $enable = (Get-ItemProperty -LiteralPath $proxyKey -Name 'ProxyEnable' -ErrorAction SilentlyContinue).ProxyEnable
    $server = (Get-ItemProperty -LiteralPath $proxyKey -Name 'ProxyServer' -ErrorAction SilentlyContinue).ProxyServer
    $ownPac = [bool]($autoConfig -match '^http://127\.0\.0\.1:\d+/tongtu\.pac$')
    $ownStatic = [bool]($enable -eq 1 -and $server -eq "127.0.0.1:$connectPort")

    if ($ownPac -or $ownStatic) {
        $backupPath = Join-Path $dataDir 'system-proxy-backup.json'
        $done = $false
        if (Test-Path -LiteralPath $backupPath) {
            try {
                $backup = Get-Content -LiteralPath $backupPath -Raw | ConvertFrom-Json
                Set-ItemProperty -LiteralPath $proxyKey -Name 'ProxyEnable' -Value ([int]$backup.ProxyEnable) -Type DWord
                if ($null -ne $backup.ProxyServer -and "$($backup.ProxyServer)" -ne '') {
                    Set-ItemProperty -LiteralPath $proxyKey -Name 'ProxyServer' -Value "$($backup.ProxyServer)" -Type String
                } else {
                    Remove-ItemProperty -LiteralPath $proxyKey -Name 'ProxyServer' -ErrorAction SilentlyContinue
                }
                if ($null -ne $backup.AutoConfigUrl -and "$($backup.AutoConfigUrl)" -ne '') {
                    Set-ItemProperty -LiteralPath $proxyKey -Name 'AutoConfigURL' -Value "$($backup.AutoConfigUrl)" -Type String
                } else {
                    Remove-ItemProperty -LiteralPath $proxyKey -Name 'AutoConfigURL' -ErrorAction SilentlyContinue
                }
                Remove-Item -LiteralPath $backupPath -Force -ErrorAction SilentlyContinue
                $done = $true
                Write-Step '已按快照还原系统代理'
            } catch {
                Write-Step "按快照还原系统代理失败：$($_.Exception.Message)"
            }
        }

        if (-not $done) {
            if ($ownPac) { Remove-ItemProperty -LiteralPath $proxyKey -Name 'AutoConfigURL' -ErrorAction SilentlyContinue }
            if ($ownStatic) { Set-ItemProperty -LiteralPath $proxyKey -Name 'ProxyEnable' -Value 0 -Type DWord }
            Write-Step '系统代理快照缺失，已摘掉本程序的 PAC 地址（原值无法恢复）'
        }
    }
} catch {
    Write-Step "系统代理检查失败：$($_.Exception.Message)"
}

# ---- 2. 确认 ---------------------------------------------------------------
if (-not $Quiet -and -not $PurgeData) {
    Write-Host "将删除安装目录：$InstallDir"
    Write-Host '数据目录会保留：%LOCALAPPDATA%\Tongtu（配置、规则包、日志）'
    $answer = Read-Host '继续卸载？输入 y 回车确认'
    if ($answer -notin @('y', 'Y', 'yes')) { Write-Host '已取消'; return }
}

# ---- 3. 快捷方式与卸载项 ---------------------------------------------------
$shellLinks = @(
    (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\通途.lnk'),
    (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\通途（命令行）.lnk'),
    (Join-Path ([Environment]::GetFolderPath('Desktop')) '通途.lnk')
)
foreach ($link in $shellLinks) {
    if ($link -and (Test-Path -LiteralPath $link)) {
        Remove-Item -LiteralPath $link -Force -ErrorAction SilentlyContinue
        Write-Step "删除快捷方式 $link"
    }
}

$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Tongtu'
if (Test-Path $uninstallKey) {
    Remove-Item -Path $uninstallKey -Recurse -Force
    Write-Step '删除卸载项'
}

# ---- 4. 安装目录 -----------------------------------------------------------
if (Test-Path -LiteralPath $InstallDir) {
    try {
        Remove-Item -LiteralPath $InstallDir -Recurse -Force
        Write-Step "删除安装目录 $InstallDir"
    } catch {
        # 常见原因是文件只读（例如从压缩包直接解出来的文件）或有句柄没释放。
        # 先清只读属性再删一遍，还剩下就逐条报出来，不留「看起来删了其实没删」。
        Write-Step "首次删除失败，清掉只读属性后重试：$($_.Exception.Message)"
        Get-ChildItem -LiteralPath $InstallDir -Recurse -Force -ErrorAction SilentlyContinue |
            Where-Object { $_.IsReadOnly } |
            ForEach-Object { $_.IsReadOnly = $false }
        Start-Sleep -Milliseconds 300
        Remove-Item -LiteralPath $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    if (Test-Path -LiteralPath $InstallDir) {
        $left = @(Get-ChildItem -LiteralPath $InstallDir -Recurse -Force -File -ErrorAction SilentlyContinue)
        if ($left.Count -eq 0) {
            Remove-Item -LiteralPath $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
            if (-not (Test-Path -LiteralPath $InstallDir)) { Write-Step "删除安装目录 $InstallDir" }
        } else {
            # 例如 0.0.0.29 归档的 _legacy\ 里被占用、或用户自己放进目录的东西：
            # 不吞掉，列出来让用户知道还剩什么、在哪里。
            Write-Step "安装目录未能完全删除，剩余 $($left.Count) 个文件："
            $left | Select-Object -First 10 | ForEach-Object { Write-Step "  残留 $($_.FullName)" }
            if ($left.Count -gt 10) { Write-Step "  ...另有 $($left.Count - 10) 个" }
            Write-Step "请手动删除 $InstallDir（或重启后再执行本脚本）"
        }
    }
}

# ---- 5. 数据目录（可选） ---------------------------------------------------
$dataDir = Join-Path $env:LOCALAPPDATA 'Tongtu'
if ($PurgeData -and (Test-Path -LiteralPath $dataDir)) {
    Remove-Item -LiteralPath $dataDir -Recurse -Force
    Write-Step "删除数据目录 $dataDir"
} else {
    Write-Step "保留数据目录 $dataDir"
}

if (-not $Quiet) {
    Write-Host ''
    Write-Host '卸载完成。'
    if (-not $PurgeData) { Write-Host '下次重新安装会直接沿用原有配置与规则包。' }
}
