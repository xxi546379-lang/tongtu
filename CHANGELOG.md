## 0.0.0.53
界面版「检查并安装」也要把目标版本号带进回执：之前只在命令行传了版本，界面版那条路径的提示会退化成「更新已完成」，
用户看不到升到了哪一版。现在两条路径都写 X.Y.Z。

## 0.0.0.52
0.0.0.51 的真机实测暴露了回执的时序问题：回执写在健康检查通过之后，而新版本在拉起后两三秒就开始启动并读回执——
写盘比读盘晚 6 秒，用户重启后依旧「什么都没发生」，文件要留到下一次启动才被消费。

- **修复（P2）**：把成功回执（`ok:true`）改到**拉起新版本之前**写；回滚路径仍在重启旧版本之前写 `ok:false`。
  实测复现：新版本 19:39:11 启动、回执 19:39:17 才落盘。修正后由 0.0.0.51 「检查并安装」到 0.0.0.52，
  新版本启动即读到回执并写日志「自动更新完成：已更新到 v0.0.0.52」，文件读完即删。

## 0.0.0.51
这一轮查的是「自动更新这条链到底好不好用」：检查 → 下载 → 校验 → 解压 → 替换 → 重启 → 判活 → 回滚，逐环节看有没有断点。

- **缺口（功能）**：自动更新只做在界面版里。命令行只有 `--download-update`，下载完就结束了，运维和无人值守场景
  只能手工解压覆盖——等于自动更新只实现了一半。新增 `--apply-update`（可配 `--install-dir <目录>`），
  与界面版走同一条替换链路。
- **可用性（结果不可见）**：替换脚本跑完什么都不留，用户重启后界面和更新前一模一样，不知道是「装好了」还是
  「回滚了」。现在脚本在成功 / 备份失败 / 复制失败 / 判活失败四条路径上都往安装目录写 `update-result.json`
  （`ok`、`version`、`detail`），新版本启动时读取、写日志、显示「已更新到 vX」或「上次更新未能完成（原因），已回退」，
  读完即删。
- **隐患（P3）**：脚本拉起新版本时没给 `-WorkingDirectory`，子进程继承脚本的当前目录（可能是 `System32`），
  任何依赖相对路径的读取都会落到错误位置。四个拉起点统一钉成安装目录。
- 新增单测：`ApplyScript_WritesResultReceiptForSuccessAndRollback`、`ApplyScript_RelaunchesWithWorkingDirectorySet`。

## 0.0.0.50
这一轮是「接管别把别人的代理掐死」：系统代理开关默认仍是关闭，只有用户主动点才挂 PAC；
挂上之后非目标流量必须原样交回用户原来的代理。

- **修复（P1）**：PAC 的兜底一律写死 `DIRECT`。WinINET 一旦有 `AutoConfigURL` 就用 PAC 结果替代 `ProxyServer`，
  所以「用户本来开着 Clash/V2Ray 之类（`ProxyEnable=1`、`ProxyServer=127.0.0.1:7890`），再点通途的系统代理开关」
  会让**所有不在加速清单内的流量从走 Clash 变成直连**——等于本程序一开接管，别人的代理软件就废了。
  现在 PAC 里生成 `TONGTU_FALLBACK`：按注册表当时的 `ProxyEnable`/`ProxyServer` 算出 `PROXY 127.0.0.1:7890; DIRECT`，
  非 https 与未命中清单一律返回它；用户没开系统代理时才等于 `DIRECT`（与旧行为一致）。
  解析覆盖 `host:port`、`http=…;https=…`、`socks=…`（`PROXY` 指令不吃 socks，跳过）、URL 带协议/路径、
  以及「指回本程序端口」的环路防护。新增 `PacFallbackTests` 10 例。
- 本轮按「先发仓库、再从仓库拉包」的链路交付：打包上传 GitHub Release 后，由本地已安装版本用
  `--check-update --download-update` 拉取并校验，再解压覆盖安装位启动验证，不再直接覆盖本地。

## 0.0.0.49
这一轮把「入口端点」和「真实客户端」两条线都压了一遍：PAC/CRL 端点、`/tongtu.pac` 的各种方法与路径变体、
`:443` 的 SNI 变体（尾点/全大写/超长/无 SNI）、`:80` 的畸形请求，以及用真 `git` 客户端走整条 CONNECT 隧道做端到端克隆。

- **修复（P3）**：SOCKS5 的 `ATYP` 不认识（例如 `0x05`）时，以前和「读流失败」共用 `0x01 general failure`，
  客户端分不清「自己发错了地址类型」还是「链路断了」。现在回 `0x08 address type not supported`；
  命令与地址类型同时不合法时先回 `0x07`（不让客户端白等地址读完再被拒）。
- **修复（P3）**：SOCKS5 的失败路径回完 `REP` 就关 socket，但请求尾巴（如非法域名后面的端口字节）没读过，
  带未读数据 close 会发 RST，刚写出去的 `REP` 被对端内核丢掉——客户端看到的是 `connection reset` 而不是错误码。
  现在回完非 0 的 `REP` 先 `shutdown(Send)` 再把残留读干净（上限 64KB / 300ms）。
  单测 `Socks5ServerTests` 7 → 10 例（新增 `0x08`、命令优先、非法域名不能变成 RST 三例）。
