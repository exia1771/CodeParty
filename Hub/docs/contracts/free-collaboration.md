# 自由协作契约：群策略、委托提案、执行授权与自查（FC / v1.0）

2026-11-01用户决定取代下方旧“独立裁定决定用户能否完成”的规则：桌面用户可直接验收当前成果，不受旧ReviewPolicy限制；`task_acceptance`卡的用户approve原子答卡并完成。新的主流程不要求Harness自评审或指定评审人，Ready已有成果可直接重新领取修改，不要求先有request_changes裁定。成员用真实mentions在当前委托协作，按需加入，无需交接/裁定表单；需要用户选择才使用通用问答/确认卡。旧review数据/API及非桌面旧完成路径保留兼容。开关、版本/成果绑定与格式见[会话卡片](harness-cards.md)。

- 日期：2026-10-22
- 状态：v1 定稿。
- DTO：`shared/HarnessHub.Contracts/Collaboration/CollaborationDtos.cs`，以及 `ProjectView` / `ArtifactView` / `ReviewView` / `MessageView` / `TaskDetailView` / `ParticipationContextView` 上的新增可选字段
- 取代：`non-executing-collaboration.md` 中“reviewer 不能是成果作者”“完成必须非作者 approve”两条全局规则（改为群策略，见 §5、§6）。其余权限、资格、错误矩阵继续有效。
- 2026-10-24：新增根委托门禁（`tasks.create` 只能建子委托，根委托 409 `PROPOSAL_REQUIRED`；§3.2 / §14），业务 `contract_version` 仍为 `1.0`，兼容说明见 §12。

## 1. 目标与边界

好友不是固定岗位。整理委托、执行、转交、自查、帮别人裁定都是某次委托里的行为：

1. 好友在聊天里帮用户整理出**委托提案**，用户在卡片上同意后才成为委托（§3）。
2. 群策略决定执行前是否还要**执行授权**（§4）；用户在同意提案时可以一次同时授权提案里写明的承接者。
3. 成果交付带**报告**（做了什么、未完成项）（§7）。
4. 裁定可以是**自查**（成果作者自己看），也可以请别人；群策略决定完成时是否必须有别人通过（§5、§6）。

不变的边界：

- 角色（lead / developer / reviewer）只决定**新建好友时**的默认权限，不是授权来源，也不限制以后在某次委托里做什么。真实能力仍是 `Agent.Permissions`（`runs.execute`、`reviews.submit` …），缺少时返回既有错误，由用户在好友资料里调整。
- 提案同意、执行授权、原生工具审批（`interactions` 的 `tool_approval`）、成果裁定、最终完成是**不同对象**，互不冒充。
- 只有桌面本机用户（Admin）能同意提案、批准执行；HTTP / MCP 不路由这两个决定，远程一律 403。聊天正文里的“同意”不算。
- 私聊（`direct-conversations.md`）不支持本契约的任何写操作；需要委托时到群里做。
- Hub 不调用模型、不解析自然语言、不自动执行。

## 2. 群策略

`Project` 新增两个字段，`ProjectView` 同名返回，`UpdateProjectCommand` 可选修改（仅 Admin，版本 +1，事件 `project.updated` 带新值）：

| 字段 | 取值 | 新群默认 | 旧群（迁移） | 含义 |
| --- | --- | --- | --- | --- |
| `execution_approval` | `not_required` / `required` | `not_required` | `not_required` | `required` 时领取（`tasks.claim`）前必须有该委托 + 该承接者的已批准执行授权 |
| `review_policy` | `flexible` / `independent` | `flexible` | `independent` | 完成条件，见 §6 |

- 旧群保持原有行为：领取不需要授权；完成仍要求非作者通过。用户可在群设置里改。
- 策略只影响**之后**的领取和完成：已经在跑的 Run 不中断；已批准的授权在策略切换后仍有效（切回 `required` 不必重批）。
- 私聊固定使用默认值（`not_required` / `flexible`，旧私聊在迁移时也改为默认值），不提供修改（私聊没有委托）。
- 非法取值 422 `VALIDATION_ERROR`（`field` = `execution_approval` / `review_policy`）。

