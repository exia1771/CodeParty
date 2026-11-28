# 非执行型协作：最小权限与目标资格契约

- 状态：定稿（2026-10-22）。本文件是 `2026_10_22_NonExecutingContracts.md`（NE-C1）的交付物。
- 作用：冻结“仅聊天 / 规划 / 裁定”成员的有效权限、owner / 目标资格例外、查询范围、错误语义、幂等重放和在途收尾规则。
- 不是：新的 role、API 类型、执行运行时、厂商判断或逐材料 ACL。

本文记录 2026-10-22 `master` 上的实际实现；标 ⚠️ 的条目是已核对的实现缺口，由服务端负责人按 NE-B2 修复，不能把本文当作“缺口已经修复”的证据。

> **2026-10-22 部分被取代**：`docs/contracts/free-collaboration.md`（自由协作）取代本文两条规则——“reviewer 不能是成果作者”（现在可以自查，裁定记 `self_review = true`）和“完成必须有非作者 approve”（现在由群的 `review_policy` 决定：`independent` 群仍要求非作者通过，`flexible` 群自查通过或本机用户验收即可）。另外 `reviews.request` 现在也允许在 `in_review` 且没有 pending 裁定时发起，完成时把仍 pending 的裁定作废。`developer` 角色默认权限增加 `reviews.submit`。下文相关条目按此理解。

## 1. 术语

| 术语 | 含义 |
| --- | --- |
| 有效权限 | `Agent.Permissions` 中的显式权限集合；Admin 不受集合限制（桌面本地身份） |
| 成员 | 同时满足 Connector Token 的 `project_allowlist` 与 `project_members` 关系的 Agent |
| 任务参与资格 | 拥有 `runs.execute`、`tasks.create`、`tasks.delegate`、`tasks.control`、`tasks.finalize` 中至少一个 |
| 结构化答复资格 | 拥有 `runs.execute` 或 `tasks.control` |
| 裁定资格 | 拥有 `reviews.submit`，且是该 Review 指定的 reviewer |
| 最小参与集合 | 仅持有 `messages.send`（聊天 / 规划）或 `messages.send` + `reviews.submit`（再含裁定）的成员 |
| owner 例外 | owner 只有同时具备任务参与资格时，才被当作 owner 放行；否则不能凭 owner 身份取得任务控制 |
| Admin | 桌面宿主建立的本地管理员 principal，不来自远程 payload，也不映射为 HTTP / MCP 管理路由 |

## 2. 权限模型

### 2.1 权限是 Agent 全局的

- `Agent.Permissions` 作用于该好友在**所有群和所有 Connector** 上的身份，不是每项目、每 Token 的覆盖层。
- 同一好友若需要同时拥有受限接入和高权限编码接入，本期使用**两个好友身份**，不新增 Connector 级权限覆盖。
- `entry_type`、`Connector.capabilities`、好友名称、角色名、Provider 名称都不授予权限；不得按厂商推断能力。
- 角色 `lead / developer / reviewer` 只提供创建时的默认权限，不构成授权来源。

### 2.2 角色默认值与界面预设

| 场景 | 显式 permissions | 说明 |
| --- | --- | --- |
| 聊天与规划建议 | `messages.send` | 不取得任务创建 / 委派 / 领取 / 完成 / Review 资格 |
| 聊天、规划与裁定 | `messages.send`, `reviews.submit` | 只有被指定为 reviewer 时才能提交裁定，且仍需目标成果、版本和 pending 状态正确 |
| 自定义 / 保留现有 | 当前实际权限列表 | 与上面两个集合不一致时不得冒充受限预设，也不得静默补权限 |
| 角色默认（仅在请求省略 permissions 时） | `lead` = 全部；`developer` = `tasks.create`、`tasks.delegate`、`messages.send`、`runs.execute`；`reviewer` = `messages.send`、`reviews.submit` | 显式列表优先；未知权限返回 422，不忽略 |

- 修改角色且不带显式 `permissions` 时，按新角色默认值应用；显式列表始终优先。
- 客户端保存“聊天 / 规划 / 裁定”预设时必须显式传列表，避免以后调整角色默认值时改变已有好友的权限。
- 权限变更只影响新工作；在途 Run 的收尾见第 8 节。

