# 通途 Tongtu

GitHub 访问加速与本地代理工具：通过 SNI 改写、DoH/DNS 回退、本地证书签发与多端口转发，改善 GitHub 及其相关域名的连接稳定性；附带域名测速巡检、连接与故障日志、崩溃留痕能力。

## 功能

- SNI 策略：可关闭 SNI、按主机名发送或使用自定义表达式。
- 解析链路：DoH 优先，plain DNS 与固定 IP 回退，失败 IP 进入缓存排除。
- 本地 MITM：为命中域名签发本地证书，支持证书缓存与 localhost 放行。
- 正向代理：HTTP CONNECT 代理端口，可配合系统代理使用。界面开关或 `--enable-connect` 开启时会同时设置 `ConnectAllowUnlisted=true`，让清单外站点也能经本机直连转发（否则非 GitHub 站点在 CONNECT 阶段直接 403）；需要「只代理加速清单」时把这键显式改回 `false`。
- 转发：SSH 原始 TCP、Git 协议（9418，GitHub 已关闭该协议，默认关闭）、443 首包分流。
- 巡检：定期探测核心域名可用性，自动修复 hosts 条目。
- 日志：运行、连接失败、故障、原生崩溃 minidump 分类落盘。
- 通用包：单包内置多 RID 载荷，本机真实运行时长达标后自动清理其他架构载荷。

## 运行环境

- 运行时：.NET 8（RollForward 兼容更高版本运行时）。
- 界面版 / 托盘常驻版：仅 Windows。
- 命令行版与核心库：可在 Windows、Linux、macOS 构建运行。
- 已真机验证：win-x64、win-x86(WOW64)、linux-x64、linux-arm64、linux-musl-x64、linux-musl-arm64；win-arm64、osx-x64、osx-arm64 仅编译通过，未做真机验证。

## 构建与冒烟

```bash
dotnet build Tongtu.sln -c Release

# 单元测试：证书名校验、SNI 解析、规则匹配、配置归一化、IP 失败缓存
dotnet test tests/Tongtu.Tests/Tongtu.Tests.csproj -c Release

# 自检：解析并复验所有探测域名
dotnet run --project src/Tongtu.Cli/Tongtu.Cli.csproj -c Release -- --selftest

# 执行一次自动巡检
dotnet run --project src/Tongtu.Cli/Tongtu.Cli.csproj -c Release -- --inspect

# 启动本地代理（另需 --apply-hosts 写入 hosts，或配置系统代理走 CONNECT 端口）
dotnet run --project src/Tongtu.Cli/Tongtu.Cli.csproj -c Release -- --serve
```

## 安全与风险说明

- 程序会在当前用户信任区安装一个**本地私有根 CA**，仅用于本地 MITM 解密；不向其他机器或第三方导出密钥。
- 接管域名时会改写本机 `hosts`；不修改系统代理注册表，程序自身端口被占用时仅更换监听端口。
- 私有 CA 不带 CRL/OCSP 吊销链，严格吊销检查环境下可能提示无吊销信息。
- 更新包仅做 SHA256 完整性校验，暂未做 Authenticode 签名。
- 本工具仅用于改善自有开发环境的网络访问，使用前请遵守当地法律法规与目标站点条款。

## 已知限制

- 更新源（`UpdateFeedUrl`）默认未配置，暂不进行自动更新检查。
- 非 Windows 平台的界面、托盘、常驻自启能力尚未适配。
- 部分被污染网络下，个别域名可能出现证书复验失败，多为解析到污染 IP 导致。
- 走 Windows Schannel 且强制吊销检查的客户端（典型是 `curl.exe`）访问被接管域名时会报 `CRYPT_E_NO_REVOCATION_CHECK`（0x80092012）。私有 CA 不带 CRL/OCSP，属预期行为：`curl` 加 `--ssl-no-revoke` 即可；Git（OpenSSL）、`Invoke-WebRequest`、浏览器不受影响。

## 协议

本项目基于 [MIT License](LICENSE) 发布，允许商用与二次分发。