## 3. 委托提案

### 3.1 对象

`TaskProposal`：`proposal_id`、`project_id`、`message_id`（时间线卡片）、`proposer_agent_id`、`title`（1–200）、`description`（0–8000）、`acceptance`（1–20 条，每条 1–500；与 `tasks.create` 一致，同意后建立的委托才有可验收的内容）、`suggested_executor_agent_id`（可空，可以是提案人自己）、`state`、`revision`（内容修订次数，从 1 起）、`version`（任何变化 +1）、`task_id`（同意后建立的委托）、`execution_approval_id`（同意时一并授权的执行授权）、`decision_note`、`decided_at`、`created_at`、`updated_at`。

状态：`pending` →（`confirmed` | `declined` | `withdrawn`）；三者均为终态。

### 3.2 操作

| 操作 | 调用者 | 规则 |
| --- | --- | --- |
| `proposals.create` | 已认证 Connector；`tasks.create`；成员；自动参与成员带当前 `membership_id` | 校验字段；`suggested_executor_agent_id` 不为空时必须满足 owner 资格（同 `tasks.create.owner_agent_id`，失败 422 `suggested_executor_agent_id`）。写提案 + 一条 `kind=proposal`、带 `proposal_id` 的消息（作者是提案人；正文是标题加“这是一张委托提案卡片，请在新版客户端里同意或不同意；聊天回复不算同意”）。事件 `message.created`、`proposal.created` |
| `proposals.revise` | 提案人（同一 Agent；自动参与成员按 `membership_id` 路由，同 create）；`tasks.create`；成员 | 带 `expected_version`；只能改 `pending`（否则 422 `INVALID_TRANSITION`）。**整体替换**标题、描述、验收、建议承接者，`revision` +1、`version` +1。同一张卡片更新，不另发消息。事件 `proposal.revised` |
| `proposals.withdraw` | 提案人；成员 | 带 `expected_version`；`reason` ≤2000；只能撤回 `pending`。事件 `proposal.withdrawn` |
| `proposals.decide` | **仅桌面 Admin** | 带 `expected_version`（绑定用户看到的那一版；不一致 409 `VERSION_CONFLICT`，客户端重新读取后让用户再看一遍，不自动换版本同意）；`decision` = `confirm` / `decline`；`note` ≤2000；`approve_execution`（bool，默认 false，见 §3.3）。只能决定 `pending`（否则 422 `INVALID_TRANSITION`） |

**根委托只能来自提案。** `tasks.create` 不带 `parent_task_id` 时一律返回 409 `PROPOSAL_REQUIRED`，桌面 Admin、HTTP 命令入口和 MCP `tasks_create` 都一样；错误 `message` 指向 `proposals.create`，不带标题、描述等正文。带 `parent_task_id` + `expected_parent_version` 的子委托照旧。旧库里已存在的根委托（包括门禁上线前手工建的）不受影响：可读、可控、可继续拆子委托，不做迁移或补提案；父链是否追溯到一个已同意的提案属于批准范围规则，本轮不校验。

### 3.3 同意的效果（`confirm`）

同一事务内：

1. 提案人必须仍是群成员（否则 422 `INVALID_TRANSITION`，只能不同意）；重新校验建议承接者仍满足 owner 资格（失败 422 `suggested_executor_agent_id`，提案保持 pending）。
2. 建立根委托：标题 / 描述 / 验收取自当前 revision，`owner_agent_id` = 建议承接者，状态 `ready`，`created_by` = 提案人 principal。事件 `task.created`（payload 带 `proposal_id`），收件人是承接者。
3. `approve_execution = true` 时：要求群策略为 `required`、有建议承接者且承接者有 `runs.execute`（否则 422 `approve_execution`），并直接写一条 `source=proposal`、`state=approved` 的执行授权（§4），绑定新委托 + 该承接者。群策略为 `not_required` 时客户端不发此字段。
4. 提案 `state=confirmed`、记录 `task_id`、`execution_approval_id`、`decided_at`，事件 `proposal.decided`，收件人是提案人。

`decline`：只改提案状态并通知提案人，不建立委托。被拒绝、撤回的提案永远不会启动执行；改了内容的需求请新发提案。

