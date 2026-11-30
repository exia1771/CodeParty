# Hub Node.js 租户运行时基础 (`src/tenant/`)

本目录实现第二阶段 Hub Node.js 迁移中的独立租户运行时基础层，严守既有单租户隔离边界且**不挂载业务 HTTP 路由、不接管现有 C# 入口、不修改存储/MCP 模块**。

## 模块与 C# 对照映射

| Node 模块 | C# 对照源码 | 核心职责 |
| --- | --- | --- |
| [data-directory.mjs](data-directory.mjs) | `ServerDataDirectory.cs`、`DesktopTokenFile.cs`、`TenantCredential.cs`、`TenantRegistry.GatewayFailure` | 私有目录创建与受保护凭据文件读写；Unix 强制 `0700` / `0600` 原子创建、`0o066` 读权限拒绝与反 symlink；Windows 在未接入并验证真实 NTFS DACL 后端前**显式隔离并 fail-closed 拒绝凭据落盘 (`WINDOWS_ACL_UNSUPPORTED`)**，绝不静默以普通文件充当受保护凭据 |
| [instance-lock.mjs](instance-lock.mjs) | `Program.cs` (`server-instance.lock`, `FileShare.None`) | 真实持有的跨进程生命周期独占锁。持续持有 OS 内核锁描述符直到显式 `release()` 或所有者进程终止；`release()` 必须正确认定辅助持锁进程退出才算成功（超时未退抛出 `503 LOCK_RELEASE_FAILED`）；非预期持锁丢失立即触发 `lock.signal` / `onLost`、使 `assertHeld()` 与后续写入失败 (`409 INSTANCE_LOCK_LOST`) 且阻止维护假成功完成；释放、丢失与出错均**禁止 `unlink` 锁文件**以防止 inode 竞争 |
| [tenant-registry.mjs](tenant-registry.mjs) | `TenantRegistry.cs` | 根 `tenants.json`（v1、`<= 1 MiB`、`MaxTenants = 32`）持久化与校验、根令牌 / `hht.` 桌面鉴权、序列化注册与凭据核验（受同一安全后端 fail-closed 约束，先落盘再入内存，永不打开租户 `harnesshub.db` 或扫入孤儿目录） |
| [worker-transport.mjs](worker-transport.mjs) | `WorkerTransport.cs`、`WorkerDiagnosticProtocol.cs`、`ListenerAvailability.cs` | 纯 Node `node:crypto` 生成无落盘自签名 ECDSA P-256 X.509 v3 证书（`SAN=127.0.0.1, localhost`、`EKU=serverAuth`）、SHA-256 原始 DER 指纹 Pinning `https.Agent`、环境变量凭据一次性读取并擦除、`HARNESSHUB_DIAG/v1` 4096 字符流式诊断白名单过滤 |
| [tenant-workers.mjs](tenant-workers.mjs) | `TenantWorkers.cs`、`WorkerParentLifetime` | 单租户单进程懒启、`Slot` 串行互斥与全局并发启动门限（上限 4）、环境变量剥离、stdin EOF 优雅停机与 `SIGTERM -> SIGKILL` 回收、可选绑定 `gatewayLock`（网关锁丢失立即触发 `stopAll()` 并拒绝后续操作）、`withExclusiveTenantMaintenance` 停机独占维护与 `assertWritable` 检查 |

## 为何存储恢复必须绑定停机生命周期

未来切片执行租户数据库备份/恢复等离线存储维护时，不能通过“发 HTTP 探测确认 `/health/ready` 不通”或“判断锁文件不在”来做弱互斥：
- `TenantWorkers.withExclusiveTenantMaintenance(tenant, fn)` 在同一个租户 `Slot` 互斥门内，先彻底停机并等待 Worker OS 进程真实退出与管道排空，再通过 `withInstanceLock(tenantDir, { role: 'maintenance' })` **实际持有** `<tenantDir>/server-instance.lock` OS 独占锁直至 `fn` 结束并确认释放完成。
- 若维护期间持锁辅助进程意外退出（锁丢失），`lock.signal` 立即触发中止、`assertWritable()` 拒绝后续写入、即使回调返回也会抛出 `409 INSTANCE_LOCK_LOST`；若退出清理无法确认释放则会抛出 `503 LOCK_RELEASE_FAILED`。

## Windows / Linux 能力与未验证缺口

| 能力项 | Linux / WSL 现状 | Windows 现状与未验证门槛 |
| --- | --- | --- |
| **实例独占锁 (`server-instance.lock`)** | `flock -nF`（非阻塞、不 fork）**已实测**：同进程互斥、跨子进程争用、`SIGKILL` / 父进程强杀自动释放、异常持锁丢失中止、`release()` 超时失败，以及与 C# `FileStream(..., FileShare.None)` 双向互斥 | **Windows 跨实现锁争用已实测通过**：Codex 于 `b39c328` 实跑验证了 Node (`powershell.exe` `FileShare.None`) 与 C# `FileStream(..., FileShare.None)` 双向互斥及释放后重获。其余：非预期持锁丢失与异常关闭恢复仍待接入 Windows CI 回归 |
| **私有目录与凭据保护** | Unix `0700` / `0600`、`0o066` 拒绝、原子写入与防 symlink **已实测** | **未实现 NTFS DACL（当前 fail-closed）**：`data-directory.mjs` 与 `TenantRegistry` 在 `win32` 默认拒绝落盘并返回 `WINDOWS_ACL_UNSUPPORTED`；在实现等价 C# `ServerDataDirectory`/`DesktopTokenFile` NTFS ACL（禁止 `Users`/`Everyone`/`AuthenticatedUsers`）并完成 Windows CI 真实 ACL 验收前，严禁将无 ACL 保护的凭据写入盘中 |
| **子进程强杀与进程树清理** | `stdin.end()` → `SIGTERM` → `SIGKILL` 与持锁退出清理 **已实测** | Windows 下 Node `child.kill()` 不保证清理 Worker 派生孙进程树，对齐 C# `Process.Kill(entireProcessTree: true)` 与 `--stop` 停机事件仍为后续接入前 Windows 验收门禁 |
| **真实服务路由与 Worker 接线** | 本切片仅含 `src/tenant/` 基础运行时与 `synthetic-worker.mjs` 受控子进程测试 | 真实 `/desktop/v1`、`/api/v1` 网关路由、真实 Worker 进程与存储/MCP 集成尚未接线，后续集成时须端到端验证 |
