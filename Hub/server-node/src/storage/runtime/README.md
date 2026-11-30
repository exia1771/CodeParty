# Hub Server Node.js Tenant Storage Runtime Wiring

本目录将既有 SQLite 存储底座（`../sqlite-session.mjs` 与 `../migrations/`）接入租户生命周期运行时（`../../tenant/`），在**不挂载 HTTP 业务路由、不修改 `src/tenant/`、不修改迁移/基础存储模块**的前提下，提供租户 Worker 级数据库启动/就绪、持锁读写会话管理与停机独占维护能力。

## 模块结构

- `paths.mjs`：租户隔离库路径解析（`<tenantDir>/harnesshub.db`）与备份/恢复路径隔离校验（拒绝跨租户越界、网关根哨兵 `harnesshub.db`、密钥目录、锁/凭据文件、侧文件 `-wal/-shm/-journal` 及符号链接）。
- `worker-storage-runtime.mjs`：`WorkerStorageRuntime` 管理单个租户 Worker 的存储生命周期：
  - **启动与就绪**：校验私有目录权限边界、绑定目录匹配的 `server-instance.lock`、可选升级前备份、在 FIFO `BEGIN IMMEDIATE` 与提交前锁重验保护下执行迁移与启动回填，并在失败且锁仍持有时自动非破坏性回退（若锁已丢失则 fail-closed 中止写盘并保留主异常与备份路径）。
  - **Session 获取与持锁/中止语义**：提供 `withRead` / `withWrite` 与显式 `beginRead` / `beginWrite` / `acquireSession`（支持 `commit()` / `rollback()` / `close()` / `Symbol.asyncDispose`）；所有写入在进入回调前与 `COMMIT` 前双重执行锁与 `AbortSignal` 校验，持锁丢失或强行中止时强制回滚并拒绝提交（`409 INSTANCE_LOCK_LOST`）。
  - **关闭管理**：`close()` 立即拒绝新请求，在宽限窗口内排空在途会话（超时或锁丢失时主动中止并回滚未提交会话），在合法持锁前提下执行优雅 `PRAGMA wal_checkpoint(TRUNCATE)`，并释放内部持有的实例锁。
- `worker-host.mjs`：`startStorageWorkerHost` 将 `WorkerStorageRuntime` 接入真实 Worker 子进程启动、Loopback Pinning HTTPS 内部鉴权、`GET /health/live` 与 `GET /health/ready`、父进程 stdin EOF 优雅退出、`SIGTERM` 与意外丢锁强制中止退出（暂不接入业务 HTTP 路由）。
- `tenant-maintenance.mjs`：`backupTenantDatabase`、`restoreTenantDatabase` 与 `initializeTenantStorageExclusive` 严格通过 `TenantWorkers.withExclusiveTenantMaintenance` 停机并持有 OS 独占维护锁执行，确保跨租户数据隔离、非破坏性失败保留与持锁丢失即时中止。

## Windows 与跨平台说明

- 在 `win32` 上若未注入已验证的 NTFS DACL `securityBackend`，私有目录与凭据链路依既定边界 fail-closed 返回 `WINDOWS_ACL_UNSUPPORTED`（Windows ACL 后端由并行工作包实现）。
- 本套件中的存储生命周期与会话基础用例在双平台运行；依赖 `TenantRegistry` 凭据目录的集成/子进程测试在 Windows 上显式标注跳过原因并待 ACL 接入后验收。

## 独立验证命令

```bash
cd Hub/server-node
npm run check
npm test
node --test "test/storage-runtime/*.test.mjs"
```