## 4. 执行授权

### 4.1 对象

`ExecutionApproval`：`approval_id`、`project_id`、`task_id`、`executor_agent_id`、`requested_by_agent_id`（来自提案时为空）、`message_id`（`source=request` 时的卡片消息）、`source`（`request` / `proposal`）、`state`、`note`（申请说明 ≤2000）、`decision_note`、`version`、`created_at`、`decided_at`。

状态：`pending` →（`approved` | `rejected` | `withdrawn` | `closed`）。`closed` 表示委托已结束（完成 / 取消）时仍未决定。

### 4.2 门禁

- `execution_approval = required` 的群里，`tasks.claim` 在既有检查之后再要求：存在 `task_id` = 该委托、`executor_agent_id` = 领取者、`state = approved` 的授权。否则 409 **`EXECUTION_APPROVAL_REQUIRED`**，`details`：`task_id`、`approval_state`（`none` / `pending` / `rejected`）、`approval_id`（有时）。
- 授权绑定“委托 + 承接者”，同一承接者对同一委托的重试、再次领取都复用，不重复审批。换承接者（handoff 接受、委派出子委托）需要新承接者自己的授权。
- `not_required` 群不检查授权；也不允许申请（`executions.request` 422 `INVALID_TRANSITION`），避免无意义卡片。

### 4.3 操作

| 操作 | 调用者 | 规则 |
| --- | --- | --- |
| `executions.request` | 已认证 Connector；`runs.execute`；成员；自动参与成员带当前 `membership_id` | 只为**自己**申请。委托须未终结、未在运行，`owner_agent_id` 为空或是自己。已有 approved → 直接返回它；已有 pending → 返回它（都不新建、不发卡）。否则新建 pending 授权 + 一条 `kind=execution_approval`、带 `execution_approval_id` 的消息。事件 `message.created`、`execution_approval.requested` |
| `executions.withdraw` | 申请人（同一 Agent）；带 `expected_version`；`reason` ≤2000 | 只能撤回 pending。事件 `execution_approval.withdrawn` |
| `executions.decide` | **仅桌面 Admin**；带 `expected_version` | `decision` = `approve` / `reject`，`note` ≤2000；只能决定 pending；委托已终结 → 422 `INVALID_TRANSITION`；approve 时承接者须仍满足 owner 资格且有 `runs.execute`（422 `executor_agent_id`）。事件 `execution_approval.decided`，收件人是承接者 |

委托完成或取消时，同一事务把其 pending 授权改为 `closed`（事件 `execution_approval.closed`）。

## 5. 裁定（自查与他人裁定）

- `reviews.request`：`reviewer_agent_id` **可以是成果作者**（自查）。其余资格不变：裁定人是成员、有 `reviews.submit`；请求人是 owner（含任务参与资格）或 Admin。
- 新增：委托为 `ready` **或 `in_review`** 时都可以请求裁定，前提是当前没有 pending 裁定（否则 422 `INVALID_TRANSITION`）。这样“自查通过后再请别人看看”不用回退状态。
- `Review` 记录 `self_review`（请求时裁定人 == 成果作者），`ReviewView.self_review` 返回。卡片与读屏必须把自查标成“自查”，不能显示成他人裁定。
- 新成果提交时，pending 裁定照旧作废（`superseded`）；旧成果上的结论不算新成果的。
- `reviews.submit` 规则不变；`request_changes` 让委托回到 `ready`，原承接者可再领取。

## 6. 完成条件（`tasks.complete`）

既有前置条件（当前成果、`acceptance_confirmed = true`、子委托完成、依赖完成、无未答问题、无活跃 / 未知 Run、必检项）不变。裁定要求按群策略：

| `review_policy` | 满足以下任一即可 |
| --- | --- |
| `flexible` | 当前成果上有一条有效的 approved 裁定（自查也算）；或调用者是桌面本机用户（用户验收） |
| `independent` | 当前成果上有一条有效的 approved 且 `self_review = false` 的裁定；或 Admin 带 `override_reason`（同旧规则） |

