# 会话工作面板：改动文件与 Harness 任务列表（receivers.work，2026-11-03）

2026-11-05：快照可选携带 `background_tasks`（Harness 自发的子 Agent / 后台命令），见[后台任务](receiver-background-tasks.md)；桌面可用 `GetBranchReceiverWorkAsync` 读取正在浏览的分支。

2026-11-06：工作快照的 `current` 和后台任务的 `live` 按各自分支的开启状态、代次和实例判断。Hub 重启后，旧代次的快照仍可供桌面作为上次记录读取，恢复后的会话可用新代次和从 1 开始的 revision 替换它。

2026-11-06 起，快照可在协商后携带 `unplanned_activity`。桌面独立显示无计划活动，计划和任务推断仍只读取实际计划。

2026-11-05：被接受的快照同时用于推断会话任务边界（计划整张替换 → 新任务，新 `session_key` → 当前任务中断），计划快照（不含思考文本）留存为任务历史，见[会话任务](session-tasks.md) §4。接收端无需改动。

2026-11-04：快照按分支保存，桌面只读活动分支，切换分支不删除，见[会话分支](conversation-branches.md) §8。

DTO：`shared/HarnessHub.Contracts/Receivers/WorkDtos.cs`；服务接口：`IReceiverWorkService`（接收端同步）、`IAdminService.GetReceiverWorkAsync`（桌面读取）。业务版本 1.0，新增能力全部显式协商。

## 1. 目的与边界

桌面全景右侧显示当前原生会话的：

- **改动文件**：会话内 Harness 新增 / 修改 / 删除 / 重命名的文件，`+N −M` 行数，按最近修改时间倒序；不重置原生会话就一直累计。
- **Harness 任务列表**：Harness 自己生成的计划（ACP `session/update` 的 `plan`，Codex `turn/plan/updated`），当前进行中的一项高亮，“Step 2 of 8”。
- **每项任务的过程**：思考、命令（状态、退出码、用时）、编辑的文件和行数、读取 / 搜索 / 抓取等工具调用及时间。
- **无计划活动**包括开始时没有可归属计划步骤的命令、编辑和其他工具活动。

这是接收端**自述的桌面展示数据**，与 acp-participation §15 的思考过程同级：

- 不产生 Task / Run / Token / 费用，不授予权限，不改变业务状态。
- 只给桌面用户。HTTP / MCP 的任何读取、事件流、snapshot、参与上下文都不返回它，也不暴露“有没有”。
- 不进日志、错误响应（错误只说哪条规则不满足，不回显内容）和测试快照（测试用固定假文本）。
- 命令、标题、思考文本由接收端先用已有的密钥脱敏规则处理（Hub Token、Harness API Key、名称含 TOKEN/KEY/SECRET/PASSWORD/CREDENTIAL 的环境变量值）。
- `kind=thought` 的 `text` 只在好友 `show_thoughts = true` 时发送；服务端在 `show_thoughts = false` 时丢弃收到的思考文本（保留条目与时间）。`ClearAgentThoughtsAsync` 同时清除该好友工作快照中的思考文本。

## 2. 协商

- Hub：`meta.entries.receiver_work = true`。
- Receiver：只有看到该 meta 才同步；旧 Hub 下行为与此前完全一致。旧 Receiver 不同步时桌面显示空状态，不伪造。
- Hub 另声明 `meta.entries.receiver_work_unplanned_activity = true` 时，Receiver 可在快照增加 `unplanned_activity`。字段缺省或为 null 表示未上报；旧 Receiver 的快照仍有效。
- 跨端展示元数据（`meta.entries.receiver_display_metadata = true` / 桌面请求头 `X-HarnessHub-Receiver-Display-Metadata: 1`）：`ReceiverWorkItem` 可附带可选 `system_label`（`waiting`、`thought`、`reply`、`plan`、`tool_preparation`）与 `system_detail`；未协商该能力时两端均省略这些字段。

## 3. 同步通道

认证 `POST /api/v1/projects/{projectId}/receiver-work/sync`，body `ReceiverWorkSyncCommand`，返回 `ReceiverWorkSyncResult`。HTTP 专用，不映射 MCP；无额外幂等 header，revision 保证重复安全。

| 字段 | 规则 |
| --- | --- |
| `membership_id` / `receiver_instance_id` / `generation` | 与 turn-controls 同样重验：当前 Token、选定接入端、该成员 membership、实例活租约、工作区代次；不匹配 409 `PARTICIPATION_STALE` / 403。 |
| `session_key` | 1–128 字符，无控制字符；接收端为当前原生会话选择的不透明键（如原生 session id 的哈希）。 |
| `revision` | ≥ 1；同一 `session_key` 内严格递增。≤ 已存 revision 返回 `accepted=false`（不报错）。不同 `session_key` 直接替换已存快照（会话已重置）；换接收端实例或工作区代次（旧实例已被租约 / 代次围栏挡住）也视为新的 revision 序列直接替换，接收端重启后 revision 可从 1 重新开始。 |
| `snapshot` | 完整替换，不做增量合并。 |

