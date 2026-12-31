<#
.SYNOPSIS
    通途 Tongtu 的 Windows 用户级安装脚本（不需要管理员权限）。

.DESCRIPTION
    把发布包里的三个单文件程序装到当前用户的程序目录，并在开始菜单与桌面建立快捷方式，
    同时写一条「应用和功能」里的卸载项（HKCU，仅当前用户可见）。

    设计口径：
      - 只动当前用户的东西（%LOCALAPPDATA%、HKCU、开始菜单当前用户、桌面），
        不碰系统目录、不改系统代理、不改 hosts —— 代理与 hosts 的接管仍由程序自己按开关决定。
      - 幂等：重复执行就是覆盖升级，已存在的快捷方式与卸载项就地更新。
      - 装完可以直接启动，也可以只装不启动（-NoStart）。

.PARAMETER Source
    发布包解压目录（含 Tongtu.exe）。默认取本脚本所在目录，找不到就取上一级目录。

.PARAMETER InstallDir
    安装目录。默认 %LOCALAPPDATA%\Programs\Tongtu。

.PARAMETER NoDesktop
    只建开始菜单快捷方式，不在桌面留图标。

.PARAMETER NoStart
    安装完成后不自动启动通途。

.EXAMPLE
    # 解压发布包后，在解压目录里执行
    powershell -ExecutionPolicy Bypass -File .\install-windows.ps1

.EXAMPLE
    # 静默安装到自定义目录，不建桌面图标，不启动
    powershell -ExecutionPolicy Bypass -File .\install-windows.ps1 -InstallDir D:\Apps\Tongtu -NoDesktop -NoStart
#>
[CmdletBinding()]
param(
    [string]$Source,
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\Tongtu'),
    [switch]$NoDesktop,
    [switch]$NoStart
)

$ErrorActionPreference = 'Stop'

function Write-Step([string]$Text) { Write-Host "==> $Text" }

# ---- 1. 定位发布包 ---------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($Source)) {
    $candidates = @($PSScriptRoot, (Split-Path -Parent $PSScriptRoot))
    $Source = $candidates | Where-Object { $_ -and (Test-Path (Join-Path $_ 'Tongtu.exe')) } | Select-Object -First 1
}
if ([string]::IsNullOrWhiteSpace($Source) -or -not (Test-Path (Join-Path $Source 'Tongtu.exe'))) {
    throw "没找到 Tongtu.exe。请把本脚本放在发布包解压目录里执行，或用 -Source 指定该目录。"
}
$Source = (Resolve-Path $Source).Path
Write-Step "发布包：$Source"

# ---- 2. 停掉正在运行的实例，避免文件被占用 ---------------------------------
foreach ($name in 'Tongtu', 'Tongtu.Resident') {
    Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object {
        Write-Step "停止正在运行的 $name (PID $($_.Id))"
        Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
    }
}
Start-Sleep -Milliseconds 500

# ---- 3. 覆盖安装 -----------------------------------------------------------
if (-not (Test-Path $InstallDir)) {
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
}
$payload = @('Tongtu.exe', 'Tongtu.Cli.exe', 'Tongtu.Resident.exe')
foreach ($file in $payload) {
    $from = Join-Path $Source $file
    if (Test-Path $from) {
        Copy-Item -LiteralPath $from -Destination $InstallDir -Force
        Write-Step "安装 $file"
    }
}
# 附带文件：配置模板、运行时目录、卸载脚本
$extras = @('appsettings.json')
foreach ($item in $extras) {
    $from = Join-Path $Source $item
    if ((Test-Path $from) -and -not (Test-Path (Join-Path $InstallDir $item))) {
        Copy-Item -LiteralPath $from -Destination $InstallDir -Force
        Write-Step "附带 $item"
    }
}
$runtimes = Join-Path $Source 'runtimes'
if (Test-Path $runtimes) {
    Copy-Item -LiteralPath $runtimes -Destination $InstallDir -Recurse -Force
    Write-Step '附带 runtimes\'
}
$uninstallScript = Join-Path $PSScriptRoot 'uninstall-windows.ps1'
if (Test-Path $uninstallScript) {
    Copy-Item -LiteralPath $uninstallScript -Destination $InstallDir -Force
}

