# Hub Server Node.js Tenant Storage Runtime Wiring

本目录将既有 SQLite 存储底座（`../sqlite-session.mjs` 与 `../migrations/`）接入租户生命周期运行时（`../../tenant/`），在**不挂载 HTTP 业务路由、不修改 `src/tenant/`、不修改迁移/基础存储模块**的前提下，提供租户 Worker 级数据库启动/就绪、持锁读写会话管理与停机独占维护能力。

## 模块结构

- `paths.mjs`：租户隔离库路径解析（`<tenantDir>/harnesshub.db`）与备份/恢复路径隔离校验（拒绝跨租户越界、网关根哨兵 `harnesshub.db`、密钥目录、锁/凭据文件、侧文件 `-wal/-shm/-journal` 及符号链接）。
- `worker-storage-runtime.mjs`：`WorkerStorageRuntime` 实现租户库的启动与就绪收敛、持锁读写会话获取及关闭管理：
  - **启动与就绪收敛**：校验私有目录权限边界、绑定目录匹配的 `server-instance.lock`、可选升级前备份、在 FIFO `BEGIN IMMEDIATE` 与提交前锁重验保护下执行迁移与回填；关闭过程中未完成的 `start()` 绝不重新标记 `ready` 或接受新会话，正常完成路径不吞掉锁释放或关闭失败；升级失败且锁仍持有时经 `restoreDatabaseBackup`（携带 `signal` 与 `beforeSwap` 替换前持锁重验）非破坏性回退，锁已丢失或已关闭时拒绝写盘并保留主异常与备份路径。
  - **Session 获取与持锁/中止语义**：提供 `withRead` / `withWrite` 与显式 `beginRead` / `beginWrite` / `acquireSession`（支持 `commit()` / `rollback()` / `close()` / `Symbol.asyncDispose`）；所有写入在进入回调前与 `COMMIT` 前双重执行锁与 `AbortSignal` 校验，持锁丢失或强行中止时强制回滚并拒绝提交（`409 INSTANCE_LOCK_LOST`）。
  - **关闭管理**：`close()` 立即拒绝新请求，排空未完结启动/在途会话（超时或锁丢失时主动中止并回滚未提交会话），合法持锁下执行 `PRAGMA wal_checkpoint(TRUNCATE)`，并释放内部持有的实例锁（正常路径不吞掉释放或关闭错误）。
- `worker-host.mjs`：`startStorageWorkerHost` 对齐 C# `Program.cs` 前置条件——要求受保护 `hht.<tenantId:N>.<hex64>` 凭据文件已存在且匹配租户身份（缺失/不匹配即拒绝启动且不创建新凭据或初始化数据库），并锁定已绑定的 `dataDir`/`tenantId`/`instanceLock`（不被 `extraStorageOptions` 覆盖）；接入 Loopback Pinning HTTPS 鉴权、`GET /health/live` 与 `GET /health/ready`、stdin EOF / `SIGTERM` 优雅退出（不吞掉关闭/放锁失败）与丢锁中止退出。**真实业务 HTTP handler 尚未接入**（仅保留健康检查与可选扩展挂载点）。
- `tenant-maintenance.mjs`：`backupTenantDatabase`、`restoreTenantDatabase` 与 `initializeTenantStorageExclusive`，严格通过 `TenantWorkers.withExclusiveTenantMaintenance` 停机并持有 OS 独占维护锁执行；利用 `createDatabaseBackup(..., { signal, beforeCommit })` 与 `restoreDatabaseBackup(..., { signal, beforeSwap })` 在异步准备完成后、实际替换目标文件前再次校验维护持锁与中止信号，确保跨租户隔离与非破坏性失败保留。

## Windows 与跨平台说明

- 主线已接入 Windows NTFS DACL `securityBackend`（`../../tenant/windows-security.mjs`）：`win32` 默认使用真实 NTFS DACL 验证私有目录与凭据文件，仅在显式禁用（`windowsBackendAvailable: false`）或注入 `UNSUPPORTED_WINDOWS_SECURITY_BACKEND` 时依既定边界 fail-closed 返回 `WINDOWS_ACL_UNSUPPORTED`。
- `test/storage-runtime/*.test.mjs` 中的存储生命周期、真实 Windows ACL 凭据检验与子进程隔离用例按 `resolveSecurityBackend().supported` 动态控制条件跳过，并在合入真实 ACL 后已在 Windows / WSL 双平台通过全量实测（19/19，0 失败 / 0 跳过）。

## 独立验证命令

```bash
cd Hub/server-node
npm run check
npm test
node --test "test/storage-runtime/*.test.mjs"
```