**快照校验**（不满足 422 `VALIDATION_ERROR`，`field` 指出位置；body > 1 MiB 413 `PAYLOAD_TOO_LARGE`）：

- `files` ≤ 300，`path` 1–1024、无控制字符；`change` ∈ added / modified / deleted / renamed；`renamed` 必须有 `previous_path`；行数 null 或 ≥ 0。
- `plan` ≤ 50，`id` 1–64 唯一，`text` 1–500，`status` ∈ pending / in_progress / completed。
- `steps` ≤ 60，`plan_entry_id` 必须引用 `plan` 中的 id 且唯一；每步 `items` ≤ 80。
- `unplanned_activity` 为 `{ items, items_truncated }`，使用与单步相同的条目规则及 80 项上限，计入快照的总大小。
- `item.id` 1–256；`kind` ∈ thought / command / edit / read / search / fetch / tool；`status` ∈ running / completed / failed / cancelled / unknown；`title` ≤ 300；`command` ≤ 4000 且仅 kind=command；`text` ≤ 16000 且仅 kind=thought；`paths` ≤ 20；`ended_at ≥ started_at`；`duration_ms` null 或 ≥ 0。
- 文本允许 `\n` `\r` `\t`，其他控制字符或不成对代理项 422。

接收端负责在限额内裁剪：文件超限保留最近修改的 300 个并置 `files_truncated`；单步条目超限丢弃最早的并置 `items_truncated`；思考文本超长保留末尾。

**节流**：同一路由最多每秒一次，轮次结束、计划变化时立即补发一次最新快照；失败只重试最新快照，不排队旧快照。

## 4. 接收端如何构造

- **文件**：只统计**会话内由 Harness 写入**的文件。ACP `tool_call(_update)` 的 `content[].type=diff`（`path` / `oldText` / `newText`，`oldText` 为 null 表示新增）按行做 diff 计数；Codex `fileChange` item 的 `changes[]`（`kind.type` add/delete/update，`move_path`，统一 diff）按 `+`/`-` 行计数。同一文件多次修改行数累加，`updated_at` 取最后一次；看不到 diff 时行数为 null。
- **计划**：始终只保留最新计划。ACP 计划条目无 id，用下标；Codex 使用 step 下标。条目首次变为 in_progress 记 `started_at`，变为 completed 记 `completed_at`。
- **归属**：活动归到当前 in_progress 的条目；没有时归到最近一个进入 in_progress 的条目；计划仍全部 pending 时归到第一个 pending 条目。这是接收端的观察归属，界面标明来源。没有可用计划时，协商了无计划活动能力的 Receiver 独立保留新观察到的工具活动，计划随后出现时这些活动仍留在原处。Codex 和 DSH 不收集无计划思考条目。未协商时，计划出现前的步骤活动不发送。
- **恢复后的首个变化**会替换 Hub 中的上次快照。续接分支且没有本地记录可恢复时，先等待可同步的活动、文件改动、计划或后台任务。
- **会话**：原生会话被替换（重置会话、换工作区、新 session）时换新 `session_key`、revision 从 1 开始、文件与计划清零。

## 5. 存储与桌面读取

- 每个 (project, membership) 一行：`session_key`、`revision`、`connector_id`、`receiver_instance_id`、`generation`、`received_at`、`snapshot_json`。不写事件、不通知 Harness。
- Hub 侧“重置会话”成功时删除该路由的行；成员移出时删除。项目归档保留。
- `IAdminService.GetReceiverWorkAsync(projectId)`：仅桌面用户；返回本会话每个有快照的成员（`agent_name` 取当前好友名）。`current = false` 表示该路由此后换了接入实例 / 工作区代次或已不在线：界面按“上次”显示，不当作当前进行中。
- 桌面在全景可见时按刷新节拍（约 1.5 秒）读取，同一快照不重绘；读取与反序列化不在 Dispatcher 上执行。无计划活动独立展示，计数不纳入步骤进度或任务历史。

## 6. 验证

服务端：身份 / 租约 / 代次围栏、revision 单调、换 session_key 替换、各限额与 413、show_thoughts=false 丢思考文本、清除思考、重置会话删除、MCP / HTTP 读取不可见。Receiver：ACP diff 计数、Codex 统一 diff 计数、计划与归属、脱敏、节流与只发最新、新会话清零、旧 Hub 不发送。WPF：空、无计划、长列表虚拟化、进行中高亮、Step N of M、点击浮层、未知行数显示 `--`、非 current 标“上次”、深色 / 高对比度 / 减少动态效果 / 窄窗。
