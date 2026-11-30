# Hub Server Node.js SQLite Storage Migrations (S2.2 Migration Engine)

本目录为 `@codeparty/hub-server` 提供基于 Node.js 24 内置 `node:sqlite` 的确定性 SQLite Schema 初始化、历史版本升级、数据回填以及非破坏性可回退副本工具，严格对齐 `Hub/server/HarnessHub.Infrastructure/Migrations`（55 项 EF Core 迁移）、`HarnessHubDbContextModelSnapshot` 与 `StorageInitializer`。

## 文件结构

- `sql/001_*.sql` … `sql/055_*.sql`：按时间顺序对应的 55 项 EF Core `Up()` 迁移 SQL 脚本（含 64 张目标表、135 个显式索引、Check 约束、外键约束、表重建及历史数据升级 SQL）。
- `catalog.mjs`：55 项迁移有序清单（`MIGRATIONS`）、`EF_PRODUCT_VERSION = '10.0.13'`、`MIGRATIONS_HISTORY_TABLE = '__EFMigrationsHistory'`、预期 64 张表清单（`EXPECTED_TABLE_NAMES`）及延迟缓存 SQL 加载器。
- `migrator.mjs`：迁移规划与执行核心，支持传入已有 `node:sqlite` `DatabaseSync` 实例（兼容外部 `BEGIN IMMEDIATE` 事务，或在独立调用时将计划读取与迁移执行统一纳入同一 `BEGIN IMMEDIATE ... COMMIT` 受保护事务边界）：
  - `getAppliedMigrations(db)` / `getMigrationPlan(db, { targetMigrationId })`
  - `applyMigrations(db, options)`
  - `initializeStorageDatabase(db, options)`（同一事务边界内执行迁移 + `StorageInitializer` 回填）
  - `isStorageReady(db)`（只读就绪探针，对齐 `StorageInitializer.IsReadyAsync`）
- `backfill.mjs`：复刻 `StorageInitializer.InitializeCoreAsync` 的 3 项启动回填：
  - `backfillLegacyMemberships(db)`：为 `Guid.Empty` / 空 `membership_id` 成员分配小写 `"D"` 格式 v4 UUID。
  - `backfillConversationBranchAutoTitles(db)`：精确移植 `ConversationBranch.DeriveAutoTitle`（按 `\n` 拆行、合并 `[\p{White_Space}\p{Cc}]`、上限 40 UTF-16 码元且不截断代理对），为旧对话初始分支回填 `auto_title`。
  - `ensureHubInstance(db)`：仅在 `hub_instance` 为空时写入 `id = 1` 单例行，永不覆盖既有 `instance_id`。
- `backup.mjs`：基于 `node:sqlite` `backup()` 的在线备份与非破坏性分阶段恢复工具：
  - `createDatabaseBackup(sourcePath, destinationPath)`
  - `verifyDatabaseBackup(backupPath)`
  - `restoreDatabaseBackup(backupPath, targetPath)`
  - `initializeStorageFile(databasePath, { backupBeforeUpgrade, rollbackOnFailure, ... })`
- `errors.mjs` / `index.mjs`：结构化 `MigrationError` 错误码与统一导出。

## 迁移覆盖范围与安全边界