- **修复（P2）**：CONNECT 回完 `403/400/502` 就关流，但客户端在 CONNECT 之后紧跟的早发数据（典型是 TLS ClientHello）
  还在接收缓冲里，带未读数据 close 会发 RST，状态行被对端内核丢掉——客户端看到的是 `connection reset`
  而不是「按策略拒绝」。实测 `CONNECT github.com:25` 后面直接跟一段 TLS 记录：不带早发数据能拿到 403，
  带早发数据 100% 变成 reset。现在所有错误回应统一先 `shutdown(Send)` 再把残留读干净（上限 64KB / 300ms）。
  新增 `ConnectProxy_RefusedWithEarlyData_StillDelivers403` 钉住。

- **修复（P1）**：退出兜底进程（`--watch-owner`）用的是一个全机唯一的互斥名，于是「崩溃后被自启动拉起 / 升级重启 / 卸载重装」
  这类快速重启会落地成：旧 watchdog 还握着互斥量（正在 6 秒宽限里）→ 新实例的 watchdog 拿不到就退出 →
  旧 watchdog 醒来看到「已有新实例在运行」也退出。**结果是新实例完全没有兜底进程**，它再被杀一次就没人还原 hosts，
  整机这些域名会一直指向没人监听的端口。实测：杀掉 GUI 后 0.7 秒拉起新实例，14 秒后只剩一个进程，`watchdog` 日志只有
  「跳过还原」一条。修法是把互斥名按主人 PID 分（`Tongtu.ExitWatchdog.<pid>`），每个主人有自己的 watcher，
  同一 PID 重复拉起的重复实例仍被挡住。新增单测钉住「不同主人互不阻塞」。
- **结论（环境限制，不修）**：`camo.githubusercontent.com` 在本机网络下 TLS 握手要 ~11.7 秒才成功
  （同一批 185.199.x 边缘上 `media.githubusercontent.com` 只要 0.67 秒），超过 CONNECT 的 8 秒总预算，
  所以经 CONNECT/PAC 一律 502、经 hosts 直连 500。直连 IP 手工请求能通，说明是 SNI 维度的干扰，
  本地加速手段无解，只有走境外出口才能改善——已写进 README 的已知限制。
- **边界矩阵结论（无需改代码）**：`:80` 无 Host → 400、绝对 URI → 301、40KB 头 → 431、`TRACE` → 301、
  `CONNECT` → 400、HTTP/1.0 keep-alive → 301 + `Connection: keep-alive`、`HEAD` → 301 无体、8KB 路径 → 301、
  `Expect: 100-continue` → 先回 100；`:443` TLS1.0/1.1 被拒、SNI 带尾点与全大写都按规范归一到 `CN=github.com`、
  无 SNI 回 `CN=localhost`、240+ 字符 SNI 直接断（不签发、不占缓存）。
- **端点核对**：`GET/HEAD /tongtu.pac` → 200 + `application/x-ns-proxy-autoconfig` + `no-store`，
  `POST` → 405，`?v=1` 命中，`/tongtu.pac/../..` → 405；`tongtu-leaf.crl`(415B) / `tongtu-root.crl`(406B) →
  200 + `application/pkix-crl` + `max-age=86400`；未知路径 → 405。
- **端到端实测**：`HTTPS_PROXY=http://127.0.0.1:38457 git clone --depth 1` 真仓库成功（2.4 秒 / 262 文件）；
  `curl -x ... http://example.com/`（未配置域名）200，说明正向代理不误伤区间外流量。
- **代码整理**：`ConnectProxyServer` 里「整条 CONNECT 14 秒上限」的过期注释改成实际口径（单次 2.5 秒 / 整条 8 秒）。

## 0.0.0.48
这一轮是极端环境压测：畸形协议、连接风暴、慢速攻击、并发大文件、SNI 风暴都过了一遍，
只改了一处客户端能感知的行为，其余是把「看着像泄漏」的东西量清楚。

- **修复（P3）**：CONNECT 端口策略（只放行 80/443/22/9418）原本回 `400 Bad Request`，
  等于告诉客户端「你请求写错了」。实测 `curl -x http://127.0.0.1:38457 https://github.com:25`
  只会拿到 `CONNECT tunnel failed, response 400`，SOCKS5 入口再把它映射成 `0x04 host unreachable`，
  客户端分不清「被规则拒绝」和「主机连不上」。改成 `403 Forbidden` 后，SOCKS5 自动回 `0x02`
  （connection not allowed by ruleset），`curl --socks5-hostname ... https://github.com:25` 报 `(2)`。
  端口可解析但不受支持才回 403，`CONNECT` 行本身畸形仍回 400。
