## 0.0.0.36
新增「境外出口 + 境内外自动分流」：让国内用不了的境外站点与 AI 类客户端走境外出口，其余流量照常直连。

- **独立端口、独立链路**（默认 `127.0.0.1:38459`）：只做「查清单 → 经上游建 TCP → 双向转发」，
  不含证书、不参与选路评分。刻意不塞进 `ConnectProxyServer` —— 那条链路已经背着 GitHub 加速与
  MITM 重签，任何改动都可能拖坏主功能。出口挂掉最多是这一个端口不通，加速通道与其它五个端口零影响。
- **两种协议入口**：HTTP `CONNECT`（浏览器 / PAC）与 SOCKS5（Telegram、Discord、各类 CLI 客户端各填一次）。
  两者都只放行清单内域名，清单外一律拒绝（HTTP 403 / SOCKS5 reply `0x02`），不会变成新的开放代理。
- **上游支持 `socks5://` 与 `http://`**，带用户名密码（含 `%40` 这类转义）。解析失败会给一句能照做改的提示，
  不接受的形态（如 `https://` 上游）直接说清只支持哪两种。日志与界面里地址一律打码成 `user:***@`。
- **境外域名清单**：默认 70 余条（AI 服务、Google 全家桶、X/Telegram/Discord、开发与包管理），
  界面里可整份编辑（每行一个）。**刻意不含 `github.com`**：GitHub 已由加速通道接管，两边抢同一域名只会互相拖死；
  真要让 GitHub 走境外 IP，自己加进清单并先关掉 hosts 接管。
- **PAC 三档生成**：本地加速域名 → `127.0.0.1:38457`、境外域名 → `127.0.0.1:38459`、其余 `DIRECT`；
  出口不可用时浏览器按 `; DIRECT` 回落，不会整片打不开。同一域名两边都命中时加速优先（本地比绕境外快）。
- **出口自检 `--exit-check`**（界面「检测出口」按钮同一实现）：三件事一次说清——出口连得上吗、
  出口 IP 和直连是否不同、清单站点能否打开。IP 回显源按淘宝 → ipip → ipify → ifconfig.me 顺序试，
  同时接受 IPv4/IPv6（只认 IPv4 时，走 IPv6 出口的宽带会被误判成「取不到 IP」）。
- **明确不做**：全局 TUN / 改系统代理 / 改注册表网络配置 / 建虚拟网卡。想用这条通路，
  让浏览器走 PAC，或让客户端把自己的代理填成 `127.0.0.1:38459`。程序不内置、不代收、不分发任何节点。

回归与验证：`dotnet build` 0 警告 0 错误，单元测试 **1151/1151 通过**（新增 20 条出口用例）。
端到端用「本机自建 SOCKS5 上游 + 真实 TLS 目标」实测：HTTP CONNECT 经出口访问清单内站点 `200`（0.18 s）、
SOCKS5 经出口 `200`（0.14 s）、清单外域名两种协议均被拒绝并落一条 `exit-deny` 日志；
`--exit-check` 正确识别出「经出口与直连同一 IP」（本地回环上游的预期结论）。

## 0.0.0.35
全项目回归测试后修掉的四个缺陷（都是「看着像正常，实际功能没生效」那一类）：

- **`--config` 指向不存在的文件时会静默用默认配置**：旧逻辑只认路径、不认文件是否存在，
  路径打错（或大小写错、盘符错）时程序照常起，用户以为自定义端口 / 接管域名在生效，其实全是默认值。
  现在文件不存在直接报错退出（`exit 2`，提示「配置文件不存在：<路径>」）；文件存在但 JSON 写坏时
  仍允许回落到默认值（**不覆盖用户文件**），但会往 stderr 打一行明确告警，不再无声无息。
- **`--clean-certs` 清不掉历史根证书**：该命令此前只清理中间 CA 存储（`CurrentUser\CA` 与机器级 CA），
  根存储（`CurrentUser\Root`）一张都不动。实测本机信任区已经堆了 3 张同名 `CN=Tongtu Root CA`，
  点「清理证书」后仍是 3 张。现在同一条命令把根存储里**非当前在用**的证书一并清掉，
  实测清掉 2 张历史根 + 10 张历史中间 CA，当前这套（指纹 `B9CE2F85…`）保留，HTTPS 不受影响。