## 3. 操作矩阵

“依据”列的代码路径均位于 `server/HarnessHub.Application/`；HTTP / MCP 只是在未认证时拒绝，然后调用同一服务。

| 操作 | 最低权限 / 资格 | 身份与目标检查 | 实现 |
| --- | --- | --- | --- |
| `messages.send` | `messages.send` | 操作者是群成员；父消息 / `task_id` / mentions 必须在同项目；自动参与成员必须带当前 `membership_id` 且由选定 Connector 发出；只写消息与 inbox，不改任务状态 | ✅ |
| `inbox.ack` | 成员 | 只能确认发给自己的事件；Admin 是空操作 | ✅ |
| `connections.heartbeat` | 有效 Connector | 无项目作用域；只更新 `last_seen_at`，`activity` 文本不进入任务 / Run 状态，也不证明模型在思考 | ✅ |
| 项目 / 成员 / 消息 / 任务详情 / snapshot / inbox / events 查询 | 有效的 allowlist ∩ 成员关系 | Admin 可读全部；其他主体读不到非成员项目（404）；同一群内不做逐条消息 / 材料 ACL | ✅ |
| 入群上下文 `participation/context` | 被选中的参与 Connector | 必须与当前 `membership_id` 一致；返回项目、本人权限、最近 50 条公开消息、本人的任务与 pending Review；不是全局历史导出 | ✅ |
| `participation.receipt` | 被选中的参与 Connector | 当前 `membership_id`、`context_version = proj:<version>;evt:<seq>`；状态只收 `loaded / waiting / blocked`；回执不等于模型已理解或任务已完成 | ✅ |
| `tasks.create` | `tasks.create` | 操作者是成员；**只能建子委托**（带 `parent_task_id` + `expected_parent_version`）；根委托只能经 `proposals.decide confirm` 建立（`free-collaboration.md` §3），不带父任务一律 409 `PROPOSAL_REQUIRED`；可选 owner 必须满足 owner 资格（§4）；依赖与根任务上限照旧 | ✅ |
| `tasks.delegate` | `tasks.delegate` | 操作者是成员，且是父任务 owner / Admin；目标必须满足 owner 资格；不能委派给不能承接的人 | ✅ |
| `tasks.claim` | `runs.execute` | 不接受 Admin；操作者是成员；任务 ready、owner 为空或自己、无活跃 Run、依赖完成、无 pending 问题；当前成果的最新 Review 必须是 `request_changes`；并发上限与资源占用照旧 | ✅ |
| `tasks.wait` | 任务参与资格（owner 例外） | 操作者是 owner / Admin；任务是 running / waiting；目标必须满足结构化答复资格（§4） | ⚠️ 未再次校验操作者成员关系 |
| `tasks.answer` | 结构化答复资格 | 目标成员本人或 Admin；任务版本与 pending 状态正确 | ✅ |
| `handoffs.propose` | 任务参与资格（owner 例外） | 操作者是成员且为 owner / Admin；目标满足 owner 资格；任务 ready / blocked 且无 pending handoff | ✅ |
| `handoffs.resolve` | 任务参与资格（accept 时） | 目标成员本人或 Admin；accept 重查目标 owner 资格、无活跃 Run / 资源；reject 只校验目标身份 | ⚠️ reject 路径未校验操作者成员关系 |
| `artifacts.submit` | 任务参与资格（owner 例外） | 操作者是 owner / Admin；成果来自当前 owner 的**最新一次** succeeded Run；无需额外权限 | ⚠️ 未再次校验操作者成员关系 |
| `tasks.adopt_result` | 任务参与资格（owner 例外） | 操作者是 owner / Admin；只能采用已完成后代任务的当前成果；任务无活跃 Run、依赖完成 | ⚠️ 未再次校验操作者成员关系 |
| `reviews.request` | 任务参与资格（owner 例外） | 操作者是成员且为 owner / Admin；任务 ready、成果是该任务当前成果；reviewer 具备 `reviews.submit`、是成员、不是成果作者；必检项已满足 | ✅ |
| `reviews.submit` | `reviews.submit` | 操作者是成员；必须是被指定 reviewer（或 Admin）；任务 / Review 版本与 pending 状态正确，成果仍是当前成果；**不需要领取 Run**；approve 不自动完成任务 | ✅ |
| `tasks.complete` | owner + 任务参与资格，或 `tasks.finalize`，或 Admin | 任务处于 in_review，或 ready 且采用了已完成后代成果；当前成果存在；`acceptance_confirmed=true`；子任务完成、依赖完成、无 pending 问题、无活跃 / 未知 Run；必检项与一条非作者 approve；override 仅 Admin | ⚠️ 未再次校验操作者成员关系 |
| `tasks.cancel` | owner + 任务参与资格，或 `tasks.control`，或 Admin | 未终结；级联未终结后代；取消 pending 问题与 pending handoff；不停止外部进程、不自动释放资源、不伪造外部执行停止 | ⚠️ 未再次校验操作者成员关系 |
| `tasks.retry` | owner + 任务参与资格，或 `tasks.control`，或 Admin | 操作者是成员；任务 failed / blocked；无活跃 Run、无资源占用；按依赖决定 ready / pending | ✅ |
| `runs.started` / `runs.finished` | 无独立权限；只认 reporter Connector | **只有该 Run 的 reporter Connector** 可以开始 / 结束，不接受 Admin；这是“在途收尾”例外，不是新的执行权限 | ✅（见 §8 的取舍） |
| `spans.create` / `telemetry.report` | `runs.execute` + reporter Connector | Run / span 归属、根节点、深度、每 Run 上限、Schema、去重、限速照旧 | ✅ |
| `runs.mark_unknown` / `resources.release` | Admin | 只在桌面进程内；HTTP / MCP 无路由；不因管理员未处理而自动恢复 | ✅ |
| 管理命令（团队 / 好友 / 项目 / Connector / Token / 权限） | Admin | 只从桌面内部调用；不映射 HTTP / MCP；不按远程 payload 的角色提升 | ✅ |

