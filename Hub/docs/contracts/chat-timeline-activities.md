# 聊天列表的活动历史（desktop timeline activities，2026-12-11）

## 第一阶段：投递与活动归属（桌面）

独立能力 `entries.activity_attributions`：客户端和 Receiver 的 meta 请求声明 `X-HarnessHub-Activity-Attributions: 1`；未声明时不返回该能力。新 Receiver 只有在该能力和 `timeline_activities` 同时存在时才发送新增证据。普通业务 JSON、聊天消息与审批的实体 ID、授权范围及操作路径不变。

- 逻辑轮次键为 `(branch_id, membership_id, action_id)`；`action_id` 是实际投递源事件 `e` + UUID N 格式。广播到不同好友仍是不同轮次。`execution_id` 标识真实执行尝试，native `turn_key` 标识原生轮次观察，均不代替投递源 ID。插入消息、自动续跑沿用 Receiver 已确认的源 action；未取得归属证据时不补猜。
- work sync 可附 `timeline_attribution[].source_event_id`（必须同时有原生 `turn_key`）、`timeline_plan_source_event_id`（必须有 `timeline_plan_turn_key`）以及 `background_attribution: [{task_id, source_event_id}]`。只引用本次实际 snapshot 中的 item/task，保留既有数量、体积与身份围栏。原生审批可以在已验证 `receiver_context` 的创建请求提供 `activity_source_event_id`，仅作展示，不形成授权。
- Hub 按实际 `EventRecord` 与 `InboxEntry`、项目/分支验证证据。绑定了 route 的 InboxEntry 使用原 membership/connector；agent-addressed directed InboxEntry 使用源事件之前真实的 member_added/member_removed 事件确认 membership generation，不迁移原投递路由。跨分支、未知或清理前的源不产生可见映射。同一活动/后台任务首个已确认源不会被后续完成、重放、旧 Receiver 省略字段或后来的 turn 覆盖。历史已在保留上限外/清理范围内、旧端未报或适配器无法精确确认的来源保持未知。
- `IAdminService.GetActivityAttributionsAsync(projectId, branchId, ActivityAttributionQuery, CancellationToken)` 仅认证桌面 RPC，查询四组已取得的真实 ID（每组最多 200）：`Turns` 为 `(MembershipId, ActionId)`；`MessageIds` 为文本/卡片消息 ID；`ActivityIds` 为工具/计划观察的稳定 ActivityId；`BackgroundTasks` 为 `(MembershipId, SessionKey, TaskId)`。结果 `ActivityAttributionPage(ProjectId, BranchId, Turns, Messages, Activities, BackgroundTasks)`；共同值 `ActivityTurnAttribution(MembershipId, AgentId, ActionId, SourceEventId, SourceMessageId?, AnchorMessageId?)`，后三组分别以 `MessageId`、`ActivityId`、`BackgroundTask` 加 `Attribution` 包装。
- 输出消息依据其原始 message.created 的 command 及合法 `act:<action_id>:<n>`、卡片原生来源证据或既有 operation source；不是根据 client_message_id、回复位置、消息时间或最新活跃成员推导执行。逐个追溯好友接力的实际源事件；真实主楼仅可作为用户会话位置证据。`SourceMessageId` 是直接源消息或答复的卡片消息；`AnchorMessageId` 是可见且已证明的用户消息/主楼。缺映射或 null 均为未知，保留原实时位置；按稳定 ID 可加载尚未显示的主楼。不得利用查询返回的投递证据自行认定一个未观察到的 turn 已执行。
- UI 保持分支及分页请求代际检查，历史已确认的映射按上述键缓存；旧 Hub 能力缺失时不调用新接口。活动历史依旧是 partial：无公开输出、无已捕获活动、无可用当前/末次轮次报告的旧轮次不能由查询补造。已确认的真实阶段继续使用原 SessionTask 数据，不以单个 turn 归属代替阶段本身。

列表消费补充：

