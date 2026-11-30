# Hub Server Node.js S2.4 Command Execution & Idempotency Pipeline

本目录按 C# `HarnessHub.Application.Commands`（`CommandExecutor.cs`、`CommandContext.cs`、`ActionOutputs.cs`）、`ConnectorAuthenticator.cs`、`CommandValidation.cs` 与既有 64 表 SQLite 迁移模型，实现 S2.4 的事务命令执行与幂等持久化底座，直接对接 `WorkerStorageRuntime`（或 `SqliteSessionManager`）。

> 本工作包聚焦于命令执行、认证重验与事务幂等内核，**暂不挂载 HTTP 路由、业务服务 handler、桌面 RPC 或修改迁移/租户模块**。

## 模块结构

- `operations.mjs`：`COMMAND_OPERATIONS`、`OPERATION_PERMISSIONS`、`ARCHIVE_OPERATIONS`、`DIRECT_CONVERSATION_OPERATIONS`、退役工作流校验 `requireSupportedCommandOperation`、`validateIdempotencyKey`（1..128 可见 ASCII）、`parseActionOutputIndex`（1..50 无前导零）、`describeActionOutput`（`entity_kind`/`entity_id`）及控制面唤醒判定 `shouldWakeReceiverWorkspaceChannel`。
- `principal.mjs`：`createExecutionPrincipal` / `createAdminPrincipal` / `createReceiverCredentialPrincipal`、`AsyncLocalStorage` 并发安全的 `createPrincipalAccessor`，以及基于既有 `access_tokens` / `connectors` / `agents` / `projects` / `project_members` 表的 `ConnectorAuthenticator`（Bearer 校验、60 秒节流 advisory `last_seen_at` 刷新、每次命令执行前重验与归档/任务群隔离过滤）。
- `idempotency.mjs`：`normalizeDtoPayload`（补齐 omitted `null`/默认字段，对齐 `.NET DefaultIgnoreCondition.Never`）、`computeCommandRequestHash`（基于 `CanonicalJson.HashRequest` 与 `RawJsonNumber`）、`parseStoredCommandReplay`（严格读取外层信封并在 `data` 上执行宽容反序列化，兼容增删字段且拒绝损坏记录）与 `commands` 表查询/写入原语（按 `(principal_id, idempotency_key)` 唯一索引作用域去重）。
- `command-context.mjs`：`CommandContext` 事务上下文，收集并刷新 `events`（`RETURNING seq`）、去重写入 `inbox`、解析参与路由唤醒目标 `inboxWakes`，并暴露 `assertWritable` / `emit` / `emitFor` / `notifyAmbient` / `deliverInBranch` / 权限辅助方法。
- `notifiers.mjs`：进程内仅提交后触发的订阅通道 `createEventNotifier`（含 `RECEIVER_WORKSPACE_CHANNEL`）与 `createReceiverInboxNotifier`。
- `command-executor.mjs`：`CommandExecutor`（`execute` / `executeAdmin` / `executeGlobal` / `executeSystem`）严格复刻 C# 执行顺序：参数与幂等键校验 → `authenticator.revalidate` → 项目白名单/归档/私聊校验 → 操作权限预检 → `request_hash` 计算 → `WorkerStorageRuntime.withWrite`（`BEGIN IMMEDIATE` + OS 实例锁/`AbortSignal` 防护）→ `SAVEPOINT hh_cmd_pre_replay` + 围栏与 `authorize` → 幂等键作用域命中检查（匹配则回滚至 savepoint 后原样重放；`request_hash` 不同抛 `409 IDEMPOTENCY_CONFLICT`）→ 执行业务 handler、`storageTransform`、事件与 `commands` 落盘 → 提交成功后才唤醒订阅者。

## 当前已覆盖与未覆盖边界

- **已覆盖**：凭据认证与每次重验（含 60s `last_seen_at` 写锁节流与 `STORAGE_BUSY` 吞吐保护）、`CommandValidation.IdempotencyKey`、项目隔离（未知/归档/私聊限制及任务对话父群围栏）、降级权限拦截防重放、`CanonicalJson.HashRequest`（含 key 序、HTML 转义与 `RawJsonNumber`）、`(principal_id, idempotency_key)` 作用域隔离、`IDEMPOTENCY_CONFLICT`、宽容重放跨版本字段演进、`storageTransform` 密钥脱敏、`events`/`inbox` 与 `entity_kind`/`entity_id` 同事务落盘、前置失败/业务异常/并发抢占/持锁丢失/`AbortSignal` 取消全量回滚且提交前不唤醒订阅者、系统扫尾 `executeSystem`（写事件不写 `commands` 行）。
- **未覆盖（留待后续 Http/业务工作包）**：HTTP 传输过滤层（`ConnectorAuthenticationFilter`、`POST /api/v1/projects/{id}/commands` 64 MiB 限流、本地化文言 `ServerText`）、各具体业务域完整 handler 实现（`messages.send` / `interactions.*` / `receivers.*` / `session_tasks.*`）、分支会话全部激活细节及 `ReceiverTurnControls` / `NativeInteractionBindings` 专有状态表围栏。

## 独立验证命令

```bash
cd Hub/server-node
npm run check
node --test "test/commands/*.test.mjs"
npm test
```
