# 后台任务：Harness 自发的子 Agent 与后台命令（receivers.work 扩展，2026-11-05）

DTO：`shared/HarnessHub.Contracts/Receivers/BackgroundTaskDtos.cs`、`ReceiverWorkSnapshot.background_tasks`（`WorkDtos.cs`）；桌面接口：`IAdminService.GetBackgroundTasksAsync` / `GetBackgroundTaskHistoryAsync` / `SearchBackgroundTasksAsync` / `GetBranchReceiverWorkAsync`。业务版本 1.0，兼容新增，显式协商。

用户原话（2026-11-05）：“委托的概念完全丢弃，改为后台或者其它，并且不再需要用户审批，并且同样可以显示对应的任务信息列表，这是 harness 自发的……希望这个功能可以跟着当前会话，而不是显示全部的……搜索功能增强，可以查所有会话分支和后台任务中的记录。”

## 1. 是什么，不是什么

**后台任务** = Harness 自己启动、在当前回合之外继续运行的工作：

- `subagent`：Harness 派出的帮手（Codex collab `spawnAgent` / 子 Agent 线程；DSH `subagent` 工具）。
- `command`：留在后台运行的命令（DSH `bash`/`pwsh` 的 `run_in_background=true`，或前台超时后被转入后台的 job）。
- `other`：其他脱离当前回合的原生 job。

与已退役的委托（task-conversations.md 顶部说明）完全无关：**不产生 Task / Run / Proposal / 审批，不需要用户同意，不授予权限，不改变业务状态，不产生 Token / 费用**。它和 receivers.work、思考过程同级，是**接收端自述的桌面展示数据**：

- 只给桌面用户；HTTP / MCP 的任何读取、事件流、snapshot、参与上下文都不返回它，也不暴露“有没有”。
- 不进日志、错误响应（只说哪条规则不满足，不回显内容）和测试快照（测试只用固定假文本）。
- `title` / `detail` / `latest_activity` / `result` 由接收端先用 receivers.work 的密钥脱敏规则处理。
- 归属是“某位好友的帮手 / 后台命令”，不是群成员。

## 2. 协商

- Hub：`meta.entries.receiver_background_tasks = true`（同时要求 `receiver_work = true`）。
- Receiver：只有看到该 meta 才在快照里带 `background_tasks`；旧 Hub 的 `ReceiverWorkSnapshot` 拒绝未知字段，所以不能无条件发送。旧 Receiver 不发送时桌面显示空状态，不伪造。
- `background_tasks` 缺省或 null = 本次未报告（不清除已存历史）；空数组 = 当前没有后台任务（同样不清除已存历史）。
- `meta.entries.receiver_background_task_history = true` 允许 Receiver 在 `subagent` 项中上传 `operations`。桌面元数据仅向带 `X-HarnessHub-Background-Task-History: 1` 的客户端声明此字段，兼容旧桌面反序列化。
- `meta.entries.receiver_background_task_details = true` 允许接入端随每条操作附带可选摘要、状态、耗时和退出码。桌面和接入端均用 `X-HarnessHub-Background-Task-Details: 1` 协商明细字段。旧桌面收到原有三字段结构。
- `meta.entries.receiver_background_task_targets = true` 允许附带可选的文件目标与发送回执 ID。桌面和接入端用 `X-HarnessHub-Background-Task-Targets: 1` 协商这两个字段。未协商时沿用各自支持的原有操作结构。
- `meta.entries.receiver_display_metadata = true` 允许在 `ReceiverBackgroundTask` 中附带可选 `title_key`、`latest_activity_key` 与 `result_key` 供多语言展示；仅向带 `X-HarnessHub-Receiver-Display-Metadata: 1` 的调用方返回这些字段。

## 3. 同步（沿用 receivers.work §3 通道）

同一个 `POST /api/v1/projects/{projectId}/receiver-work/sync`、同样的身份 / 租约 / 代次围栏、revision 与节流。快照新增：