- `TurnKey` 永久可空，`receiver_observed` 仅证明时间来源而不证明原生 turn。只有相邻、同 `(BranchId, MembershipId, SessionKey, TurnKey)` 且 TurnKey 非空的工具/Skill 才可以聚合；空值不要按同好友/会话或时间聚合。逻辑 action 可包含多次原生 turn，不能代替空 TurnKey 证明同一原生活动。
- `SessionTaskId` 非空为已经观察到的真实阶段归属，`PlanEntryId` 仅在该阶段与 `PlanUpdatedAt` 的实际计划版本内有效。空值表示无可靠归属（未计划、清空、旧记录或证据缺失），不得补给当前/最近阶段。折叠阶段不能打乱其他好友的全局实际时间顺序。
- 涉及我使用直接 `ReplyToMessageId` 查询目标自身 `MessageView.AuthorKind/AuthorAgentId`；`ParentMessageId` 是展平后的 thread root，不是所有回复的直接目标。目标未加载可按稳定 ID 查询同分支可见消息；未知/不可读取不猜。`GetInteractionsAsync(projectId, "pending", cursor)` 是项目级且状态在读取时过滤，按卡片真实 `MessageId` 的分支及可见性筛选、按 `InteractionId` 去重；只有持续跟随 `NextCursor` 到 null 才是全量，空页不代表结束。未完成分页时待处理数为部分或未知，卡片处理实体和路径不变。

## 1. 权威来源与覆盖

聊天列表不是新的消息/审批系统，以下数据的身份、状态及详情一律沿用原权威入口：

| 展示 | 来源/稳定键 | 覆盖与详情 |
| --- | --- | --- |
| 消息、直接回复、附件、待确认/已确认审批 | 原 `MessageView` / desktop interaction envelope、消息 ID、thread root 与实际 reply target | 原消息分页、SSE、权限、计数、已读不变；不复制到活动账。 |
| 阶段 / 会话任务 | `IAdminService.GetSessionTasksAsync(projectId,branchId)` / `TaskId` | declared/inferred 区分，真实 StartedAt/EndedAt/UpdatedAt；每 route 保留 100 个任务，末次计划（每步有界）。不按轮询重新创建阶段。 |
| 后台命令 / 子代理 | `GetBackgroundTasksAsync` / membership、branch、session_key、task.id | 每 route 历史 200；原详情/操作历史按需读取。不搬运任务 prompt、detail、result、输出。 |
| 工具观察、真实计划调整 | 新 `GetTimelineActivitiesAsync` / ActivityId, Sequence | 内存快照不等于完整事件流。只有已接受的真实观察可追加，未知时序/归属保留未知，不从最终计划或旧库填造历史。 |

新活动账仅 desktop 可读；不写 Project/EventRecord 业务事件，不进入 HTTP/MCP 读取、参与上下文、消息正文、消息计数、已读/mentions、审批/执行权限。活动摘要不是费用/Run/Token 记录。

## 2. Receiver → Hub（可选归属补充）

沿用原 `POST /api/v1/projects/{projectId}/receiver-work/sync`、完整身份/租约/工作区 generation、session key 与 revision 围栏，不改变旧 WorkSnapshot 结构或 ACK。新 Receiver GET meta 声明 `X-HarnessHub-Timeline-Activities: 1`，只有 `entries.timeline_activities=true` 才可附：

- `timeline_attribution`（最多 256）：`[{item_id, turn_key?, skill?:true}]`，item_id 必须准确引用本次发送的非 thought、非生成标记 work item。turn_key 为对实际 adapter 工作事件中的本次工作 session/turn ID 的命名空间 SHA-256 小写十六进制（64 字符），不上传原生 turn ID、不借用邻近的消息/轮。Claude 真实 native `Skill` tool_use 才提供 `skill:true`；已 mount/启用的 Skill、文件读取或模型文字不算 Skill 执行。
- `timeline_plan_turn_key` 可空：仅当前已观测 plan 变化具有明确 work event turn identity 的情况（和 plan_updated_at 一起）。未报告、恢复时未能验真的历史、DSH/MiniMax 等本次事件无法确认归属时缺省；不从 route.currentSource/时间推断。
- 归属内存有界，仅附于真实 outgoing snapshot 所保留的 item，随裁剪/新 session/能力撤回释放；不新增 WorkStore/Memory 磁盘内容。旧 Hub 不宣告能力，原同步结构不变；新 Hub 接受旧 Receiver 无归属的快照（partial）。

## 3. 持久观察

在当次 work sync 已通过原身份/revision 校验后、同一写事务内 append 安全活动摘要。不是每次轮询一条通知。

