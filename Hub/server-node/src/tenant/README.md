# Hub Node.js 租户运行时基础 (`src/tenant/`)

本目录实现第二阶段 Hub Node.js 迁移中的独立租户运行时基础层，严守既有单租户隔离边界且**不挂载业务 HTTP 路由、不接管现有 C# 入口、不修改存储/MCP 模块**。

## 模块与 C# 对照映射

| Node 模块 | C# 对照源码 | 核心职责 |
| --- | --- | --- |
| [windows-security.mjs](windows-security.mjs) | `ServerDataDirectory.cs`、`DesktopTokenFile.cs`、`PrivateFileAesGcmKeyStore.cs` | Windows NTFS DACL 安全后端：经 `powershell.exe -EncodedCommand`（秘钥仅走 stdin 管道，绝不进入命令行/环境变量；异常回显仅保留必要类别、不附整段 `EncodedCommand`）构建等价 C# 的 `SetAccessRuleProtection(true, false)` + 仅允许当前用户/`LocalSystem`/`Administrators` `FullControl` 的 `DirectorySecurity` / `FileSecurity`，`CreateNew` 创建、带备份路径 `File.Replace` 原子更新（兼容 PowerShell 5.1 / .NET 4.8，覆盖后重设保护 DACL 并支持失败回退原文件）、读后复核继承与 `WorldSid`/`AuthenticatedUserSid`/`BuiltinUsersSid`、并检查 `ReparsePoint`；不可用/非 NTFS 时 fail-closed |
| [data-directory.mjs](data-directory.mjs) | `ServerDataDirectory.cs`、`DesktopTokenFile.cs`、`TenantCredential.cs`、`TenantRegistry.GatewayFailure` | 跨平台私有目录与受保护凭据封装：Unix 强制 `0700` / `0600` 原子创建、`0o066` 读权限拒绝与反 symlink；Windows 默认通过 `resolveSecurityBackend` 对接 `createWindowsSecurityBackend`（显式禁用 `windowsBackendAvailable: false` 或权限验证失败时 fail-closed 拒绝落盘） |
| [instance-lock.mjs](instance-lock.mjs) | `Program.cs` (`server-instance.lock`, `FileShare.None`) | 真实持有的跨进程生命周期独占锁。持续持有 OS 内核锁描述符直到显式 `release()` 或所有者进程终止；`release()` 必须确认持锁进程退出才算成功（超时抛出 `503 LOCK_RELEASE_FAILED`）；非预期锁丢失立即触发 `lock.signal` / `onLost`、使 `assertHeld()` 与后续写入失败 (`409 INSTANCE_LOCK_LOST`) 且阻止维护假成功完成；**禁止 `unlink` 锁文件** |
| [tenant-registry.mjs](tenant-registry.mjs) | `TenantRegistry.cs` | 根 `tenants.json`（v1、`<= 1 MiB`、`MaxTenants = 32`）持久化与校验、根令牌 / `hht.` 桌面鉴权、序列化注册与凭据核验（受同一安全后端约束，先落盘再入内存，永不打开租户 `harnesshub.db` 或扫入孤儿目录） |
| [worker-transport.mjs](worker-transport.mjs) | `WorkerTransport.cs`、`WorkerDiagnosticProtocol.cs`、`ListenerAvailability.cs` | 纯 Node `node:crypto` 生成无落盘自签名 ECDSA P-256 X.509 v3 证书、SHA-256 原始 DER 指纹 Pinning `https.Agent`、环境变量凭据读取并擦除、`HARNESSHUB_DIAG/v1` 4096 字符流式诊断白名单过滤（支持 `'end'` / `'close'` / `'error'` 清理收敛） |
| [process-tree.mjs](process-tree.mjs) | `TenantWorkers.cs` (`Process.Kill(entireProcessTree: true)`) | 按 `(rootPid, startTime, ppid, pgid, workerInstanceId)` 核验进程身份与边界（严格排除自身、父进程、PID<=1/4 及 PID 重用）；Linux 经 `/proc` 自下而上信号与回收残留孙进程树（上报 `remainingPids` 与非 `ESRCH` 故障）；Windows 经只读 `-EncodedCommand`（`Win32_Process` `CreationDate` 校验 + `Process.Kill()` + `WaitForExit` / `HasExited` 核对）清理整棵派生子进程树，绝不触碰现有服务 |
| [stop-signal.mjs](stop-signal.mjs) | `ServerStopSignal.cs`、`Stop-Server.ps1`、`Update-Server.ps1`、`update-server.sh` | Windows 命名事件 `Local\HarnessHub.Server.Stop.<sha256_24>` 监听与同会话 `--stop` 信号兼容（`.NET EventWaitHandle` + `OpenExisting`/`WaitHandleCannotBeOpenedException` 退出码 `2`）及 POSIX `SIGTERM`/`SIGINT` 监听器，明确不操纵已安装 Windows SCM / systemd 服务 |
| [tenant-workers.mjs](tenant-workers.mjs) | `TenantWorkers.cs`、`WorkerParentLifetime` | 单租户单进程懒启、`Slot` 串行互斥与全局并发启动门限（4）、POSIX `detached` 进程组隔离、环境变量剥离、stdin EOF 优雅停机（Windows 默认仅在超时/异常退出/阻塞管道时触发整树清理，对齐 C# `StopWorkerAsync`；Linux 默认低开销扫描 `/proc`）、统一有界诊断流排空、明确 `WORKER_STOP_FAILED` 判定与失败保留 `slot.worker` 阻断 `withExclusiveTenantMaintenance` 进入，可选绑定 `gatewayLock` 与 `stopSignal` |

