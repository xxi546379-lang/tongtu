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