- 工具项从已观察的 native work item 投影：保留稳定逻辑 ActivityId（项目、成员、分支、connector、session、原生 item identity 的不透明散列）及状态、来源观察开始/结束时刻、可用 duration（观察时间而非模型精确请求计时）。同一 ID 的有意义更新追加新 Sequence，原位更新由客户端做；相同观察与旧 revision 忽略。已终态不推断重新开始；缺项、截断/掉线/新 session 不推出成功/失败。排除 hidden thought 和 live generation-only（waiting/reply/plan/tool_preparation）标记，即使旧端省略 structured label；不把这些标记当作已执行工具。
- 通用时间线只返回枚举类别、可证的安全固定标签/类型和必要引用，不保存自由 title、raw tool command/params/query/path/Prompt、隐藏或公开思考正文、result、完整 plan 文本或消息副本。泛型工具无可信短标签时 Summary=null，由 UI 本地化 Subtype；实际 Skill 可用固定 Skill 标签。
- `SessionTaskId` / `PlanEntryId` / `PlanUpdatedAt` 仅在工作 item 确实归属已观察的计划步骤且可核实时附带。首次归属以该计划版本的实际观察为准，计划不变时只使用对应已保留的 plan observation（不读取刚被声明的新任务来认领旧 item）；未知/无计划保持 null。plan entry index 仅在该观察计划版本有效，不是跨计划的稳定身份。TurnKey 仅由上节明确证据补充，后续缺失不篡改已核实归属。
- 每次确实变化的可观察计划（本次接受 revision，比较 prior 同 session plan 的实际 identity/text/status，**不新写明细文本**）生成独立 `Kind=plan` 行，Subtype initial/adjustment/cleared，实际 StepsTotal/StepsCompleted/StepsInProgress。已知 PlanUpdatedAt 用其观察时刻，否则明确 Hub observed；近邻时间绝非消息或轮因果。最终/末次 PlanJson 不能恢复过去所有调整，升级不虚构回填。它不是另一 SessionTask/阶段。
- 版本记录以 SQLite 自增 sequence 分页，每 route 最多 2000 个**保留的观察版本**，每 accepted sync 最多 256 个工具观察，计划变化单独保留。源快照本身会节流、裁剪，未上报的变化无法复原；始终 Coverage=partial。分支/成员、项目/租户隔离；历史清除遵循该分支 existing clear cutoff 并以首个观察的项目事件位置为可见性围栏（不是因果 anchor）。缺失旧逻辑项记录时，只有能确认源观察时间晚于精确清空事件时间才进入新历史；旧快照恢复/时钟不明不能复活清空历史。没有采集到的历史不能等同无活动。

## 4. 桌面读取

`IAdminService.GetTimelineActivitiesAsync(Guid projectId, Guid branchId, TimelineActivityQuery query, CancellationToken=default)`（认证 desktop RPC）。`X-HarnessHub-Timeline-Activities: 1` 显式 opt-in meta `entries.timeline_activities`；旧桌面不接收新增字段，新桌面对旧 Hub 不调用该方法。Capability 仅指读契约存在，不承诺任何 Harness/历史完整度。

`TimelineActivityQuery(BeforeSequence?,AfterSequence?,Limit=100)`，互斥且 exclusive（max 200）。`TimelineActivityPage(ProjectId,BranchId,Items,HasMore,LatestSequence,NextSequence?,Coverage="partial")`。初始/向前历史按 Sequence 倒序；增量按 Sequence 正序。Items 为有界保留的 immutable change observations，不移位复用 sequence。NextSequence=本页实际边界（历史最小/增量最大），分页必须沿该值；LatestSequence 是独立首屏 high-water，不得以 LatestSequence 跳过尚未读的增量页。空或 partial 不代表零调用。

沿用桌面活动/工作状态的刷新节奏进行增量读取，不新建业务 SSE 事件、向模型提供历史或单独高频轮询。仅在列表已启用且 Hub 宣告该能力时查询。

`TimelineActivityView`：

- Sequence long（每条观察版本）、ActivityId string（逻辑稳定 key）、AgentId、MembershipId、BranchId、SessionKey。
- Kind tool/plan；Subtype command/edit/read/search/fetch/tool/skill 或 initial/adjustment/cleared；Status（观察状态）、Summary?、StartedAt、EndedAt?、ObservedAt（Hub 收到观察时间）、DurationMs?、TimeSource receiver_observed/hub_observed。
- 可选 SessionTaskId、PlanEntryId、TurnKey、StepsTotal、StepsCompleted、StepsInProgress、PlanUpdatedAt。

UI：通过 ActivityId upsert、Sequence 大者优先；两个分页 cursor 分开并依照 branch+activation generation 围栏。分支 `history_cleared_after_seq` 变化时与消息清空一致，清空本地活动集合和 cursor、拒绝旧 in-flight 分页并重新首屏读取，不能只做增量 upsert。独立 ChatItem，不把活动塞进消息或审批列表，不改变消息历史 cursor、thread 结构与计数。多源按各自可靠时间+稳定 key 插入/重排；不得把活动历史盲 prepend 到消息页。TimeSource=hub_observed 要显示观察时间；计划/活动缺证据可不分组，详情无保留明细时明确不可用。

