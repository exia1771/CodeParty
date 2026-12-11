# 聊天列表的活动历史（desktop timeline activities，2026-12-11）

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
- 只保存枚举类别、可证的安全固定标签/类型和必要引用，不保存自由 title、raw tool command/params/query/path/Prompt、隐藏或公开思考正文、result、完整 plan 文本或消息副本。泛型工具无可信短标签时 Summary=null，由 UI 本地化 Subtype；实际 Skill 可用固定 Skill 标签。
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
