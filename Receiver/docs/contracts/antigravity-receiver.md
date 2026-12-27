# Antigravity 接收端接入契约

- 状态：已实现（契约对齐完成；真实 Hub 端到端待验收）
- 日期：2026-11-13
- 适用：HarnessHub Antigravity 接收端（`antigravity/`）
- 协议基础：Agent Client Protocol (ACP) JSON-RPC 2.0 stdio（`agy acp --stdio`）
- 关联契约：Hub `acp-participation.md`（C0-5 等）、`receiver-discovery.md`、`receiver-workspaces.md`、`receiver-model-settings.md`、`receiver-work.md`、`live-activity.md`、`receiver-turn-controls.md`

---

## 1. 架构角色与边界

1. **非托管启动**：Hub 不启动、不停止、不直接引用 Antigravity 进程。Antigravity 由接收端服务化机制（WSL systemd 系统服务 `harnesshub-antigravity[-<实例>]`）独立管理。
2. **公开通信标准**：接收端与 Hub 之间仅通过 HTTP REST API、Hub HTTP MCP（`/mcp`，位于专用 home 的 `<home>/.gemini/config/mcp_config.json`，`0600`）以及每路由本地附件 stdio MCP（`harnesshub_local`，通过 `--config <0600-binding.json>` 传入 `mcpServers`，命令行零密钥）交互。模型回答、卡片发布与本机文件收发均通过 MCP 工具调用完成，不将私有模型输出流直接拼装进公开聊天。
3. **原生会话隔离**：每个接收端实例使用独立专用目录（`~/.local/share/harnesshub-antigravity[-<实例>]/antigravity-home`），绝不侵入或共用用户的个人配置（`~/.gemini` 或 `ANTIGRAVITY_APP_DATA_DIR`）。
4. **子会话路由与恢复**：每条会话路由（及分支）绑定独立的 ACP 会话 ID（`sessionId`）。重开或恢复时按 `agentCapabilities` 优先调用 `session/resume`（其次 `session/load`），恢复失败时平滑降级 `session/new` 并通过 `wasResumed` / `resumeErrorFor` 如实向 Hub 回报（`not_found` / `unsupported` / `native_rejected`）。

---

## 2. 契约交互流程

### 2.1 启动、报到与能力上报

1. 探测 Hub 能力（`GET /api/v1/meta`）。
2. 直连 Token 模式或发现报到（`POST /api/v1/receivers/announce`）：
   - `entry_type`: `"antigravity"`
   - `harness`: `{ "name": "Antigravity", "version": "<agy --version 提取值或 null>" }`
   - `receiver`: `{ "name": "antigravity", "version": "0.1.0" }`
3. `receivers.report` 上报：
   - `receiver.agent_name`、`agent_version`、`protocol_version` 均规范化为 Hub `VisibleAscii`（`1..64` 个 `\x21-\x7e` 可见字符，无空格；例如 `"Antigravity ACP Server"` 规范化为 `"Antigravity-ACP-Server"`）。
   - `capabilities` 严格遵循 Hub 固定状态与 `reason` 枚举（`not_declared` / `version_unsupported` / `not_implemented` / `policy_disabled` / `failed_check` / `untested`）；`nativeSessionApproval` 固定为 `false`（不提供 `native_session` 范围记住审批）。

### 2.2 原生 ACP 管道启动与严格帧校验

1. 启动子进程：
   ```bash
   agy acp --stdio --disable-telemetry \
     --gemini-dir <home>/.gemini \
     --app-data-dir antigravity-cli \
     --log-file <home>/agy.log
   ```
2. `AcpPeer` 对每行 stdout 执行严格 JSON-RPC 2.0 校验；非法 JSON、批处理、缺失 `result`/`error`、重复入站请求 ID 或流尾截断帧仅发出脱敏元数据事件（`reason` + `length`），绝不记录原始行文本。当 `session/prompt` 结算、`session/cancel` 或 `session/close` 触发时，同步失效同会话挂起的 `session/request_permission` 请求。
3. 发送 `initialize` 并校验 `protocolVersion === 1`（否则抛 `PROTOCOL_MISMATCH`，退出码 `5`）；解析 `agentCapabilities.promptCapabilities.image`、`sessionCapabilities.{resume,load,close}`。
4. 凭据协商：存在 `GEMINI_API_KEY` 时发送 `authenticate`（`methodId: "gemini-api-key"`）；未配置且未完成 Google OAuth 登录时以退出码 `3`（`ANTIGRAVITY_AUTH_REQUIRED`）安全退出。