## 第一阶段增量：聊天历史快照

独立能力 `entries.chat_activity_snapshots` 通过 `X-HarnessHub-Chat-Activity-Snapshots: 1` 声明；旧端缺少能力时保持未知，不调用新桌面 RPC。Receiver 只在该能力存在时附加用量证据 `activity_source_confirmed`，旧用量 wire 与既有账本统计不变。

上下文数值通过 `X-HarnessHub-Chat-Activity-Snapshot-Context: 1` 协商。桌面检测到 `entries.chat_activity_snapshot_context` 后才在快照查询中设置 `include_context: true`。Hub 保存同一路由报告中与活动轮次对应的最新上下文观测，返回原始数值、窗口和质量标记。历史记录缺少观测时省略 `context` 字段。

桌面客户端同时发送两个请求头，桌面 RPC 按各自的请求头返回对应的可选字段，查询参数不变。

- `X-HarnessHub-Chat-Display-Anchor: 1` 返回最新位置 `display_anchor`（`message_id`、`received_at`），兼容只认识单个位置的旧桌面。
- `X-HarnessHub-Chat-Display-Anchors: 1` 返回 `display_anchors` 数组，按回执时间升序列出同一轮已确认的追加位置，包含最新位置。没有可见的追加位置时省略。老服务缺少数组时，客户端仍可使用单个位置。

Hub 只在同一份报告包含活动轮次和已校验的追加回执时，按项目、分支、成员和轮次记录用户消息位置。追加事件须晚于原触发事件，回执时间不得早于当前执行开始时间。重复回执按消息 ID 去重，较早的回执可补齐中间位置，不覆盖较新的位置。升级旧库保留当时已记录的最新回执，无法补推缺失的中间位置。历史分页和按轮次查询均返回该轮可见的位置，清空历史后不恢复旧位置。

活动气泡可随追加回执转向新消息。聊天回复按服务端主楼 ID 平铺，同一楼共用一处分割线和计数，逐条保留直接回复对象。活动气泡显示原消息时占用该消息的位置，切换后有回复的主楼和楼内原消息在原位恢复普通样式。历史翻页、迟到的活动归属和重载不改变消息父级、原始投递归属、事件与审批权限。

活动气泡优先显示本轮最新消息，展开的实时回复留在其原有位置。没有本轮消息时，气泡显示最近的活动摘要，没有活动时收起正文行。历史状态在图标旁显示文字。普通气泡和活动气泡的长正文都按实际换行收起到十行，可以展开查看全文。

- 每个真实逻辑轮次 `(branch_id, membership_id, action_id)` 最多一条观察记录，来自已接受的实际 active_turn 或可证实的回复/无公开回复 outcome。单纯投递、skip、断线及消失不构成开始或完成；failed/unknown 仅更新已有执行观察。source 仍以真实投递、原成员身份、分支及清历史 fence 校验。每 route 保留 2000 个观察，历史裁剪及未观测的部分均为 partial。
- 每次实际变化且有确证源的 plan 版本复用现有 timeline 记录保存有界、经既有工作快照校验的 checklist；旧 plan 仅保留当时已记录的计数，绝不将当前 SessionTask.PlanJson 回填旧版。清空计划的实际版本可返回空 entries；null 表示未记录明细。
- 用量仅读取已有 native completed-turn ledger，Receiver 必须同时确认原生样本身份与已接受 native turn 的源绑定，Hub 再验证投递与分支。旧账本没有确证不回填归属；不复制用量、工具正文、消息、卡片或实时 runtime。原估算口径保留；无历史证据的 context、速度、用时等不能用实时值或零代替。

`IAdminService.GetChatActivitySnapshotsAsync(projectId, branchId, ChatActivitySnapshotQuery, cancellationToken)` 只读桌面授权。Query: IncludeHistory=true，BeforeSequence/AfterSequence 互斥且 exclusive，Limit=100（1..200）；Turns 为最多 200 个 `ActivityTurnRef(MembershipId,ActionId)`。历史向前按 sequence 倒序，增量按正序；详情查询 IncludeHistory=false，亦可与历史页同请求，去重键为 branch+membership+action。只返回有真实观察/计划/确证用量的条目，不以投递或请求本身制造历史。

