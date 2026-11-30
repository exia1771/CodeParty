# Hub Server Node.js S2.4 Command Execution & Idempotency Pipeline

本目录按 C# `HarnessHub.Application.Commands`（`CommandExecutor.cs`、`CommandContext.cs`、`ActionOutputs.cs`）、`ConnectorAuthenticator.cs`、`CommandValidation.cs` 与既有 64 表 SQLite 迁移模型，实现 S2.4 的事务命令执行与幂等持久化底座，直接对接 `WorkerStorageRuntime`（或 `SqliteSessionManager`）。

> 本工作包聚焦于命令执行、认证重验与事务幂等内核，**暂不挂载 HTTP 路由、业务服务 handler、桌面 RPC 或修改迁移/租户模块**。

## 模块结构

- `operations.mjs`：`COMMAND_OPERATIONS`、`OPERATION_PERMISSIONS`、`ARCHIVE_OPERATIONS`、`DIRECT_CONVERSATION_OPERATIONS`、外层公开退役工作流校验 `requireSupportedCommandOperation` / `requireSupportedPublicCommandRequest`（对外部请求中的退役前缀及 `task_acceptance` 返回 `422 UNSUPPORTED_CAPABILITY`，同时区分 `CommandExecutor` 内核对历史/内部命令与表字段的兼容支持）、`validateIdempotencyKey`（1..128 可见 ASCII）、`parseActionOutputIndex`（1..50 无前导零）、`describeActionOutput`（`entity_kind`/`entity_id`）及控制面唤醒判定 `shouldWakeReceiverWorkspaceChannel`。
- `principal.mjs`：`createExecutionPrincipal` / `createAdminPrincipal` / `createReceiverCredentialPrincipal`、`AsyncLocalStorage` 并发安全的 `createPrincipalAccessor`，以及基于既有 `access_tokens` / `connectors` / `agents` / `projects` / `project_members` 表的 `ConnectorAuthenticator`（Bearer 校验、60 秒节流 advisory `last_seen_at` 刷新与 `STORAGE_BUSY` 吞吐保护、每次命令执行前 `revalidate()` 防撤销/降级重放与归档/任务群隔离过滤）。
- `idempotency.mjs`：`normalizeDtoPayload`（补齐 omitted `null`/默认字段，对齐 `.NET DefaultIgnoreCondition.Never`）、`computeCommandRequestHash`（基于 `CanonicalJson.HashRequest` 与 `RawJsonNumber`）、`parseStoredCommandReplay`（严格校验外层 `command_id` / `request_id` / `data` / `event_cursor` 与整数安全精度，绝不将非法或超精度整数静默降为 `0`；对 `data` 支持缺省新字段兼容默认值、跳过已移除多余字段并拒绝格式错误字段）与 `commands` 表查询/写入原语（按 `(principal_id, idempotency_key)` 唯一索引作用域去重）。
- `command-context.mjs`：`CommandContext` 事务上下文，收集并刷新 `events`（`RETURNING seq`）、去重写入 `inbox`、解析参与路由唤醒目标 `inboxWakes`，并暴露 `assertWritable` / `emit` / `emitFor` / `notifyAmbient` / `deliverInBranch` / 权限辅助方法。
- `notifiers.mjs`：对照 C# 有界通道隔离语义实现的提交后唤醒通道 `createEventNotifier`（每订阅者独立有界缓冲 `capacity=256`、`DropOldest` 与 `RECEIVER_WORKSPACE_CHANNEL`）和 `createReceiverInboxNotifier`（同 `(connectorId, projectId)` 去重、容量边界 `256`、`drain()`）；单个订阅者回调异常严格隔离，绝不中断同通道其他订阅者或使已提交命令报错。
- `command-executor.mjs`：`CommandExecutor`（`execute` / `executePublic` / `executeAdmin` / `executeGlobal` / `executeSystem`），默认绑定 `ConnectorAuthenticator` 并强制所有非管理员身份在重放与执行前完成数据库复核；明确内部/历史执行路径与 `enforcePublicRetirement`（或 `executePublic`）外层退役拦截契约；按 C# 顺序校验、加 `BEGIN IMMEDIATE` 与 `SAVEPOINT hh_cmd_pre_replay`，校验 `storageTransform` 产物的可重放性后再写入 `commands`（非法转换自动回滚），且提交后独立安全地发送订阅唤醒。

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
