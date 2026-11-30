# Hub Server Node.js SQLite Storage Migrations (S2.2 Migration Engine)

本目录为 `@codeparty/hub-server` 提供基于 Node.js 24 内置 `node:sqlite` 的确定性 SQLite Schema 初始化、历史版本升级、数据回填以及可回退副本工具，严格对齐 `Hub/server/HarnessHub.Infrastructure/Migrations`（55 项 EF Core 迁移）、`HarnessHubDbContextModelSnapshot` 与 `StorageInitializer`。

## 文件结构

- `sql/001_*.sql` … `sql/055_*.sql`：按时间顺序对应的 55 项 EF Core `Up()` 迁移 SQL 脚本（含 64 张目标表、135 个显式索引、Check 约束、外键约束、表重建及历史数据升级 SQL）。
- `catalog.mjs`：55 项迁移有序清单（`MIGRATIONS`）、`EF_PRODUCT_VERSION = '10.0.13'`、`MIGRATIONS_HISTORY_TABLE = '__EFMigrationsHistory'`、预期 64 张表清单（`EXPECTED_TABLE_NAMES`）及延迟缓存 SQL 加载器。
- `migrator.mjs`：迁移规划与执行核心，支持传入已有 `node:sqlite` `DatabaseSync` 实例（兼容外部 `BEGIN IMMEDIATE` 事务与独立调用）：
  - `getAppliedMigrations(db)` / `getMigrationPlan(db, { targetMigrationId })`
  - `applyMigrations(db, options)`
  - `initializeStorageDatabase(db, options)`（原子执行迁移 + `StorageInitializer` 回填）
  - `isStorageReady(db)`（只读就绪探针，对齐 `StorageInitializer.IsReadyAsync`）
- `backfill.mjs`：复刻 `StorageInitializer.InitializeCoreAsync` 的 3 项启动回填：
  - `backfillLegacyMemberships(db)`：为 `Guid.Empty` / 空 `membership_id` 成员分配小写 `"D"` 格式 v4 UUID。
  - `backfillConversationBranchAutoTitles(db)`：精确移植 `ConversationBranch.DeriveAutoTitle`（按 `\n` 拆行、合并 `[\p{White_Space}\p{Cc}]`、上限 40 UTF-16 码元且不截断代理对），为旧对话初始分支回填 `auto_title`。
  - `ensureHubInstance(db)`：仅在 `hub_instance` 为空时写入 `id = 1` 单例行，永不覆盖既有 `instance_id`。
- `backup.mjs`：基于 `node:sqlite` `backup()` 的在线备份与可回退副本工具：
  - `createDatabaseBackup(sourcePath, destinationPath)`
  - `verifyDatabaseBackup(backupPath)`
  - `restoreDatabaseBackup(backupPath, targetPath)`
  - `initializeStorageFile(databasePath, { backupBeforeUpgrade, rollbackOnFailure, ... })`
- `errors.mjs` / `index.mjs`：结构化 `MigrationError` 错误码与统一导出。

## 迁移覆盖范围与回退边界

- **已覆盖（55 / 55 项 `Up()` 迁移）**：从 `20261021115849_InitialCreate` 到 `20261129210000_AddKeyVaultWebsiteAccountHints` 的全部 55 项正向建表、加列、索引、表重建（`037` `team_roles` 去内置角色重建、`039` `conversation_branches` 补 Check 约束重建）及内联数据升级 SQL，并在 `__EFMigrationsHistory` 记录 `MigrationId` 与 `ProductVersion = '10.0.13'`。
- **刻意未实现原地 `Down()`**：与 C# `TeamRolesPermissionsAndSkillRequests` 等单向数据迁移一致，不提供破坏性原地降级 DDL；降级与回退通过**事务原子回滚**与**升级前 `node:sqlite` 在线可回退副本（`createDatabaseBackup` / `restoreDatabaseBackup`）**保障。
- **拒绝未知与未追踪库**：遇到高于基线版本的未知 `MigrationId`（`MIGRATION_UNKNOWN_APPLIED`）、无 `__EFMigrationsHistory` 却已有用户表的数据库（`MIGRATION_UNTRACKED_SCHEMA`）或向下指定早期目标（`MIGRATION_DOWNGRADE_NOT_SUPPORTED`）时快速失败，不静默破坏数据。

## 与 `sqlite-session.mjs` 的后续对接方式

本工作包保持零外部依赖且未修改 `sqlite-session.mjs` 或 `package.json`。后续主线整合时，`SqliteSessionManager` 可直接通过事务回调调用：

```js
import { initializeStorageDatabase } from './migrations/index.mjs';

await sessionManager.withWrite((db) => initializeStorageDatabase(db));
```

如需升级前保留可回退副本，可在开启写会话前调用 `createDatabaseBackup` 或直接使用 `initializeStorageFile(dbPath, { backupBeforeUpgrade: true })`。

## 独立验证命令

在 `Hub/server-node/` 下使用 Node.js 24+ 运行：

```bash
node --test "test/storage-migrations/*.test.mjs"
```