| 字段 | 规则 |
| --- | --- |
| `background_tasks` | ≤ 50；`id` 1–256 唯一、无控制字符；`kind` ∈ subagent / command / other；`status` ∈ running / completed / failed / cancelled / unknown |
| `title` ≤ 300、`detail` ≤ 4000、`agent_label` ≤ 200、`model` ≤ 200、`latest_activity` ≤ 300、`result` ≤ 8000 | 允许 `\n` `\r` `\t`，其他控制字符或不成对代理项 422 |
| `started_at` / `updated_at` 必填；`ended_at ≥ started_at`；`duration_ms`、`activity_count` null 或 ≥ 0；`exit_code` 仅 kind=command | 违反 422 `VALIDATION_ERROR`，`field` 如 `snapshot.background_tasks[3].result` |
| `operations` 可选，仅用于 `kind=subagent`，每项最多 256 条 | 每条包含 `{id, tool, at}`。`id` 在帮手范围内唯一，`id` 和 `tool` 均为 1–128 个 ASCII 字母、数字、下划线、点、冒号、斜杠或连字符，`at` 为 UTC 时间。可选字段有经过脱敏的单行 `summary`（最多 240 字符）、沿用 receivers.work 的 `status`、毫秒 `duration_ms`（0 至 31,536,000,000）及命令 `exit_code`。 |
| `operations[].files` 可选，最多 8 项 | 文件目标由该帮手的原生工具事件提供。每项 `{path, kind, previous_path?, added_lines?, removed_lines?}`，`(path, kind)` 唯一。路径沿用 receivers.work 的规范化、脱敏与长度限制。`kind` 为 read / list / search / added / modified / deleted / renamed。`previous_path` 仅用于 renamed，行数仅用于变更且为非负整数。仅收到调用时，文件仍可作为目标展示，状态按原生事件判定。 |
| `operations[].message_id` 可选 | 从同一帮手的 Hub `messages_send` 成功回执取非空 UUID。桌面按原会话与分支定位消息。操作记录只保存上述诊断字段，原始参数、补丁正文、工具输出、消息正文和思考留在原有来源。 |

接收端在限额内裁剪：任务超过 50 个时保留全部 running，再按 `updated_at` 保留最近的；`result` 超长保留末尾并置 `result_truncated=true`；`detail` 超长保留开头。

后台命令以原生状态、退出码和有限结果作为进度信息。原生来源提供活动计数或最近活动时，同时保留并展示。命令结果可来自已采集的原生终态通知或经归属校验的只读查询，保留原生截断标记。

**接收端的观察规则**（接收端实现，界面不得表述为 Harness 声明）：

- 后台任务不随回合结束被改成 unknown（与 receivers.work 的 items 不同）；只有原生报告结束、失败、取消或接收端确认原生会话已被替换时才改变状态。原生会话被替换（新 `session_key`）时快照里的列表清零，但 Hub 已存历史保留。
- 计划尚未出现时也照常发送（后台任务不归属计划步骤）。
- 接收端重启后从持久状态恢复的 running 任务改为 unknown（原生进程已随接收端重启，状态不再能确认）；首个终态生效，已结束的任务只在原生明确重新开始时回到 running。
- DSH 的 `subagent` 类 job 只更新已识别的帮手（先按 id，再按运行中且标题相同），匹配不上时不新建，避免同一帮手出现两条。
- Codex：`collabAgentToolCall` 和 `subAgentActivity` 确认帮手身份和状态，已确认子线程的工具 item 计入活动。命令在原回合结束后由 `thread/backgroundTerminals/list` 按 item ID 和 process ID 确认。完成事件或已保存的对应 item 提供终态、退出码与输出；终端消失且无完成证据时状态为 unknown。
- DSH（ACP）：`started subagent <id>` 确认帮手。`started background job <id>` 或 `moved to background job <id>` 确认命令。接收端使用原生 `job/settled` 和按会话归属的只读输出查询，恢复时可用仍保留的原生通知预览。原生查询不可用时仍可接收兼容版本的终态通知。
- Claude Code：命令状态来自命令任务的 SDK 生命周期。在已经确认的同一任务和运行身份下通过原生 SDK 控制查询读取有限输出，原生摘要作为兼容回退。
- Antigravity：从父会话原生完成回执读取状态、退出码和结果预览。长输出保留原生截断信息。

## 4. 存储