`ChatActivitySnapshotPage(ProjectId, BranchId, Items, HasMore, LatestSequence, NextSequence?, Coverage="partial")` 的分页游标只覆盖历史观察条目；指定详情不计入分页。NextSequence 为该页实际边界，LatestSequence 为现存观察的 high-water（不是日期）；详情查询无 NextSequence。观察可能更新而不产生新 sequence，刷新已显示详情用 Turns，不能只依靠增量游标。

每条 `ChatActivitySnapshotView` 的 Attribution 沿用此前稳定归属契约；Sequence、FirstStartedAt、ObservedAt 可空。LastExecution、LastOutcome 是独立历史观察而非当前 live 控制态，未观测结束不能显示已完成或把历史停止指向新轮。Plan 是该真实 action 最近实际版本；Usage 是确证完成的原生用量样本（最多 100，超出 UsageHasMore=true），不冒充会话总计。未知不补造，旧记录保留原时间位置，清历史后不恢复，列表的全局 timeline 与现有 steer/stop/审批路径保持不变。

## 成员历史轮次

桌面端在请求中发送 `X-HarnessHub-Member-Turn-History: 1`，收到 `entries.member_turn_history = true` 后可调用只读的 `IAdminService.GetMemberTurnHistoryAsync(projectId, branchId, membershipId, query, cancellationToken)`。缺少能力时不调用此方法。旧客户端未发送该头或版本不匹配时，元数据省略此字段。此能力不改变 Receiver 用量上报、活动快照和仪表板的统计规则。

- 每行对应当前项目、分支、成员代次和好友的一个已入账原生轮次。按项目所属团队匹配，分支专属成员只允许查询该分支。项目已归档、分支已删除、成员已移除或作用域不符时返回 `NOT_FOUND`。
- 汇集该成员所有接收端的记录，用 `(connector_id, turn.entry_id)` 区分条目。分身独立展示。保留已有 Run 覆盖的账本条目，不另外拼入 Run。没有确定分支的旧条目不归到当前分支。
- 未清除过历史的分支可展示有确切归属的用量，即使它没有逻辑行动锚点。清除后仅当 Hub 在写入时已核实原生轮次与对应投递的关联，且来源事件序号严格大于该分支的 `history_cleared_after_seq` 时才可见。完成时间、观察时间和上报时间都不能替代投递证据。
- 查询参数 `limit` 默认 20，范围 1 至 100。首次查询省略 `before` 或传 null。按 `occurred_at` 倒序排列，缺失时使用 `observed_at` 排序并保持 `occurred_at` 为空。同一时间按 `entry_id`、`connector_id` 倒序排列。
- 返回 `items`、`next_cursor` 和 `total_count`。计数是本次读取时可见的已上报记录总数。每项含 `connector_id` 及 `turn`，后者沿用 `ChatActivityUsageView`，含用量、已报告的模型、耗时、吞吐与估算费用。默认响应不含会话键、原生轮次键、消息、提示词或工具正文。
- Receiver 和桌面端分别以 `X-HarnessHub-Member-Turn-Snapshots: 1` 协商 `entries.member_turn_snapshots`。桌面仅在支持时请求 `include_snapshots: true`。可选的 `items[].snapshot` 只在有可展示证据时出现。旧网关、旧接收端和没有确切关联的旧记录继续显示用量。
- 新 Receiver 仅在已确认原生用量与投递来源、启用活动快照时随用量附上 `turn_snapshot`。其中 `timeline_turn_key` 使用该原生轮次的工作时间线键，账本键和去重规则保持不变。可选 `received_event_ids` 最多 16 个，只含该轮实际收到的触发和已确认插入事件。自动续跑不重复记录触发消息。可选 `subagent_count`、`subagent_labels` 记录该轮直接启动的子代理数量及已脱敏的名称（最多 20 项，各 80 字符），不传子代理提示词或原生 ID。
- Hub 校验投递及清除边界后保存引用。桌面只读该页可见的消息摘要、启动时采集的子代理信息，以及同项目、分支、成员、好友、连接器、投递事件和时间线轮次键的命令与最后一份含任务的计划。同轮清空计划保留已观察的任务，清空分支历史则按清除边界隐藏整轮。命令版本按活动 ID 去重。仅成员历史可读的命令预览取自已脱敏的工作项，命令及消息预览各限 160 字符，不改变通用时间线返回字段。裁剪、缺报、无法核实的记录不从当前任务或邻近轮次补齐。
- `next_cursor` 为空表示已读完。否则将其原样传给下一次查询的 `before`，从边界条目之后读取更早的轮次。游标只在当前作用域和可见历史内有效，失效返回 `INVALID_CURSOR`。切换成员、分支或清除历史时重置客户端分页和在途结果。