- **非 Windows 导出的根 CA 是 DER，命令行工具读不了**：`cacert/tongtu-root-ca.cer` 一直是
  `X509ContentType.Cert`（DER 二进制），而 Linux 启动提示与 quickstart 都让用户拿它去
  `update-ca-certificates` / `curl --cacert`。`curl --cacert <DER>` 会直接报
  `error setting certificate file`、`did not add any certificates from CA file` 并中断请求，
  用户只会看到「加速把 HTTPS 弄坏了」。现在**同时**导出 `tongtu-root-ca.pem`（同一张证书的 PEM 文本），
  安装指引、`docs/linux-quickstart.md`、`docs/macos-quickstart.md` 统一指向 `.pem`；
  Windows 侧继续用 `.cer`（certutil / 双击安装 / X509Certificate2 都认）。
- **cmd / PowerShell 5.1 里 CLI 中文全乱码**：程序输出 UTF-8，而这两个宿主按控制台代码页（简体中文 936）
  解码子进程输出，于是「写入 hosts」显示成「鍐欏叆 hosts」。`InvariantGlobalization` 下拿不到 GBK 编码器，
  改不了输出编码（且管道 / 重定向仍该保持 UTF-8），改为在代码页不是 65001 时用纯 ASCII 提示一句
  `chcp 65001`，走 stderr，不污染 `--pac` 之类要重定向取内容的输出。

回归与验证：`dotnet build` 0 警告 0 错误，单元测试 **1131/1131 通过**；Linux（Ubuntu 22.04 + Xvfb）
实机跑通 `--version / --runtime-id / --selftest / --resolve / --pac / --serve`（四端口监听、
MITM 反向代理 302、CONNECT 隧道 302 0.53 s、SSH 转发监听、巡检 8/10），`--profile-*` 与
`--check-update` 在 Windows 侧全流程通过。

## 0.0.0.34
Unix 交付包补上图形界面（0.0.0.33 及更早的 Linux / macOS 包里只有 CLI）：
- `scripts/pack-unix.ps1` 现在先 publish `Tongtu.App`（产物名 `Tongtu`）再 publish `Tongtu.Cli`，四个 RID 的包里
  同时有界面与命令行。界面与 Windows 是同一套 `App.axaml` / `MainWindow.axaml`，没有为 Unix 另写 UI；
  Avalonia 的 X11 / macOS 后端本来就在 `Avalonia.Desktop` 里，`Tongtu.App.csproj` 一处不用改。
- `run.sh` 补图形界面入口与依赖提示：缺 `libx11-6 / libice6 / libsm6 / fonts-noto-cjk` 时报什么、怎么装；
  macOS 补 `xattr -d com.apple.quarantine` 放行命令。
- 体积：linux-x64 40.9 MB → 91.3 MB、osx-arm64 39.5 MB → 82.7 MB（多一个 50 MB 左右的自包含界面可执行）。
- 实测：Ubuntu 22.04 + Xvfb 起 `./Tongtu`，侧栏 / 加速面板 / 域名表 / 运行状态 / 引导弹窗与中文渲染全部正常，
  版本号显示 `v0.0.0.34 测试版`（截图 `测试/截图/ui-0034-linux-home.png`）。
- macOS 侧仅编译通过（本机无 Mac 真机），渲染与交互以 Linux / Windows 实测为准。
- `docs/linux-quickstart.md`、`docs/macos-quickstart.md` 同步改写，不再声称「只有 CLI」。

## 0.0.0.33
第二轮代码压缩（只删重复与死配置，不改任何对外行为）：
- 删掉常驻进程里重复的 `PortInspector`（120 行）：它和 Core 的 `PortGuard` 做的是同一件事
  （netstat 解析 + 一句话占用结论），连 `Parse` / `ExtractPort` / `GetProcessName` 三段实现都逐字相同。
  现在统一走 `PortGuard.FindListeners`，并在 `PortGuard` 上补一个 `DescribeOccupied`（文案沿用原来的）。
  两版原本有两个语义差异，按更严格的一侧统一：越界端口（0 / 99999）不再返回、同一端口的 IPv4+IPv6 双栈行只留一条。
- 测试工程 39 份复制粘贴的 helper 收敛到 `TestEnv`：`NewTempDir` 原来在 20 个测试类里各抄一份、
  `NewResolver` 9 份、`FreePort` 4 份、`TryDelete` 4 份、`FindShippedConfig` 2 份。
