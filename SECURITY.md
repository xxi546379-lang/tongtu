# 安全说明

本项目是**本地 HTTPS 中间人代理**：把 github 相关域名指向本机，用本机自签发的根 CA 为站点现场签发证书，与浏览器完成一次 TLS，再与真实站点建立一次 TLS 转发。因此它的安全性质与抓包调试工具同类，请先读完本节再决定是否启用。

## 加密强度

- 只启用 **TLS 1.2 / TLS 1.3**（SSL3、TLS 1.0、TLS 1.1 均关闭），密码套件走操作系统默认（Windows Schannel，AES-GCM / CHACHA20-POLY1305）。
- 根 CA 与站点证书为 RSA 2048 + SHA256；根 10 年、中间 5 年、站点 1 年。
- 根 CA 只安装到 `CurrentUser\Root`，不影响其他 Windows 用户，也不写入 `LocalMachine`。
- 站点证书仅缓存在内存（默认 256 张），不落盘。
- 正向代理（CONNECT）默认**裸隧道转发、不解密**，仅在裸隧道失败时对白名单域名回退本地解密。

## 已知限制（请按需评估）

1. **根 CA 私钥的落盘保护取决于平台**：Windows 上用 DPAPI（`CryptProtectData`，CurrentUser 作用域）加密存储，只有写入它的那个 Windows 用户能解开，目录权限同时收紧到「当前用户 + SYSTEM + Administrators」；Linux/macOS 上仍是无口令 PKCS#12 文件 + `0600` 权限。无论哪种，都请勿在共用/不受信任的电脑上启用本工具。
2. **上游证书吊销状态不检查**（OCSP/CRL 关闭），链校验失败仍一律拒绝。
3. 内置规则对 `gist.github.com`、`*.github.com`、`*.github.io`、`*.githubapp.com`、`*.githubassets.com`、`*.githubusercontent.com` 等放开"域名不匹配"校验（`RelaxNameCheck`），用于适配 SNI 改写后的边缘证书。链校验失败不会被放过。
4. 程序默认不向外发送任何遥测；无更新源时不会发起更新请求。诊断包（用户手动导出）含脱敏配置、环境摘要与最新崩溃日志，不含证书私钥、不含 hosts 全文、不含全量日志。

## 停止与回滚

- 关闭程序并"恢复 hosts"，即可撤掉域名劫持。
- 界面内可卸载根 CA；卸载后浏览器不再信任本工具的证书。
- 手动清理：删除 `%LOCALAPPDATA%\Tongtu`（含 `cacert`、`logs`、`dumps`），并在"管理用户证书 → 受信任的根证书颁发机构 → 用户"中删除 `Tongtu Root CA`。

## 报告安全问题

请通过 GitHub 的 **Security → Report a vulnerability**（Private vulnerability reporting）提交，不要开公开 issue。请附版本号（`--version` 或界面底部版本）、复现步骤、以及导出诊断包中的 `环境.txt`（其中不含密钥与路径）。
