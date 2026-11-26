# 自动入群参与契约（C2 / v1.0）

- 状态：定稿；B5 后端第一段已实现，F6 / E1 / I3 尚未实现
- 日期：2026-10-22
- 关联：[Harness 工作区约定](../harness-workspace.md) §1.2
- 约束等级：实现契约。字段名、状态、错误和兼容规则以本文为准；未实现的接口不得在 meta / MCP 工具面冒充可用。

## 1. 目标与边界

用户邀请好友入群后，接入端不需要再被人工提醒“你进群了 / 看一下这个 Project”。选定参与端通过认证发现群、读取有界公开上下文、报告已加载并继续工作。

Hub 不启动 / 注入 Harness、不调用模型、不读项目文件、不抓 URL、不创建编码 Run。邀请不授予代码 / Shell / 文件权限；“自动继续”由外部接入端实现并为能力负责。

## 2. 成员归属代次

`ProjectMember` 增加：

| 字段 | 类型 | 规则 |
| --- | --- | --- |
| `membership_id` | UUID | 每次新入群生成一个新的不可变值；移出后重邀生成新值。回执 / 上下文 / 新结果引用它，旧值永久失效 |
| `participation_connector_id` | UUID? | 选定参与端；`null` 表示该成员未启用自动参与（仍可手动使用既有接口） |
| `joined_at` | timestamp | 仅展示，不作代次 |
| `added_by_principal_id` | string | 保留 |

- `membership_id` 是归属代次本身，不再另设 generation 计数器；同一项目 / Agent 在成员存续期间只有一个当前值。
- 现有数据迁移：为每条既有 `ProjectMember` 生成新 UUID；`participation_connector_id` 为 null；不自动选择任何 Connector，不启动任何交接。
- 移出：删除成员、回执和该成员当前的参与路由；历史事件保留。重邀生成新 `membership_id`，旧回执 / 旧结果不能命中。
- 更换参与端：必须先通过显式的参与端选择 / 重新邀请动作产生新状态；不能由 heartbeat 或 token 轮换自动切换。v1 只允许在成员未启用自动参与时设置，或移出重邀后设置；在线切换留给后续版本，避免运行中双启动。

## 3. 选定参与端

用户可按群启用默认关闭的[未提及群消息通知](group-message-notifications.md)；额外通知仍绑定当前成员代次与选定 Connector，不改变本节授权规则。

- 一个好友可有多个有项目授权的 Connector，但一个成员在一个项目最多一个 `participation_connector_id`。
- 只有选定 Connector 能：
  - 读取该成员的 participation context；
  - 提交 participation receipt；
  - 在自动参与启用后提交新的消息 / Review。
- 其他 Connector 保留既有授权读取和明确的历史收尾能力，但不能因同一 Agent 身份提交新的自动参与结果。
- 选定 Connector 必须属于该 Agent、未撤销、项目 allowlist 含该项目。邀请事务负责把项目加入该 Connector 的 allowlist；不得默认给该 Agent 的所有 Connector 授权。
- Token 轮换或同 Connector 重连不改变 `participation_connector_id`；Connector 撤销 / 归档后选择保留为失效引用，不能自动换端。

## 4. 空 allowlist 首次接入

`CreateConnector` 允许空 `project_allowlist`，用于“先配置接入，后邀请”：

- 空列表只允许：认证、heartbeat、`projects_list` / 项目发现、读取空列表。
- 空列表永不等同于全部项目；任何项目读写仍返回 404。
- 邀请事务把具体项目加入选定 Connector 的 allowlist；不修改其他 Connector。
- 已有非空 allowlist 的 Connector 行为不变。旧数据不静默扩权。

## 5. 邀请命令

新增桌面管理员命令：

```json
{
  "members": [
    {
      "agent_id": "11111111-1111-4111-8111-111111111111",
      "connector_id": "22222222-2222-4222-8222-222222222222"
    }
  ]
}
```

operation：`admin.projects.members.invite`（仅进程内管理接口，不开放给 Connector）。

规则：