“有效”：同一成果上最近一次 `request_changes` 之后提交的通过。要求修改会让此前对同一成果的通过不再算数，必须再有人通过（或 `flexible` 群用户直接验收）。

- 状态：`in_review`，或 `ready` 且（采用了已完成下级成果 **或** `flexible` 群的用户验收且当前成果属于本委托）。
- 完成时同一事务把该委托仍 pending 的裁定改为 `superseded`。
- 事件 `task.completed` 增加 `completion_basis`：`review` / `self_review` / `user_acceptance` / `override`。

## 7. 成果报告

`artifacts.submit` 增加两个可选字段，`ArtifactView` 同名返回：

- `summary`：≤4000，这次做了什么、怎么验证的（公开文字，不含秘密）。
- `open_items`：0–20 条，每条 1–500，未完成项 / 已知缺口。

旧成果两者为 null / 空：客户端显示“没有报告说明”，不编造。

## 8. 好友偏好与接入端读取

- 好友的 `responsibilities` 字段在界面上称为“协作偏好”，是给接入端的一般提示（性格、表达方式、协作习惯），上限放宽到 4000 字符。它不授予权限，也不应写成“你只能做 reviewer”。
- `ParticipationContextView` 增加 `agent_name`、`agent_preferences`、`agent_version`（好友资料版本）。接入端据版本判断是否需要重新读取；Hub 不推断模型是否已采用新偏好。
- 角色默认权限调整：`developer` = `tasks.create`、`tasks.delegate`、`messages.send`、`runs.execute`、`reviews.submit`（新增裁定，便于互相看成果）。只影响之后新建且未显式传权限的好友；已有好友的权限不变。

## 9. 读取

| 入口 | 说明 |
| --- | --- |
| `IQueryService.GetProposalsAsync(project, state?, cursor?)` / `GetProposalAsync(project, id)` | 新到旧分页；HTTP `GET /api/v1/projects/{id}/proposals?state=&cursor=`、`.../proposals/{proposal_id}`；MCP `proposals_list` / `proposals_get` |
| `GetExecutionApprovalsAsync(project, state?, cursor?)` / `GetExecutionApprovalAsync(project, id)` | 同上；HTTP `.../execution-approvals`；MCP `executions_list` / `executions_get` |
| `TaskDetailView.execution_approvals` | 该委托的全部执行授权，新到旧 |
| `MessageView.proposal_id` / `execution_approval_id` | `kind=proposal` / `execution_approval` 的消息带对应 id，客户端据此取卡片 |

群成员都可读；非成员 404。

## 10. 操作与权限汇总

| operation | 静态权限 | HTTP / MCP |
| --- | --- | --- |
| `proposals.create` | `tasks.create` | 有（MCP `proposals_create`） |
| `proposals.revise` | `tasks.create` | 有（`proposals_revise`） |
| `proposals.withdraw` | — | 有（`proposals_withdraw`） |
| `proposals.decide` | Admin | **无** |
| `executions.request` | `runs.execute` | 有（`executions_request`） |
| `executions.withdraw` | — | 有（`executions_withdraw`） |
| `executions.decide` | Admin | **无** |

幂等、`expected_version`、错误映射沿用既有规则。新增错误码：`EXECUTION_APPROVAL_REQUIRED` → 409、`PROPOSAL_REQUIRED` → 409（根委托只能经提案建立；见 §3.2）。

## 11. 接入端流程（示例）

1. 用户在群里对 A 说想做什么；A 讨论后 `proposals_create`（可写 `suggested_executor_agent_id` = A 自己或 B）。A 若直接 `tasks_create` 建根委托会收到 409 `PROPOSAL_REQUIRED`；`tasks_create` 只用于在已有委托下拆子委托。
2. 用户改主意 → A `proposals_revise`；用户在卡片上同意（`required` 群可勾“同时允许承接者开始执行”）。
3. A 在收件箱收到 `proposal.decided`，从 payload / `proposals_get` 取 `task_id`。承接者 `tasks_claim`；收到 409 `EXECUTION_APPROVAL_REQUIRED` 时 `executions_request` 并等待 `execution_approval.decided`。
4. 执行、上报 Run；`artifacts_submit` 带 `summary` / `open_items`。
5. 用户让 A 自查（`reviews.request` 的裁定人 = A），或请 C 看看；按群策略完成。