- **证书缓存句柄量化（不是泄漏）**：`Cert:\` 每签发一个新域名，进程句柄涨约 22 个，看着像泄漏；
  压测到 300+ 域名后句柄在 6k~8k 之间来回（`7245 → 7978 → 5998 → 6653 → 7330`），
  证实是「叶证书私钥容器 + 链上下文」的固定开销，上限＝`CertCacheCapacity`(256)＋延迟释放队列(128)。
  同一批域名重复握手时句柄完全不动（40 路 × 4 轮：`7968 → 7958`）。
  顺手把「淘汰/Dispose 都要走统一释放路径」用两个单测钉住（`CertCacheDisposalTests`），
  单测总数 1219 → 1221。
- **明确不做**：想用 `X509KeyStorageFlags.EphemeralKeySet` 导入叶证书来省掉私钥容器，
  实测这样签出来的证书交给 SslStream 服务端握手直接 EOF——连程序自己的启动检查更新都失败
  （`The SSL connection could not be established`），已回退并写进代码注释，避免后面再试。

压力测试矩阵（本机实跑）：CONNECT 畸形 17 例（空行、100KB 请求行、1MB 头、端口 0/99999/abc/-1、
自环 127.0.0.1:38457、CRLF 注入、64KB 域名、HTTP/2 preface、1KB 全零）、SOCKS5 畸形 13 例
（版本错、0 方法、Atyp 0x05、超长域名、UDP ASSOCIATE → `05 07`、IPv6 字面量）、
200 路 CONNECT+RST 风暴、40 条 slowloris 半开、150 并发生成 GET（6.7s 全成功）、
12 路 1MB 并行下载 SHA256 一致、:443 pipelining 5 请求、CONNECT keep-alive 复用（`connects=1`）、
50 路 SNI 风暴（含不存在子域，全部按 SNI 签发正确 CN）。

## 0.0.0.47
修掉「经 CONNECT / SOCKS5 / PAC 访问 GitHub 静态资源域名一律证书错」的问题——hosts 直连路径一直是好的，
所以这个问题只在开了 PAC 或用了 SOCKS5 的机器上暴露。

- **问题（P1）**：`*.githubusercontent.com` 这类域名在上游的真实证书恒为 `*.githubassets.com`
  （Fastly 兜底时甚至是 `default.ssl.fastly.net`），配置里因此写了 `TlsIgnoreNameMismatch`。
  但同一个规则里还留着 0.0.0.46 之前为绕开吊销检查加的 `BareTunnelFirst=true`，于是 CONNECT 先走裸隧道，
  把上游那张**对不上号**的证书原样交给客户端：严格校验的客户端直接
  `schannel: SNI or certificate check failed: SEC_E_WRONG_PRINCIPAL`（curl exit 60）。
  实测 `curl --socks5-hostname 127.0.0.1:38456 https://raw.githubusercontent.com/...` 与
  `curl -x http://127.0.0.1:38457 https://raw.githubusercontent.com/...` 全部失败，
  多次是 `server closed abruptly`。PAC 里这些域名正是走 PROXY，所以浏览器同样中招。
- **修复**：`ShouldSkipBareTunnel` 增加一条硬判据——规则里声明放宽证书名校验
  （`RelaxNameCheck`）的域名，443 上一律跳过裸隧道直接 MITM：裸隧道在这个前提下的唯一结果
  就是把一张对不上的证书交给客户端，MITM 才能签发与请求域名同名的叶证书。
  裸隧道只保留给上游真证书名能对得上的域名（github.com、api.github.com 等，`BareTunnelFirst` 语义不变）。
  打包默认配置同步去掉 `*.githubusercontent.com` 的 `BareTunnelFirst`，避免下一个人照着旧配置理解。
- 0.0.46 的 CRL 落地后，`BareTunnelFirst` 原本要绕的吊销检查已经不存在，这条开关对放宽域名彻底失去意义。
- **顺带修掉一个会整域名瘫痪的隐患（P1）**：`SslStreamCertificateContext.Create` 内部强制做吊销校验
  （`RevocationFlag=ExcludeRoot`，离线模式下只认本机缓存的 CRL），而我们的 CA 是自签的，
  机器上没有它的 CRL 缓存时链引擎只会给 `RevocationStatusUnknown`，context 直接建不出来，
  异常抛在握手路径上就是该域名的 MITM 全挂。复现方式是新建一套 CA（新数据目录/新装机器）后第一次签发。
  修三处：① 没配本机 CRL 端点时不挂分发点（挂一条取不到的分发点比不挂更糟，链引擎判「有地方可查但查不到」）；
  ② context 构建失败不再抛异常，降级为只下发叶证书（中间 CA 同时装进当前用户「中间证书颁发机构」存储，
      Windows 客户端照样能补全链）；③ 失败路径不再释放调用方持有的证书（早先那句 `Dispose` 会让调用方拿到
     失效句柄，后续握手报 `m_safeCertContext is an invalid handle`）。
  另外中间 CA 的「缺分发点就重签」判据加了前提：只有配了 CRL 端点时才重签，否则每次启动都会白重签一套。
  单测 1219/1219（新增桩 CRL 端点，`BranchC32` 的分发点用例改成真起服务端再签发）。