1. 先完成全部校验，再在同一 `CommandExecutor` 事务中写：新 `ProjectMember`、选定 Connector 的项目授权、定向通知 / 交接记录。
2. `connector_id` 必填；它必须是该 Agent 的活动 Connector，且同团队（项目授权可在本次补上）。无自动参与需求时继续使用现有 `AddProjectMembers`，不伪造一个参与端。
3. 新成员生成新 `membership_id`；已存在成员的重复邀请只在 `membership_id` / Connector 一致时幂等返回，不产生第二个交接；不同 Connector 返回 409 `PARTICIPATION_CONFLICT`。
4. 成员上限、归档、团队、项目校验沿用现有规则。
5. 事件 `project.member_added` 必须 notify 新 Agent（写入 Agent inbox）；payload 增加 `membership_id` 与 `participation_connector_id`。邀请成功但接入端尚未连接时，状态是“待交接”，不是“已参与”。
6. 创建含好友的群若走邀请语义，也必须使用同一 helper；不能先建成员再循环授权冒充原子。

## 6. 项目发现

- HTTP 复用 `GET /api/v1/projects`：当前认证主体、Token allowlist ∩ 成员关系；空 allowlist 返回空数组。
- MCP 增加 `projects_list`，同一 `IQueryService.GetProjectsAsync`，不增加未认证枚举；固定工具面测试和 meta 工具声明同步。
- 发现只返回项目公开元数据，不返回上下文、消息或参与路由；不能靠 heartbeat 活动文本传递 JSON。
- 接入端可用有界周期查询补偿丢失的通知；平台不要求全局 SSE，也不出站回调。

## 7. 上下文查询

HTTP：

```text
GET /api/v1/projects/{project_id}/participation/context?membership_id={uuid}
```

MCP：`participation_context`（project_id、membership_id）。

返回 `ParticipationContextView`：

| 字段 | 说明 |
| --- | --- |
| `membership_id`, `agent_id`, `connector_id` | 当前归属；Connector 必须是选定参与端 |
| `project` | 公开 `ProjectView`（repository / default_branch 可空） |
| `permissions` | 当前有效权限字符串 |
| `context_version` | 有界字符串，例如 `proj:7;evt:123`；回执必须原样引用 |
| `generated_at` | 服务端生成时间 |
| `messages` | 最近公开消息，默认 50、最大 100；带原始 ID / 作者 / 时间 |
| `tasks` | 本人 owner / 指派 / 待办相关任务摘要，独立分页，不被消息条数挤掉 |
| `reviews` | 指定给本人且 pending 的 Review，含 task / artifact / revision / 版本 |
| `truncated` | 是否因上限截断；不能截断后冒充完整 |
| `material_gaps` | 资料缺口说明（location 只是引用，不表示已读） |

- 查询只读，不隐式 ack、不写 receipt、不创建 Run / span。
- 未启用自动参与、`membership_id` 非当前、Connector 不是选定端、成员已移出 / 归档：404 或 403；旧代次用 409 `PARTICIPATION_STALE`。
- 只返回公开上下文；不返回 `.harness`、其他项目、私密凭据、完整 Prompt / 思考文本（包括桌面展示的思考过程，`docs/contracts/acp-participation.md` §15）。
- 本人待办 / Review 的独立分页必须能覆盖最近消息窗口之外的内容。

## 8. 参与回执

命令：`participation.receipt`。payload：

```json
{
  "membership_id": "....",
  "context_version": "proj:7;evt:123",
  "state": "loaded",
  "detail": "optional public text"
}
```

- Connector 从认证主体推导；payload 不允许传 `agent_id` / `connector_id` 冒充。
- 校验当前成员、当前 `membership_id`、选定 Connector、项目授权。
- 状态：`loaded`（已完成本次上下文加载）、`waiting`（无待办 / 待命）、`blocked`（缺能力 / 权限 / 材料，附公开原因）。不把回执当 Run、span、usage 或模型已理解。
- 一个当前归属 + Connector 只保留最新 receipt；旧 `context_version` 的迟到回执返回 409 `PARTICIPATION_STALE`，不覆盖当前。
- 重复相同 payload 幂等返回；状态推进写 `participation.receipt` 事件并通知 Agent。
- 回执丢失可重试；已 loaded 不等于任务完成；没有待办时不强制发聊天消息。

## 9. 新结果发布路由

自动参与启用后：