- 删掉 6 条从未被任何元素挂上的死样式（`Border.tag` / `Border.tile` / `Button.link` / `Button.link:focus-visible` /
  `TextBlock.weaker` / `TextBlock.dot.accent`）和一个没人用的图标几何 `IconUpdate`。
- 账：生产 C# 30,443 → 30,347 行、测试 17,644 → 17,491 行、XAML 2,006 → 1,971 行（合计 −396）；
  1131 个单测全绿，编译 0 警告。
- 顺带做了一轮安全面核查（只核查、未改代码）：没有硬编码凭据；`src` 里没有任何注册表网络写入；
  外部命令只起 netstat / netsh / explorer / open / xdg-open 且不经 shell；监听全部绑回环地址。

## 0.0.0.32
界面深度优化（只动外观与排版，不改任何功能与交互逻辑）：
- 令牌与字阶：深色底压到 `#0E1116`、卡片 `#171C23`、发丝线半透白；正文两档提对比；
  新增 `SurfaceHi / Ink4 / AccentHover`，浅色字典同步补齐同名键（缺键会让 `DynamicResource` 在浅色下回落成错色）；
  字号不再「卡片标题 15 / 正文 13」只差 2px 且同色，改成 20 SemiBold 页标题 + 13 SemiBold 小标题 + 12.5 正文的三档断崖。
- 强调色收敛到单一角色：原来青绿铺满整屏（开关、数值、按钮、选中态），现在只出现在「主操作」和「正在生效」上，
  主按钮 hover 直接换色而不是降透明度（降透明度会让青绿发灰），新增 `Button.danger` 给「停止」用同一个幽灵壳只换警示色。
- 加速面板：「运行状态」卡原来是七行小字糊成一块，改成 4 条带发丝行线的键值行；链路串 `hosts → … · CONNECT … · SOCKS5 …`
  装进深底等宽块，读起来像终端输出而不是一句人话；空态从「一片空白 + 一个孤零零的圆环」改成引导态——
  一句话说清测什么 + 「立即测速」主按钮 + 时间预期；没有样本时不再画只有一根尖的折线。
- 快捷操作五个入口原来是一行行纯文字，认不出是入口，现在统一 16 网格线图标 + 悬停箭头。
- 诊断页：标题行不再塞一百多字口径说明（会被挤成被裁断的公告），拆成「选域名 + 重新诊断」一行，
  加一条状态带（结论在左、口径在右、全文进 Tooltip）；五步卡与结论区各下移一行。
- 设置页右列不再大片留白（列宽 `*,20,*` → `1.12*,20,*`），并把从未定义过的样式类 `body-strong` 改回 `strong`
  （原写法不报错但也不生效，字重一直是默认值）。
- 「根证书 有效」是状态词不是量级读数，字号从 28 降到 20，不再和旁边三个数字抢同一视觉重量。

## 0.0.0.31
代码压缩第一轮（纯重构，不改变任何行为与界面）：
- 新增 `ProcessRunner`：把「起外部命令 → 并发读两路管道 → 超时杀进程」收成一处，
  HostsFileService / PortGuard（两处）/ PortInspector / ResidentRecovery / Supervisor /
  CertService / CertStoreCleaner / FileSystemHardening 九处复制粘贴改为调用它。
- 新增 `SafeFile.PromoteTemp`：临时文件 + 原子替换（Replace，失败退化 Move）的 7 处写法收成一处
  （配置、累计时长、常驻设置、常驻状态、会话、hosts、常驻恢复）。
- 四个代理入口（443 前端 / CONNECT / SOCKS5 / SSH·Git 转发）共用 `ProxyAcceptLoop` 与 `ProxyShutdown`：
  接入循环、停机序列各一份。
- `ConnectProxyServer` 三处「隧道排干 → 关套接字 → 等两个泵任务」收成 `DrainTunnelAsync`。
- `UpdateService.DownloadAsync` 三处「下载一次 → 记来源 → 失败记账」收成本地函数 `TryAsync`。
- 常驻进程的 `SystemProxyManager` 改为委托界面版同款 `SystemProxySwitch`（不再维护第二份快照/还原实现），
  并删掉一个没有任何调用方的 `EnsureCleanState`。
- 新增 `RuntimeElevation.IsAdministrator`：界面版、启动器、常驻进程、证书清理 4 处管理员判断收成一处。
- 打包脚本共用 `scripts/_pack-common.ps1`（版本号读取 + SHA256SUMS 写入）。
- 账：生产 C# 30,980 → 30,443 行（−537），脚本 1,036 → 1,025 行；1131 个单测全绿。

