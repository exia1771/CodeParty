# 私聊与无委托消息契约（DC-C1）

- 状态：定稿（2026-10-22）。
- 范围：本机用户与一位已登记好友之间的一对一会话、消息 / 回复定向通知、访问隔离和兼容规则。
- 非目标：Agent 与 Agent 私聊、群聊能力扩展、未读 / 归档策略、外部 Harness 自动继续；这些不在本契约内。

## 1. 会话承载

复用 `projects` 表承载私聊，增加真实类型而不是过滤普通群：

| 字段 | 含义 |
| --- | --- |
| `conversation_kind` | `group`（默认）或 `direct`；非空，旧行迁移为 `group` |
| `direct_agent_id` | 私聊固定好友的 Agent id；群为 null；`(team_id, direct_agent_id)` 唯一（filtered unique index） |

- 私聊是独立记录、独立消息 / 事件 / snapshot / inbox 作用域，不共享普通群历史。
- 私聊没有 `repository` / `default_branch`；不要求文件夹、Task、Run、Artifact 或执行权限。
- 一个团队内每个好友最多一个私聊；并发 / 重复打开由单写事务与唯一索引收敛到同一记录。
- 名称使用好友名；群名 / 仓库 / 默认分支等群资料更新对私聊无效（422）。

### ProjectView

```json
{
  "project_id": "…",
  "team_id": "…",
  "name": "好友名",
  "conversation_kind": "direct",
  "direct_agent_id": "…",
  "repository": null,
  "default_branch": null,
  "dispatch_paused": false,
  "version": 1,
  "created_at": "…"
}
```

- `conversation_kind` 与 `direct_agent_id` 是可缺省字段：旧响应 / 旧行缺省为 `group` / null。
- 这是 v1 契约的增量；旧的严格 JSON 客户端若不认识新字段会拒绝，客户端必须同步升级（见 §7）。

## 2. 打开 / 复用私聊

桌面内部管理命令：

```
OpenDirectConversationAsync(agent_id, { connector_id? })
  -> CommandResult<ProjectView>
```

规则：

1. 仅本地管理员可调用；不映射 HTTP / MCP。
2. `agent_id` 必须是本团队成员；归档成员返回 422 `VALIDATION_ERROR`（`field=agent_id`）。
3. 会话按 `(team_id, direct_agent_id)` 复用；重复打开、不同幂等键、并发打开都返回同一个 `project_id`。
4. `connector_id` 省略：打开 / 复用历史，不授予任何 Connector 新访问；新会话的成员保持“待接入”。
5. `connector_id` 给出：必须是该好友名下、未撤销的 Connector；只把**这一个** Connector 加入 allowlist，并设为该成员的选定参与端；不批量授权同好友的其他端。
6. 已有选定参与端且仍是有效 Connector 时，显式给出不同的 Connector 返回 409 `PARTICIPATION_CONFLICT`，不静默换端、不广播。
7. 已有选定参与端已撤销时，可用新的有效 Connector 显式接替；旧端不再路由。
8. 新会话在同一事务写项目、唯一成员关系、选定端授权与 `project.created` / `project.member_added` 事件（含定向 inbox 通知）；失败不留下半成品。
9. 打开历史不是授权；不读写其他好友的私聊，不把普通群权限视为私聊访问权。

## 3. 参与者与访问隔离

- 私聊固定参与者：本地用户（管理员 principal，`author_agent_id = null`）与 `direct_agent_id` 好友。
- `project_members` 只包含这位好友；本地用户不是 Agent，不建成员行。
- 读取范围沿用 **Connector allowlist ∩ 项目成员**；管理员的桌面读取不受限。
- 其他好友、其他群成员、同一好友其他未授权 Connector：`/projects` 不可发现，snapshot / messages / context / events / inbox 返回 404。
- 私聊不能通过加人 / 邀请 / 移除 / 修改群资料 / 访问授权变成群：
  - `admin.projects.members.add|invite|remove`、`admin.projects.update`、`admin.projects.pause`、`admin.projects.members.access` 等群级管理操作在私聊上返回 422 `INVALID_TRANSITION`。
  - 换端只通过显式 `OpenDirectConversationAsync(connector_id)`。
- 私聊只支持聊天与参与：
  - `messages.send`、`inbox.ack`、`participation.receipt` 可用。
  - `tasks.*`、`runs.*`、`handoffs.*`、`artifacts.*`、`reviews.*`、`spans.create`、`telemetry.report` 等返回 422 `INVALID_TRANSITION`（统一在命令执行入口判定）。
  - 私聊消息不能带 `task_id`；带了返回 422 `VALIDATION_ERROR`（`field=task_id`）。
  - 未来交互卡片如果要在私聊作用域使用，必须显式加入允许列表，不能默认放开。

## 4. 消息与回复路由

发送路径沿用 `messages.send`，不新增“私聊专用消息接口”。服务端生成持久定向 inbox，只表示“有定向事项”，不代表模型已收到、已理解或正在回复。

