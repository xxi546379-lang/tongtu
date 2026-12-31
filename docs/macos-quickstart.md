# macOS 使用说明（命令行）

macOS 目前**只有 CLI 形态**，没有托盘 / 界面版。代理、hosts、证书这些能力都有，但安装证书要靠命令行完成。

## 1. 前置条件

- .NET 8 运行时（`brew install dotnet`，或从 dotnet.microsoft.com 下 arm64 / x64 对应包）。
- `sudo` 权限只在「写 /etc/hosts」「装根证书」时用到。

## 2. 取包

从 Release 下 `tongtu-<版本>-osx-<arch>.zip` 解压；或者自己打：

```bash
dotnet publish src/Tongtu.Cli/Tongtu.Cli.csproj -c Release -r osx-arm64 --self-contained true -o out/osx-arm64
```

## 3. 数据目录

`~/.local/share/Tongtu`（遵循 XDG，`XDG_DATA_HOME` 可覆盖）。可用 `TONGTU_HOME` 整体改名。

- 配置：`config.json`
- 根证书：`cacert/tongtu-root-ca.cer`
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
  ~/.local/share/Tongtu/cacert/tongtu-root-ca.cer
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
| 界面 / 托盘 / 开机自启 | 有 | 无（仅 CLI） |
| 写 / 还原 hosts | 界面按钮 + 提权 | `sudo --apply-hosts`，刷新 DNS 用 `dscacheutil` |
| 装根证书 | 界面「安装证书」自动装 | 需手动执行 `security add-trusted-cert`（CLI 会打印命令） |
| CONNECT / SOCKS5 代理 | 有 | 有，端口同 Windows（38457 / 38456） |
| 本地 DNS（127.0.0.1:53） | 有 | 未实现，用 `--resolve` 或 PAC 代替 |

## 7. 已知限制

- 关掉终端即停止，没有守护进程与开机自启。
- 不做 TUN / 全局透明代理（与 Windows 版口径一致：定位是加速与本地代理，不是 VPN）。
- 上游证书的吊销状态探测依赖网络，离线时按「未检查」处理，不阻断连接。