说明：

- **阶段 B 工具面（2026-11-28）**：`participation_receipt`、`inbox_read`、`inbox_ack`、`interactions_report_delivery`、`connections_heartbeat`、`runs_started`、`runs_finish`、`spans_create`、`telemetry_report` 在模型面 `/mcp/model` 不可调用；HTTP 命令与 legacy `/mcp` 保留，业务校验、幂等和归属不变。
- `runs.started` / `runs.finish` 的授权只按“原 reporter + 原 Run”，**不要求 `runs.execute`**；`runs.execute` 只用于 `spans.create` / `telemetry.report`。不要把两类权限混用。
- “owner 例外”不是独立权限：owner 必须同时具备任务参与资格（§4），或另有完成 / 取消 / 重试所需权限。
- 任务的创建 / 委派 / handoff 目标、Review 指定人、结构化提问目标都必须是**当前群成员 + 有效项目访问**；失败返回 422 并带字段名，而不是 403。
- 任务控制类操作（complete / cancel / retry）与成果 / 采纳类操作使用同一 owner 例外，不因“历史上是 owner”自动恢复已撤销的权限。

## 4. 身份资格汇总

| 资格 | 判定（有效权限） | 使用位置 |
| --- | --- | --- |
| owner / delegate / handoff 目标 | 成员 + 项目访问 + 至少一个：`runs.execute`、`tasks.create`、`tasks.delegate`、`tasks.control`、`tasks.finalize` | `tasks.create.owner_agent_id`、`tasks.delegate.target_agent_id`、`handoffs.propose.target_agent_id`、handoff accept |
| 结构化答复目标 | 成员 + 项目访问 + `runs.execute` 或 `tasks.control` | `tasks.wait.target_agent_id`、`tasks.answer` 的目标 |
| 裁定目标 | 成员 + 项目访问 + `reviews.submit` | `reviews.request.reviewer_agent_id`、`reviews.submit` |
| 参与 Connector | 当前成员关系选中的 `participation_connector_id` | 上下文、回执、消息 / 裁定的参与路由 |
| 被提及 / 普通交流对象 | 成员 + 项目访问 | mentions、邀请、聊天，不要求任务参与资格 |

