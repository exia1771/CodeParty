# Hub Node.js 租户运行时基础 (`src/tenant/`)

本目录实现第二阶段 Hub Node.js 迁移中的独立租户运行时基础层，严守既有单租户隔离边界且**不挂载业务 HTTP 路由、不接管现有 C# 入口、不修改存储/MCP 模块**。

## 模块与 C# 对照映射

| Node 模块 | C# 对照源码 | 核心职责 |
| --- | --- | --- |
| [data-directory.mjs](data-directory.mjs) | `ServerDataDirectory.cs`、`DesktopTokenFile.cs`、`TenantCredential.cs`、`TenantRegistry.GatewayFailure` | 私有目录创建（Unix `0700`、防 symlink、不静默改写既有目录权限）、受保护凭据文件读写（Unix `0600`、原子临时文件写入）、`hht.`/`hhc.` 令牌与常量时间摘要复用 |
| [instance-lock.mjs](instance-lock.mjs) | `Program.cs` (`server-instance.lock`, `FileShare.None`) | 真实持有的跨进程生命周期独占锁；在锁定期间由 OS 内核描述符持续持有，禁止仅探测文件存在性或探测健康检查代替真实持有；退出、异常或父进程 `SIGKILL` 经管道 EOF 自动释放，禁止释放时 `unlink` 锁文件以免 inode 竞争 |
| [tenant-registry.mjs](tenant-registry.mjs) | `TenantRegistry.cs` | 根 `tenants.json`（v1、`<= 1 MiB`、`MaxTenants = 32`）持久化与校验、根令牌 / `hht.` 桌面鉴权、序列化注册与凭据核验（先落盘再入内存，永不打开租户 `harnesshub.db` 或扫入孤儿目录） |
| [worker-transport.mjs](worker-transport.mjs) | `WorkerTransport.cs`、`WorkerDiagnosticProtocol.cs`、`ListenerAvailability.cs` | 纯 Node `node:crypto` 生成无落盘自签名 ECDSA P-256 X.509 v3 证书（`SAN=127.0.0.1, localhost`、`EKU=serverAuth`）、SHA-256 原始 DER 指纹 Pinning `https.Agent`、环境变量凭据一次性读取并擦除、`HARNESSHUB_DIAG/v1` 4096 字符流式诊断白名单过滤 |
| [tenant-workers.mjs](tenant-workers.mjs) | `TenantWorkers.cs`、`WorkerParentLifetime` | 单租户单进程懒启、`Slot` 串行互斥与全局并发启动门限（上限 4）、环境变量剥离（防泄漏全局密钥与外部监听覆盖）、stdin EOF 优雅停机与 `SIGTERM -> SIGKILL` 回收、`withExclusiveTenantMaintenance` 停机独占接口 |

## 为何存储恢复必须绑定停机生命周期

未来切片执行租户数据库备份/恢复等离线存储维护时，不能通过“发 HTTP 探测确认 `/health/ready` 不通”或“判断锁文件不在”来做弱互斥：
- `TenantWorkers.withExclusiveTenantMaintenance(tenant, fn)` 在同一个租户 `Slot` 互斥门内，先彻底停机并等待 Worker OS 进程真实退出与句柄回收，再调用 `acquireInstanceLock(tenantDir, { role: 'maintenance' })` **实际持有** `<tenantDir>/server-instance.lock` OS 独占锁直至 `fn` 结束并显式 `release()`。
- 若外部进程（例如另一个网关实例或独立 Worker）仍持有 `server-instance.lock`，`acquireInstanceLock` 会立即抛出 `409 INSTANCE_LOCKED` 快速失败，绝不破坏现场。

## Windows / Linux 能力与未验证缺口

| 能力项 | Linux / WSL（本工作区已实测） | Windows 现状与未验证门槛 |
| --- | --- | --- |
| **私有目录与凭据权限** | `0700` / `0600` 原子创建与读取校验（拒绝 `0o066` 组/其他读写及 symlink）已实测 | `fs.chmodSync` 无法构建受保护 NTFS DACL；等价 `icacls` / Win32 helper 创建与读取拒绝 `Users`/`Everyone` 仍为 Windows CI 必过门禁 |
| **实例独占锁 (`server-instance.lock`)** | `flock -nF`（非阻塞、不 fork）真实持有内核 `LOCK_EX`，覆盖同进程重入、跨子进程争用、`SIGKILL` 异常死亡与父进程强杀 pipe EOF 自动释放，已实测 | 已编写 `powershell.exe` 托管 `FileShare.None` 对等后端实现，但本次仅在 Linux 宿主机验证，Windows 并发持有/崩毁释放与与 C# `FileShare.None` 双向争用待 Windows CI 实测 |
| **子进程强杀与进程树清理** | `stdin.end()` → `SIGTERM` → `SIGKILL` + pipe drain 等待，已实测 | Node `child.kill()` 在 Windows 上不保证杀死 Worker 派生孙进程树，对应 C# `Process.Kill(entireProcessTree: true)` 行为待 Windows 实测补全（如 Job Object / `taskkill /T /F`） |