# ---- 3.1 清理旧版残留 ------------------------------------------------------
# 本版是单文件发布：目录里应当只有三个 exe + appsettings.json + 卸载脚本。
# 0.0.0.6–0.0.0.12 时代留下的 wpf / aspnetcore dll、pdb、runtimes\ 会一直躺着，
# 覆盖安装只加文件不删，装几次目录就乱一次；0.0.0.29 把这些移进了 _legacy\，
# 那次是「移动不是删除」，这里补上真正的清理。
$keep = @(
    'Tongtu.exe', 'Tongtu.Cli.exe', 'Tongtu.Resident.exe',
    'appsettings.json', 'uninstall-windows.ps1', 'install-windows.ps1'
)
$legacyDir = Join-Path $InstallDir '_legacy'
if (Test-Path -LiteralPath $legacyDir) {
    Remove-Item -LiteralPath $legacyDir -Recurse -Force -ErrorAction SilentlyContinue
    Write-Step '清理 _legacy\（0.0.0.29 归档的历史残留）'
}
$oldRuntimes = Join-Path $InstallDir 'runtimes'
if (Test-Path -LiteralPath $oldRuntimes) {
    Remove-Item -LiteralPath $oldRuntimes -Recurse -Force -ErrorAction SilentlyContinue
    Write-Step '清理 runtimes\（非单文件发布时代的依赖目录）'
}
# 只删「明显是运行时产物」的文件，不动别的：*.dll / *.pdb / *.xml /
# *.deps.json / *.runtimeconfig.json，且必须在本次拷贝清单之外。
$staleFiles = @(Get-ChildItem -LiteralPath $InstallDir -File -ErrorAction SilentlyContinue | Where-Object {
        $keep -notcontains $_.Name -and (
            @('.dll', '.pdb', '.xml') -contains $_.Extension.ToLowerInvariant() -or
            $_.Name -like '*.deps.json' -or
            $_.Name -like '*.runtimeconfig.json')
    })
if ($staleFiles.Count -gt 0) {
    foreach ($file in $staleFiles) {
        Remove-Item -LiteralPath $file.FullName -Force -ErrorAction SilentlyContinue
        Write-Step "清理残留 $($file.Name)"
    }
    Write-Step "共清理 $($staleFiles.Count) 个旧版残留文件"
} else {
    Write-Step '没有旧版残留需要清理'
}

$exe = Join-Path $InstallDir 'Tongtu.exe'
$cli = Join-Path $InstallDir 'Tongtu.Cli.exe'
$version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
if ([string]::IsNullOrWhiteSpace($version)) { $version = '0.0.0.0' }
# ProductVersion 形如 0.0.0.18+<commit>，去掉构建元数据，避免「应用和功能」里显示一长串哈希
$version = ($version -split '\+')[0].Trim()
Write-Step "安装目录：$InstallDir（版本 $version）"

# ---- 4. 快捷方式 -----------------------------------------------------------
$shell = New-Object -ComObject WScript.Shell

function New-Shortcut([string]$Path, [string]$Target, [string]$Arguments = '', [string]$Description = '') {
    $link = $shell.CreateShortcut($Path)
    $link.TargetPath = $Target
    if ($Arguments) { $link.Arguments = $Arguments }
    $link.WorkingDirectory = Split-Path -Parent $Target
    $link.IconLocation = "$Target,0"
    if ($Description) { $link.Description = $Description }
    $link.Save()
    Write-Step "快捷方式 $Path"
}

$startMenuDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
New-Shortcut -Path (Join-Path $startMenuDir '通途.lnk') -Target $exe -Description '通途 · GitHub 加速'
New-Shortcut -Path (Join-Path $startMenuDir '通途（命令行）.lnk') -Target $cli -Arguments '-h' -Description '通途命令行版'

if (-not $NoDesktop) {
    $desktop = [Environment]::GetFolderPath('Desktop')
    if ($desktop) {
        New-Shortcut -Path (Join-Path $desktop '通途.lnk') -Target $exe -Description '通途 · GitHub 加速'
    }
}

# ---- 5. 应用和功能里的卸载项（HKCU，不写系统注册表） ----------------------
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Tongtu'
if (-not (Test-Path $uninstallKey)) {
    New-Item -Path $uninstallKey -Force | Out-Null
}
$uninstallCommand = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "' +
    (Join-Path $InstallDir 'uninstall-windows.ps1') + '"'
$sizeKb = [int]((Get-ChildItem -LiteralPath $InstallDir -Recurse -File -ErrorAction SilentlyContinue |
    Measure-Object -Property Length -Sum).Sum / 1KB)
$entries = [ordered]@{
    DisplayName     = '通途 Tongtu'
    DisplayVersion  = $version
    Publisher       = 'Tongtu'
    DisplayIcon     = "$exe,0"
    InstallLocation = $InstallDir
    UninstallString = $uninstallCommand
    QuietUninstallString = $uninstallCommand + ' -Quiet'
    InstallDate     = (Get-Date -Format 'yyyyMMdd')
}
foreach ($pair in $entries.GetEnumerator()) {
    New-ItemProperty -Path $uninstallKey -Name $pair.Key -Value $pair.Value -PropertyType String -Force | Out-Null
}
New-ItemProperty -Path $uninstallKey -Name 'NoModify' -Value 1 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name 'NoRepair' -Value 1 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name 'EstimatedSize' -Value $sizeKb -PropertyType DWord -Force | Out-Null
Write-Step '已登记卸载项（当前用户）'

# ---- 6. 启动 ---------------------------------------------------------------
if (-not $NoStart) {
    Write-Step '启动通途'
    Start-Process -FilePath $exe -WorkingDirectory $InstallDir
}

Write-Host ''
Write-Host "装好了：$exe"
Write-Host "想卸载：设置 → 应用 → 已安装的应用 → 「通途 Tongtu」，" 
Write-Host "        或执行 $InstallDir\uninstall-windows.ps1"
