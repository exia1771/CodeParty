# 会话任务：当前任务与任务历史（session_tasks，2026-11-05）


DTO：`shared/HarnessHub.Contracts/Sessions/SessionTaskDtos.cs`；Harness 写入 `ICommandService.SetSessionTaskAsync`（HTTP 命令 `session_tasks.set`、MCP 工具 `session_tasks_set`）；桌面读取 `IAdminService.GetSessionTasksAsync`。业务版本 1.0。

## 1. 目的与边界

- **会话任务**是一个会话（群 / 私聊 × 好友 × 会话分支）里 Harness 正在做的“一件事”：有标题、状态、可选摘要与范围。它下面挂 Harness 自己的计划步骤（[receiver-work](receiver-work.md) 的 `plan` / `steps`）。
- 一个会话里同一时间最多一个**当前任务**（`status = active`）。新任务开始时旧任务结束并进入本会话的**任务历史**。
- 来源两种，界面必须区分：
  - `declared`：Harness 经 `session_tasks.set` 自己声明 / 切换 / 结束。
  - `inferred`：Harness 没有声明时，Hub 从接收端工作快照的计划变化推断（§3）。只是观察结果，界面标“推断”，不得表述为 Harness 声明。
- 不是委托时代的 Task / Run：不产生 Run、Token、费用、事件、收件箱条目，不授予权限，不改变消息或会话状态。
- 本期只给桌面读取。Harness 只能看到自己那次命令的返回值；跨会话可见（会话看板）是后续分期，届时另行定义哪些字段可以给 Harness 读。
- 标题、摘要、范围是 Harness 写的文本：不进日志、错误响应（只说哪条规则不满足）和测试快照。计划快照沿用 receiver-work 的脱敏结果，且**从不保存思考文本**。

## 2. 协商

- Hub：`meta.entries.session_tasks = true` 表示本节命令与 §3 推断已启用。
- 旧 Hub 没有该开关时 Harness 不应调用：HTTP 得到 422 `VALIDATION_ERROR`（操作不可用），MCP 没有该工具。
- 接收端无需改动：推断只依赖已有的 `receiver-work/sync`。

## 3. Harness 声明：`session_tasks.set`

HTTP `POST /api/v1/projects/{projectId}/commands`，`operation = "session_tasks.set"`，需要 `Idempotency-Key`；MCP 工具 `session_tasks_set`（`project_id`、`idempotency_key`、`payload`）。群与私聊都可用。

| 字段 | 规则 |
| --- | --- |
| `status` | `active`（默认）/ `completed` / `abandoned` |
| `title` | 1–300 字符，去首尾空白后非空，不含控制字符（不允许换行）。`active` 必填；结束时可省略，表示结束当前任务 |
| `summary` | 可选，≤ 500 字符，允许 `\n` `\t` |
| `scope` | 可选，≤ 20 项，每项 1–256 字符、无控制字符、不重复（模块名或路径；后续分期用于提示重复工作，本期只保存） |

调用者：已认证的 Connector 成员（`agent_id` 存在），必须是该成员当前选定的接入端（`participation_connector_id`）；否则 403 `FORBIDDEN`。桌面管理员不能声明（403）。目标会话 = 该成员当前会话所在分支（`session_branch_id ?? active_branch_id`）。

语义：

- `active`：
  - 当前任务存在且标题相同（去首尾空白后按序数比较）→ 不新开任务，只更新提供了的 `summary` / `scope`；推断任务被 Harness 认领后改为 `declared`。
  - 否则当前任务以 `replaced` 结束，新开一个 `declared` 任务，`started_at = now`。
- `completed` / `abandoned`：
  - 当前任务存在 → 以该状态结束；给了 `title` 时同时改名。
  - 没有当前任务且给了 `title` → 记一条已结束的任务（`started_at = ended_at = now`）。
  - 没有当前任务也没给 `title` → 422 `INVALID_TRANSITION`。