- 每条任务一行 `receiver_background_tasks`：(project_id, membership_id, branch_id, session_key, task_id) 唯一；另存 agent_id、connector_id、receiver_instance_id、generation、kind、status、started_at、updated_at、received_at、`task_json`。分支取法与 receivers.work 相同（`ConversationBranches.SessionBranch`）。
- 只有被接受的同步（revision 前进）才写入：快照里出现的任务按唯一键 upsert（完整替换该行）；快照里没出现的已存任务**不删除**（历史）。`background_tasks` 不保存进 `receiver_work.snapshot_json`。
- 帮手的 `operations` 随相同任务行合并。重复 ID 保留首次接受的工具与时间，同一个工具的后续报告可补齐明细和完成状态。已记录的终态不受重放的运行状态覆盖。Hub 按时间保留最近 256 条，同时刻按 ID 排序。快照省略、传 null 或重复传空数组均不清除历史。操作和任务行一起过期。
- 每个 (project, membership, branch) 最多保留 200 行，超出时删除 `updated_at` 最早的。Hub“重置会话”不删除历史行（它们之后显示为“上次记录”）；成员移出时级联删除；项目归档保留；分支删除后列表与搜索都不再提供。

## 5. 桌面读取

- `GetBackgroundTasksAsync(projectId, branchId)`：仅桌面用户；`branchId = null` 取活动分支；分支不属于该会话或已删除 404。返回该分支所有好友的任务，`agent_name` 取当前好友名；`live = true` 仅当这一行的 connector、receiver_instance、generation 与该成员当前选定接入端、活租约、代次一致，且 session_key 等于该路由在该分支当前 receiver_work 行的 session_key。排序：live 的 running 在前，其余按 `started_at` 倒序。
- `GetBackgroundTaskHistoryAsync(projectId, branchId, membershipId, sessionKey, taskId)` 走现有已认证的 `POST /desktop/v1/rpc/admin`。参数可从后台任务列表取得。返回 `operations`（保留窗口内旧到新）。null 表示该帮手未报告操作历史，空数组表示报告时没有已观察操作，找不到该分支中的帮手则返回 404。后台任务列表和搜索响应省略操作历史。
- 非 live 的 `running` 界面显示“状态未确认 · 上次记录为运行中”，不能显示成仍在运行；非 live 行整体标“上次”。
- **跟随当前会话**：桌面只请求正在查看的分支（群里本地浏览的分支，私聊为活动分支），切换 / 浏览分支时清空并立即重读，迟到的其他分支结果丢弃。
- `GetBranchReceiverWorkAsync(projectId, branchId)`：与 `GetReceiverWorkAsync` 同语义，但读取指定分支，让全景工作面板在浏览未激活会话时也显示该分支保存的工作快照（`current` 规则不变）。

使用已连接的桌面客户端查询单个列表项：

```csharp
var history = await admin.GetBackgroundTaskHistoryAsync(
    tasks.ProjectId, helper.BranchId, helper.MembershipId, helper.SessionKey, helper.Task.Id, cancellationToken);
```

## 6. 搜索

`SearchBackgroundTasksAsync(projectId, query)`：仅桌面；关键词规则、ASCII 大小写不敏感、摘要（≤ 320，MatchStart/MatchLength）与 conversation-search.md 的正文搜索相同；覆盖该会话所有未删除分支；按 title → detail → result → latest_activity → agent_label 取第一个命中的字段；按 `started_at` 倒序最多 100 条，`truncated` 表示还有更多。查询词不进日志、URL 或事件。

## 7. 验证

服务端：meta、校验与限额、只在 revision 前进时 upsert、不在快照里的历史保留、200 行裁剪、分支归属、live 判定（换实例 / 代次 / session_key / 离线）、删除分支后不可见、HTTP / MCP 不可见、搜索字段顺序与摘要。Receiver：Codex collab / subAgentActivity / 子线程活动、DSH subagent / 后台 job / 完成通知解析、回合结束不改状态、持久化与恢复、旧 Hub 不发送。WPF：标题栏后台按钮与运行中计数、浮层列表（空态、运行中计时、展开详情、上次记录）、跟随浏览分支、搜索结果“后台任务”分组、深色 / 高对比度 / 减少动态效果 / 窄窗。