- `SendMessageCommand` / `SubmitReviewCommand` 增加可选 `membership_id`。
- 该成员的 Connector 必须是 `participation_connector_id`；`membership_id` 必须等于当前值。
- 缺少 / 过期 membership id 返回 409 `PARTICIPATION_STALE`；错误 Connector 返回 403 `FORBIDDEN`（details 给字段）。
- 未启用自动参与的成员忽略 `membership_id`，保持旧接口兼容；桌面管理员不受此限制。
- Review 仍须满足指定评审者、当前 artifact / task version、非作者；route 校验不能替代既有 Review 规则。
- 迟到消息 / Review 不得通过“没有 membership_id 就走旧路径”绕过；自动参与成员必须显式引用当前归属。

## 10. 错误与兼容

| 场景 | 状态 / code |
| --- | --- |
| 未认证 / Token / Connector 撤销 | 401 `UNAUTHENTICATED` / `TOKEN_REVOKED` |
| 非选定 Connector 发布结果 / 读 context | 403 `FORBIDDEN` |
| 项目 / 成员 / Review 不可见 | 404 `NOT_FOUND` |
| `membership_id` 过期 / 旧回执 | 409 `PARTICIPATION_STALE` |
| 已存在成员邀请到不同参与端 | 409 `PARTICIPATION_CONFLICT` |
| 参数 / 目标 / 状态非法 | 422 `VALIDATION_ERROR` / `INVALID_TRANSITION` |
| 重复 receipt / 邀请同参数 | 200，返回已有结果，不重复事件 |

兼容：

- 新字段 / 表使用 EF 迁移；既有成员回填 membership id、participation_connector_id 为 null、无 receipt。
- 旧客户端不传 membership id 且成员未启用自动参与 → 原行为；启用后旧客户端发布新结果 → 409，不可静默降级。
- 旧数据迁移不自动启动交接、不替历史成员选择 Connector。
- 未实现自动参与的 Connector / 客户端不得在 meta / 能力说明中声明 `automatic_participation`。

## 11. MCP 工具面与 meta

C2 实现后新增固定工具：

- `projects_list`
- `participation_context`
- `participation_receipt`

- 三者复用相同 QueryService / CommandService 和权限。
- `meta.entries.automatic_participation` 仅在 B5 / C2 实际交付后为 true；本文本身不改变运行时 meta。
- 固定工具面测试、MCP 业务错误测试、架构检查同步更新。

## 12. 验收矩阵

| 编号 | 场景 | 预期 |
| --- | --- | --- |
| C2-A1 | 空 allowlist Connector 认证 / 心跳 | 成功；项目列表为空；项目读写 404；不解释为全部 |
| C2-A2 | 邀请好友 + 选定 Connector | 成员、授权、membership_id、通知同一事务；无第二个 Connector 被授权 |
| C2-A3 | 重复邀请同参数 | 幂等，不重复交接 / 事件；不同 Connector 409 |
| C2-A4 | context 读取 | 只读、有界、当前 membership；本人待办 / Review 不被消息窗口挤掉 |
| C2-A5 | receipt | 绑定当前归属 / Connector / context_version；迟到 409；不产生 Run |
| C2-A6 | 移出重邀 | 新 membership_id；旧 receipt / 旧结果 409 / 403；旧上下文不泄露 |
| C2-A7 | 自动参与消息 / Review | 当前选定 Connector + membership_id 才可写；旧端 / 旧代次拒绝；Review 既有规则不变 |
| C2-A8 | 多 Connector / 切端 | 只有选定端参与；不因 heartbeat 多端启动；切端有显式状态 |
| C2-A9 | MCP / HTTP | 发现 / context / receipt 同服务同规则；工具面 / meta 准确 |
| C2-A10 | 旧数据 / 旧客户端 | 回填安全，不自动启动；未启用自动参与的旧路径仍可用 |

## 13. 实现顺序

1. 本文定稿并冻结字段名 / 错误。
2. 共享 DTO + EF 迁移（membership_id、participation_connector_id、receipt）。
3. B5：原子邀请、空 allowlist、定向通知、context、receipt、结果路由。
4. F6：客户端一键邀请与状态展示。
5. E1：外部接入端自动发现 / 加载 / 继续。
6. I3：真实自动参与验收。

没有外部接入端时，只能验收平台协议层，不能把模拟客户端记为自动参与完成。