返回 `SessionTaskSetResult`：`task_id`、`title`、`status`、`origin`、`replaced_task_id`（本次被替换结束的任务，可空）。重放同一幂等键返回原结果。

## 4. Hub 推断（`receiver-work/sync` 被接受时）

在同一事务内、按快照所属分支执行（受理规则不变：身份 / 租约 / 代次 / revision 围栏先过）：

1. **原生会话被替换**：当前任务的 `session_key` 非空且与本次不同 → 当前任务以 `interrupted` 结束。
2. **声明任务**：当前任务是 `declared` → 只把本次计划快照挂到它上面（空计划不覆盖），从不因计划变化结束。
3. **推断任务**：
   - 本次计划为空 → 不变。
   - 没有当前任务 → 新开 `inferred` 任务，标题 = 第一个 `in_progress` 条目的文本，没有则第一个条目（截到 300 字符，换行折成空格）。
   - 当前推断任务的计划被**整张替换**（本次计划非空，且与任务最后一份计划没有任何相同文本的条目）→ 旧任务结束（最后一份计划全部 `completed` 记 `completed`，否则 `replaced`），按上一条新开推断任务。
   - 否则更新当前任务的计划快照。
4. 当前任务的 `session_key` 为空时（先声明、后有快照）补上本次的 `session_key`。

计划快照 = `plan` 全部条目 + `steps`（每步只保留最新 20 条，丢弃思考文本，`items_truncated` 如实置位），用于历史回看。

Hub 侧“重置会话”（receiver-work §5 删除工作快照）时当前任务以 `interrupted` 结束，历史保留。

## 5. 存储

- 表 `session_tasks`，每行一个任务：`project_id`、`agent_id`、`membership_id`、`branch_id`、`task_id`（UUID）、`session_key`（可空串）、`origin`、`status`、`title`、`summary`、`scope_json`、`plan_json`、`started_at`、`ended_at`、`updated_at`。
- 每个 (project, membership, branch) 至多一行 `status = active`（过滤唯一索引）。
- 每个 (project, membership, branch) 最多保留 100 条，超出时先删结束时间最早的已结束任务。
- 成员移出时级联删除；项目归档保留；会话分支删除时保留（分支不可读即不可见）。

## 6. 桌面读取

`IAdminService.GetSessionTasksAsync(projectId, branchId)`：仅桌面；`branchId = null` 为活动分支；分支不存在或已删除 404。返回 `SessionTaskListView`，每项 `SessionTaskView`：

- 好友（`agent_id` / `agent_name` 取当前好友名）、`membership_id`、`branch_id`、`task_id`、`title`、`origin`、`status`、`summary`、`scope`、`started_at`、`ended_at`、`updated_at`。
- `steps_total` / `steps_completed`：来自任务最后一份计划；没有计划时都是 null（界面不显示 0/0）。
- `plan` / `steps`：回看用的计划快照。
- `previous_session`：任务的 `session_key` 非空，且与该路由在该分支当前工作快照的 `session_key` 不同（或该快照已不存在）→ true，界面标“上一个原生会话”。
- 排序：当前任务在前，其余按 `started_at` 倒序。

## 7. 验证

服务端：声明 / 同名更新 / 替换 / 结束 / 无当前任务时的结束与 422；非选定接入端与管理员 403；字段限额与控制字符；幂等重放；私聊可用；推断开新任务、同计划更新、整张替换按全部完成与否记 completed / replaced、空计划不变、声明任务不被计划结束；新 session_key 与重置会话记 interrupted；100 条裁剪；思考文本不入库；MCP 工具面与 HTTP 映射；不写事件、HTTP / MCP 读取不可见。WPF：当前任务标题与来源、开始时间、无任务空态、历史列表（结果、N/M 步、上一个原生会话）、历史详情只读计划、长列表虚拟化、深色 / 高对比度 / 减少动态效果 / 窄窗。
