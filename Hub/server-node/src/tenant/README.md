# Hub Node.js 租户运行时基础 (`src/tenant/`)

本目录实现第二阶段 Hub Node.js 迁移中的独立租户运行时基础层，严守既有单租户隔离边界且**不挂载业务 HTTP 路由、不接管现有 C# 入口、不修改存储/MCP 模块**。

## 模块与 C# 对照映射

| Node 模块 | C# 对照源码 | 核心职责 |
| --- | --- | --- |
| [windows-security.mjs](windows-security.mjs) | `ServerDataDirectory.cs`、`DesktopTokenFile.cs`、`PrivateFileAesGcmKeyStore.cs` | Windows NTFS DACL 安全后端：经 `powershell.exe -EncodedCommand`（秘钥仅走 stdin 管道，绝不进入命令行/环境变量；异常回显仅保留必要类别、不附整段 `EncodedCommand`）构建等价 C# 的 `SetAccessRuleProtection(true, false)` + 仅允许当前用户/`LocalSystem`/`Administrators` `FullControl` 的 `DirectorySecurity` / `FileSecurity`，`CreateNew` 创建、带备份路径 `File.Replace` 原子更新（兼容 PowerShell 5.1 / .NET 4.8，覆盖后重设保护 DACL 并支持失败回退原文件）、读后复核继承与 `WorldSid`/`AuthenticatedUserSid`/`BuiltinUsersSid`、并检查 `ReparsePoint`；不可用/非 NTFS 时 fail-closed |
| [data-directory.mjs](data-directory.mjs) | `ServerDataDirectory.cs`、`DesktopTokenFile.cs`、`TenantCredential.cs`、`TenantRegistry.GatewayFailure` | 跨平台私有目录与受保护凭据封装：Unix 强制 `0700` / `0600` 原子创建、`0o066` 读权限拒绝与反 symlink；Windows 默认通过 `resolveSecurityBackend` 对接 `createWindowsSecurityBackend`（显式禁用 `windowsBackendAvailable: false` 或权限验证失败时 fail-closed 拒绝落盘） |
| [instance-lock.mjs](instance-lock.mjs) | `Program.cs` (`server-instance.lock`, `FileShare.None`) | 真实持有的跨进程生命周期独占锁。持续持有 OS 内核锁描述符直到显式 `release()` 或所有者进程终止；`release()` 必须确认持锁进程退出才算成功（超时抛出 `503 LOCK_RELEASE_FAILED`）；非预期锁丢失立即触发 `lock.signal` / `onLost`、使 `assertHeld()` 与后续写入失败 (`409 INSTANCE_LOCK_LOST`) 且阻止维护假成功完成；**禁止 `unlink` 锁文件** |
| [tenant-registry.mjs](tenant-registry.mjs) | `TenantRegistry.cs` | 根 `tenants.json`（v1、`<= 1 MiB`、`MaxTenants = 32`）持久化与校验、根令牌 / `hht.` 桌面鉴权、序列化注册与凭据核验（受同一安全后端约束，先落盘再入内存，永不打开租户 `harnesshub.db` 或扫入孤儿目录） |
| [worker-transport.mjs](worker-transport.mjs) | `WorkerTransport.cs`、`WorkerDiagnosticProtocol.cs`、`ListenerAvailability.cs` | 纯 Node `node:crypto` 生成无落盘自签名 ECDSA P-256 X.509 v3 证书、SHA-256 原始 DER 指纹 Pinning `https.Agent`、环境变量凭据读取并擦除、`HARNESSHUB_DIAG/v1` 4096 字符流式诊断白名单过滤 |
| [tenant-workers.mjs](tenant-workers.mjs) | `TenantWorkers.cs`、`WorkerParentLifetime` | 单租户单进程懒启、`Slot` 串行互斥与全局并发启动门限（4）、环境变量剥离、stdin EOF 优雅停机与 `SIGTERM -> SIGKILL` 回收、可选绑定 `gatewayLock`（网关锁丢失立即触发 `stopAll()`）、`withExclusiveTenantMaintenance` 停机独占维护与 `assertWritable` 检查 |

## 为何存储恢复必须绑定停机生命周期

- `TenantWorkers.withExclusiveTenantMaintenance(tenant, fn)` 在租户 `Slot` 互斥门内先停机并等待 Worker OS 进程真实退出与管道排空，再通过 `withInstanceLock(tenantDir, { role: 'maintenance' })` **实际持有** `<tenantDir>/server-instance.lock` OS 独占锁直至 `fn` 结束并确认释放。
- 若持锁辅助进程意外退出（锁丢失），`lock.signal` 立即中止、`assertWritable()` 拒绝写入并抛出 `409 INSTANCE_LOCK_LOST`；若释放超时仍未终止则抛出 `503 LOCK_RELEASE_FAILED`。

## Windows / Linux 能力与未验证缺口

| 能力项 | Linux / WSL 现状 | Windows 现状与未验证门槛 |
| --- | --- | --- |
| **实例独占锁 (`server-instance.lock`)** | `flock -nF`（非阻塞、不 fork）**已实测**：同进程/跨子进程互斥、`SIGKILL` / 父进程强杀释放、锁失活中止与释放失败处理，及与 C# `FileShare.None` 双向互斥 | **Windows 跨实现锁争用已实测通过**（Codex 验证 Node ↔ C# `FileStream(..., FileShare.None)` 双向互斥及释放重获）；Windows 异常持锁丢失与释放超时仍待接入 Windows CI 回归 |
| **私有目录与凭据 NTFS DACL** | Unix `0700` / `0600`、`0o066` 拒绝、原子写入与防 symlink **已实测**；本分支亦通过脚本构造/Base64/stdin 隔离/fail-closed 单元测试覆盖 `windows-security.mjs` | **已实现 Windows NTFS DACL 后端但本端 Linux/WSL 沙盒无法直跑 `powershell.exe`**：原生 Windows 创建 `DirectorySecurity`/`FileSecurity`、拒绝 `Users`/`Everyone`/`AuthenticatedUsers` 及 `TenantRegistry` 实盘读写需由 Windows 宿主机 Node 24 执行实测验收；验收完成前不接管现行 Windows 服务入口 |
| **子进程强杀与进程树清理** | `stdin.end()` → `SIGTERM` → `SIGKILL` 与持锁退出清理 **已实测** | Windows 下 Node `child.kill()` 不保证清理 Worker 派生孙进程树，对齐 C# `Process.Kill(entireProcessTree: true)` 与 `--stop` 停机事件仍为后续接入前 Windows 验收门禁 |
| **真实服务路由与 Worker 接线** | 本切片仅含 `src/tenant/` 基础运行时与 `synthetic-worker.mjs` 受控子进程测试 | 真实 `/desktop/v1`、`/api/v1` 网关路由、真实 Worker 进程与存储/MCP 集成尚未接线，后续集成时须端到端验证 |