## 为何存储恢复必须绑定停机生命周期

- `TenantWorkers.withExclusiveTenantMaintenance(tenant, fn)` 在租户 `Slot` 互斥门内先停机并等待 Worker OS 进程真实退出与管道排空，再通过 `withInstanceLock(tenantDir, { role: 'maintenance' })` **实际持有** `<tenantDir>/server-instance.lock` OS 独占锁直至 `fn` 结束并确认释放。
- 若持锁辅助进程意外退出（锁丢失），`lock.signal` 立即中止、`assertWritable()` 拒绝写入并抛出 `409 INSTANCE_LOCK_LOST`；若释放超时仍未终止则抛出 `503 LOCK_RELEASE_FAILED`。

## Windows / Linux 能力与未验证缺口

| 能力项 | Linux / WSL 现状 | Windows 现状与未验证门槛 |
| --- | --- | --- |
| **实例独占锁 (`server-instance.lock`)** | `flock -nF`（非阻塞、不 fork）**已实测**：同进程/跨子进程互斥、`SIGKILL` / 父进程强杀释放、锁失活中止与释放失败处理，及与 C# `FileShare.None` 双向互斥 | **Windows 跨实现锁争用已实测通过**（Codex 验证 Node ↔ C# `FileStream(..., FileShare.None)` 双向互斥及释放重获）；Windows 异常持锁丢失与释放超时仍待接入 Windows CI 回归 |
| **私有目录与凭据 NTFS DACL** | Unix `0700` / `0600`、`0o066` 拒绝、原子写入与防 symlink **已实测** | **已在 Windows Node 24 实测验收**（`8be69be` 合入：13 通过、0 失败及 C# ↔ Node 原生 DACL 对拍通过） |
| **子进程树优雅退出、强杀与停机信号** | POSIX `detached` 进程组隔离、`/proc` 身份核验整树 `SIGTERM -> SIGKILL`（含孙进程与崩溃后孤儿进程回收）、外部无关进程隔离、`ServerStopSignal` POSIX `SIGTERM`/`SIGINT` 与事件名对拍 **已实测** | **已实现 Windows CIM/Process 树强杀与 `Local\HarnessHub.Server.Stop.<24hex>` 命名事件（兼容 PS 5.1/.NET 4.8），但 WSL 沙盒未跨系统直跑 Windows 实机**：真实 Windows 派生孙进程树强杀、真实 `EventWaitHandle` 收发及不触碰现有服务边界需由 Windows 宿主机 Node 24 实测验收（见 `WORKER_LIFECYCLE_CAPABILITIES`） |
| **真实服务路由与 Worker 接线** | 本切片仅含 `src/tenant/` 基础运行时与 `synthetic-worker.mjs` 受控子进程测试 | 真实 `/desktop/v1`、`/api/v1` 网关路由、真实 Worker 进程、密钥端到端与真实业务集成尚未接线，后续集成时须端到端验证 |