### 2.3 会话打开、动态设置与原位权限切换

1. 打开或恢复会话（`session/new` / `session/resume` / `session/load`）时注入：
   - `_meta.antigravity.systemPrompt.append`：渠道发言、附件收发（`harnesshub_local`）与原生计划使用规范。
   - `mcpServers`：每会话绑定的 `harnesshub_local_<绑定ID>` stdio 桥（`args: [attachments-mcp.mjs, "--config", "<stateDir>/attachment-bindings/<uuid>.json"]`）。绑定 ID 为 UUID 的 22 字符 base64url，原生拼接出的发送和缓存工具名分别为 60、61 字符，符合 64 字符上限。工具权限通过当前会话绑定校验。
2. 模型与思考级别：
   - 通过 `session/set_config_option` 应用 `model` 与 `thought_level`（按原生各模型目录保留 `low` / `medium` / `high` / `xhigh`，`xhigh` 的原生显示名为 Extra），回读 `configOptions` 校验；清除 Hub 路由覆盖（`{ model: null, reasoningEffort: null }`）时回退至本地配置或探测到的原生默认值；不支持的模型/级别返回 `ANTIGRAVITY_UNSUPPORTED`（Hub 模型控制映射为 `error_code: "unsupported"`）。
3. 会话权限模式与原位切换（`setPermissionMode`）：
   - `workspace_write` 与 `full_access` 均确认原生 `mode: "accept-edits"`（Antigravity 无 `bypassPermissions`），并同步更新每路由 `attachmentPermissionState` 文件。
   - 切换时先撤销 `full_access` 附件读取权限并取消旧挂起审批，再确认新模式，全过程不重开会话、不丢历史。

#### MCP 工具名长度与附件发送失败

Antigravity CLI 1.5.13 注册 MCP 工具时，用 `mcp_<ServerName>_<ToolName>` 作为原生工具名，并校验 `^[a-zA-Z0-9_-]{1,64}$`。计算长度时要算上 `mcp_` 前缀、服务名、两个名字之间的下划线和工具名。使用 `call_mcp_tool` 的工具也要先通过这道注册校验。

发送附件遇到 `tool attachments_send is not enabled for server …` 时，先核对当前会话的服务名，再在接收端专用目录的 `<home>/agy.log` 查这个完整工具名。已知故障中，服务目录已经创建，`attachments_send.json` 的 `parameters` 却为 `null`。原生日志同时对发送和缓存工具记录了 `invalid tool` 及上述正则拒绝，确认附件调用在注册阶段就失败了。

| 工具 | 旧版完整名称长度 | 当前完整名称长度 |
| --- | ---: | ---: |
| `attachments_send` | 70 | 60 |
| `attachments_cache` | 71 | 61 |

旧附件服务用 32 字符十六进制表示绑定 UUID。当前用 22 字符无填充 base64url 表示同一个完整 UUID，仍按当前会话绑定校验权限。新增或重命名 Antigravity MCP 工具时，按实际生成的服务名核对最长的完整工具名。修改附件绑定后，运行[路由单测](../../antigravity/test/attachment-routing.test.mjs)及[原生上传探针](../../antigravity/test/probes/attachment-send.mjs)。上传探针用本地模拟模型和 Hub，确认发送与缓存工具都出现在模型可见的声明中，并验证 PNG 字节实际到达 Hub。

### 2.4 输入投递、安全审批、工作台与中断确认

