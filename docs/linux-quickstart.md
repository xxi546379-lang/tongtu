# Tongtu Linux 快速使用说明

> 通途（Tongtu）在 Linux 上目前以 **命令行（CLI）** 方式运行。  
> GUI（Avalonia 界面）目前主要面向 Windows；Linux / macOS 下请使用 CLI。

## 环境要求

- Linux（已在 Ubuntu 24.04 验证）
- .NET 8 SDK 或运行时

安装 .NET 8（Ubuntu 示例）：

```bash
# 按微软官方文档添加源后
sudo apt update
sudo apt install -y dotnet-sdk-8.0
```

## 获取与编译

```bash
git clone https://github.com/xxi546379-lang/tongtu.git
cd tongtu
dotnet build src/Tongtu.Cli -c Release
```

可执行文件一般在：

`src/Tongtu.Cli/bin/Release/net8.0/`

## 常用命令

```bash
# 查看版本
./tongtu-cli --version

# 帮助
./tongtu-cli --help

# 自检（建议先跑）
./tongtu-cli --selftest

# 启动代理服务
./tongtu-cli --serve
```

## 说明

- CLI 核心代理逻辑（SNI、DoH、hosts、CONNECT 等）在 Linux 上可正常运行。
- 系统 hosts 修改、系统代理设置等需要管理员权限时，请使用 `sudo`（按你的发行版习惯操作）。
- 当前没有独立 Linux GUI 安装包；需要图形界面时请在 Windows 使用官方 GUI，或等待后续跨平台 UI 打包。

## 问题反馈

请到仓库 Issues 提交：  
https://github.com/xxi546379-lang/tongtu/issues