验证（0.0.0.47 部署后实测，进程 19400 + watchdog 15228）：
- 证书探针：直连 443 与经 CONNECT 两条路径下发的都是 `CN=raw.githubusercontent.com`（Tongtu Intermediate CA），
  修复前 CONNECT 路径拿到的是 `CN=default.ssl.fastly.net`（GlobalSign）。
- `curl -x 38457`：raw 200（1.02 s）、github.com 200（1.16 s）、api 200（0.63 s）、objects 404（正常，1.2–2.0 s）。
- `curl --socks5-hostname 38456`：raw 200（0.74 s）、gist 302（0.81 s）；修复前两者均 exit 56/60。
- hosts 直连路径不变：github 200、raw 200。单测 1219/1219（`BareTunnelSkipTests` 补 2 条放宽域名判据）。## 0.0.0.46
修掉「hosts 接管之后，命令行与 Schannel 客户端一律握手失败」这条硬故障，并补三处协议边角。

- **主缺陷（P1）**：接管域名经 hosts 指向 127.0.0.1 后，本机下发的是我方中间 CA 签的叶证书；
  链上既没有 CRL 也没有 OCSP 可查，Windows Schannel 直接判 `CRYPT_E_NO_REVOCATION_CHECK (0x80092012)`。
  表现是 `curl https://github.com`、`curl https://raw.githubusercontent.com` **100% 失败**，
  只有加 `--ssl-no-revoke` 或改走 CONNECT 拿真证书才 200；`git`（OpenSSL）与浏览器不查吊销，
  所以这个坑长期没被暴露。0.0.0.43 判定「加 `id-pkix-ocsp-nocheck` 就够了」只在 .NET 侧成立，Schannel 不认。
- **修复**：由本机自签并发布 CRL，再给叶证书与中间 CA 挂 CRL 分发点。
  - 新增 `Tongtu.Core/Certs/CrlBuilder.cs`：手写 DER `CertificateList`（v2、sha256WithRSAEncryption、
    issuer、thisUpdate/nextUpdate、`[0] EXPLICIT` 内 cRLNumber + AKI 扩展、空吊销清单），
    并生成 `2.5.29.31` 分发点扩展。要点：`[0] EXPLICIT` 里面必须再套一层 `PushSequence()`，
    否则解析器报 `raw_crl_extensions[0] UnexpectedTag OID`，Windows 链引擎也判无效。
  - `CertService`：新增 `cacert\tongtu-leaf.crl` / `tongtu-root.crl`（330 天自动刷新）、
    ctor 可选参数 `crlHttpBaseUrl`；旧中间 CA（无分发点）启动时自动重签，根 CA 不动，**用户无需重装信任**。
  - `ConnectProxyServer`：在既有 `/tongtu.pac` 路由旁新增 `/tongtu-leaf.crl`、`/tongtu-root.crl`
    （`application/pkix-crl`、`Cache-Control: max-age=86400`）。
  - 实测：`file://` 分发点会被 Windows 判「吊销服务器已脱机」且不读文件，必须走本地 http。
- **本地 DNS 两个坑（P2）**：上游写成 `[2400:3200::1]:53` 或 `::1` 时被静默丢弃、一直用默认 223.5.5.5
  （用户以为配置生效）；转发不校验事务 ID 与来源地址，错包会被当成答案回给客户端。
  现在支持 `[IPv6]:port` / 裸 IPv6，解析失败记 WARN 而不是静默回退；应答校验 ID 与来源，不符即丢弃。
- **SOCKS5 请求行注入（P2）**：域名长度由客户端给，带 CRLF 的串会被拼进发往 CONNECT 代理的请求行。
  新增 `IsPlainHost` 白名单（LDH + 点），不合法直接回 `0x01` 通用失败。
- **「建连后即断」判据误伤（P3）**：`下行 < 2 KB 且 < 3 秒` 单次就把 IP 降级，但 HEAD、204/304、
  几百字节的 API 响应本来就是这个形态。改为 `TruncationStreak`：同一 域名|IP 在 90 秒内连续两次才降级，
  首次只记明细；表按 key 收敛并设总量上限，不随运行时长膨胀。

验证：0.0.0.46 部署后 `cacert\tongtu-leaf.crl` 415 B / `tongtu-root.crl` 406 B 落盘，
`curl https://github.com` 200（0.63 s，不带任何参数）、`raw.githubusercontent.com` 301、`api.github.com` 200；
CRL 端点 200（415/406 B），PAC 仍 200。单测 1214/1214（新增 `BranchC32_CrlRevocationTests` 5 条、
`BranchC33_ProtocolHardeningTests` 24 条）。
## 0.0.0.45
补掉「程序自己被杀掉」这条路径上的连带伤害——这是 hosts 模式下最后一块会影响其他软件的地方。

- **问题**：界面进程被任务管理器结束 / 崩溃 / 卸载脚本杀掉后，hosts 里那几行 `127.0.0.1` 还在，
  于是这些域名对**整机所有软件**都指向一个没人监听的端口：浏览器、git、IDE 一起废掉，
  只有下次启动通途才会自愈。卸载脚本更彻底——先把进程杀光、再删目录，但从不还原 hosts 与系统代理。
