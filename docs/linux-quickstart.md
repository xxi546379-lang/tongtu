# Tongtu Linux 快速使用说明

> 通途（Tongtu）在 Linux 上提供 **图形界面 + 命令行** 两种形态，同一个包里都有。
> 界面与 Windows 是同一套 Avalonia 界面（`App.axaml` / `MainWindow.axaml`），不是另做的 Linux 版。

已在 Ubuntu 22.04（X11，Xvfb 虚拟屏）实测启动并截图核对：侧栏、加速面板、域名表、运行状态、引导弹窗、中文渲染全部正常。

## 环境要求

- 桌面环境（X11；Wayland 下走 XWayland 也可启动）。
- 自包含单文件，**不需要**预先安装 .NET 运行时。
- 缺 X11 库时（报 `libX11.so` / `libice.so` / `libSM.so` 找不到）：

```bash
# Debian / Ubuntu
sudo apt install -y libx11-6 libice6 libsm6 fontconfig fonts-noto-cjk
# Fedora
sudo dnf install -y libX11 libICE libSM fontconfig google-noto-sans-cjk-fonts
```

`fonts-noto-cjk` 不装的话，界面能开但中文会变方块。

## 取包

从 Release 下 `tongtu-<版本>-linux-<arch>.zip`（x64 / arm64），解压后：

```bash
chmod +x ./Tongtu ./Tongtu.Cli
./Tongtu          # 图形界面
```

或者自己打：

```bash
pwsh scripts/pack-unix.ps1 -Rids linux-x64
```

## 图形界面

```bash
./Tongtu
```

首启会弹四步引导（「通途做什么」→ 测速 → 写 hosts → 装证书），「跳过引导」可直接关闭。
界面里能做的事与 Windows 版一致：一键测速、写 / 还原 hosts、导出 PAC、开 CONNECT / SOCKS5、看流量与日志。

**差异**：Linux 上没有「提权」入口（界面里按 `OperatingSystem.IsWindows()` 隐藏）；需要 root 的操作（写 `/etc/hosts`、装根证书）用 `sudo ./Tongtu` 启动，或改用下面的 CLI 命令。

## 命令行

```bash
./Tongtu.Cli --version                  # 版本
./Tongtu.Cli --selftest                 # 自检（端口、证书、网络）
./Tongtu.Cli --resolve gist.github.com  # 走 DoH 解析候选 IP
./Tongtu.Cli --inspect                  # 当前实际生效情况
./Tongtu.Cli --serve                    # 起反向代理 + CONNECT/SOCKS5（前台）
./Tongtu.Cli --pac ~/tongtu.pac         # 导出 PAC
sudo ./Tongtu.Cli --apply-hosts         # 写 /etc/hosts
sudo ./Tongtu.Cli --restore-hosts       # 还原
```

## 数据目录

`~/.local/share/Tongtu`（XDG，可用 `TONGTU_HOME` 覆盖）：`config.json`、`cacert/`、`logs/run-<日期>.log`。

根证书有两种写法，用途不同（都在 `cacert/` 下）：

| 文件 | 格式 | 给谁用 |
|---|---|---|
| `tongtu-root-ca.pem` | PEM 文本 | `curl --cacert`、openssl、`update-ca-certificates`、Java/Node 等 |
| `tongtu-root-ca.cer` | DER 二进制 | Windows 侧 certutil / 双击安装，Linux 上一般用不到 |

装进系统信任库（让浏览器与命令行都认）：

```bash
sudo cp ~/.local/share/Tongtu/cacert/tongtu-root-ca.pem /usr/local/share/ca-certificates/tongtu.crt
sudo update-ca-certificates
```

只想让某条 curl 命令认（不装系统）：`curl --cacert ~/.local/share/Tongtu/cacert/tongtu-root-ca.pem ...`。
指 `.cer` 会报 `did not add any certificates from CA file`，那是格式不对，不是证书坏了。

## 问题反馈

https://github.com/xxi546379-lang/tongtu/issues
