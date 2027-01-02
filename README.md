# 通途 Tongtu

> 当前构建版本：`0.0.0.47 测试版`（Test build），历史产物见 [Releases](https://github.com/xxi546379-lang/tongtu/releases)。项目仍在自用测试阶段，尚无外部使用者，也没有任何下载记录，因此不存在存量升级迁移问题。版本号只从 `Directory.Build.props` 取，凡是给人看的地方（界面、`--version`、`--help`、反馈与诊断包）都带「测试版」字样。

GitHub 访问加速与本地代理工具：通过 SNI 改写、DoH/DNS 回退、本地证书签发与多端口转发，改善 GitHub 及其相关域名的连接稳定性；附带域名测速巡检、连接与故障日志、崩溃留痕能力。

## 文档

- [Linux 快速使用说明](docs/linux-quickstart.md)（CLI 编译、自检、`--serve`）
- [macOS 快速使用说明](docs/macos-quickstart.md)（CLI、hosts、`security add-trusted-cert`）
- [常见问题 FAQ](docs/faq.md)（打不开、证书不受信任、端口占用、命令行报证书错）

> 待补清单只留在本地开发目录，不入库：它是给自己看的待办，放在仓库里容易被当成对外承诺，
> 也常因为过期状态误导读者。

## 功能

- SNI 策略：可关闭 SNI、按主机名发送或使用自定义表达式。
- 解析链路：DoH 优先，plain DNS 与固定 IP 回退，失败 IP 进入缓存排除。
- 本地 MITM：为命中域名签发本地证书，支持证书缓存与 localhost 放行。
- 正向代理：HTTP CONNECT 代理端口，可配合系统代理使用。界面开关或 `--enable-connect` 开启时会同时设置 `ConnectAllowUnlisted=true`，让清单外站点也能经本机直连转发（否则非 GitHub 站点在 CONNECT 阶段直接 403）；需要「只代理加速清单」时把这键显式改回 `false`。
- PAC 自动代理脚本：按接管清单生成 `FindProxyForURL`，命中域名走本地 CONNECT、其余直连，比全量系统代理更少干扰。界面「导出 PAC」写数据目录，命令行 `--pac [path]` 打印或落盘。只生成文本，**不修改系统代理设置**。
- 流量统计：总量按秒采样；另按域名记账（`HostTrafficTable`），域名表显示每个域名累计流量，流量页给出 Top 8 域名与占比，用来判断「带宽是谁跑掉的」。
- 接管清单界面可编辑：设置页直接改域名清单（一行一个，自动去空行与重复），保存写回 `config.json`，重启生效。
- 转发：SSH 原始 TCP、Git 协议（9418，GitHub 已关闭该协议，默认关闭）、443 首包分流。
- 巡检：定期探测核心域名可用性，自动修复 hosts 条目。
- 本地 DNS 接管（可选，默认关闭）：`EnableLocalDns` 打开后监听 `127.0.0.1:53`，命中加速清单的域名回本机解析结果，其余原样转发上游（默认 `223.5.5.5:53`）。用于覆盖 hosts 方案管不到的三类流量：应用自带 DoH/DoT、IPv6 优先、安全软件回写 hosts。需自行把系统 DNS 指向 `127.0.0.1` 才生效；端口冲突时改 `LocalDnsPort`，不会改动系统代理与注册表网络设置。
- 日志：运行、连接失败、故障、原生崩溃 minidump 分类落盘。
- 通用包：单包内置多 RID 载荷，本机真实运行时长达标后自动清理其他架构载荷。
- 敏感操作二次确认：写 hosts、还原 hosts、装根证书、覆盖配置档前先弹确认层，说清「会改什么、怎么退回去」，不再靠系统 UAC 兜底。
- 配置档：把当前 `config.json` 整体存成「办公 / 家里 / 精简」等命名快照，一键切换（切换前自动留底 `profiles\_before-switch.json`，重启生效）。界面在设置页「配置档」，命令行 `--profile-list/--profile-save/--profile-use/--profile-delete`。
- 规则源离线兜底：同步失败时明说「沿用本地已存的 N 份包」，并记录上次成功同步时间（`rulepack-feed.json`），不清空清单。

## 安装（Windows）

发布包是「便携 + 可选安装」双形态，同一份 zip 两种用法：

**便携**：解压后直接双击 `Tongtu.exe`，不写任何安装信息，删目录即卸载。

**安装到当前用户**（不需要管理员权限）：

```powershell
# 在解压目录里执行
powershell -ExecutionPolicy Bypass -File .\install-windows.ps1

# 装到自定义目录、不建桌面图标、装完不启动
powershell -ExecutionPolicy Bypass -File .\install-windows.ps1 -InstallDir D:\Apps\Tongtu -NoDesktop -NoStart
```

安装脚本做的事只有三件，全部在**当前用户**范围内：
- 把三个单文件程序复制到 `%LOCALAPPDATA%\Programs\Tongtu`（可 `-InstallDir` 改）；
- 建开始菜单与桌面快捷方式（`-NoDesktop` 可省）；
- 写一条当前用户的「应用和功能」卸载项（`HKCU\...\Uninstall\Tongtu`）。

它**不碰系统目录、不改系统代理、不改 hosts** —— 加速方式仍由程序里的开关决定。重复执行即覆盖升级。

**卸载**：设置 → 应用 → 已安装的应用 → 「通途 Tongtu」；或执行安装目录里的 `uninstall-windows.ps1`。
卸载默认**保留**数据目录 `%LOCALAPPDATA%\Tongtu`（配置、规则包、日志），重装可接着用；要一起删就加 `-PurgeData`。

## Linux / macOS（命令行）

界面版仅 Windows；Linux、macOS 请使用 CLI。详见 [docs/linux-quickstart.md](docs/linux-quickstart.md)。

```bash
git clone https://github.com/xxi546379-lang/tongtu.git
cd tongtu
dotnet build src/Tongtu.Cli -c Release
# 可执行一般在 src/Tongtu.Cli/bin/Release/net8.0/
./tongtu-cli --selftest
./tongtu-cli --serve
```

也可从 [Releases](https://github.com/xxi546379-lang/tongtu/releases) 下载对应平台的 `tongtu-cli-*-linux-*.tar.gz` / `osx-*.tar.gz` 预编译包。

## 与其他方案对比

| | 通途 Tongtu | 改 hosts 手填 IP | dev-sidecar 类工具 |
|---|---|---|---|
| 解析 | DoH 优先 + plain DNS/固定 IP 回退，失败 IP 进负缓存排除 | 靠外部 IP 源，失效要等人工更新 | 内置 IP 源，多为定时拉取 |
| 接管方式 | hosts（可选）+ 本地 DNS（可选）+ CONNECT/SOCKS5 代理，可混用 | 只有 hosts | hosts + 系统代理 |
| 解密面 | 可只走隧道、不装根证书的部分也能用；开启 MITM 才签证书 | 无解密 | 通常完整 MITM |
| 可回滚 | 退出还原 hosts / 系统代理，原状态有记录；卸载默认保留数据 | 需手工改回 | 视实现 |
| 客户端适配 | 浏览器、git、curl 直连；另给 SOCKS5 入口给只认 SOCKS5 的终端工具 | 只对支持 hosts 的程序有效 | 依赖系统代理的才有用 |
| 诊断 | 分类日志、崩溃 minidump、一键诊断包 | 无 | 有日志但一般不打包 |
| 系统改动 | 只碰 hosts 与当前用户代理设置，不写注册表网络配置 | 只碰 hosts | 常见写系统代理/证书 |
| 体积 | 单文件自包含（约 160 MB zip 三件套） | 零 | 依赖运行时 |

## 运行环境

- 运行时：.NET 8（RollForward 兼容更高版本运行时）。
- 界面版 / 托盘常驻版：仅 Windows。
- 命令行版与核心库：可在 Windows、Linux、macOS 构建运行。
- 已实测（CI 原生 runner 或实机跑通自检 + 服务冒烟）：win-x64、win-x86(WOW64)、win-arm64、linux-x64、linux-arm64、linux-musl-x64(Alpine 容器)、osx-x64、osx-arm64；linux-musl-arm64 为历史轮次真机/模拟通过，本轮仅编译与格式核验。

## 开发环境与技术栈

- **开发机**：Windows 11 x64（NT 10.0.26300，AMD64）。
- **SDK**：.NET SDK 10.0.404；项目目标框架 `net8.0`（`RollForward=LatestMajor`，兼容更高运行时）。
- **语言**：C#（LangVersion latest，`Nullable enable`，`ImplicitUsings enable`）。
- **解决方案结构**：
  - `Tongtu.Core`：代理核心库，依赖 ASP.NET Core 共享框架（`Microsoft.AspNetCore.App`）、[Yarp.ReverseProxy 2.2.0](https://github.com/microsoft/reverse-proxy)、[DnsClient 1.7.0](https://github.com/MichaCo/DnsClient.NET)。
  - `Tongtu.App`：Avalonia 11.2.3 桌面界面（Desktop + Fluent 主题）。
  - `Tongtu.Resident`：.NET 8 Windows 平台 WinForms 托盘常驻。
  - `Tongtu.Cli`：纯控制台命令行。
  - `Tongtu.Tests`：xUnit 单元测试。
- **构建工具链**：`dotnet` CLI；发布打包为 PowerShell 脚本（`scripts/`），无第三方打包框架。

## 复刻源码并自行打包

任何人可完整克隆仓库、本地构建、自测并重新出方案 A 精简包：

```bash
# 1. 克隆
git clone https://github.com/xxi546379-lang/tongtu.git
cd tongtu

# 2. 还原 + 构建
dotnet restore
dotnet build Tongtu.sln -c Release

# 3. 单元测试：证书名校验、SNI 解析、规则匹配、配置归一化、IP 失败缓存、CONNECT 目标校验
dotnet test tests/Tongtu.Tests/Tongtu.Tests.csproj -c Release

# 4. 自检：解析并复验所有探测域名
dotnet run --project src/Tongtu.Cli/Tongtu.Cli.csproj -c Release -- --selftest

# 5. 自行出全部发布归档（方案 A 精简包 + 方案 B 通用包；未验证包按条件产出），产物落在 dist/
pwsh scripts/build-release.ps1
```

> 不打包时直接源码运行：`dotnet run --project src/Tongtu.Cli/Tongtu.Cli.csproj -c Release -- --serve`（另需 `--apply-hosts` 写入 hosts，或配置系统代理走 CONNECT 端口）。

## 发布产物

两套方案，均由 `scripts/build-release.ps1` 生成到 `dist/`，再由 `scripts/upload-release.ps1` 挂载到 Release；本体为自包含单文件，目标机器无需安装 .NET 运行时。

> 自 `0.0.0.34` 起，Unix 交付包（`tongtu-<版本>-<rid>.zip`，由 `scripts/pack-unix.ps1` 产出）**同时包含图形界面与 CLI**：`Tongtu` 是界面（与 Windows 同一套 Avalonia XAML），`Tongtu.Cli` 是命令行。`0.0.0.33` 及更早的 Unix 包只有 CLI。
> 下表中 `tongtu-cli-*` 是 `build-release.ps1` 的另一条链路（CI 分架构 CLI 载荷），与本节的跨平台界面包不要混淆。

### 方案 A：分 RID 精简包（推荐）

按平台下载对应归档，只含本平台本体 + 默认配置，无打包脚本、无调试符号。

| 归档 | 平台 / 架构 | 形态 | 验证状态 |
|---|---|---|---|
| `tongtu-<版本>-win-x64.zip` | Windows x64 | 界面版 + CLI + 常驻版 | 已实测 |
| `tongtu-cli-<版本>-win-x86.zip` | Windows x86（WOW64） | CLI | 已实测 |
| `tongtu-cli-<版本>-win-arm64.zip` | Windows ARM64 | CLI | 已实测（CI 原生 ARM64 runner） |
| `tongtu-cli-<版本>-linux-x64.tar.gz` | Linux x64（glibc） | CLI | 已实测 |
| `tongtu-cli-<版本>-linux-arm64.tar.gz` | Linux ARM64（glibc） | CLI | 已实测（CI 原生 ARM64 runner） |
| `tongtu-cli-<版本>-linux-musl-x64.tar.gz` | Alpine x64（musl） | CLI | 已实测（runtime-deps Alpine 容器） |
| `tongtu-cli-<版本>-linux-musl-arm64.tar.gz` | Alpine ARM64（musl） | CLI | 历史轮次通过，本轮格式核验 |
| `tongtu-cli-<版本>-osx-x64.tar.gz` | macOS Intel | CLI | 已实测（CI 原生 Intel runner） |
| `tongtu-cli-<版本>-osx-arm64.tar.gz` | macOS Apple Silicon | CLI | 已实测（CI Apple Silicon runner） |

### 方案 B：通用包（已验证 / 未验证）

- **已验证通用包** `tongtu-<版本>-universal-verified.zip`：Windows 三形态 + 已验证/历史 RID 载荷（`win-x86`、`win-arm64`、`linux-x64`、`linux-arm64`、`linux-musl-x64`、`linux-musl-arm64`、`osx-x64`、`osx-arm64`，位于 `runtimes/<RID>/`）。本机稳定运行达到阈值后，自动清理其他架构载荷，只保留本机本体。
- **未验证通用包** `tongtu-cli-<版本>-unverified-runtimes.zip`：仅放未真机验证 RID 的 CLI 载荷，无 Windows 本体；**仅编译通过、不保证可运行**，仅供对应平台用户自测。本轮所有 RID 均已实测或历史通过，**不产出未验证包**；后续新增未实测架构时再随版本生成。

### 校验和

每个归档在 `SHA256SUMS.txt` 内附 SHA256。校验方式：

- Windows：`Get-FileHash <归档> -Algorithm SHA256`，与清单比对。
- Linux / macOS：`sha256sum -c SHA256SUMS.txt`。

> 状态口径：**已实测**＝本轮在对应环境跑通自检与服务冒烟；**历史**＝过往轮次真机/模拟通过，本轮仅编译与二进制格式核验；**仅编译**＝尚未在目标系统运行。

> Alpine（musl）原生部署：基础 Alpine 镜像需先 `apk add --no-cache libstdc++ libgcc`，或直接使用 `mcr.microsoft.com/dotnet/runtime-deps:8.0-alpine` 一类已带原生 C++ 依赖的环境；缺依赖时二进制报 `__cxa_pure_virtual` / `std::exception` 等符号重定位失败（exit 127）。

> 许可声明：所有归档根目录（以及通用包内各 `runtimes/<RID>/` 载荷目录）均随附 `LICENSE`（MIT）与 `THIRD-PARTY-NOTICES.txt`（第三方组件名称、版本、许可清单）。

## 安全与风险说明

- 程序会在当前用户信任区安装一个**本地私有根 CA**，仅用于本地 MITM 解密；不向其他机器或第三方导出密钥。
- 接管域名时会改写本机 `hosts`；不修改系统代理注册表，程序自身端口被占用时仅更换监听端口。
- 私有 CA 由本机自签并随程序发布空吊销清单（`tongtu-leaf.crl` / `tongtu-root.crl`，挂在 CONNECT 端口的 `/tongtu-*.crl`），叶证书与中间 CA 都带 CRL 分发点；0.0.0.46 起 `curl.exe` 这类强制吊销检查的客户端也能正常握手，无需 `--ssl-no-revoke`。
- 更新包仅做 SHA256 完整性校验（校验值取自 GitHub API 的 `digest`）。**发布包当前没有 Authenticode 签名**：签名需要代码签名证书（私钥资产，不能进仓库）。仓库已提供 `scripts/sign-release.ps1`，拿到证书后一条命令即可签完并逐文件验签；脚本在缺证书时直接以退出码 2 失败，不会生成假签名。`-SelfTest` 可用临时自签证书验证脚本链路（已实测通过）。
- 国内直连 GitHub 资产主机（`release-assets.githubusercontent.com`）实测只有几 KB/s，因此下载更新包时会在**直连过慢后自动改走公共镜像**（默认 `gh-proxy.com`、`ghfast.top`）。镜像只负责搬运字节，内容必须与清单里的 SHA256 一致才会落盘，不一致直接丢弃；清单没有 SHA256 时不会使用镜像。可在配置里用 `UpdateUseMirrors: false` 关闭，或用 `UpdateMirrors` 换成自建镜像。
- 本工具仅用于改善自有开发环境的网络访问，使用前请遵守当地法律法规与目标站点条款。

## 已知限制

- 更新源默认指向本仓库的最新发布（`UpdateFeedUrl` 留空即用内置地址），可自行改成自建清单。
- 自动升级只在 Windows 上可用（依赖 PowerShell + robocopy 进程模型）；其他平台会解压到暂存目录并提示手动替换。
- Windows 自动升级会排除更新包里「本机原本没有的另外两个形态」的可执行文件，避免界面版目录被塞入 CLI 与常驻版。
- 非 Windows 平台的界面、托盘、常驻自启能力尚未适配。
- 部分被污染网络下，个别域名可能出现证书复验失败，多为解析到污染 IP 导致。
- 按 SNI 被干扰的域名，本地加速手段无解：实测 `camo.githubusercontent.com` 与本机同一批 185.199.x 边缘上 TLS 握手要 11.7 秒（`media.githubusercontent.com` 只要 0.67 秒），超过 CONNECT 的 8 秒总预算，经 CONNECT/PAC 一律 502、经 hosts 直连 500。直连该 IP 手工请求能通，说明瓶颈在 SNI 维度而不是 IP，只有走境外出口才能改善。
- 走 CONNECT / SOCKS5 代理进 MITM 的连接**不协商 HTTP/2**，一律按 HTTP/1.1 转发：实测把上游协商到的 `h2` 透传给客户端后，未编译 h2 支持的 Schannel 客户端（本机 `curl.exe` 即典型）会在握手阶段直接报 `SEC_E_UNSUPPORTED_FUNCTION`（0x80090302），整条连接挂掉，代价大于收益。裸隧道（未接管域名）仍可正常协商 `h2`。
- 0.0.0.45 及更早版本签发的证书没有吊销信息，走 Schannel 且强制吊销检查的客户端（典型是 `curl.exe`）会报 `CRYPT_E_NO_REVOCATION_CHECK`（0x80092012）；0.0.0.46 起已随包发布本机自签 CRL 解决。若把 CONNECT 端口（默认 38457）用防火墙挡住，这条本机 CRL 取不到，严格吊销检查的客户端仍会提示无吊销信息。

## 协议

本项目基于 [MIT License](LICENSE) 发布，允许商用与二次分发。