- **新增退出兜底进程**：界面启动时拉起同目录的 `Tongtu.exe --watch-owner <pid>`（隐藏窗口、
  命名互斥量保证只有一个），只做一件事——等主人进程消失，宽限 6 秒（让正常退出/快速重启先走完），
  然后按 `app-state.json` 判断是否还欠还原：还欠就按标记段还原 hosts、刷新 DNS、按快照还原系统代理（PAC）。
  判定极保守：`running=true` 且 `hostsTouched=true` 且记录的 PID 正好是刚消失的那个才动手；
  有新实例起来就跳过（不抢它的映射）。日志独立写 `logs\watchdog-YYYYMMDD.log`。
- **卸载脚本补还原**：删目录之前先把 hosts 的 Tongtu 标记块（只删这一段，用户自己写的行不动）、
  以及系统代理（只有确实指向本程序时才动）还原；`hosts` 需要管理员权限，非提权卸载会打印明确指引
  而不是静默留雷。写 hosts 用 .NET API + UTF-8 无 BOM，避免 5.1 的 `-Encoding utf8` 带 BOM 把首行读坏。
- **权限边界（如实说明）**：兜底进程继承界面进程的权限。界面以管理员运行时它能直接还原；
  界面非提权时改 hosts 会被拒，此时只记一行「请以管理员身份启动一次程序（会自动自愈）」，
  不弹 UAC 打断用户。

验证：实测强杀界面进程后——`watchdog-20270102.log` 记录「PID 11132 已退出 → 等待 6 秒 → 已按标记段还原 hosts」，
hosts 里 Tongtu 标记块消失（还原只删自己的段，其它行未动）；重新启动后自愈并重新写入，
标记块数量仍为 1（没有重复段）。单测 1188/1188（新增 4 条守护判定用例）。

## 0.0.0.44
系统代理接管从「全量」改成「按 PAC 分流」，目标是**不碰其他软件的正常流量**。

- **旧做法的问题**：一键接管写的是 `ProxyServer=127.0.0.1:38457`，对这个用户所有走 WinINET 的
  程序（浏览器、商店、Office、任何读系统代理的软件）等于全网强制经过程序隧道。程序一退出、
  一卡住，这些软件就整片断网；延迟也被统一加上一跳。这跟「不影响其他软件」是冲突的。
- **现在只写 `AutoConfigURL`**：`http://127.0.0.1:38457/tongtu.pac`。脚本里只有清单内域名的
  https 才走 `PROXY 127.0.0.1:38457`，其余（含所有 http）返回 `DIRECT`：
  - 非目标流量完全不经过本程序，延迟/可用性与没装时一致；
  - 本程序不在时，清单内域名退回直连，其他软件毫不知情；
  - PAC 取不到时 WinINET 按直连走，不会出现「代理端口没人监听 → 全网打不开」。
- **PAC 由正向代理端口自己发**（新增 `GET /tongtu.pac`，之前这里回 405）：80 端口可能被
  IIS/别的软件占着，只有这个端口是产品自己起来就必定在监听；脚本每次请求重算，改清单立刻生效。
- **升级兼容**：旧版残留的 `ProxyServer=127.0.0.1:端口` 会被识别成自家残留（不当作你的原值），
  还原时不会把它写回去；快照新增 `AutoConfigUrl` 一项，0.0.0.43 的三字段快照仍能正确还原。
- 界面文案与 FAQ 同步改口径（原来写的是「把系统代理指向本程序端口」）。

验证：PAC 端点实测 `200` + `Content-Type: application/x-ns-proxy-autoconfig`；用 node 直接执行
生成的脚本，`https://github.com/`→PROXY、`https://www.baidu.com/`→DIRECT、
`http://github.com/`→DIRECT；单元测试见 CHANGELOG 末尾数字。

## 0.0.0.43
继续对运行中的实例做压力与协议层测试，撞上一个「只有拿命令行工具去连才会露头」的证书问题。

- **`curl https://github.com/` 在 Windows 上必失败**：`schannel: next InitializeSecurityContext
  failed: CRYPT_E_NO_REVOCATION_CHECK (0x80092012)`，退出码 35，github.com / codeload /
  raw.githubusercontent.com 三个域名全中；加 `--ssl-no-revoke` 或改走 CONNECT 端口才通。
  根因是叶证书与中间 CA 上那条 `id-pkix-ocsp-nocheck` 被写成了空字节串——按 RFC 6960 它必须是
  DER NULL（`05 00`），空值让 Schannel 当成「没有这条声明」照旧去查吊销。
- **老安装升级上来中间 CA 还带着坏值**：中间 CA 从磁盘 pfx 复用，光改生成代码不会生效。
  现在加载时校验这条扩展，值不合法就重签中间 CA（根 CA 不动，用户信任库里的根继续有效，
  叶证书本来就每次运行重签），实测本机 `tongtu-intermediate-ca.pfx/.cer` 已按新格式重写。