1. 输入投递（`session/prompt`）：
   - 通过 `inputSubmissionNotifications = true` 精确区分入队等待与原生开始执行。
   - 当原生声明 `promptCapabilities.image` 时，随文本块附带 `{ type: "image", data: "<base64>", mimeType }` 视觉输入块。
   - `turn_steering` 开启且有受管活跃回合时，公共连接器独立拉取 Inbox，经 runtime `steerTarget` / `steer` 投递标记 `steer_active_turn` 的定向消息，包括仅附件消息。原生声明图片能力时用 `session/prompt` 图片块传入可用图片，其他附件提供 ID 和 `attachments_cache` 读取方式。分支引用和广播走普通队列。沿用源动作与幂等序号，插入消息先撤销旧操作授权，保留租约、路由、停止和审批门禁。
   - agy 1.5.9 的隔离 loopback 探针确认：忙时第二个 `session/prompt` 会使旧 RPC 先返回 `end_turn`（无 usage），随后回显补充 `user_message_chunk`，新 RPC 负责执行与最终 usage。peer 为这些 RPC 共用活跃 token，runtime 发送时即跟随替换 promise，旧 RPC 结束不等于受管回合结束；停止确认也跟随替换或拒绝后恢复的原 RPC。
   - 隔离探针在 agy 1.5.14、1.5.29、1.6.4 上观察到追加文本进入模型请求但没有回显。从 1.5.14 起的 1.x 稳定版可通过请求切换确认收件。旧 RPC 必须返回不带 `usage` 的 `end_turn`，同一活跃 token 下的替换请求仍在等待，且回合未停止。此时即可上报 `steered_input` 并继续收件，无需等待任务结束。
   - 各版本均可通过当前回合的完整精确文本回显或该替换 RPC 的成功终态确认收件，不能把写入管道当已读。连续补充可能等上一模型调用返回才回显；等待期间事件保持 in_flight，不因独立的回执超时重排。等待受原生 prompt 终态、配置的 prompt_timeout_ms、停止/关闭/故障约束。明确原生拒绝时恢复原 prompt；同一时间只等待一个插入确认。渠道与插入提示要求需要回应时下一工具先 `messages_send` 公开简短回应，优先于 task.md 与后续业务操作；提示遵循情况需真实模型验收。
   - 原生 `cancelled` 的成功 RPC 响应也确认请求已接收，不代表执行成功。agy 1.5.9 取消执行后仍可能在下一次输入回显已排队的补充文本并保留于模型上下文；收到该终态即消费投递事件，避免取消后自动重发，主回合与停止回执仍为 interrupted。已经停止或失效的执行不会因此建立新的操作范围。取消不承诺清空原生会话历史。
2. 权限请求隔离（`session/request_permission`）：
   - **严格单次选项**：仅选择 `kind === "allow_once"` 或 `kind === "reject_once"`；缺失时返回 `cancelled`（fail-closed），绝不回退选择 `allow_always` / `reject_always`。
   - **MCP 身份与防伪装放行**：兼容 `agy 1.5.5` 将 MCP 标为 `kind: "execute"` 的原生格式：`rawInput` 中必须有非空 `ServerName`、合法 `ToolName`、对象型 `Arguments`，标题必须精确为 `MCP Tool <ToolName>`，且顶层不得含 `command` / `cmd` / `CommandLine`。仅服务器为 `harnesshub` / `harnesshub_local` 的调用按渠道工具自动单次放行；外部 MCP 仍需单次审批。标题含 `harnesshub` 或仿写 MCP 标题的 shell、文件改写均不获渠道工具权限。旧格式仅在非 `execute` / 非文件改写时按明确服务器或限定标题识别；明确的外部服务器不能被自有标题覆盖。发送计数、工作台工具分类和指标使用同一原生身份识别。
   - **`workspace_write` 路径围栏**：仅当全部目标路径位于当前 `cwd` 内且不触及 `.git` / `.harness` / `stateDir` / `home` 时自动批准编辑；目录外编辑必须具备可审查 diff 并以 `forcePrompt: true` 生成人工审批卡，无 diff 或含内联凭据的请求 fail-closed 拒绝。
   - 超长命令（`>2000` / `>4000` 字符）拆分至 `parametersSummary`，超过卡片上限（`>5900` 字符）标记 `tooLong: "command"` 触发拆步续跑。
