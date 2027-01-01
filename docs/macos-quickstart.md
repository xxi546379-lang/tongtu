# macOS 使用说明

> 通途（Tongtu）在 macOS 上提供 **图形界面 + 命令行** 两种形态，同一个包里都有。
> 界面与 Windows 是同一套 Avalonia 界面；macOS 侧用 Avalonia 原生后端，没有另写一套 UI。

macOS 侧目前是**仅编译验证**（本机没有 Mac 真机），渲染与交互以 Linux / Windows 实测为准。

## 1. 取包

从 Release 下 `tongtu-<版本>-osx-arm64.zip`（Apple Silicon）或 `-osx-x64.zip`（Intel），解压后：

```bash
chmod +x ./Tongtu ./Tongtu.Cli
xattr -d com.apple.quarantine ./Tongtu ./Tongtu.Cli   # 未签名包首次运行要放行
./Tongtu          # 图形界面
```

或者自己打：

```bash
pwsh scripts/pack-unix.ps1 -Rids osx-arm64
```

## 2. 图形界面

首启弹四步引导，可「跳过引导」。测速、写 / 还原 hosts、导出 PAC、CONNECT / SOCKS5、流量与日志都在界面里。

**差异**：macOS 上没有「提权」入口；写 `/etc/hosts`、装根证书需要 `sudo`，直接 `sudo ./Tongtu` 启动即可。

## 3. 数据目录

`~/.local/share/Tongtu`（遵循 XDG，`XDG_DATA_HOME` 可覆盖），可用 `TONGTU_HOME` 整体改名。

- 配置：`config.json`
- 根证书：`cacert/tongtu-root-ca.pem`（同一份证书的 PEM 文本，`security` / `curl --cacert` / openssl 都用它；
  `tongtu-root-ca.cer` 是 DER 二进制，供 Windows 侧 certutil 与双击安装用）
- 日志：`logs/run-<日期>.log`

## 4. 常用命令

```bash
./Tongtu.Cli --version            # 版本
./Tongtu.Cli --selftest           # 自检（端口、证书、网络）
./Tongtu.Cli --resolve gist.github.com   # 走 DoH 解析候选 IP，不依赖系统 DNS
./Tongtu.Cli --inspect            # 当前实际生效情况：端口、hosts、证书、上游选路
./Tongtu.Cli --serve              # 起反向代理 + CONNECT/SOCKS5（前台，Ctrl+C 停）
./Tongtu.Cli --pac ~/Desktop/tongtu.pac  # 导出 PAC
```

接管与还原（都要 `sudo`）：

```bash
sudo ./Tongtu.Cli --apply-hosts     # 写 /etc/hosts 并刷新 DNS 缓存（dscacheutil + mDNSResponder）
sudo ./Tongtu.Cli --restore-hosts   # 还原
```

装根证书（CLI 会直接打印要执行的命令，不会静默改系统）：

```bash
sudo security add-trusted-cert -d -r trustRoot -k /Library/Keychains/System.keychain \
  ~/.local/share/Tongtu/cacert/tongtu-root-ca.pem
```

不需要 https 解密就别装：只用代理（`--serve`）时拿的是真证书。

## 5. 配置档

```bash
./Tongtu.Cli --profile-list              # 列出已存配置档
./Tongtu.Cli --profile-save 办公          # 把当前 config.json 存成「办公」
./Tongtu.Cli --profile-use 家里           # 切到「家里」，重启后生效；切换前的配置自动留底
./Tongtu.Cli --profile-delete 精简        # 只删快照
```

## 6. 与 Windows 的差异

| 能力 | Windows | macOS |
|---|---|---|
| 图形界面 | 有 | 有（同一套界面，未经 Mac 真机验证） |
| 托盘 / 开机自启 | 有 | 无 |
| 写 / 还原 hosts | 界面按钮 + 提权 | 界面按钮或 `sudo --apply-hosts`，刷新 DNS 用 `dscacheutil` |
| 装根证书 | 界面「安装证书」自动装 | 需手动执行 `security add-trusted-cert`（CLI 会打印命令） |
| CONNECT / SOCKS5 代理 | 有 | 有，端口同 Windows（38457 / 38456） |
| 本地 DNS（127.0.0.1:53） | 有 | 未实现，用 `--resolve` 或 PAC 代替 |

## 7. 已知限制

- 没有守护进程与开机自启（与 Linux 一致）。
- 不做 TUN / 全局透明代理（定位是加速与本地代理，不是 VPN）。
- 上游证书的吊销状态探测依赖网络，离线时按「未检查」处理，不阻断连接。
- 包未做 codesign / notarize，首次运行需 `xattr -d com.apple.quarantine`。