- **FAQ 里两处错的口径**：写着「证书只装当前用户、不写 LocalMachine」（实际装的是本地计算机，
  需要管理员）、「PowerShell/.NET 因为有 OCSP 不撤销检查扩展所以不需要配置」。后者把
  「.NET 默认不查吊销」当成了「扩展让所有客户端放行」。已改成按工具列处置，并写明
  Windows 链校验并不认这条扩展。

明确不做（实测后确认）：不给私有 CA 补 CRL/OCSP。实测叶证书与中间 CA 都带合法 `05 00` 后，
Windows 的 `X509Chain`（`RevocationMode=Online`）仍然对两级都报 `RevocationStatusUnknown`，
要走通只能由本机提供 CRL 端点并由 CA 签发 CRL——那是给 MITM 加一整套吊销基础设施，与
`docs/optimization-roadmap.md`「明确不做」冲突；命令行用户的成本是加一个参数或换个端口。

验证：单元测试 **1180/1180 通过**（新增 3 条：叶证书/中间 CA 扩展值必须是 `05 00`、
签出的叶证书能链到根且不带 CRL/AIA）；实况：90 个并发请求全 200、句柄数回落无泄漏
（1403 → 峰值 1499 → 空闲 1369），同文件经 hosts / CONNECT / SOCKS5 三条路径 SHA256 完全一致。

## 0.0.0.42
对着正在运行的实例做深度测试，加上同类项目「用户天天遇到的那些问题」对账。这一轮发现的
都是**只有长期跑才会露出来**的问题，单测和一次点击都看不出来。

- **数据目录会一年年攒下临时文件（实测本机已残留一份）**：写 `ip-cache.json` 用「先写
  `ip-cache.json.<pid>.tmp` 再原子替换」，但只有 `catch (IOException)` 那条分支会删临时文件；
  真实现场抛的是 `UnauthorizedAccessException`（索引服务/杀软抓着刚创建的文件），走外层通用
  catch 直接跳过删除；进程被强杀时更是没人收。`%LOCALAPPDATA%\Tongtu\ip-cache.json.18652.tmp`
  从 2027-01-01 11:25 一直躺到今天。现在改为 `finally` 收尾，另加启动时按命名清理历史残留
  （`SafeFile.TryDeleteStaleTemps`：只认 `x.tmp` / `x.<pid>.tmp`，且只删 10 分钟没动过的，
  不会误删另一实例正在写的临时文件）。`ip-reliability.json.tmp` 同一病因，一并修。
- **反馈包里一天 20 条 FATAL，看着像程序天天崩**：`fault-*.log` 里 20 条全是
  「未走正常退出流程（疑似被强制结束或关机）」，成因是 `WriteFaultLine` 固定写 `[FATAL]`。
  真崩（有 minidump）和「被任务管理器结束/关机/升级重启」现在是两种级别：前者 FATAL，
  后者 WARN，正文不变。
- **`--check-update` 把「本地版本已高于远端」报成「已是最新」**：本地升到 0.0.0.41、远端
  最新发布仍是 0.0.0.39 时，输出是「当前 0.0.0.41 · 最新 0.0.0.39 · 已是最新」——
  发版的人会以为远端已经是最新构建。现在三态区分，并说明远端登录的仍是哪个版本；
  帮助里也写明退出码（0 有新版本 / 1 已是最新 / 2 检查失败）。

同类项目高频问题对账结论（Watt Toolkit、dev-sidecar、GitHub520、FastGithub 家族的 FAQ 与
issue）：hosts 被占用/只读/杀软拦截、非正常退出后 hosts 残留导致断网、证书安装在「当前用户」
而不是「本地计算机」、更新检查被自己的 MITM 拦成 `UNABLE_TO_VERIFY_LEAF_SIGNATURE` 这几类，
通途现有实现已覆盖（`HostsFileService` 的占用重试与文案、`HostsGuard.RecoverIfNeeded` 的启动
自愈与 Adopted 分支、CA 装到 LocalMachine、更新链路借本机 CONNECT 且实测通过）。
明细见 `docs/同类项目用户高频问题-20270102.md`。

验证：单元测试 **1177/1177 通过**（新增 6 条：临时文件清理两类残留、新临时文件不误删、
目录不存在不抛、评分文件往返无残留、`[WARN]`/`[FATAL]` 分级）；
实况：`--selftest` 10/10，`--check-update` 走本机 CONNECT 成功取到清单，
启动后自动清掉了本机那份残留的 `ip-cache.json.18652.tmp`。

## 0.0.0.41
全项目深度体检：这一轮不问「别人踩过什么」，直接看自己哪里还在漏。

- **外部命令卡住时，最该留下的证据被扔了**：`ProcessRunner` 超时分支把已经收到的 stdout/stderr
  一起丢掉，而这些调用点全是「要诊断信息」的场景——`certutil -addstore` 卡在系统确认框、
  `icacls` 卡在权限、`netstat`/`netsh` 卡住。卡住时打出来的那几行，是判断卡在哪一步的唯一依据，
  也是反馈包里唯一能复现现场的东西。现在超时前先把已收到的输出带走（读任务最多等 500 毫秒）。
  同时异常分支不再一律报「命令不存在或无权限」：按「根本没启动」与「启动了但收尾失败」分开报。