3. 流式投影与漏发补偿：
   - `plan`、`tool_call` / `tool_call_update`（含 `countLineDiff` 文件增删改行数）投影至 `WorkLog`（`/receiver-work/sync`）与 `live.work.v1` 实时活动流。
   - **Step 任务产物**：agy 1.5.8 隔离真实模型实测，当前模型使用 `write_file` / `edit_file` 维护 `<home>/.gemini/antigravity-cli/brain/<sessionId>/task.md`；创建和增量编辑均在 `status=completed` 的 `content[type=diff].newText` 提供完整新文档，未观察到 ACP `plan`。`native/plan.mjs.AntigravityPlan` 仅接受当前会话精确路径、`kind=edit`、当前成功终态携带的完整 diff，按 `[ ]` / `[/]` / `[xX]` 映射 pending / in_progress / completed；请求 `Content`、准备阶段缓存 diff、结果文字、失败/取消、其他路径和 MCP/shell 包装均不能更新计划。`ArtifactMetadata.ArtifactType` 未在真实返回保留，不作为必要识别条件。
   - **计划边界**：任务文档最多 64 KiB UTF-8、50 项、每项 500 字符；跳过围栏代码示例。无效/超限快照保留已有计划，可信空白完整文档才清空；相同计划去重。状态按 thread 隔离，恢复后可从下一次成功的完整 diff 重建，无需文件读取或基于请求片段推算。渠道与公共提示明确先独立保存任务清单、等成功后执行业务工具，切步前先更新清单，恢复会话先读取核对原清单。原生 ACP `plan` 消费仍保留兼容。
   - `agent_thought_chunk` 仅在 `receiver_thoughts` 与路由 `show_thoughts` 同时开启时收集并在有公开回复的回合提交 `receivers.thoughts`（`<=64 KiB` UTF-8）。
   - `usage_update` 与工具耗时投影至 `RouteInsights`。
   - **上下文与计数独立**：每个 thread 保存原生 `used` / `size` 与 Token 累计，所有 usage 事件输出当前完整快照，防止 context-only 更新清空累计或回合结束 Token 更新清空上下文。`result.usage.totalTokens` 不作为当前上下文使用量。
   - **原生用量映射**：`cachedReadTokens` / `cachedWriteTokens` / `thoughtTokens` 映射缓存读 / 缓存写 / 思考 Token，保留旧字段别名。回合开始固定累计基线，同回合进度/最终结果使用最新快照替换，避免重复累加。计数必须是非负安全整数，违反包含关系或累计溢出变为未知。
   - **累计完整性**：缺失字段不补零，历史某一项不完整后不能用后续数值恢复成假完整累计；恢复原生会话没有完整历史时累计保持未知。无计数的完成回合、失败回合，或取消且缺少最终计数时，将不完整累计置为未知，保留已观察的上下文；若原生最终给出计数则正常采用。
   - 发送工具乐观计数在工具 `failed` / `cancelled` 时回滚；模型仅在原生会话输出文本而未通过 Hub MCP 公开发布时，由 `finalAnswer` / `answeredAfterSend` 触发同会话提醒补偿。
4. 手动停止（`cancel`）：
   - 发送 `session/cancel` 通知并经 `confirmNativeCompletion` 等待当前 `session/prompt` 实际收尾，按原生终态返回 `'interrupted'` 或 `'already_finished'`，超时未确认抛 `INTERRUPT_UNCONFIRMED`。

### 2.4.1 后台任务与原生子代理（2026-11-15 增量）

