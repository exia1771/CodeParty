# 分支会话：同一会话内多个分支同时开启（CB-C2，2026-11-05）

状态：契约草案，按 §13 分期实施。

- 范围：独立会话分支。看板、通信与派生另有契约。
- 本文修订 [会话分支](conversation-branches.md)（CB-C1）：CB-1、CB-4、CB-5、§3、§4 的 inbox 行、§5.2–5.4、§10.1、§10.3 被本文取代的部分在 §12 列出。其余条款继续有效。
- 业务版本 1.0 的可选扩展，新增能力全部显式协商。旧接收端、旧客户端的行为与 CB-C1 完全一致。

## 1. 决定

| 编号 | 决定 |
| --- | --- |
| BS-1 | **分支会话**是 (群 / 私聊, 成员, 会话分支) 上的一条原生会话路由，有自己的代次、意图、回执、报告状态和空闲计时。同一成员可以在同一会话的多个分支各开一条分支会话，同时运行、互不串话。 |
| BS-2 | 不新增“子会话”实体：每个分支就是一个会话（第三轮）。分支只由用户新建，窗口只由用户弹出；Harness 和程序都不会自动新建分支或弹窗。 |
| BS-3 | `projects.active_branch_id` 改称**主分支**，语义收窄为：旧接收端唯一工作的分支、手动 MCP 成员无上下文写入的落点、委托 `task_history` 的判断依据、未指定分支的旧客户端发送落点。主分支仍可由桌面切换（CB-C1 §5，只影响旧端路由）。 |
| BS-4 | **发送即激活**：桌面在分支 X 发消息时，在同一事务内为 X 上每条支持本能力、自动参与且尚未开启分支会话的路由开启分支会话。之前开过则模式为 `resume`，否则为 `fresh`。消息作为该分支会话的第一个事项投递。 |
| BS-5 | **落点**：消息写入发送时指定的分支。Harness 输出写入其来源事件所属的分支；没有来源事件时写入调用者显式给出的、自己已开启的分支会话。回复、话题、卡片答复要求与目标消息同一分支。 |
| BS-6 | **冷处理**：桌面告诉 Hub 哪些分支在前台（窗口可见）。分支会话不在前台即为后台。后台且空闲满阈值（群设置，默认 30 分钟，可改短）时 Hub 关闭该分支会话；之后再发消息按 BS-4 重新开启（resume）。后台分支会话里待处理的审批 / 提问 10 分钟超时，自动拒绝，之后才开始空闲计时。 |
| BS-7 | **Hub 退出**：所有分支会话随宿主进程结束而关闭；下次启动后按 BS-4 恢复。前台状态只存在内存里，不持久化。 |
| BS-8 | **不设上限**：分支会话数量不限。接收端起不来更多会话时按回执失败如实显示（CB-C1 §5.4），不在 Hub 侧排队等待名额。 |
| BS-9 | **旧接收端**：选端未声明 `branch_sessions` 的路由只在主分支工作（CB-C1 原语义）。其他分支的事项不投递给它，桌面在该分支对这位好友显示“接收端不支持同时开启多个会话”。 |
| BS-10 | 分支默认继承成员的工作区目录。空白分支可设置独立目录，通过现有会话代次下发。详见 [工作区与文件夹锁定](receiver-workspaces.md#文件夹锁定)。 |

非目标：

- Harness 主动开启、关闭或切换分支会话。
- 跨分支的消息转发。
- 本期每分支独立工作区。
- 每分支独立的模型覆盖。CB-8 保持按路由。

## 2. 协商

- **Hub**：`meta.entries.branch_sessions = true`。前提是 `conversation_branches`、`receiver_workspace_intents` 都为 true。
- **Receiver**：`capabilities.branch_sessions.state = supported`。前提是同时声明 `workspace_sessions` 与 `conversation_branches`，并满足 §10 全部义务。报告键必须在 meta 开启后才发送。
- **判定**：Hub 以该路由选定端最新的有效报告判定是否支持。没有报告（从未上线）时按不支持处理，只在主分支开启。接收端声明能力后，其他分支的会话在下次发送或下一次意图轮询时开启。
- **降级**：同一路由能力消失（新报告不再声明）时，Hub 立即关闭该路由的非主分支会话（§6.3），对应分支显示“接收端不支持同时开启多个会话”。
- **主分支变化**：支持本能力的路由保持原基础分支及各会话代次，generation 0 的基础会话也先固定在变化前的主分支；切换门禁与新代次只作用于旧接收端。若之后丢失本能力且基础分支不是当前主分支，Hub 关闭额外会话，并为基础会话请求当前主分支的新 `resume` 代次，旧输出围栏仍生效。
- **删除分支**：同事务关闭该分支的基础 / 额外会话（`branch_deleted`），GET / SSE 意图不返回已删除分支；重试不得将已删除基础会话暗中搬到其他分支。

## 3. 数据模型

每条路由的**基础会话**就是成员行本身（`project_members` 上已有的 generation / request / cutoff / 回执 / `session_branch_id` / `session_mode`，另加 `session_closed_at`、`session_close_reason`、`session_activity_at`），绑定 `session_branch_id ?? 主分支`。基础会话所在分支以外的分支会话存新表 `branch_sessions`，每行一条：

| 列 | 说明 |
| --- | --- |
| `project_id`、`agent_id`、`membership_id`、`branch_id` | 唯一 `(project_id, membership_id, branch_id)`；FK (project, agent) 级联删除，同其他路由表 |
| `connector_id` | 开启时的选定端；选端变化时关闭全部分支会话（同 CB-C1 代次归 0） |
| `state` | `open` / `closed` |
| `generation`、`request_id`、`mode`（fresh / resume）、`history_after_event_seq` | 每个分支会话独立的代次与 cutoff，语义同 receiver-workspaces |
| `requested_workspace` | 开启时成员的期望目录（本期等于成员的 `requested_workspace`） |
| `receipt_json` | 该分支会话的工作区回执（同 `WorkspaceReceiptJson` 的形状，含 branch / native_history 等） |
| `report_json` | 最近一次 §7 报告里该分支会话的状态（session、activity、queue、active_turn、runtime、waiting_interaction_ids、last_outcome、error），带 receiver_instance_id 与 seq |
| `opened_at`、`closed_at`、`close_reason` | `close_reason` ∈ `idle` / `connector_changed` / `capability_lost` / `member_removed` / `hub_restart` / `branch_deleted` / `user` |
| `last_activity_at` | 最近的消息、回合、后台任务或审批活动时间；空闲计时的起点 |
| `generation_seq` | 每次开启 +1，用于幂等与晚到围栏 |

- **迁移**：只新建表与三列，不搬数据；现有路由的会话就是其基础会话，旧读端和旧接收端照常读成员行。只有声明 `branch_sessions` 的路由才会有 `branch_sessions` 行。
- **代次空间**：每个会话（基础会话与每行）的 generation 独立递增。所有带 generation 的接口（§7–§9）以 `(membership_id, branch_id, generation)` 为身份，**省略 `branch_id` = 该路由的基础会话**（旧接收端的基础会话就在主分支，行为不变）。
- **收件箱**：`inbox.branch_id`（可空，旧行为 null = 基础会话）。
- **不保存**：Hub 仍不保存原生会话 ID，也不保存消息以外的 Harness 文本。

## 4. 消息落点与投递

### 4.1 桌面发送

- `SendMessageCommand.branch_id`（新增，可选）：目标分支，必须属于本会话且未删除，否则 404 / 409 `BRANCH_CONFLICT`。省略时落主分支（旧客户端）。
- 新客户端在每个窗口里始终带上该窗口正在显示的分支；不再有“浏览中不可发送”的限制（CB-C1 浏览卡片作废，见 §11）。
- `expected_branch_id` 保留，作为 CAS：给出时必须等于 `branch_id`（或省略 `branch_id` 时等于主分支）。
- `parent_message_id`、`thread_id` 与卡片答复：要求目标在同一分支，否则 409 `BRANCH_CONFLICT`。不再要求目标在主分支。
- `context_branch_ids`：只能引用其他分支，不能引用发送目标自己；同群任意分支可引（第四轮决定 12A）。

### 4.2 发送即激活（同一写事务）

对目标分支 X 上每条自动参与的路由，在写入消息之前：

1. 路由未声明 `branch_sessions`：X 是主分支 → CB-C1 原行为；否则跳过，不写该好友的收件箱条目（§4.4），消息照常写入。
2. 已有 `open` 的 X 分支会话 → 刷新 `last_activity_at`。
3. 否则开启：generation+1、新 request_id、`history_after_event_seq` = 本消息写入前的最大事件 seq、mode 按 BS-4 取 `fresh` / `resume`；写 `receiver.session_requested`（payload 带 `branch_id`、`session_mode`），通知意图通道。

开启不检查其他分支是否忙碌：分支会话彼此独立。CB-C1 §5.2 的整体门禁只保留给主分支切换。

### 4.3 Harness 写入

- 自动参与路由的业务写沿用 `act:e<source-event>:n` 围栏。来源事件所属分支即落点。围栏同时校验该分支会话为 `open`，且 generation 与 cutoff 匹配；不匹配 409 `PARTICIPATION_STALE`。
- 自动参与路由的业务写一律需要来源事件（沿用现有围栏），因此没有“无来源事件的主动消息”。Harness 若显式带 `branch_id`，必须等于来源事件的分支，否则 409 `BRANCH_CONFLICT`。从未请求过会话（generation 0 且无分支会话行）的路由保持原来的不设围栏行为，落主分支。
- 手动 MCP 成员（无代次）的写入落主分支（已知边界不变）。

### 4.4 收件箱

- `inbox` 增加 `branch_id`，收件箱读取（HTTP `inbox`、legacy MCP `inbox_read`）的条目同名返回（旧条目省略 = 基础会话）。阶段 B 的模型面 `/mcp/model` 不提供 `inbox_read`；HTTP inbox 仍是 Receiver 的拉取入口，条目形状与分支字段不变。2a 中消息事件（含停止后的继续消息）带分支；卡片 / 审批的答复、关闭等事件不带，接收端按建卡时所在的会话路由。
- 投递对象按目标分支筛选：
  - 支持能力的路由：收到所有分支的事项，按 `branch_id` 路由到对应的分支会话。
  - 不支持能力的路由：只收到主分支的事项。
- 游标与 ACK 仍按路由（成员）单一递增，不按分支拆分。接收端要按 §10.3 处理“分支 A 的事项已处理、分支 B 的更早事项仍在排队”的情况。

## 5. 读取

| 读取 | 规则 |
| --- | --- |
| `participation/context` | 新增查询参数 `branch_id`（省略 = 主分支）。返回该分支的 messages、该分支会话的 `workspace`、`branch`；`context_version` 包含分支 ID 与该分支会话的 generation。 |
| `participation_receipt` | legacy 不变：仍按路由保存，只对应基础会话；模型面 `/mcp/model` 不暴露该工具。分支会话的就绪状态以 §7 报告里的工作区回执为准。 |
| `GET messages` / snapshot `recent_messages` | 新增可选 `branch_id`；省略 = 主分支（同 CB-C1）。 |
| `MemberView.workspace` | 仍为基础会话（旧读端）。分支会话状态由桌面专用 `IAdminService.GetBranchSessionsAsync` 读取：每位好友每个会话（基础 + 分支会话行）的 `branch_id`、`is_base`、`state`、`close_reason`、`workspace`、`foreground`、`idle_deadline_at`，以及不支持本能力的成员列表。 |
| `GetConversationBranchesAsync` | 每个分支增加 `session_summary`：开启的好友数、运行中数、后台剩余时间最短的截止时刻、不支持的好友数。 |

### 5.1 桌面分支重试

`RequestReceiverSessionCommand` 新增可选 `branch_id` 与 `expected_request_id`；省略 `branch_id` 保持基础会话旧行为。显式指定分支时必须给出该会话的 `expected_generation`，给出 `expected_request_id` 时也必须提供代次。成员 / 接收端 / 代次 / 请求发生变化返回 409 `PARTICIPATION_STALE`，未知或已删除分支返回 404，尚未开启的额外会话不由重试接口创建（仍通过发送即激活）。

重试只替换目标会话，返回其 `ReceiverWorkspaceView`，按 `resume_branch_session` 选择 fresh / resume。目标正在启动、回合 / 队列 / 卡片 / 后台任务未结束时返回 `RESOURCE_BUSY`；其他分支忙碌不阻挡额外分支的失败重试。原审批重置的 connector / receiver instance CAS 保持不变。

所有分支仍共享成员工作目录：额外会话重试不能 `change_workspace`；基础会话实际改变目录时仍有其他开启会话则返回 `RESOURCE_BUSY`，同路径重试不受该门禁影响。基础重试保持自己的绑定分支，清工作面板 / 当前任务只作用于目标分支。

### 5.2 桌面可信状态与汇总

`BranchSessionView` 新增 `connector_id`、`receiver_instance_id`、`session`、`activity`、`activity_since`、`queue`、`active_turn`、`waiting_interaction_ids`、`reported_at`、`turn_stop`。`turn_stop` 沿用停止视图的 `can_resume` 与 `resume_message_id`。额外会话的暂停 / 继续及后续输入门禁只对应该分支，不受基础会话另一回合影响；继续消息仍写回原分支。

桌面 `BranchSessionView.runtime` 是该会话经过校验的运行指标（沿用 `ReceiverRuntime`，包括本次会话的 Token、上下文与费用）。仅当前会话身份及活租约下的报告可提供；缺报、过期或尚无计量时为 null。界面切换所显示分支时重新计算全景，不能借用基础会话或其他分支的指标；公开 `session_summary` 与 Harness 参与上下文不增加此字段。

会话历史快照保留同一会话绑定最后一次已上报的 `context.compaction_count`。后续上报缺少次数时保留该值，已确认的 0 可以覆盖旧值。悬停卡优先显示当前计数，再读取该会话的历史值，只显示大于 0 的次数。旧次数不作为当前上下文占用。

桌面 `BranchSessionView.last_outcome` 与 `error` 使用同一报告身份围栏，类型分别为 `ReceiverOutcome` 与 `ReceiverError`。基础会话取顶层报告，其他会话取各自的 `branch_sessions[]` 元素。报告没有对应字段时保持 null，禁止借用其他会话或解释通用 `unknown` 为特定中断原因。两字段仅供桌面读取，不进入公开汇总、事件或 Harness 参与上下文。

当当前会话报告有排队消息、没有在途回合或待用户处理项，并且当前租约、会话代次与模型选择对应的回执为 `failed/catalog_changed` 时，桌面视图显示 `activity=blocked` 与 `error.code=model_unavailable`。队列计数保留。该错误由桌面查询据现有回执得出，接收端报告格式及公开汇总保持原有语义。收到新模型选择后，旧回执不再阻挡桌面显示实际队列状态。

报告必须属于当前 connector、租约持有实例与该会话代次 / request。最新路由报告缺少某分支、元素代次过期、租约过期、会话关闭时，该会话的实时状态为 null（未知），历史工作区回执可保留。`idle_deadline_at` 仅在已确认 ready 回执、可信 idle 报告、所有队列计数为 0、无回合 / 后台任务 / 待答卡片且在后台时提供；未知不能触发空闲关闭。

`session_summary` 字段为 `open_members`（所有开启会话，含工作区失败）、`running_members`（可信回合、排队、等待用户或后台工作，未知不计）、`idle_deadline_at`（该分支最早可信空闲截止时刻）、`unsupported_members`（该分支上不能参与的旧端好友数）。公开分支列表只暴露计数与截止时刻，不含实时报告明细。

## 6. 前台、后台与冷处理

### 6.1 前台

桌面专用 `SetForegroundBranchesAsync(projectId, branchIds)`。客户端在窗口显示、隐藏、切换分支时调用，传入当前所有可见窗口里显示的分支集合。只存内存；宿主退出即清空。私聊同样适用。

### 6.2 空闲

分支会话在下列条件**同时**满足时为空闲：

- 不在前台。
- 报告 `activity = idle`，`queue` 全为 0。
- 没有进行中的回合。
- 没有运行中的后台任务（receiver-background-tasks 的 live running）。
- 没有待处理的审批 / 提问。
- `last_activity_at` 之后没有新消息。

### 6.3 关闭

- **计时**：宿主后台服务每 30 秒执行一次 `IAdminService.SweepBranchSessionsAsync`（先 §6.4 再空闲关闭），启动时先执行 `CloseBranchSessionsForRestartAsync`（BS-7）。后台且空闲时长 ≥ 阈值的分支会话转为 `closed`（`close_reason = idle`），写 `receiver.session_closed`（payload `membership_id`、`branch_id`、`generation`、`reason`），通知意图通道。
- **阈值**：群设置 `idle_close_minutes`，默认 30，范围 5–30。私聊用全局默认。
- **接收端**：按 §10.4 以可再恢复的方式挂起原生会话。
- **晚到输出**：关闭后的输出 409 `PARTICIPATION_STALE`。
- **主分支会话也可以被空闲关闭**。旧接收端路由例外：它没有分支会话语义，不关闭，保持 CB-C1 行为。

### 6.4 后台审批超时

- 后台分支会话里的审批 / 提问卡片自创建（或该分支会话转为后台）起满 10 分钟仍未答复时，Hub 关闭该卡片：`state = closed`、`close_reason = expired`、`close_detail = background_timeout`，写 `interaction.closed`。接收端按“未答复即拒绝”处理原生请求（与停止回合时撤回卡片同一路径）。
- 卡片显示“后台超时自动拒绝”（客户端按 `close_detail` 识别）。Hub 同时记一次该会话的活动，之后按 §6.2 重新计算空闲。
- 分支回到前台时暂停计时，重新转入后台时重新从 10 分钟开始。

## 7. 接收端报告

`receivers.report` 新增 `branch_sessions[]`。只在 meta 与能力都开启后发送；顶层字段继续代表基础会话（可能不是当前主分支），旧 Hub 忽略新键前不会发送。

| 字段 | 规则 |
| --- | --- |
| `branch_id` | 必须是该路由当前 `open` 的分支会话，且不是基础分支（基础会话用顶层字段） |
| `generation`、`request_id` | 必须匹配该分支会话；不匹配的元素被忽略（`ignored[]` 回显），不影响其他元素 |
| `workspace` | 该分支会话的回执，规则同 CB-C1 §5.4 |
| `session`、`activity`、`activity_since`、`queue`、`waiting_interaction_ids`、`active_turn`、`runtime`、`last_outcome`、`error` | 同顶层字段的含义与校验，作用域是该分支会话；`active_turn.native_progress_at` 同样绑定该分支会话当前开放代次与轮次身份，代次变更/替换/关闭即清空，并在未协商读取端省略 |

- 每份报告必须包含该路由全部 `open` 的非基础会话。缺少或代次已过期的元素视为“状态未知”，清除旧实时报告，桌面不显示为空闲或沿用旧回合；已有工作区回执 / 历史 runtime 保留。
- 不额外限制 `branch_sessions[]` 条数；报告体上限沿用现有 1 MiB，CB-C1 的分支创建数量等既有限制保持不变。
- 基础会话已关闭时允许省略顶层 `workspace`，即使其代次非零且从未产生回执。不会捏造 ready / failed；若发送回执仍须匹配基础代次及 request。基础会话仍开启时非零代次必须提供回执。此例外只允许汇总报告描述其他开启会话；已关闭基础会话的业务输出、工作同步、轮次控制和 `active_turn` 仍返回 409 `PARTICIPATION_STALE`。
- 租约、`seq`、事件游标（`last_received_event_seq` / `last_handled_event_seq`）仍按路由，不按分支。

## 8. 其他接收端通道

下列接口都新增可选的 `branch_id`，省略 = 该路由的基础会话：

- `receiver-turn-controls/sync`（停止 / 继续）
- `receiver-work/sync`（工作面板、后台任务、会话任务推断）
- `receiver-model-settings/sync` 的路由回执：**2a 暂不支持**，回执仍只对应基础会话。模型覆盖按路由生效（CB-8），接收端对每个分支会话应用同一设置。
- `receiver-resources/sync`：远端资源浏览仍使用基础会话。自定义目录的其他分支按当前路径展示本机可访问的资源。
- 交互的 `receiver_context`

带 `receiver_context` 的原生卡片创建使用已验证会话的分支作为消息落点：显式 `branch_id` 属于该分支会话，省略时使用该成员的基础分支（可能不是主分支）。操作授权来源必须来自同一分支。审批答复、关闭与轮次控制仍按原生请求的身份归属；主分支切换不会把已有会话的卡片移到另一分支。

身份校验从 `(membership, generation)` 改为 `(membership, branch, generation)`，并要求该分支会话为 `open`。快照和记录按 `branch_id` 保存（工作面板、后台任务、会话任务已经是按分支的表）。

`GET /receiver-workspaces` 和事件流：`workspaces[]` 允许同一 `project_id` 出现多次。每项新增 `branch_id`，以 `(project_id, membership_id, branch_id)` 唯一。已关闭的分支会话不再出现；接收端据此挂起。不支持能力的路由仍只有主分支一项。

## 9. 错误

| 场景 | 码 |
| --- | --- |
| `branch_id` 不属于本会话或已删除 | 404 `NOT_FOUND` |
| `expected_branch_id` 与目标不符；回复 / 话题 / 卡片跨分支 | 409 `BRANCH_CONFLICT` |
| 写入、报告、同步指向未开启或已关闭的分支会话，或 generation 不符 | 409 `PARTICIPATION_STALE` |
| 报告的 `branch_sessions` 元素指向基础分支或重复 | 422 `VALIDATION_ERROR`（`field`） |
| `idle_close_minutes` 超出 5–30 | 422 `VALIDATION_ERROR` |

## 10. 接收端义务（声明 `branch_sessions = supported` 的前提）

1. **路由键**：本地状态按 `(project_id, membership_id, branch_id)` 区分分支会话：队列、在途回合、等待、工作面板、成本键、运行信息。同一路由的多个分支会话可以同时执行回合。
2. **意图**：按 `workspaces[]` 中每个 `(project, membership, branch)` 项开启或保持对应的原生会话。fresh / resume 及失败码沿用 CB-C1 §10.2。项消失即挂起该分支会话（§10.4）。
3. **事项路由**：按收件箱条目的 `branch_id` 把事项交给对应的分支会话。某分支会话未开启时，该分支的事项暂存，不丢弃；超过 cutoff 的旧事项跳过。ACK 仍只推进到所有分支都已处置的连续水位。
4. **挂起**：以可再恢复的方式离开原生会话（CB-C1 §10.3）。Codex `thread/unsubscribe`；DSH 保持闲置、不 `session/close`。挂起后不得再提交该分支会话的输出。
5. **持久映射**沿用 CB-C1 §10.1 的分支映射。主分支和非主分支的原生会话均保存在接收端私有状态，工作区无需会话文件。
6. **报告**：按 §7 报告全部 `open` 的分支会话；轮次控制、工作同步、模型回执、资源同步按 §8 带 `branch_id`。
7. **降级**：Hub 不支持（meta 缺省）时只运行主分支，行为与 CB-C1 一致。

## 11. 桌面界面

- **独立窗口**：每个分支可以单独弹出窗口，窗口绑定 (会话, 分支)。聊天、全景、后台任务、任务历史都按该分支显示。主窗口里切换分支只改变主窗口显示的分支，不切换 Harness。
- **发送即启动**：
  - 输入框在任何分支都可以发送。CB-C1 的“浏览中只读”和“启动此会话”卡片作废。
  - 群设置“切换聊天时同步切换好友会话”作废（迁移时忽略已存的值）。
- **分支状态**：标题区和分支列表显示每个分支的会话状态：
  - 运行中 N
  - 后台运行中 · 剩余 N 分钟
  - 未开启
  - 某好友的接收端不支持同时开启多个会话
  - 失败与重试沿用 CB-C1 §5.4
- **提醒**：后台分支有新消息时沿用群消息通知（规则 7），不自动弹窗。
- **前台上报**：窗口显示、隐藏、切换分支时调用 §6.1。

## 12. 被取代的 CB-C1 条款

| CB-C1 | 本文 |
| --- | --- |
| CB-1 每个 Project 只有一个活动分支，全员跟随 | BS-1 / BS-3：主分支 + 多条分支会话 |
| CB-4 新建 / 切换对每条路由发新代次 | 只对旧端路由和主分支切换保留；新端按 BS-4 发送即激活 |
| CB-5 忙碌整体拒绝 | 只用于主分支切换 |
| §3 消息写入活动分支 | §4.1 / §4.3 |
| §4 inbox 不按分支过滤 | §4.4 |
| §5.2–5.4 切换门禁与回执 | 回执规则不变，按分支会话适用；门禁只用于主分支切换 |
| §10.1 / §10.3 | §10.4 / §10.5 |
| 2026-11-04 浏览与 Harness 激活分离 | §11 发送即启动 |

## 13. 分期与兼容

1. **2a 服务端**：
   - 表与迁移、镜像。
   - 落点与发送即激活。
   - 收件箱分支筛选。
   - 参与上下文、报告、同步通道的 `branch_id`。
   - 前台与冷处理、后台审批超时。
   - meta 开关。

   旧接收端与旧客户端的回归必须全部通过；没有新端时行为不变。
2. **2b 接收端**：Codex、DSH 多分支会话路由（§10），协议 fixture + 临时目录验证。
3. **2c 客户端**：分支窗口、发送即启动、状态与前台上报。

## 14. 验证矩阵（摘要）

- **服务端**：
  - 迁移镜像。
  - 两个分支同时开启、互不串话（落点、收件箱、上下文、报告、同步各自隔离）。
  - 发送即激活 fresh / resume。
  - 旧端只在主分支、其他分支不投递并显示不支持。
  - 关闭后晚到输出被拒。
  - 空闲条件逐项、前台暂停、阈值范围。
  - 后台审批 10 分钟自动拒绝后再计时。
  - 能力消失降级。
  - 选端变化与成员移出关闭。
  - 宿主重启后恢复。
- **接收端**：
  - 两个分支会话并发回合。
  - 事项按分支路由与暂存。
  - 挂起后可恢复。
  - 报告全部分支。
  - 旧 Hub 不发新键。
- **客户端**：
  - 分支窗口独立。
  - 任何分支可发送。
  - 状态文案与剩余时间。
  - 前台上报。
  - 后台通知不弹窗。
  - 键盘 / UIA / 高对比度 / 窄窗。
