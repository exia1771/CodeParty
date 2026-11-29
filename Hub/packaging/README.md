# Windows 发布、服务与更新包

**简体中文** ｜ [English](README.en.md) ｜ 返回 Hub 文档：[../README.md](../README.md) ｜ Linux / WSL2 服务端部署：[linux/README.md](linux/README.md)

Windows 发布包包含两个生命周期相互独立的应用程序（以下脚本均在 `Hub/` 目录下执行）：

- `HarnessHub.Host.exe`：Windows 原生 WPF 桌面客户端。关闭客户端窗口不会停止服务端。
- `service/HarnessHub.Service.exe`：多租户服务端网关（无 WPF 依赖）。每台注册接入的电脑都分配有独立的持久化数据库与内部工作进程，负责 HTTP/MCP、管理接口与后台维护。

使用 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-Package.ps1` 构建发布目录；追加 `-SelfContained` 可生成自带运行时的离线包。`Build-Installer.ps1` 需要安装 Inno Setup 6（`ISCC.exe`），生成的安装程序同时包含桌面端与服务端，但**不会**静默注册或启动 Windows 系统服务（服务安装为下方的显式管理员操作）。桌面端也可直接连接已有的远程服务端。

## 应用内更新（In-App Updates）

客户端默认从官方 GitHub Releases（`exia1771/CodeParty`）检查并下载对应版本的自包含安装包或便携版 ZIP（也可在 **「全部设置 → 应用更新」** 切换回 **「当前连接的 Hub」**），并始终提供安全的官方 Release 页面浏览器跳转入口。GitHub 请求绝不携带 Hub 凭据，且只允许经官方域名白名单与完整 SHA-256 / 大小校验后的资产下载。

当使用 Hub 服务端托管更新源时，安装版桌面端检查 `GET /updates/latest.json`，便携版桌面端检查 `GET /updates/portable/latest.json`，两者均从 `/updates/packages/...` 下载对应版本的安装包。服务端网关从其部署可执行文件旁的 `updates/` 目录提供这些静态文件；检查更新不会唤醒租户工作进程，也无需携带凭据。

一键生成面向 GitHub Releases 的完整自包含发布资产（安装器 + 便携 ZIP + `latest.json` + `portable-latest.json` + `SHA256SUMS.txt`）：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-ReleaseAssets.ps1 -Version 1.0.3
```

一条命令构建 Hub 托管更新源：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-Update.ps1 `
  -Version 1.0.1 `
  -ReleaseNotesFile docs/releases/1.0.1.md `
  -MinimumSupportedVersion 1.0.0
```

脚本会以相同的 `-Version` 发布桌面端与服务端、编译安装程序，先写入带版本号的安装包，再在 `artifacts/updates/<channel>` 中原子替换 `latest.json`。部署时将该目录整体复制到已部署的 `HarnessHub.Service.exe` 同级目录（安装器布局下为 `<app>\service\updates`）。以相同版本号重复执行仅在包字节完全一致时幂等通过；若 SHA-256 不同会被拒绝，防止断点续传拼接到不一致的字节。`-MinimumSupportedVersion` 为可选项，普通非强制更新可省略。

便携版自包含 x64 桌面 ZIP 更新包使用 `scripts/Publish-PortableUpdate.ps1 -Version 1.0.2 -ReleaseNotesFile docs/releases/1.0.2.md` 构建。将生成的 `packages/HarnessHub-Portable-1.0.2-win-x64.zip` 与 `portable/latest.json` 部署到同一个 Hub `updates/` 目录下。首次使用时将 ZIP 解压到当前 Windows 用户可写的目录；后续应用内更新会自动替换该目录下的桌面程序文件并以当前用户身份重启客户端，保留 `service` 目录与应用数据。

更新清单 Schema 与兼容性规则见 [../docs/contracts/app-updates.md](../docs/contracts/app-updates.md)。

## 本地开发运行

- `scripts/Start-Dev.ps1`：编译解决方案，启动或复用本地后台服务端，并打开桌面客户端。两者进程生命周期独立。
- `scripts/Start-DevServer.ps1`：在当前普通 PowerShell 终端前台直接运行服务端并输出实时日志（按 `Ctrl+C` 停止），普通用户即可运行，无需管理员提权（系统服务操作仍需管理员）。
- `scripts/Start-Server.ps1` / `scripts/Stop-Server.ps1`：启停同一登录会话下的后台开发服务端；关闭控制台窗口不会终止服务端或客户端。

正常启动绝不自动创建演示好友或签发 Connector Token；旧版根级 `-BootstrapDemo` 参数会被直接拒绝，测试数据必须在显式注册的测试租户内创建。

## Windows 系统服务

