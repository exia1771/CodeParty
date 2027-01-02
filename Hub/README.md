# Code Party · Hub

**简体中文** ｜ [English](README.en.md) ｜ 返回总入口：[../README.md](../README.md) ｜ 接收端文档：[../Receiver/README.md](../Receiver/README.md)

`Hub/` 是 Code Party 的大本营，由两部分组成：

- **`HarnessHub.Host`（Windows 原生 WPF 桌面客户端）**：承载群聊与私聊、分支会话、实时工作面板、工具审批卡、网页作品预览与全部设置。关闭客户端窗口不会停止后台服务端。
- **`HarnessHub.Service`（独立多租户服务端网关）**：基于 ASP.NET Core、SQLite 与 MCP Streamable HTTP。每台注册接入的电脑拥有独立的租户数据库（`tenants/<tenant-id>/`）与内部工作进程，彼此物理隔离。

普通使用请从 [GitHub Releases](https://github.com/exia1771/CodeParty/releases) 下载自包含的 Windows 便携客户端及 Windows/Linux 服务端包，分别解压后运行 `HarnessHub.Host.exe`、`HarnessHub.Service.exe` 或 `./HarnessHub.Service`，不需要安装 .NET SDK。详见[发布包快速开始](../README.md#快速开始)。

下文主要介绍源码开发。以下命令如无特别说明，均在 **`Hub/` 目录**下执行（从仓库根目录 `cd Hub`）。

## 环境要求

- **操作系统**：
  - **Windows 11 x64**：支持运行 WPF 桌面客户端与服务端网关（前台开发服务、后台开发服务或 Windows 系统服务）。
  - **Linux x64 / WSL2**：仅支持运行独立服务端网关 `HarnessHub.Service`（不运行 WPF 客户端，由 Windows 桌面客户端连入）。
- **.NET SDK**：建议使用已安装的最新稳定版 .NET 10 SDK，最低版本 `10.0.103`。运行框架依赖构建需要 .NET 10 ASP.NET Core 运行时，Windows 桌面端还需 .NET 10 桌面运行时（Windows 版 .NET 10 SDK 已包含两者）。[下载 .NET 10](https://dotnet.microsoft.com/download/dotnet/10.0)
- **WebView2 Runtime**：Windows 桌面客户端需安装 Microsoft Edge WebView2 Runtime（用于渲染会话内的网页作品与 HTML 预览）。
- **界面语言**：客户端支持**简体中文**与 **English**。在 **「全部设置 → 外观」**（**All Settings → Appearance**）的「语言」项中可设为「跟随系统」、「简体中文」或「English」；默认在中文系统语言（`zh` 系列）下使用中文，其余系统语言下自动使用英文。

## 启动与连接

### 1. Windows 同机一键构建并启动

在普通 Windows PowerShell 中进入 `Hub/` 目录执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Dev.ps1
```

- 默认编译 `Release`，在后台启动本地服务端网关（默认监听 `http://127.0.0.1:5617`），并将服务地址与本机初始化令牌文件路径传给客户端自动完成租户注册，无需手动复制初始凭证。
- 关闭桌面客户端或终端不会停止后台服务端；需要停止同会话后台开发服务端时执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Stop-Server.ps1
```

### 2. Windows 前台 Dev Server 与分别启动

如果你希望像常规命令行服务一样在当前终端直接查看服务端实时日志、用 `Ctrl+C` 停止，可使用前台开发服务脚本：

```powershell
# 在当前普通用户终端前台运行服务端（默认回环地址与 %LOCALAPPDATA%\HarnessHub，普通用户即可运行，无需管理员提权）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-DevServer.ps1

# 也可按需跳过重复编译或指定独立端口与数据目录：
# powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-DevServer.ps1 -NoBuild -ServerUrl http://127.0.0.1:5627 -DataDirectory D:\Temp\HubDev
```

需要把服务端放到后台或单独打开桌面客户端时：

```powershell
# 仅在后台启动开发服务端（普通用户即可运行，无需管理员提权）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Server.ps1

# 仅启动桌面客户端（首次运行会编译客户端；后续已编译时可加 -NoBuild）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Client.ps1
```

> [!NOTE]
> - **首次单独启动客户端的连接方式**：`Start-DevServer.ps1` 与 `Start-Server.ps1` 仅编译并启动服务端，不会像 `Start-Dev.ps1` 那样自动把初始化令牌传给客户端。`Start-Server.ps1` 首次启动会输出 `desktop-access-token` 的实际文件路径（仅路径，不输出令牌内容）；首次通过 `Start-Client.ps1` 单独启动客户端时，请按下方第 3 步打开 **「全部设置 → 连接服务」**，填入该文件的内容完成注册。
> - **权限边界**：`Start-Dev.ps1`、`Start-DevServer.ps1`、`Start-Server.ps1`、`Stop-Server.ps1` 以及不带 `-SystemService` 的 `Update-Server.ps1` 均由普通用户运行，无需管理员提权；注册、启停或更新 Windows 系统服务 `HarnessHub`（如 `Install-ServerService.ps1`、`Update-Server.ps1 -SystemService`）仍需管理员 PowerShell。

### 3. 连接远程服务或 Linux / WSL2 服务端

在 Linux x64 / WSL2 的 `Hub/` 目录中，可直接用 Bash 在前台构建并启动服务端（默认数据目录 `~/.local/state/harnesshub`，按 `Ctrl+C` 停止，无需 `sudo`）：

```bash
bash scripts/update-server.sh
```

当服务端运行在 Linux / WSL2、另一台机器或 Windows 系统服务中时：

1. 在 Windows 本地的 `Hub/` 目录启动桌面客户端：`powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Client.ps1`
2. 打开客户端左下角 **「全部设置 → 连接服务」**（**All Settings → Server**）。
3. 填入服务端地址（非本机回环地址需配置 HTTPS）以及服务端数据根目录下生成的 `desktop-access-token` 初始化令牌内容，先点击「测试连接」，通过后点击「保存并连接」。
   - `desktop-access-token` 仅用于授权客户端注册租户，请勿外泄；每台注册后的电脑拥有独立的 `tenants/<tenant-id>/` 数据库与工作进程，不跨设备同步聊天记录。

Windows 客户端的「全部设置 → 连接服务 → 已连接设备」可为原空间添加只读设备。可使用已有 HTTPS 地址，或在电脑连接本机服务时手动开启受信任局域网的 Wi-Fi 入口。详见[配对契约](docs/contracts/linked-devices.md)。本次只包含 Hub 侧支持。

### 4. 数据目录与部署文档

- **服务端数据根目录**：由 `--data-dir` 或 `HARNESSHUB_DATA_DIR` 指定（Windows 交互运行默认 `%LOCALAPPDATA%\HarnessHub`，Linux / WSL2 前台运行默认 `~/.local/state/harnesshub`），各租户数据位于 `tenants/<tenant-id>/`。
- **客户端缓存目录**：由 `HARNESSHUB_CLIENT_DIR` 指定（默认 `%LOCALAPPDATA%\HarnessHub\Client`）。
- **Windows 独立服务端、便携客户端与应用内更新**：见 [`packaging/README.md`](packaging/README.md)。
- **Linux / WSL2 服务端发布包、源码构建与 systemd 部署**：见 [`packaging/linux/README.md`](packaging/linux/README.md)（含 Cloudflare Tunnel 远程连接方案 [`packaging/linux/CLOUDFLARE.md`](packaging/linux/CLOUDFLARE.md)）。

## 更新并重启服务端

拉取最新源码后，在 `Hub/` 目录下按你的服务端运行方式执行：

```powershell
# Windows 后台开发服务（普通用户即可运行，无需管理员提权；自定义配置可传 -DataDirectory、-ServerUrl、-TokenFile）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Update-Server.ps1

# Windows 前台开发服务（在原终端按 Ctrl+C 后重新执行，普通用户即可运行）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-DevServer.ps1
```

```powershell
# Windows 系统服务 HarnessHub（系统服务操作仍需管理员 PowerShell）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Update-Server.ps1 -SystemService
```

```bash
# Linux / WSL2 前台服务（在终端运行，自动停止同数据目录的旧进程并编译重开，无需 sudo；自定义数据目录时先设置 HARNESSHUB_DATA_DIR）
bash scripts/update-server.sh
```

```bash
# Linux / WSL2 系统服务 harnesshub-server.service（按终端提示完成 sudo 授权）
bash scripts/update-server.sh --system-service
```

## 构建与验证

在 `Hub/` 目录下使用 Windows PowerShell 执行：

```powershell
dotnet restore HarnessHub.slnx --locked-mode
dotnet build HarnessHub.slnx -c Release --no-restore
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Test-Architecture.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Test-Smoke.ps1
dotnet test server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj -c Release
```

更多说明见 [客户端检查](client/tests/README.md)、[服务端测试](server/tests/README.md)、[共享契约测试](shared/tests/README.md)、[ACP 协议测试套件](connectors/acp/README.md) 以及 [Hub 契约索引](docs/contracts/README.md)。

## 目录结构

```text
app/
  HarnessHub.Host/            Windows 原生 WPF 桌面客户端宿主
  HarnessHub.Service/         多租户服务端网关、数据库迁移、HTTP/MCP 与内部租户工作进程
client/
  HarnessHub.Client/          WPF 视图、ViewModel、中英双语资源、主题样式与第三方开源声明 (ThirdPartyNotices.txt)
  tests/                      客户端交互与布局检查 (.Checks)
server/
  HarnessHub.Domain/          领域模型
  HarnessHub.Application/     应用服务与业务编排
  HarnessHub.Infrastructure/  SQLite / EF Core 持久化实现
  HarnessHub.Transports/      HTTP API、SSE 与 MCP Streamable HTTP 传输层
  tests/                      服务端集成测试
shared/
  HarnessHub.Contracts/       前后端与 MCP 共享数据契约
  HarnessHub.Remote/          桌面客户端远程协议代理
  tests/                      契约与协议测试
connectors/
  acp/                        ACP 协议接入校验套件 (HarnessHub.Acp / Kit)
docs/                         产品架构、MCP 工具设计指南与接口契约文档
packaging/                    Windows 服务、安装器与 Linux/WSL 服务端部署说明
scripts/                      启动、前台 Dev Server、更新重启、发布、架构检查与冒烟测试脚本
HarnessHub.slnx               整体解决方案
```
