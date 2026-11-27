# Code Party · Hub

返回总入口：[../README.md](../README.md) ｜ 接收端文档：[../Receiver/README.md](../Receiver/README.md)

`Hub/` 包含 Code Party 的 Windows 原生桌面客户端（`HarnessHub.Host`，WPF）与独立多租户服务端网关（`HarnessHub.Service`，ASP.NET Core + SQLite + MCP Streamable HTTP）。以下所有命令如无特别说明，均在 **`Hub/` 组件目录**下执行（从源码根目录先 `cd Hub`）。

## 环境要求

- **操作系统**：Windows 11 x64（运行 WPF 桌面客户端及本地服务端）；Linux `x64` / WSL2 仅支持运行独立服务端 `HarnessHub.Service`（不运行 WPF 客户端）。
- **.NET SDK** 从已安装的稳定版中选择最高的 SDK，最低为 10.0.103。运行框架依赖构建需要 .NET 10 的 ASP.NET Core 运行时，Windows 客户端还需要 .NET 10 桌面运行时。[下载 .NET 10](https://dotnet.microsoft.com/download/dotnet/10.0)
- **WebView2 Runtime**：Windows 系统需安装 Microsoft Edge WebView2 Runtime（用于客户端内的网页作品与 HTML 预览）。

## 启动与连接

### 1. 同机一键构建并启动

在 Windows PowerShell 中进入 `Hub/` 目录执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Dev.ps1
```

- 默认编译 `Release`，启动后台服务端网关（默认监听 `http://127.0.0.1:5617`），并将服务地址与本机初始化令牌文件路径传给客户端，无需手动填写初始服务凭证。
- 关闭桌面客户端不会停止后台服务端；停止同会话开发服务端请执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Stop-Server.ps1
```

### 2. 分别启动服务端与客户端

在 `Hub/` 目录的 Windows PowerShell 中执行：

```powershell
# 仅启动服务端
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Server.ps1

# 仅启动桌面客户端（可加 -NoBuild 跳过重复编译）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Client.ps1
```

### 3. 连接已有远程服务或 Linux / WSL 服务端

在 Linux x64 / WSL2 的 `Hub/` 目录中，可直接用 Bash 启动服务端

```bash
bash scripts/update-server.sh
```

当服务端运行在另一台机器、Windows 服务或 Linux / WSL 中时：

1. 在本地 `Hub/` 目录仅启动客户端：`powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Client.ps1`
2. 打开客户端 **「全部设置 → 连接服务」**。
3. 填写服务端地址（非本机回环地址需配置 HTTPS）以及服务端数据根目录（`--data-dir` / `HARNESSHUB_DATA_DIR`）下生成的 `desktop-access-token` 初始化令牌内容。
   - **安全注意**：`desktop-access-token` 仅用于授权客户端注册租户，切勿公开；每台注册后的电脑拥有各自独立的 `tenants/<tenant-id>/` 数据库与工作进程，不跨设备同步聊天记录。

### 4. 数据目录与部署文档

- **服务端数据根目录**：由 `--data-dir` 或 `HARNESSHUB_DATA_DIR` 指定（交互运行默认 `%LOCALAPPDATA%\HarnessHub`），各租户数据位于 `tenants/<tenant-id>/`。
- **客户端缓存目录**：由 `HARNESSHUB_CLIENT_DIR` 指定（默认 `%LOCALAPPDATA%\HarnessHub\Client`）。
- **Windows 服务安装与应用更新包**：见 [`packaging/README.md`](packaging/README.md)。
- **Linux / WSL2 独立服务端发布与 systemd 部署**：见 [`packaging/linux/README.md`](packaging/linux/README.md)。

## 更新并重启服务端

```powershell
# Windows 开发服务，用原登录账号运行。自定义配置可传 -DataDirectory、-ServerUrl、-TokenFile。
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Update-Server.ps1
```

```powershell
# Windows 系统服务 HarnessHub，用管理员 PowerShell 运行。
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Update-Server.ps1 -SystemService
```

```bash
# Linux / WSL2 前台服务，在新终端运行。默认数据目录为 ~/.local/state/harnesshub。
# 自定义数据目录时设置 HARNESSHUB_DATA_DIR 为原值。
bash scripts/update-server.sh
```

```bash
# Linux / WSL2 系统服务 harnesshub-server.service，按提示授权。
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

## 目录结构

```text
app/
  HarnessHub.Host/            Windows 原生 WPF 桌面客户端宿主
  HarnessHub.Service/         多租户服务端网关、数据库迁移、HTTP/MCP 与内部租户工作进程
client/
  HarnessHub.Client/          WPF 视图、ViewModel、主题样式与第三方开源声明 (ThirdPartyNotices.txt)
  tests/                      客户端测试与检查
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
docs/                         产品架构与接口契约文档
packaging/                    Windows 服务、安装器与 Linux/WSL 服务端部署说明
scripts/                      启动、更新重启、发布、架构检查与冒烟测试脚本
HarnessHub.slnx               整体解决方案
```