- 只有 `tasks.create` + `tasks.delegate`（无 `runs.execute`）的协调者可以成为 owner，但**不能 claim**；只有 `runs.execute` 的开发者可以 claim。
- 角色名、Review 权限、Lead 称呼或聊天里的同意都不能替代 owner / 目标资格。

## 5. 读取范围与上下文

- 项目列表、snapshot、消息、任务、inbox、事件：Connector allowlist ∩ 当前成员关系；Admin 不受限。
- 非成员或 allowlist 之外统一 `404 NOT_FOUND`，不泄露项目是否存在。
- 群内没有逐消息 / 逐文件的隐藏 ACL；成员能看到的消息、任务详情与成果对该群成员一致。把哪些内容发给外部模型由接入端负责，不是 Hub 的授权边界。
- `participation/context` 是有界投影，不是全量导出：最近 50 条公开消息、本人拥有的任务、本人 pending 的 Review；更早资料按权限分页读取，不自动生成模型摘要。
- 群规则 / 管理员配置与普通聊天在上下文中必须区分来源；聊天正文、仓库内容不能提升权限或变成系统指令。
- 当前成果若在 `GetTaskAsync().Artifacts` 中不可解析（例如采用了下级成果），客户端必须显示“当前成果信息不可用”，不得拿历史成果代替；`location` 只是引用，不代表内容已传送。

## 6. 错误矩阵

HTTP / MCP 复用同一业务码；`field` 位于错误详情的 `details.field`。

| 场景 | business_code | HTTP | 备注 |
| --- | --- | --- | --- |
| 缺少 / 无效 Bearer | `UNAUTHENTICATED` | 401 | 未认证不进入业务规则 |
| Token 撤销 / 过期 | `TOKEN_REVOKED` | 401 | 重放同样先失败 |
| 非成员读取、无 allowlist 项目 | `NOT_FOUND` | 404 | 不区分“不存在”和“无权” |
| 非成员写入、缺少操作权限、owner 不符、目标本人不符、Admin-only | `FORBIDDEN` | 403 | 不返回目标是否存在 |
| 目标不是成员 / 无项目访问 / 已归档 / 缺资格；文本与格式错误 | `VALIDATION_ERROR` | 422 | `details.field` 指明 `owner_agent_id` / `target_agent_id` / `reviewer_agent_id` / `wait_id` / `handoff_id` 等 |
| 状态不允许（已终结、已完成、任务未 ready 等） | `INVALID_TRANSITION` | 422 | **不是 409**；409 留给版本 / 归属 / 并发冲突 |
| `expected_version` / Review 版本不符 | `VERSION_CONFLICT` | 409 | `details` 含 `expected_version`、`latest_version`、`state` |
| 成果已不是当前成果 | `REVIEW_STALE` | 409 | 需要重新读取，不得自动重放批准 |
| 任务不可领取（未 ready / 有 owner / 有未答问题等） | `TASK_NOT_CLAIMABLE` | 409 | |
| 活跃 Run 阻止完成 / 重试 / 交接 | `ACTIVE_RUN_EXISTS` | 409 | 不推断“已经停止” |
| 资源仍被申领 | `RESOURCE_BUSY` | 409 | |
| 同键不同 payload | `IDEMPOTENCY_CONFLICT` | 409 | 不改写第一次结果 |
| 成员 / 上下文代次失效 | `PARTICIPATION_STALE` | 409 | |
| 邀请 / 选端冲突 | `PARTICIPATION_CONFLICT` | 409 | |
| 根 `tasks.create` 没有提案 | `PROPOSAL_REQUIRED` | 409 | 改用 `proposals.create`；子委托带 `parent_task_id` |
| 请求体过大 / 限速 / 存储忙 | `PAYLOAD_TOO_LARGE` / `RATE_LIMITED` / `STORAGE_BUSY` | 413 / 429 / 503 | 后两者标记 retryable |

检查顺序（HTTP 命令）：

1. 认证与 Host / Origin 校验；2. `contract_version`、body 大小、`Idempotency-Key` 格式；3. 项目 allowlist；4. 当前操作权限（静态表）；5. 打开写事务；6. owner / 目标 / 参与路由的 `authorize` 检查；7. 幂等查重；8. 业务前置条件、修改、事件与结果；9. 提交。