## 0.0.0.30
- 「需注意」和「可达」不再互相打脸：诊断摘要改成「通但有隐患 N」，建议区直接写明两个口径的关系——
  首页「可用域名 10/10 · 全部可达」只看探测域名 TCP 能否连上，诊断看的是五步（DNS/TCP/TLS/证书/内容）。
  同一时刻「10/10 可达」配「7 个隐患」是正常的，以前并排放着像 bug。首页「可用域名」也加了同口径提示。
- 升级时清旧版残留：安装脚本新增清理段，删掉 `_legacy\`、非单文件发布时代的 `runtimes\`，
  以及不在本版清单里的 `*.dll / *.pdb / *.xml / *.deps.json / *.runtimeconfig.json`（只认运行时产物，不动别的东西）。
- 卸载不再吞错误：删除安装目录失败时清只读属性重试，仍失败则逐条列出剩余文件与位置，不再一句「失败」了事。
- 待补清单收口：只留还没做的实质问题和明确不做的项，「补历史 tag、自动发版 workflow、界面改版」
  这类纯台账与观感项按判定撤掉并写明为什么不做；清单本身转回本地开发目录，不再随仓库发布。

## 0.0.0.29
- 敏感操作先确认：写 hosts、还原 hosts、装根证书、覆盖配置档这四件事，原来点一下就直接执行、只靠系统 UAC 兜底，
  现在先弹一层确认，写清「会改什么、怎么退回去」，取消即不动任何系统状态。
- 配置档（多配置切换）：把当前 `config.json` 整体存成命名快照（办公 / 家里 / 精简），一键切回；
  切换前自动留底 `profiles\_before-switch.json`，选错档能整份退回去；重启生效。界面在设置页，CLI 新增
  `--profile-list` / `--profile-save` / `--profile-use` / `--profile-delete`。
- 规则源离线兜底：同步失败时不再只丢一句「失败」，而是说明「沿用本地已存的 N 份包」并带上上次成功同步时间
  （`rulepack-feed.json`），清单不会被清空。
- 根证书临期引导：到期前 90 天起，证书提示会带「还有 N 天到期，建议点安装证书换新证」，旧证换新时自动清理。
- 设置页高级项折叠：域名清单、主站接管开关、在线规则源与规则格式收进折叠区，首屏先给常用动作。
- 文档：新增 `docs/faq.md`（打不开、证书不受信任、命令行报证书错、端口占用）与 `docs/macos-quickstart.md`；
  待补清单重写为「只列没做的」，删掉早已实现却被写成待办的那部分。

## 0.0.0.28
- 域名诊断快 20 倍：10 个域名原来是一个接一个测、每个域名把 6 个候选全测完，实测一整页要 66–85 秒；
  现在三个域名同时测、拿到第一个能通的就收手，同一网络下 3.3 秒出结果，判断结论与原来逐项一致。
- 诊断进行时自动让后台巡检歇着，跑完再拉起：两边不再抢同一条链路，诊断结论不会被「并发挤超时」污染。

## 0.0.0.27
- 默认不再接管 github.com / api.github.com：主站被接管后 TLS 由本地证书重签，会打断登录、OAuth 授权、
  GitHub CLI / IDE 换 token（连接器卡在「未连接」、gh 换 token EOF 都是这个原因）。加速资产域名不变。
- 新增设置项「同时接管 GitHub 主站」，需要主站提速的用户可自行打开；旧配置里固化的主站接管会自动收敛。
## 0.0.0.26
- 域名诊断页建议卡：hosts 已接管时按钮改为「还原 hosts」，不再劝你重复写入。
- 选路明细（`可用候选仅 N 个，并入内置边缘地址池…`）降为明细级，日志页的关键事件不再被它刷屏。

## 0.0.0.25
- 规则包说明文案与行为对齐：hosts 当场同步，只有导出的 PAC 需要重新导出。

## 0.0.0.24
- 启用/撤销规则包后立刻按新清单重写 hosts，不再等下一轮巡检；撤销时撤掉的域名也不会残留指向本机。
- 在线规则源占位文案改为「粘贴规则源地址（留空=不在线同步）」，同步失败有兜底提示，不再停在「正在同步…」。

## 0.0.0.23
- 导出 PAC 的结果提示从卡片最底部挪到「快捷操作」标题下：窗口不高时原来那行会落在可视区外，点完像没反应。
- 状态语「全部可达，但延迟偏高」改为「全部可达，但个别节点偏慢」：分数常被最慢的单个样本拉下来，说成整体延迟高会误导。

## 0.0.0.22
- 加速面板「快捷操作」新增「以管理员身份重启」：非管理员启动时一键弹 UAC，确认后带着 hosts 接管、443 监听回来，不用再自己找右键。

## 0.0.0.21
- 裸隧道优先改为默认：codeload / githubassets / githubstatus / github.io 等域名不再因为自签证书被 git、curl 拒绝。
- 普通权限启动不再往日志刷「Access to the path 'hosts.tongtu.bak' is denied」红色报错，改成一条明确的中文提示。

## 0.0.0.20
- 修 git / curl 等命令行工具连不上 GitHub：这类工具走 Windows schannel 且严格校验吊销，
  自签 MITM 证书一律被拒（CRYPT_E_NO_REVOCATION_CHECK）。现在 github.com / api.github.com /
  *.githubusercontent.com 优先走裸隧道（上游真证书），被 SNI 阻断时才回退 MITM。
  `git clone/push`、`curl` 不再需要 `sslVerify`/`--ssl-no-revoke` 之类的开关。

## 0.0.0.19
- 加速方式新增三档一键预设：标准（hosts + CONNECT + SOCKS5）、仅代理（不写 hosts，退出不残留系统改动）、
  仅 hosts（关掉代理入口，少两个监听端口）。
- 预设按钮下方就地显示切换结果；非管理员点「仅 hosts」时明确提示「hosts 未写入，需要以管理员身份运行」，
  不再假装成功。
# 变更记录

版本号只来自 `Directory.Build.props`；每条按「用户能感知的变化」写，内部重构单独标注。

## 0.0.0.18（2026-12-31）

- **新增 Windows 用户级安装器**：`scripts/install-windows.ps1` 把三个单文件程序装到
  `%LOCALAPPDATA%\Programs\Tongtu`，建开始菜单/桌面快捷方式，并在「应用和功能」登记卸载项；
  不需要管理员权限，重复执行即覆盖升级。
- **新增对应卸载器** `scripts/uninstall-windows.ps1`：清快捷方式、卸载项与安装目录，
  默认保留数据目录（配置/规则包/日志），`-PurgeData` 才一起删。删除自身所在目录前会把脚本
  挪到临时目录再删，避免「删不掉自己」。
- 发布包仍是同一份 zip，便携与安装两种用法并存。
- 文档：README 补「安装（Windows）」与「与其他方案对比」表；根目录首行版本号改正（此前停在 0.0.0.4）。

## 0.0.0.17（2026-12-30）

- 规则包列表加「删除」入口（仅导入包可见）：删除前先撤销该包带来的域名与规则，再删
  `rulepacks\` 里的文件，避免 hosts 里留下找不到来源的域名（FB-450）。

## 0.0.0.16（2026-12-30）

- 导入的规则包落盘到 `rulepacks\`，重启后仍在列表里（FB-449）。
- 在线规则源：填入规则源地址可一次同步多份包；只下载入库，不自动启用。

## 0.0.0.15（2026-12-30）

- 状态页改为结论化表达：当前模式、证书是否信任、加速是否生效、Top 流量域名一眼可见。
- 新增 SOCKS5 入口（默认 `127.0.0.1:38456`）：给终端里只认 SOCKS5 的 git / 客户端用，
  请求转交本机 CONNECT 通道；只做协议翻译，不额外解密（FB-448）。

## 0.0.0.14（2026-12-30）

- 界面复查修复：日志页滚动跟随、设置页开关状态与文案不一致等问题（FB-445~447）。

## 0.0.0.13（2026-12-29）

- 系统代理一键开关：写入前记录原状态，关闭/退出时还原，可回滚。
- 首次启动引导：证书 → 加速方式 → 自检 三步向导，可跳过，跳过状态持久化。
- 规则包：内置五份（npm/Yarn、Docker Hub、Hugging Face、PyPI、VS Code 扩展市场），
  支持导入本地 JSON 包并启用/撤销。

## 0.0.0.12 及更早

见 `docs/taskbook.md`（随仓库发布的缺陷与验证记录）与历史提交。