将服务端发布到 `LocalService` 可访问的稳定目录后，在**管理员 PowerShell** 中执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\service\Install-ServerService.ps1 `
  -ExecutablePath 'C:\Program Files\HarnessHub\service\HarnessHub.Service.exe' `
  -DataDirectory 'C:\ProgramData\HarnessHub' -Start
Get-Service HarnessHub
```

服务以 `LocalService` 账号注册，采用延迟自动启动与故障恢复策略。脚本会为服务账号授予所选数据目录的访问权限，锁定新建目录的 ACL，并拒绝任何对 `Everyone`、`Authenticated Users` 或内置 `Users` 组开放读写的既有目录，且绝不自动搬移旧数据库。通过 `Stop-Service HarnessHub` 可请求优雅停机，`Start-Service HarnessHub` 重新启动；使用 `Uninstall-ServerService.ps1` 移除服务注册时会完整保留所有数据、凭证与程序文件。

交互式运行的默认数据根目录为 `%LOCALAPPDATA%\HarnessHub`，而系统服务模式必须显式指定数据根目录。根目录包含私有的 `tenants.json` 注册表，每个租户在 `tenants/<tenant-id>/` 下拥有独立的状态、数据库、附件、头像与管理凭证；租户之间不共享任何好友配置或会话，也不提供跨租户同步。独占锁 `server-instance.lock` 防止两个网关进程同时占用同一数据根目录。

根目录下若存在旧版单体 `harnesshub.db`，网关会保持原样且不打开；请勿将旧数据库复制到网关根目录指望自动挂载。

网关在 `<server-root>\desktop-access-token` 生成 256 位注册凭证（仅服务账号、`SYSTEM` 与 `Administrators` 可读写），仅用于授权客户端注册与引导校验，不提供租户业务或历史数据访问权限。在桌面客户端 **「全部设置 → 连接服务」**（**All Settings → Server**）中填入网关地址与该凭证，客户端会提交其稳定安装 ID 与私有注册证明，换取并保存 `hht.<tenant-id>.<secret>` 租户凭证，随后丢弃根注册凭证。接收端发现凭证保持 `hhr_` 前缀，连接器凭证使用 `hhc.<tenant-id>.<secret>`。每个内部工作进程使用新生成的临时私有 HTTPS 证书，网关在转发凭据前严格锁定证书指纹，且绝不将私钥导出为磁盘 PFX 文件。

## 服务端配置与数据库备份

```powershell
.\service\HarnessHub.Service.exe --urls http://127.0.0.1:5617 --data-dir 'D:\Private\HarnessHub'
```

环境变量 `HARNESSHUB_SERVER_URL`、`HARNESSHUB_DATA_DIR`、`HARNESSHUB_DESKTOP_TOKEN_FILE`、`HARNESSHUB_ALLOWED_HOSTS` 与 `HARNESSHUB_LANG` 分别对应 `--urls`、`--data-dir`、`--desktop-token-file`、`--allowed-hosts`（分号分隔的 Host 白名单）与 `--lang auto|zh-CN|en`（控制台输出语言）。默认仅监听本机回环地址；监听非回环地址必须通过 `appsettings.json` 或 `Kestrel__Certificates__Default__*` 配置 HTTPS 与服务端证书，程序不会自动开启防火墙规则。

只读 SQLite 在线备份为显式维护命令（选择实际租户目录）：

```powershell
.\service\HarnessHub.Service.exe --data-dir 'D:\Private\HarnessHub\tenants\<tenant-id>' --backup-database 'D:\Backups\tenant.db'
```

## 更新与验证

```powershell
# 在 Hub 源码目录下，使用管理员 PowerShell 更新并重启已安装的 HarnessHub 系统服务：
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Update-Server.ps1 -SystemService

# 若运行的是当前用户下的后台开发服务，在普通 PowerShell 中执行（无需 UAC）：
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Update-Server.ps1
```

手动替换已安装服务的程序文件前请先停止服务，并备份 `tenants.json` 与各租户目录。租户工作进程会随网关优雅退出并在下次请求时按需重建。

- `scripts/Test-Smoke.ps1`：使用临时数据目录与随机回环端口校验引导凭证、临时客户端注册、租户桌面/MCP 鉴权以及优雅停机与端口释放（加 `-WithClient` 可连同客户端开合一起验证，运行前需先关闭已打开的桌面端实例）。
- `scripts/Test-TenantIsolation.py`：检验双租户物理数据库隔离、跨租户越权拦截、原生凭据、工作进程守卫、重启持久化与工作进程清理。测试运行目录包含临时私有凭据，切勿公开上传，仅可分享结果报告。

Windows 服务集成遵循 [Microsoft ASP.NET Core Windows 服务指南](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/windows-service?view=aspnetcore-10.0)，并锁定 [Microsoft.Extensions.Hosting.WindowsServices 10.0.13](https://www.nuget.org/packages/Microsoft.Extensions.Hosting.WindowsServices/10.0.13)。
