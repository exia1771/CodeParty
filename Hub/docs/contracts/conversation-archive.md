# 删除群聊、隐藏会话与置顶契约（CA-C1）

- 状态：定稿（2026-10-24）。
- 范围：桌面用户归档 / 恢复群、从“会话”列表隐藏入口、置顶入口；删除好友时连带归档私聊；归档后各入口的可见性。
- 非目标：硬删除与级联清理、Connector 自己归档或隐藏、多用户的个人列表偏好。

## 1. 字段

`projects` 增加三个可空时间（迁移 `AddProjectArchiveAndPin`，旧行全为 null）；`ProjectView` 同名带出：

| 字段 | 含义 | 改版本 |
| --- | --- | --- |
| `archived_at` | 群被删除（归档）的时间；null 为正常 | 归档 / 恢复各 +1 |
| `pinned_at` | 桌面“会话”列表置顶时间；null 为未置顶 | 否 |
| `hidden_at` | 桌面从“会话”列表移走入口的时间；null 为显示 | 否 |

三者都是可缺省字段，旧客户端读到 null 行为不变。

## 2. 桌面管理方法（`IAdminService`，不映射 HTTP / MCP，支持幂等键）

| 方法 | 规则 | 错误 |
| --- | --- | --- |
| `ArchiveProjectAsync(project_id, { expected_version })` | 群与私聊都可；写 `archived_at`，把该群仍开着的接收报告标为停止；不改 `pinned_at` / `hidden_at` | 版本旧 → `VERSION_CONFLICT`；有活跃 Run（accepted / running / cancel_requested / unknown）→ 409 `ACTIVE_RUN_EXISTS`；已归档的新请求 → 404（同键重放返回原结果） |
| `RestoreProjectAsync(project_id)` | 清 `archived_at`；未归档时幂等成功、不改版本 | 已删除好友的私聊 → `VALIDATION_ERROR`（`project_id`） |
| `SetProjectPinnedAsync(project_id, { pinned })` | 置顶写当前时间（已置顶保留原时间）并清 `hidden_at`；取消置顶清 `pinned_at` | 已归档 → 404 |
| `SetProjectHiddenAsync(project_id, { hidden })` | 隐藏写当前时间（再次隐藏前移）并清 `pinned_at`；取消隐藏清 `hidden_at`。不动消息、成员、访问，Connector 照常读写 | 已归档 → 404 |
| `GetArchivedProjectsAsync(team_id)` | 该团队已归档的群与私聊，`archived_at` 新的在前 | 未知团队 → 404 |

- `OpenDirectConversationAsync` 遇到已归档的私聊时恢复它（历史保留，一好友一私聊的唯一索引不变），并清 `hidden_at`。
- `UpdateAgentAsync(archived = true)`（删除好友）在同一事务里归档该好友的私聊；不撤销接入端，Token 由“好友已归档”检查返回 401 `TOKEN_REVOKED`。恢复好友不会自动恢复私聊，再打开私聊时恢复。
- “会话”列表是否显示由客户端判断：`hidden_at` 为 null，或该会话最近一条消息晚于 `hidden_at`。服务端不在新消息时清 `hidden_at`。

## 3. 归档后的可见性

- 普通查询（`GetProjectsAsync`，桌面与 Connector）不返回已归档项目；对它的读、写、snapshot、事件流一律 404 `NOT_FOUND`，与无权访问一致，不泄露存在。唯一例外是上表的恢复与已归档列表。
- Connector 的 allowlist 行保留，认证时从有效范围中去掉已归档项目；恢复后无需重新授权。`receivers.report` 对已归档项目返回 404。
- SSE 端点在检查访问前已发出 200 响应头（对未知项目也是如此）：已归档项目的流不返回任何事件并结束。
- 群成员读取仍返回已删除好友，带 `archived = true`；客户端按此过滤（成员列表、提及候选）。

## 4. 事件

写入项目自己的事件流，无 inbox 收件人：

| 事件 | 载荷 |
| --- | --- |
| `project.archived` | `project_id`、`archived_at`、`version` |
| `project.restored` | `project_id`、`version` |

置顶与隐藏是桌面列表偏好，不产生事件。