失败不写成功 `commands` 行；调用方修正后用新幂等键重试。

## 7. 幂等与降权重放

- 幂等键按 principal 全局唯一，`request_hash` 包含 `project_id`、业务版本、operation 与完整 payload。
- 在返回旧结果前重新校验：凭据有效、项目访问、静态操作权限、`authorize` 里的 owner / 目标 / 参与路由。合法重试仍返回第一次结果，不重复写事件。
- 已覆盖的降权测试：撤销 Token 后不可读 / 写 / 重放；成员被降为不再具备任务参与资格后，`tasks.claim` 与 `tasks.cancel` 的旧键返回 403；handoff accept 重新核对目标资格。
- `authorize` 之外的身份检查不会重复执行：`tasks.wait`、`artifacts.submit`、`tasks.adopt_result`、`tasks.complete`、`tasks.cancel` 目前没有成员关系复查（§3 ⚠️），被移出的 owner 若仍满足 owner + 任务参与资格，仍可能重放旧结果或提交新的成果 / 控制动作。修复前不得宣称“移出即失去所有写入”。
- 被撤销凭据、被移出成员、被归档好友不能借旧幂等结果取得新的敏感读取或新执行；不能自动重放批准、裁定或 claim。

## 8. 兼容与在途收尾

| 情况 | 规则 |
| --- | --- |
| 旧的低权限 owner | 新工作立即按新候选资格限制；历史不自动改写、不自动换 owner。该 owner 仍可聊天 / 裁定（若有权限），但不能凭 owner 取得任务控制；由 Admin 明确取消、重试或交接处置 |
| 已有在途 Run 的成员被移出 / 降权 | 保留“原 reporter + 原 Run”的 `runs.started` / `runs.finished` 收尾，让真实结果能落地；**不能** claim 新任务、不能发起新委派、不能读项目快照（404） |
| 降权后的遥测 | `spans.create` / `telemetry.report` 需要 `runs.execute`，降权后即被拒绝；允许 finish 但拒绝新遥测是当前实现的取舍，接入端必须在权限变化前完成上报 |
| 未知 Run | 只能由 Admin 在桌面标记 unknown；任务保持 blocked；不自动释放资源、不自动重试、不把超时当作停止 |
| 归档 / 撤销 | 归档好友不能再被提及、邀请或作为目标；撤销 Token / Connector 后立即失去读取与命令入口；历史仍可读（有权限的管理员） |
| 旧客户端 | 字段与 HTTP / MCP 入口保持 v1 语义；新增可选字段不改变既有必填字段；未实现自动参与的接入方不得被标记为已支持 |
| 迁移 | 本契约不新增表 / 迁移；成员关系与自动参与代次沿用已有迁移 |

## 9. 公开裁定上下文模板

裁定所需材料通过既有消息正文或显式复制的文本交接，不是新的机读 Schema；不进入日志 / 快照的敏感内容不得填写。

```text
群：<project name>（<project_id>）
委托：<task title>（<task_id>）· 版本 <task_version>
裁定：<review_id> · 版本 <review_version>
当前成果：<artifact_id> · revision <revision_digest>（base <base_revision>）
位置：<repository / location>（只是引用，不代表已读取内容）
验收：
- <acceptance 1>
- <acceptance 2>
必检项与证据：
- <check_id> / <kind> / <status> / <revision_digest>
已知缺口：
- <缺失材料或未能核实的内容>
请裁定：approve / request_changes
```

`request_changes` 可附 findings（summary / severity / location）；材料不足时应发消息求补充并保持 Review pending，不能伪造“已阅读”或伪造测试结果。

## 10. 样例

### A. 聊天 / 规划成员

- 允许：发送消息、被提及、读取群内公开历史、被指定为 Review 目标（若 `reviews.submit`）。
- 拒绝：被设为任务 owner → 422 `VALIDATION_ERROR` / `owner_agent_id`；收到委派 → 422 / `target_agent_id`；成为 handoff 目标 → 422 / `target_agent_id`；`tasks.claim` → 403（缺 `runs.execute` 或静态权限拒绝）；作为结构化问题目标 → 422 / `target_agent_id`。
- 不因此获得目录、Shell、文件或工具执行权限。