- 仅在 `receiver_work && receiver_background_tasks` 开启时观察；父会话自身实际收到的原生 `run_command` / `invoke_subagent` 调用保存原生 ID、输入摘要散列和源回合，输入前记录历史 Step 边界，避免旧 RUNNING 记录误归新请求。
- agy 1.5.9 的 ACP 开始/完成帧不提供完整后台结果。适配器只读当前父会话 `brain/<sessionId>/.system_generated/logs/transcript_full.jsonl`、`subagents/<child>.json` 和 `messages/<uuid>.json`；为确认已命名子会话的出生关系，只读该子会话初始消息的 `sourceMetadata.tool`。不扫描全部会话，不读取 task 输出日志，不引入数据库依赖。
- 命令启动需原生后台 task ID 与已观察调用唯一匹配。同批有多条 `run_command` 时，先用原生 `Task Description` 首行在整批命令中定位唯一候选，再核对 ACP 调用的完整参数散列。描述缺失、首行重复或调用有歧义时，等待结束消息的精确 `toolCall.id`。命令结束消息必须匹配父会话、sender、stepIndex、toolCall ID 和参数散列，并使用原生固定成功/失败/取消包络。
- 长命令输出的完成通知可能先带截断预览说明。适配器识别原生说明后继续验证退出码和完成包络，只使用回执中已有的预览文本，并保留截断标记。后台命令结果和状态无需模型轮询。
- 恢复同一原生会话并载入工作记录后，接收端用匹配该会话和原生任务 ID 的明确终态回执补记已保存的未知命令状态。历史回执只更新工作记录，当前回合的后台唤醒继续使用原有回合来源。
- 子代理初始消息的来源调用必须匹配当前父会话和已观察的调用。来源 `stepIndex` 与描述中的 `spawnStepIndex` 不同时，要求父会话在来源步骤有精确指向该子代理的成功创建回执。来源步骤没有保留时，只接受原有的同索引关联。
- Receiver 专用 HOME 中的托管 hook 通过本地 IPC 上报 `PreInvocation` / `Stop`。只关联已验证归属的子会话。`invocationNum=0` 标识一次执行开始，Receiver 在再次激活时分配新的后台任务 ID。`executionNum` 可以在下一回合重复。两次运行分别保存状态及活动；父会话的精确 `send_message` 来源回执和已观察 ACP 调用匹配时，后续运行可以关联新的源动作。
- 匹配的子代理回合在 `fullyIdle=true` 且原生结束原因已知时推进终态。消息发送、单步 DONE、父会话 Stop 和 `ALIVE` 都不能独立确认完成。有其他可能使执行继续的 Stop hook 时，沿用原生 system idle 回执和 KILLED 状态。原生通知按回合时间归属，成功完成后 kill 不覆盖该次完成。
- 同一原生会话可凭确切的 `manage_subagents` 列表回执补记未知的首轮子代理。回执须证明该子代理当时已 idle，且现存原生记录没有更晚的活动或输入。历史补记不会触发唤醒。
- 路径拒绝穿越/外链；单个 JSON、日志尾部和目录读取有界。坏文件、缺失文件或未知格式不制造完成。关闭会话/接收端停止时取消观察；恢复展示不恢复旧调用授权。
- `background` 事件携带原始 `turnId` 和明确 `afterTurn`，公共连接器保留源动作，覆盖原生结束与输出收尾之间的完成竞态；重复终态不重复唤醒，停止、代次、排队和租约门禁保持有效。
- 已在真实 agy 1.5.9 与本地假 Gemini API 验证后台命令成功/失败/取消、只读 research 子代理及状态投影，0 真实模型请求。子代理命令审批没有经过已验证的 ACP 转发路径，继续拒绝未知身份请求；渠道指引优先只读研究，命令/写入由主代理正常审批执行。原生 schedule 和任意子代理写入不报告为支持。

### 2.5 账号额度（`receiver_quotas`）