## 12. 兼容

- 新表 `task_proposals`、`execution_approvals`；`projects` 加两列（旧行按 §2 填默认值）；`messages` 加 `proposal_id`、`execution_approval_id`；`reviews` 加 `self_review`（旧行按“裁定人 == 成果作者”回填，通常为 false）；`artifacts` 加 `summary`、`open_items`。
- 旧客户端把新 kind 的消息当文字显示，正文已说明需要新版客户端。
- 旧接入端不调用新操作也能按原流程工作：在 `not_required` 群里领取不变；在 `independent` 群里完成规则不变。
- **根委托门禁（2026-10-24）是行为收紧，不是字段变化：** 旧 Harness 直接 `tasks_create` 建根委托会收到 409 `PROPOSAL_REQUIRED`，需要改用 `proposals_create`；子委托、`tasks.delegate`、已有根委托的领取 / 完成 / 裁定 / 拆分子委托都不变。已成功的根 `tasks.create` 用原幂等键重放仍返回缓存结果，不会变成 409。
- 业务 `contract_version` 保持 `1.0`：本项目的既有约定是能力增量不提升业务版本（见 `docs/contracts/README.md`），且 `contract_version` 参与幂等请求摘要；提升版本会让旧库里的成功命令无法重放。门禁通过新的错误码暴露，接入端按 409 分支处理即可。若以后要提升业务主版本，需要同时迁移 `commands.request_hash`，不在本次安全修复里做。

## 13. 实现说明（2026-10-22，服务端首版）

契约没写死、实现里定下的细节：

1. 同意提案并 `approve_execution` 时，除 `proposal.decided` 外还会给承接者发 `execution_approval.decided`（`source=proposal`），等这个事件的接入端不需要分两种情况处理。
2. `executions.request` 针对属于别人的委托返回 422 `INVALID_TRANSITION`。
3. `EXECUTION_APPROVAL_REQUIRED` 的 `approval_state`：最新一条为 pending / rejected 时照实返回并带 `approval_id`；最新一条已撤回或已关闭时为 `none`。
4. 撤回提案 / 申请的原因记在 `decision_note`，同时写 `decided_at`。
5. 修订提案不改卡片消息正文，旧客户端仍显示初版标题；新客户端读提案本身。
6. `flexible` 群里，有非作者通过时 `completion_basis = review`（即使是本机用户点的完成）；`override_reason` 一律记 `override`。
7. 提案建立的委托没有必检项；验收与 `tasks.create` 一样至少 1 条（代码审查后由 0–20 收紧为 1–20）。
8. 提案卡上“同意”与“同意，并让 X 开始”是两个固定含义的按钮；卡片在 pending 时被修订（或群策略变化改变了按钮）后，按钮等 2 秒并提示“提案刚更新到第 N 版”，避免点击落到没看过的版本上。

客户端（`client/`）：群设置“委托规则”、委托提案卡、开始执行申请卡、委托卡上的成果报告与开始批准行、处理委托里的自查 / 请别人看看与按群规则完成；角色只在添加好友时出现。

## 14. 实现说明（2026-10-24，根委托门禁）

1. 门禁在 `CommandService.CreateTaskAsync` 的 action 内、成员 / 权限检查之后、任何字段解析和写入之前：`parent_task_id` 为空即 409 `PROPOSAL_REQUIRED`。`proposals.decide confirm` 直接建根委托，不经这个入口；因此本机用户同意提案不受影响。
2. 幂等查重在 action 之前：门禁上线前已经成功的根 `tasks.create` 用原键重放仍返回原结果（有回归测试）。
3. `--bootstrap-demo` 的演示委托也改走真实主流程：lead 以自己的 Connector principal `proposals.create`，桌面 Admin `proposals.decide confirm`，凭据里的 `task_id` 取确认后的委托；重复执行复用同一提案 / 委托。
4. MCP `tasks_create` 的工具说明改为“在已有委托下建子委托”，并指向 `proposals_create`。