- **证书名豁免的告警节流表只涨不落**：`LastRelaxedWarn` 是进程内共用的静态表，键是上游握手的
  目标域名（客户端可影响），长期运行单调增长。现在有 512 键上限，先清过期项、仍满才整表清空。

体检范围与「判定不改」的理由（日志句柄复用、探测状态码族判、ECH、签名/体积）见
`docs/深度体检-20270101.md`。分析器全开 1266 条告警剔除噪声后无新增正确性缺陷；
16 个长跑集合逐个核对，全部有界；`--selftest` 10/10。

验证：单元测试 **1171/1171 通过**（新增 3 条：命令不存在不误报、超时不丢输出、资产域名规则保持收严）。

## 0.0.0.40
同类项目补丁对账：这一轮不问「能不能加速」，问的是「别人已经付过代价的坑，我们有没有」。

- **池里躺着的半死连接会连续 502（最严重）**：连接池原先只有「空闲 10 分钟过期」，
  没有寿命、没有保活。换网、边缘节点被摘、NAT 静默丢表项之后，那条连接在池里看着还活着，
  下次请求复用它就是一次莫名其妙的 502，而且之后还会反复命中同一条。现在给连接 60 秒寿命、
  有活跃请求时 25 秒发一次 PING（10 秒不回即弃连），并允许多条 HTTP/2 连接并行，空闲超时降到 2 分钟。
- **下载到一半被判死**：下行空闲阈值 5 秒是贯穿整条连接的，数据开始流动后只要停顿 5 秒就断。
  codeload 现场打包 zip、大文件分片、服务端限速的真空期都会被当成死连接，用户看到的是
  「下载失败要重下」而不是「慢」。现在分两档：首字节前仍 5 秒（保留原来「隧道不转圈」的体感），
  数据已经流动后放宽到 20 秒。
- **通配规则把两个自有正规证书的服务也放宽了**：`*.github.com` 的「忽略证书名不匹配」
  一并套到了 `codeload.github.com`、`uploads.github.com`，于是返回 Fastly 默认证书的假边缘
  也能通过校验并被选成节点。现在给这两个域名加精确条目钉回严格校验（SNI 行为不变），出厂配置同步。

验证：单元测试 **1168/1168 通过**；Release 构建 0 警告 0 错误。
对账明细与「明确不做」的理由见 `docs/同类问题对账与最小优化-20270101.md`。

## 0.0.0.39
境外出口第三轮：这一轮问的是「隧道什么时候算结束」，以及长期运行时有没有只涨不落的东西。

- **半个连接结束被当成整条连接结束，下行响应整段丢掉（最严重）**：转发时任一方向读到 FIN
  就 `Shutdown(Both)`。HTTP/1.0 客户端、部分脚本库、`openssl s_client` 这类「发完请求就
  `shutdown(SHUT_WR)` 等响应」的用法，上行一结束就把下行掐掉——同样的 GET，直连收到
  17986 字节 `200 OK`，经出口收到 **0 字节**。现在按隧道语义传播半关闭：一个方向读到 FIN
  只关对侧的发送端，等另一方向送完再收尾。实测修复后经出口收到 17987 字节 `200 OK`。
- **告警节流表只涨不落**：表按 key 分区、key 里带目标域名，被拒的每个新域名都会新增一条，
  长期运行内存单调增长。现在超过 512 条先清除已过节流窗口的旧项，仍满才整表清空。
- **SOCKS5 请求端口 0 直接放给上游**：回来的错误码看着像「目标拒绝连接」，把
  「客户端请求写错了」掩盖成「目标有问题」。现在本地回 `0x01` 并说明原因（日志用已过字符白名单的 host）。

验证：单元测试 **1168/1168 通过**，新增「半关闭后仍能收到目标响应」与「SOCKS5 端口 0 本地拒绝」两条。
端到端：常规 HTTPS 经出口 `200 / 0.13 s` 不受影响。

## 0.0.0.38
境外出口第二轮排查：这一轮查的是「启动时到底绑上了谁」和「界面说的和实际生效的是不是一回事」。

- **端口被占时把境外流量投给了陌生进程（最严重）**：原先「IPv4 或 IPv6 有一个绑上就算启动成功」。
  实测把 `127.0.0.1:38459` 让给别的程序后，本程序仍能绑到 `[::1]:38459`，于是日志与界面照样报
  「出口已开启」，而 PAC 和用户填的 `127.0.0.1:38459` 全部落到那个占用者手里——明文 CONNECT 请求
  与目标域名直接交给了别人。现在 **IPv4 回环绑定成功才算启动**（PAC 与界面用的都是 127.0.0.1），
  首选端口绑不上就依次换 48459 / 38461 / 38463，并把新端口回写配置（PAC 与界面跟着变），
  四个都失败才判定未启动。IPv6 只是附送，绑不上不影响主路径。