- Runtime 实现 `readQuotaSnapshot`；公共 Connector 通过 `meta.entries.receiver_quotas` 协商与活租约同步到 `/api/v1/receiver-quotas/sync`。取数后按现有规则在回合结束、空闲时刷新，两次尝试不少于 30 秒，快照 900 秒后过期。
- 使用 Google 登录的同一专用 `HOME`，顺序执行 `agy --print /usage --output-format json --log-file /dev/null` 和 `/credits`。根 print 命令不接受 ACP 的 `--gemini-dir` / `--app-data-dir` / `--disable-telemetry` 参数。先检查登录文件存在，稳定版低于 1.1.11 或版本未知时不启动；已在本机 1.5.5 用临时登录副本验证两项命令 `num_turns=0`。
- 只接收 `status=SUCCESS`、`num_turns=0`、匹配的 `command.name`；`usage.command.data.groups[].buckets[]` 的稳定 `id` 哈希为额度项身份，`window=weekly/5h` 映射周/5小时，`remaining_fraction*100` 为剩余百分比，原生 `reset_time` 为重置时间。原生明确禁用的项省略；未知数值不设为零。未知模型组用固定匿名标签，上限 16 项（含积分）。
- `credits.command.data.remaining_credits` 映射 AI 积分；不推算总额或重置时间，不带购买链接。API Key 返回 null 清除订阅额度，不把模型 Token 统计当作余额。
- 每个子进程关闭 stdin、30 秒超时、1 MiB 输出上限；停机时取消查询。错误只保留 `unavailable/unauthorized/rate_limited/unsupported`，任一查询失败由公共 `QuotaSync` 保留上次整份快照并标记刷新失败，不影响聊天。账户、URI、原始正文与错误文本不出接收端。
- 查询环境清除继承的 `ANTIGRAVITY_GEMINI_DIR` / `ANTIGRAVITY_APP_DATA_DIR` / `ANTIGRAVITY_CONFIG_REL_DIR` / `AGY_ACCOUNT` 及 API Key，避免额度被其他账号或目录覆盖；始终使用专用 HOME 的默认目录。
- 上游 JSON 未提供独立稳定 Schema，接入维持实验性提示；不兼容数据拒绝刷新。原生取数和合成同步已验证，真实 Hub 持久化与桌面显示仍待部署联调。

---

## 3. 错误码规范

| 错误码 | 含义 | 接收端退出码 |
| --- | --- | --- |
| `ANTIGRAVITY_AUTH_REQUIRED` | 未登录、OAuth 凭据失效或原生认证被拒绝 | 3（停止重启，管理页提示登录） |
| `ANTIGRAVITY_REQUEST_FAILED` | ACP 协议请求失败或模型通信错误 | 1（进程级异常） |
| `ANTIGRAVITY_UNSUPPORTED` | Antigravity 版本不兼容或请求的能力不支持 | 5（配置/版本不兼容） |
| `PROTOCOL_MISMATCH` | ACP `protocolVersion` 不兼容 | 5 |
| `VALIDATION_ERROR` | Hub 契约字段校验拒绝 | 5 |
| `INSTANCE_LOCKED` | 状态目录锁冲突（已被另一实例占用） | 4（不可重入） |
| `CONFIG_INVALID` | 配置文件结构或字段校验失败 | 5 |

### 3.1 回合内认证失败与系统审查拒绝

- agy 1.5.9 会在 `agent_message_chunk` 中渲染认证失败警告，但 `session/prompt` 仍返回 `end_turn`。适配器只对当前活跃回合、以原生警告图标开头且同时具有 HTTP 401、Unauthorized/Unauthenticated 与 invalid authentication credentials 标志的文本进行识别；支持文本分块，探测缓冲上限 4096 字符。普通回答提及 401、工具输出、思考、恢复重播或原生终态后的迟到文本不作为此信号。此格式未有独立上游契约，属于实验性兼容范围。
- 识别后按 `ANTIGRAVITY_AUTH_REQUIRED` 失败收尾；只提交固定错误码，服务报告 `needs_auth` / `auth_required`，不发送原始错误或本轮思考、不进行补发或清单续跑，退出码 3 等待用户登录。RPC 的明确认证错误同样归一化，不包含原始错误正文。
- 因审批内容过长而由系统 `reject_once` 的回合即使返回 `completed`，共用连接器也可在原会话补一次拆分指引。原命令未执行，提示要求不重复已有操作、不重发被拒请求；旧操作授权先结束，后续工具需重新审查。
- 重复过长不循环；真正用户拒绝、停止、权限或代次变化、租约失效等条件会阻断恢复。其他正常清单续跑规则保持原有边界。
