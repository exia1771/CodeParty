# Windows 独立发布包与应用内更新

**简体中文** · [English](README.en.md) · 返回 Hub 文档：[../README.md](../README.md) · Linux / WSL2：[linux/README.md](linux/README.md)

Windows x64 发布包是两份相互独立的 ZIP，均自带 .NET 运行时，不需要管理员权限即可解压并运行：

- `HarnessHub-Portable-<版本>-win-x64.zip`：仅桌面客户端，运行 `HarnessHub.Host.exe`，通过设置连接服务端。
- `HarnessHub-Server-<版本>-win-x64.zip`：仅独立服务端，运行 `HarnessHub.Service.exe`。在终端实时输出日志，按 Ctrl+C 停止；也可选择注册为 Windows 系统服务。
- Windows 安装器暂不发布，暂不接入代码签名，Windows 可能提示未知发行者。旧版安装器及更新契约保留历史兼容。

从 `Hub/` 构建 Windows 发布资产（需要 .NET SDK 与 Python 3）：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-ReleaseAssets.ps1 -Version 1.0.3
```

稳定版本生成两份 ZIP、`portable-latest.json` 与 `SHA256SUMS.txt`。预发布版本也生成两份 ZIP，但不生成稳定更新清单。Linux Server 由独立 Linux Job 构建，发布工作流汇总三个包及校验和。Receiver 通过独立 npm 工作流发布。

## 应用内更新（In-App Updates）

便携客户端默认从官方 GitHub Releases 检查 `portable-latest.json` 并下载对应版本，也可在 **全部设置 → 应用更新** 切换为当前连接的 Hub。GitHub 请求不携带 Hub 凭据，下载校验大小与 SHA-256。

通过 Hub 托管便携更新：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/Publish-PortableUpdate.ps1 -Version 1.0.3
```

将 `artifacts/updates/stable` 中的 `packages/` 和 `portable/latest.json` 部署到服务端可执行文件同级的 `updates/` 目录。旧安装版的 `/updates/latest.json` 契约仍受支持，但新 Release 不再生成安装器或该清单。已有安装版可手动下载便携版。便携更新只替换客户端文件，服务端及用户数据不受影响。

清单 Schema 见 [应用更新契约](../docs/contracts/app-updates.md)。

## 本地开发运行

- `scripts/Start-Dev.ps1`：编译解决方案，启动或复用本地后台服务端，并打开桌面客户端。两者进程生命周期独立。
- `scripts/Start-DevServer.ps1`：在当前普通 PowerShell 终端前台直接运行服务端并输出实时日志（按 `Ctrl+C` 停止），普通用户即可运行，无需管理员提权（系统服务操作仍需管理员）。
- `scripts/Start-Server.ps1` / `scripts/Stop-Server.ps1`：启停同一登录会话下的后台开发服务端；关闭控制台窗口不会终止服务端或客户端。

正常启动绝不自动创建演示好友或签发 Connector Token；旧版根级 `-BootstrapDemo` 参数会被直接拒绝，测试数据必须在显式注册的测试租户内创建。

## Windows 系统服务

将服务端发布到 `LocalService` 可访问的稳定目录后，在**管理员 PowerShell** 中执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-ServerService.ps1 `
  -ExecutablePath 'C:\Program Files\HarnessHubServer\HarnessHub.Service.exe' `
  -DataDirectory 'C:\ProgramData\HarnessHub' -Start
Get-Service HarnessHub
```

服务以 `LocalService` 账号注册，采用延迟自动启动与故障恢复策略。脚本会为服务账号授予所选数据目录的访问权限，锁定新建目录的 ACL，并拒绝任何对 `Everyone`、`Authenticated Users` 或内置 `Users` 组开放读写的既有目录，且绝不自动搬移旧数据库。通过 `Stop-Service HarnessHub` 可请求优雅停机，`Start-Service HarnessHub` 重新启动；使用 `Uninstall-ServerService.ps1` 移除服务注册时会完整保留所有数据、凭证与程序文件。

交互式运行的默认数据根目录为 `%LOCALAPPDATA%\HarnessHub`，而系统服务模式必须显式指定数据根目录。根目录包含私有的 `tenants.json` 注册表，每个租户在 `tenants/<tenant-id>/` 下拥有独立的状态、数据库、附件、头像与管理凭证；租户之间不共享任何好友配置或会话，也不提供跨租户同步。独占锁 `server-instance.lock` 防止两个网关进程同时占用同一数据根目录。

根目录下若存在旧版单体 `harnesshub.db`，网关会保持原样且不打开；请勿将旧数据库复制到网关根目录指望自动挂载。

网关在 `<server-root>\desktop-access-token` 生成 256 位注册凭证（仅服务账号、`SYSTEM` 与 `Administrators` 可读写），仅用于授权客户端注册与引导校验，不提供租户业务或历史数据访问权限。在桌面客户端 **「全部设置 → 连接服务」**（**All Settings → Server**）中填入网关地址与该凭证，客户端会提交其稳定安装 ID 与私有注册证明，换取并保存 `hht.<tenant-id>.<secret>` 租户凭证，随后丢弃根注册凭证。接收端发现凭证保持 `hhr_` 前缀，连接器凭证使用 `hhc.<tenant-id>.<secret>`。每个内部工作进程使用新生成的临时私有 HTTPS 证书，网关在转发凭据前严格锁定证书指纹，且绝不将私钥导出为磁盘 PFX 文件。

## 服务端配置与数据库备份

```powershell
.\HarnessHub.Service.exe --urls http://127.0.0.1:5617 --data-dir 'D:\Private\HarnessHub'
```

环境变量 `HARNESSHUB_SERVER_URL`、`HARNESSHUB_DATA_DIR`、`HARNESSHUB_DESKTOP_TOKEN_FILE`、`HARNESSHUB_ALLOWED_HOSTS` 与 `HARNESSHUB_LANG` 分别对应 `--urls`、`--data-dir`、`--desktop-token-file`、`--allowed-hosts`（分号分隔的 Host 白名单）与 `--lang auto|zh-CN|en`（控制台输出语言）。默认仅监听本机回环地址；监听非回环地址必须通过 `appsettings.json` 或 `Kestrel__Certificates__Default__*` 配置 HTTPS 与服务端证书，程序不会自动开启防火墙规则。

只读 SQLite 在线备份为显式维护命令（选择实际租户目录）：

```powershell
.\HarnessHub.Service.exe --data-dir 'D:\Private\HarnessHub\tenants\<tenant-id>' --backup-database 'D:\Backups\tenant.db'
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