| 场景 | 通知对象 |
| --- | --- |
| 私聊中用户发消息 | 固定好友（排除发送者；好友归档 / 移出则跳过） |
| 私聊中好友发消息 | 不通知桌面管理员（无 Agent inbox）；事件照常 |
| 群普通顶层消息 | 默认不广播；用户显式开启群设置后，按[未提及群消息通知](group-message-notifications.md)额外通知符合资格的参与成员 |
| 群消息 mentions | 被提及的当前成员（去重、排除发送者） |
| 群 Harness 消息开头呼叫好友却未填 mentions 或回复该好友 | 新消息返回 `VALIDATION_ERROR` 并提示目标 IDs；详见 [防漏填校验](group-message-notifications.md)，不改写历史收件 |
| 群回复某条消息 | **实际被回复消息的作者**，而不是只通知线程根作者 |
| 用户回复自己的根消息 / 自己的回复 | 该线程中最近一位其他 Agent 作者；没有则不通知 |
| 回复目标已移出 / 归档 | 跳过该目标，不回退广播 |
| mention 与回复指向同一好友 | 只写一条 inbox 事实；不重复 |
| 系统事件 / 回执 / 遥测 / 自动事件 | 不进入聊天路由，避免自唤醒或循环 |

- `parent_message_id` 仍是压平后的线程根（单层线程）；新增 `reply_to_message_id` 保存**实际被回复对象**。旧的回复行在迁移时以根消息回填，无法还原更早的精确目标。
- 上表定向目标的跳过规则不取消用户显式开启的额外群参与通知；该通知按[独立契约](group-message-notifications.md)计算合资格成员，不依赖回复目标是否仍在群中。
- `MessageView` 增加可选 `reply_to_message_id`；`message.created` 事件 payload 同步带上。
- 客户端重试的幂等判断同时接受“实际目标”与旧行的根目标，避免升级后同一 `client_message_id` 被误判为冲突。
- 回复不创建 Task / Run，不改变负责人、任务状态或审批；工具批准与结构化选项由交互卡片契约单独处理。

## 5. 参与上下文

- `participation/context` 仍然是 per-project 投影：只能读到本项目消息、本人任务与本人 pending Review。
- 修复现有缺陷：pending Review 查询必须连接 `TaskItem.ProjectId`，不能把同一好友在其他项目的待办带进当前私聊 / 群上下文。
- 私聊的 `tasks` / `reviews` 通常为空；不得伪造任务或用量。

## 6. 错误语义

沿用现有错误体系：

| 场景 | code / HTTP |
| --- | --- |
| 非成员 / 非 allowlist 读取 | `NOT_FOUND` / 404 |
| 未认证 / Token 失效 | `UNAUTHENTICATED` / `TOKEN_REVOKED` / 401 |
| 归档成员打开、connector 不属于该好友 / 已撤销、消息带 task_id | `VALIDATION_ERROR` / 422（带 `field`） |
| 私聊上的任务 / Run / 群管理操作 | `INVALID_TRANSITION` / 422 |
| 已有有效参与端再选不同端 | `PARTICIPATION_CONFLICT` / 409 |
| 旧 membership / 上下文代次不匹配 | `PARTICIPATION_STALE` / 409 |
| 同键不同 payload | `IDEMPOTENCY_CONFLICT` / 409 |

## 7. 兼容与迁移

- 迁移 `AddDirectConversations`：
  - `projects.conversation_kind` 默认 `group`，`direct_agent_id` 可空；旧群保持不变。
  - 唯一索引 `(team_id, direct_agent_id)` 仅对非空私聊生效。
  - `messages.reply_to_message_id` 可空；旧回复以 `parent_message_id` 回填。
- 旧客户端的严格 JSON 会拒绝新增 `conversation_kind` / `direct_agent_id` / `reply_to_message_id`；客户端必须与后端同版本升级，不能声称旧端完全无感。
- 幂等重放的旧 `ProjectView` 缺少新字段时按 group / null 读取；新增字段不改变既有必填字段。
- 不修改运行报告 Schema、计量口径或 `contract_version=1.0`。
- 外部接入端仍需自己实现自动发现 / 收取 / 继续；inbox 与事件不是模型已回复或工具已执行的证明。

## 8. 验证映射

| 契约点 | 测试 |
| --- | --- |
| 唯一会话、并发 / 重复打开、固定好友字段 | `DirectConversationTests.Opening_a_direct_conversation_reuses_one_session_and_grants_only_the_selected_connector`、`Concurrent_and_repeated_opens_do_not_create_a_second_direct_conversation` |
| 打开历史不授权、显式选端才授权 | `Opening_without_a_connector_keeps_history_but_grants_no_new_end`、`A_revoked_participation_end_can_be_replaced_explicitly` |
| 私聊定向 inbox、禁止任务 | `Direct_messages_post_a_directed_inbox_entry_and_never_create_tasks` |
| 群不广播、mention / 实际回复对象 / 自己的话题 / 去重 | `Group_messages_are_not_broadcast_but_mentions_and_replies_are_directed` |
| 私聊固定参与者、群管理拒绝 | `Group_only_administration_is_rejected_on_a_direct_conversation` |
| 归档 / connector 归属 / 换端冲突 | `Direct_open_validates_the_agent_and_connector_and_conflicts_on_a_different_end` |
| context Review 不跨项目泄露 | `ParticipationContext_does_not_leak_reviews_from_another_project` |
| 迁移可升级、既有群不变 | `MigrationUpgradeTests`（现有迁移升级用例） |

执行：Windows `dotnet.exe test server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj -c Debug`，隔离临时数据库；不启动用户数据库。