- **已覆盖（55 / 55 项 `Up()` 迁移）**：从 `20261021115849_InitialCreate` 到 `20261129210000_AddKeyVaultWebsiteAccountHints` 的全部 55 项正向建表、加列、索引、表重建（`037` `team_roles` 去内置角色重建、`039` `conversation_branches` 补 Check 约束重建）及内联数据升级 SQL，并在 `__EFMigrationsHistory` 记录 `MigrationId` 与 `ProductVersion = '10.0.13'`。
- **刻意未实现原地 `Down()`**：与 C# `TeamRolesPermissionsAndSkillRequests` 等单向数据迁移一致，不提供破坏性原地降级 DDL；降级与回退通过**事务原子回滚**与**升级前 `node:sqlite` 在线可回退副本（`createDatabaseBackup` / `restoreDatabaseBackup`）**保障。
- **严格拒绝异常迁移状态**（计划读取与校验均在事务边界内完成）：
  - `MIGRATION_UNTRACKED_SCHEMA`：数据库已有用户表但 `__EFMigrationsHistory` 不存在或记录为空。
  - `MIGRATION_UNKNOWN_APPLIED`：`__EFMigrationsHistory` 存在高于或不属于基线 55 项的未知 `MigrationId`。
  - `MIGRATION_DISCONTINUOUS_HISTORY`：`__EFMigrationsHistory` 已应用记录不构成从 `001` 开始的连续前缀（存在缺口/跳号）。
  - `MIGRATION_DOWNGRADE_NOT_SUPPORTED`：指定的 `targetMigrationId` 早于当前已应用最高序号。

## 备份与恢复的非破坏性约束

- **停机独占契约**：`restoreDatabaseBackup` 明确要求目标数据库处于**停机独占**状态（由后续租户生命周期调度保证所有 Worker 与连接已停止）。函数内部的 `assertExclusiveTargetOffline`（可写性检查 + `PRAGMA locking_mode = EXCLUSIVE;` + `BEGIN EXCLUSIVE;`）仅作**前置安全探测**，用以在暂存阶段前快速拦截仍活跃的读写连接并返回 `MIGRATION_RESTORE_TARGET_BUSY`，**不能替代租户生命周期停机保障全程持锁**。
- **跨平台权限验证边界**：文件及侧文件只读保护（`chmod 0o444` / NTFS Read-Only）在 Windows 与 POSIX 上均可直接验证；目录级只读约束（`chmod 0o555`）仅适用于 POSIX，Windows 目录级 NTFS ACL 约束（如 `icacls`）将随后续 S2.2/S2.3 租户 ACL 接入统一验收。
- **路径安全校验**：`createDatabaseBackup`、`restoreDatabaseBackup` 与 `initializeStorageFile` 均校验源/目标路径为常规本地文件，明确拒绝同一源/目标路径（含硬链接/符号链接解析后的同文件）、目录、符号链接以及 `-wal` / `-shm` / `-journal` 侧文件目标（`MIGRATION_INVALID_BACKUP_PATH`）。
- **分阶段非破坏性替换**：`restoreDatabaseBackup` 先校验恢复副本完整性，再经独立临时文件生成并校验新副本，然后将现有目标库及其侧文件重命名移入可回退暂存前缀（**不直接删除原库或 WAL/SHM**），确认新副本就位并二次校验通过后才清理暂存文件。任何阶段失败均保留原始备份与原数据库/侧文件（或回退原暂存文件），并保留主异常上下文。
- **`initializeStorageFile` 回退异常隔离**：若升级失败触发自动回退且恢复过程自身受阻（如锁竞争或目标不可写），`initializeStorageFile` 保留原始备份路径、标记 `restoredFromBackup = false`、将恢复错误挂在 `primaryError.rollbackError`，并重新抛出**主升级异常**。

## 与 `sqlite-session.mjs` 的后续对接方式

本工作包保持零外部依赖且未修改 `sqlite-session.mjs` 或 `package.json`。后续主线整合时，`SqliteSessionManager` 可直接通过事务回调调用：

```js
import { initializeStorageDatabase } from './migrations/index.mjs';

await sessionManager.withWrite((db) => initializeStorageDatabase(db));
```

如需升级前保留可回退副本，可在停机或开启写会话前调用 `createDatabaseBackup` 或直接使用 `initializeStorageFile(dbPath, { backupBeforeUpgrade: true })`。

## 独立验证命令

在 `Hub/server-node/` 下使用 Node.js 24+ 运行：

```bash
node --test "test/storage-migrations/*.test.mjs"
```