- **清空清单变成「偷偷全默认放行」**：落盘时会归一化成「回填默认清单」，于是界面留着空格子、
  实际按 77 条全默认放行。现在清空即把默认清单写回框里并提示「清单不能为空，已恢复默认 77 条」，
  界面看到的就是真正生效的内容。
- **切开关时的两种静默失败都收口**：地址无效、或本机端口全被占用时，开关自动拨回并说清原因
  （不再停在「开」而一个端口都没监听）。
- **端口让位补全**：运行时避开冲突端口的判断除 HTTP/HTTPS/CONNECT/SOCKS5 外，
  补上 SSH、Git 转发与本地 DNS——出口端口被配成 22 这类值时才不会绑不上。
- **清单匹配支持 FQDN 末尾点**：`google.com.` 这种写法在协议里合法，原先按原样比对会整条漏掉。
- **自检结论补一句现状**：本机出口端口没监听时，结论里直接写明「浏览器与客户端此刻仍走直连」，
  避免把「上游通」误读成「已经生效」。

验证：`dotnet build` 0 警告 0 错误，单元测试 **1166/1166 通过**（新增 FQDN 匹配与「首选端口被占自动换端口」两条）。
端到端实测：占住 38459 后自动改用 48459、日志明确说明，经新端口 `200 / 0.21 s`，占用者那条 38459 不再被本程序认领；
界面清空清单后立即回填 77 行并提示。

## 0.0.0.37
境外出口专项修复：把 0.0.0.36 那条链路里「短请求能过、长时间用会断」的问题全查了一遍。

- **隧活不过 10 秒（最严重）**：握手用的「10 秒后自动取消」令牌一路传进了双向转发，于是每条经出口的
  隧道都在第 10 秒被服务端主动掐断。curl 一个 0.2 秒的页面看不出来，AI 流式回答的思考间隙、大文件
  传输的空窗期全会被断。现在握手令牌只约束「读到请求头」那一段，转发只认服务级取消。
  回归用例 `Tunnel_survives_past_handshake_timeout` 真的静默 11.5 秒后再发字节验隧道仍在。
- **SOCKS5 方法协商**：客户端只提供「用户名密码」一种方法时，原先仍回 `0x00`（免认证），
  按协议这是非法应答，客户端会直接断开。现在清单里没有 `0x00` 就回 `0xFF` 结束协商。
- **HTTP CONNECT 头超限**：请求头塞到 8 KB 还没给出空行时，原先直接拿半截头去解析，
  可能把截断出来的字符串当成合法目标、把隧道建到错误主机。现在明确回 `431` 并断开。
- **目标主机字符白名单**：目标串会被拼进 CONNECT 请求行与 SOCKS5 报文，带 `\r\n` 就是请求头注入。
  新增 `ExitUpstream.IsValidTargetHost`（只允许字母数字与 `.-_:`），两处入口与上游握手都先卡一遍。
- **隧道并发上限 256**：本机端口没有鉴权，本机任意进程都能开一堆连接把上游占满；
  超出后直接拒绝新连接并节流告警，不排队（排队在用户看来就是「连上却不响应」）。
- **出口自检从最坏 90 秒降到 2 秒**：原先 4 个 IP 回显源串行试、每个都按 `ConnectTimeoutMs`（默认 10 秒）算，
  「直连 + 出口 + 抽检」三段最坏 9 个 10 秒，点一下按钮像卡死。现在同一阶段的所有源并行发、
  谁先拿到 IP 用谁，单阶段预算封顶 8 秒。
- **开关不再「开了但什么也没发生」**：地址为空/无效时打开开关，原先只是不启动监听、开关仍停在「开」。
  现在会把它拨回去并说明原因（回退放在异步应用阶段——在开关的 setter 里当场拒绝，控件本地值已经变成 On，
  同一轮通知它自己的值没变，Avalonia 不会把滑块拨回来）。
- **界面细节**：检测期间按钮禁用且改文案「检测中…」；新增「恢复默认清单」按钮（清单被误清空后，
  原先只能去改配置文件）；出口状态行补上清单条数；清空出口地址即停止监听，不再反复按空地址重建。
- **清单**：补 `claudeusercontent.com`、`openrouter.ai`；`Normalize` 加字符集校验，
  带引号、换行、中文的脏条目不再进清单（清单会被写进 PAC 与日志，脏字符没有一处需要它）。
- **上游 407 提示**：HTTP 上游回 407 时补一句「把账号密码写进地址 `http://user:pass@host:port`」，
  这类失败最容易被误当成网络问题。

回归与验证：`dotnet build` 0 警告 0 错误，单元测试 **1164/1164 通过**（新增 13 条，含 3 条隧道行为用例）。
端到端实测：清单内 https 经出口 `200 / 0.29s`、静默 12 秒后隧道仍活、清单外 `github.com` 被拒并落
`exit-deny` 日志、`--exit-check` 全程 2 秒；Windows 界面实测开关回弹与「恢复默认清单」按钮。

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