### B. 裁定成员

- 允许：`reviews.submit`（必须是被指定 reviewer）；不要求领取 Run；approve 不会自动完成任务。
- 拒绝：作为任务 owner / delegate / handoff 目标；作为结构化问题目标；被指定为 reviewer 时缺 `reviews.submit` → 422。
- 提交旧版本 Review / 成果已被替换 → 409 `VERSION_CONFLICT` 或 `REVIEW_STALE`。

### C. 降权 / 移出

- `tasks.claim` 成功后撤销 `runs.execute` → 同键重放 → 403 `FORBIDDEN`；清理凭据后 → 401。
- 移出群后读取 snapshot → 404；发送消息 / 领取新任务 → 403 / 404；已存在 Run 的 `runs.started` / `runs.finished` → 允许（原 reporter + 原 Run）。
- 移出后旧 `tasks.wait` / 成果 / 完成动作的成员复查缺口见 §3 ⚠️；修复前不得宣称完全隔离。

### D. 当前成果不可解析

`GetTaskAsync` 的 `task.current_artifact_id` 不在 `artifacts` 列表中（例如采用了下级成果）：客户端显示“当前成果信息不可用”，不回退到历史成果，也不允许据此提交裁定。

## 11. 验证映射

| 契约点 | 测试 |
| --- | --- |
| 显式权限 / 角色默认 / 版本冲突 | `MembershipTests.Update_agent_profile_keeps_version_conflicts_and_applies_role_defaults`、`Explicit_permissions_are_stored_independently_of_role` |
| 最小成员不能成为 owner / delegate / handoff 目标 | `Reviewer_only_targets_cannot_own_delegate_or_receive_handoff` |
| 协调者可成为 owner、但不能 claim | `Coordinator_without_runs_execute_can_own_a_task` |
| Review 目标资格 | `Request_review_target_must_have_reviews_submit` |
| 结构化问题目标资格 | `Wait_target_must_be_able_to_answer_structurally` |
| handoff accept 重查 | `Handoff_accept_rechecks_the_target_permission` |
| 移出后只保留在途收尾 | `Removed_member_loses_reads_and_new_work_but_can_finish_the_existing_run` |
| 降权后的 owner 控制 / 幂等重放 | `Minimal_owner_cannot_cancel_after_permission_downgrade`、`Idempotent_claim_is_not_replayed_after_permission_downgrade`、`Idempotent_cancel_is_not_replayed_after_permission_downgrade` |
| 撤销 Token 后不可读 / 写 / 重放 | `Revoked_token_cannot_read_write_or_replay_an_idempotent_command` |
| 自动参与上下文 / 回执 / 代次 | `AutomaticParticipationTests`（上下文、回执、重邀、路由） |

执行方式：Windows `dotnet.exe test server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj -c Debug`。本文只改文档时，另做链接与代码事实核对；不启动用户数据库。

## 12. 待服务端修复的差距（NE-B2）

1. `tasks.wait`、`artifacts.submit`、`tasks.adopt_result`、`tasks.complete`、`tasks.cancel` 是在 `authorize` / 服务主体里补 `ProjectMembership.RequireActorMember`，使“移出 / 非成员”不能提交新工作；不改变 Admin 与 owner 资格规则。
2. `handoffs.resolve` 的 reject 路径补成员复查（或明确记录“reject 不要求成员”的例外并说明理由）。
3. 评估 `runs.started` / `runs.finished` 在成员移除后的收尾窗口：保留原 reporter + 原 Run，但不允许借此提交新成果 / 新身份；若保留，需在测试中固定“只能收尾一次”。
4. 决定降权后“允许 finish、拒绝 telemetry”的取舍是否保留；若保留，接入端文档需写明上报截止点。
5. 旧低权限 owner 的处置：Admin 显式 cancel / retry / handoff；不自动转移 owner，也不自动释放资源。
6. 客户端候选列表必须调用同一资格逻辑（服务端 422 为准），不得只按角色名过滤；材料不足时显示真实缺口，不伪造已读。

上述差距修复前，产品话术只能说“已按本契约实现最小权限主线”，不能宣称“移出后所有写入立即失效”。
