# Harness 互动请求契约（IC-C1 / v1.1）

2026-11-01扩展：新增按`meta.entries.task_acceptance_cards`协商的`task_acceptance`与按`interaction_markdown`协商的`body_format`。卡片内容格式与完整示例见[Harness自定义会话卡片](harness-cards.md)。普通卡片回答、原生工具授权与用户成果验收分别记录，不能互相冒充；旧正式review流程仅保留历史兼容，不再阻挡桌面用户验收。

- 日期：2026-10-22
- 状态：v1基线已实施；2026-10-31增加按能力协商的原生会话审批扩展（§13）
- DTO：`shared/HarnessHub.Contracts/Interactions/InteractionDtos.cs`

## 1. 目标与边界

Harness 遇到需要用户回答、选择、确认方案或批准一次工具操作时，经认证入口主动创建**互动请求**；群聊里出现一张卡片，本机用户在卡片上答复；原接入端取回答复、交回原生请求，并报告应用结果。

- 平台只保存请求、答复和接入端报告的回传状态。不扫描终端、不从普通消息猜选项、不调用模型、不执行工具、不停止原生进程。
- 普通文字“同意 / approve”、表情、话题回复都**不是**答复；只有 `interactions.respond` 命令算数。
- 方案确认（`confirm`）、用户成果验收（`task_acceptance`）、工具授权（`tool_approval`）互不代替；旧`reviews.submit`不能替桌面用户回答验收卡。

## 2026-11-01：会话内验收与自由格式

`CreateInteractionCommand`新增可选`body_format=plain|markdown`（省略为plain）及`acceptance`；新可选字段null时序列化省略，保持旧命令形状和幂等哈希。`InteractionView`投影实际BodyFormat及服务端验收快照。普通kind禁止acceptance；`task_acceptance`必须有顶层task_id与`acceptance.expected_task_version/artifact_id`，禁止action/receiver_context/operation_context/approval_options/run_id混用。标题、Markdown正文或普通选择题的选项文案由Harness自由组织，Hub保持统一会话布局，不执行动态UI代码。

`ProjectView.allow_harness_acceptance_requests`默认true，桌面可通过`UpdateProjectCommand`改变；来源群策略实时作用所有独立scope。关闭时关闭pending验收卡，重新开启不复活。普通协作/问答卡不受影响。发卡者必须是当前task owner、真实选定Connector/当前成员、具有messages.send+runs.execute且活租约有效；同当前任务版本/成果的pending请求跨key复用，显式supersedes可按原有归属与版本规则原子替换。

服务端保存TaskId/TaskVersion/当前ArtifactId与RevisionDigest/任务标题/验收条目快照，及原成员/Connector/工作区代次。桌面`interactions.respond` approve在同一事务完成任务并答卡；reject只答卡，不完成。用户明确同意就是验收，不需裁定人或额外复选框。业务Run、子任务/依赖/待答问题和required check等真实完成条件仍验证。用户验收不要求原生进程持续在线，但会重验任务/成果/成员/代次/目录状态；新成果/版本、撤权、取消/归档、代次改变、关闭开关的旧卡读取为closed，不能批准。

重复答复不会二次完成；验收卡不生成或使用任何原生tool/session/operation grant。普通confirm或普通工具approve不完成Task。回答事件让Harness取得真实已完成/未通过结果，已完成后不自动重跑原工作。具体DTO与JSON范例见上方格式文档。

## 2. 种类与输入

| kind | 卡片 | 答复 |
| --- | --- | --- |
| `text` | 问题 + 文本框 | `text` 必填，1–4000 字符 |
| `single_choice` | 2–20 个选项，选一个 | `option_ids` 恰好 1 个 |
| `multi_choice` | 2–20 个选项，选若干 | `option_ids` 数量在 `[min_selections, max_selections]`，默认 1 到选项数；不得重复 |
| `confirm` | 方案确认 | `decision` = `confirm` / `decline` |
| `tool_approval` | 工具操作的批准 | `decision` = `approve` / `reject`；默认只批准一次，会话范围须显式选§13提供的项 |

- `allow_text=true` 时，选择 / 确认 / 审批可以附一段 ≤4000 字符的说明；否则不许带 `text`。
- 选项 `option_id`：可见 ASCII，≤64；`label` ≤200；`description` ≤1000；同一请求内 `option_id` 不重复。
- `title` ≤200，`body` ≤4000，都按纯文本显示，不执行 HTML / XAML / 命令。
- `tool_approval` 必须带 `action`：`tool` ≤200、`summary` ≤2000、`scope` ≤2000（null 表示接入端没说明，卡片显示“影响范围未声明”）、`parameters_summary` ≤4000（不得含秘密）、`fingerprint` 可见 ASCII ≤128。批准只对应这个 fingerprint；原生动作变了，接入端必须撤回旧请求并重新发卡。
- 没有默认答复；超时、断线、未知一律不视为批准。
- 基线不支持“始终允许”；会话范围仅按§13协商并显式选择。跨会话持久规则与秘密输入不支持（密码 / Token / Key 走原安全入口）。

## 3. 创建 `interactions.create`

调用者必须是已认证的 Connector（桌面管理员不能代 Harness 发卡），并且：

- 是项目成员、未归档、Connector 有项目访问；有 `messages.send`（卡片也是群里的一条消息）。
- `tool_approval` 还要求 `runs.execute`，只聊天 / 规划 / 裁定的好友不能发起工具审批。
- 自动参与成员必须带当前 `membership_id`（规则同 `messages.send`，见 automatic-participation §9）；过期 409 `PARTICIPATION_STALE`，非选定 Connector 403。
- `native_ref` 必填，可见 ASCII ≤256，只回给发起 Connector。
- `task_id` 可选，须同项目；`run_id` 可选，须是本 Agent 的、未结束的 Run（若同时给 `task_id` 须属于该任务）。
- `expires_in_seconds` 60–604800。
- `supersedes_interaction_id` 可选：同一 Connector 的未决请求，创建新请求的同一事务内把旧的关闭为 `superseded`。旧请求已答复 / 已关闭时 409 `INTERACTION_CLOSED`。

效果：写互动记录，并在群里插入一条 `kind=interaction`、带 `interaction_id` 的消息（作者是发起好友，正文是标题和“这是一张需要在新版客户端里处理的卡片；在聊天里回复文字不会被当作答复”）。写事件 `interaction.created`。幂等按既有 `idempotency_key` 规则。

- 私聊（`docs/contracts/direct-conversations.md`）里同样可用：`interactions.*` 在私聊操作允许列表中；私聊没有委托 / 执行，所以 `task_id` / `run_id` 在私聊里不会通过校验。

## 4. 状态

```text
pending ──respond──▶ answered
   │
   └──(到期 / 撤回 / 被替代 / 关联委托结束 / 关联执行结束 / 发起者离群)──▶ closed + close_reason
```

- `close_reason`：`expired`、`withdrawn`、`superseded`、`task_closed`（关联委托 completed / canceled）、`run_ended`（关联 Run 结束）、`requester_left`（发起者被移出、归档或 `membership_id` 已换代）。
- 没有常驻清理器：读写时现算。读到已到期 / 已失效的 pending，返回 `closed` 与对应 `close_reason`；写命令遇到它时返回 409 `INTERACTION_CLOSED`（`details.close_reason`），存储里的 pending 不会再被答复。撤回与被替代会落库并发事件 `interaction.closed`。
- `version` 每次状态或回传变化 +1。

### 回传状态（只在 `answered` 后有值）

```text
pending_delivery ─▶ received ─▶ applied | failed
        │               └─────▶ unknown ─▶ applied | failed
        ├─▶ applied | failed | unsupported | unknown
```

- `received`：接入端拿到答复；`applied`：接入端报告已交回原生请求并被接受（不代表工具执行成功、成果获批或委托完成）；`failed`：交回失败；`unsupported`：接入端无法交回原生请求；`unknown`：不确定（例如确认丢失），需要接入端核对原生请求后再报 `applied` / `failed`。
- `applied` / `failed` / `unsupported` 是终态。同一状态重复报告幂等；倒退或越级报告 422 `INVALID_TRANSITION`。

## 5. 答复 `interactions.respond`（仅桌面）

- 只有本机管理员（WPF 进程内调用）可以答复；HTTP / MCP 不路由此操作，远程调用一律 403。其他好友、Lead、裁定官或群聊里的同意都不能代批。
- 带 `expected_version`；不一致 409 `VERSION_CONFLICT`。请求已非 pending 时 409 `INTERACTION_CLOSED`（带 `close_reason` 或 `answered`）。
- 答复前重新核对未到期、发起者仍在群、`membership_id` 未换代、关联委托 / 执行仍有效；失效返回 409 `INTERACTION_CLOSED`。
- 输入按 §2 校验，失败 422 `VALIDATION_ERROR`（`details.field`）。
- 答复和 `delivery_state=pending_delivery` 同一事务写入，记录 `answered_by=local_user` 与时间，之后不可改写。事件 `interaction.answered`，并通知发起 Agent 的收件箱。
- 同键同内容重试返回原结果；同键不同内容 409 `IDEMPOTENCY_CONFLICT`。两个窗口同时答复，只有一个成功，另一个得到 409。

## 6. 撤回 `interactions.withdraw`

只有发起 Connector 可以撤回自己的 pending 请求；带 `expected_version`，`reason` ≤2000。已答复 / 已关闭 409 `INTERACTION_CLOSED`。事件 `interaction.closed`。

## 7. 回传报告 `interactions.delivery`

- 只有发起 Connector（同一 Agent 的其他 Connector 也不行，403），且发起者仍是当前成员（`membership_id` 换代时 409 `PARTICIPATION_STALE`）。
- 只能对 `answered` 的请求报告；`detail` ≤2000，公开文字，不含秘密。
- 事件 `interaction.delivery`。
- 阶段 B 起 `interactions_report_delivery` 只在 legacy `/mcp` 与 HTTP 命令可用；模型面 `/mcp/model` 不暴露该工具。Receiver 和外部 Connector 仍用 HTTP `interactions.delivery` 上报，模型不需要调用。

## 8. 查询与可见性

- `GET /api/v1/projects/{project_id}/interactions?state=&cursor=`、`GET .../interactions/{interaction_id}`；MCP `interactions_list` / `interactions_get`；进程内 `IQueryService.GetInteractionsAsync / GetInteractionAsync`。按创建时间新到旧，每页按服务端页大小；`state` 在读时过期判断之后过滤，所以一页可能少于页大小，继续用 `cursor` 翻页。
- 项目成员都能看到卡片摘要（标题、正文、选项、动作摘要、状态、回传状态）。
- `response` 只给本机管理员和发起 Connector；`native_ref` 只给发起 Connector。其他好友、同一 Agent 的其他 Connector 看到的这两个字段都是 null。
- 消息查询里 `kind=interaction` 的消息带 `interaction_id`，客户端据此取卡片。

## 9. 错误

| 场景 | 状态 / code |
| --- | --- |
| 未认证 / Token 撤销 | 401 `UNAUTHENTICATED` / `TOKEN_REVOKED` |
| 缺 `messages.send` / `runs.execute`、非发起 Connector、远程答复 | 403 `FORBIDDEN` |
| 项目 / 请求不可见 | 404 `NOT_FOUND` |
| 版本不一致 | 409 `VERSION_CONFLICT` |
| 请求已答复 / 已关闭 / 已失效 | 409 `INTERACTION_CLOSED` |
| 自动参与 `membership_id` 过期 | 409 `PARTICIPATION_STALE` |
| 参数非法 | 422 `VALIDATION_ERROR`（`details.field`） |
| 回传状态倒退 / 越级 | 422 `INVALID_TRANSITION` |

失败不写事件、不改委托或执行。

## 10. MCP 工具

legacy `/mcp`：`interactions_create`、`interactions_list`、`interactions_get`、`interactions_withdraw`、`interactions_report_delivery`。模型面 `/mcp/model`：前四项；`interactions_report_delivery` 不在模型面暴露。命令类工具参数为 `project_id`、`idempotency_key`、`payload`。**没有**答复工具。

## 11. 接入端流程

1. 原生端出现提问 / 审批 → `interactions_create`（保存返回的 `interaction_id` 与自己的 `native_ref` 对应）。
2. 轮询 `inbox_read`（legacy）或 HTTP `/inbox`、`interactions_list(state=answered)`，看到 `interaction.answered` 后 `interactions_get` 取 `response`。模型面 `/mcp/model` 不提供 `inbox_read`；Receiver 会话由连接器投递事件，不需要模型自己轮询。
3. 先报 `received`，核对原生请求仍在等待、`fingerprint` 未变，再交回；按实际结果报 `applied` / `failed`；交不回去报 `unsupported`；不确定报 `unknown`，核对后再补报。不要为了“重试”重新执行工具。
4. 原生请求取消或变化 → `interactions_withdraw`，必要时用 `supersedes_interaction_id` 发新卡。

## 12. 兼容

- 新表 `interactions` 与 `messages.interaction_id` 列用 EF 迁移添加；旧消息 `interaction_id` 为 null。
- 旧客户端把 `kind=interaction` 的消息当普通文字显示，正文已说明需要新版客户端；不存在文字批准后门。
- 未实现本契约的接入端不受影响。

## 13. 原生会话审批范围（2026-10-31 / AP2）

### 13.1 能力与兼容

- `meta.entries.interaction_approval_scopes=true`表示服务端支持本节字段与原生控制通道；业务外层`contract_version`仍为`1.0`。本节为协商后的可选扩展，旧请求缺省保持§2的一次批准含义。
- 跨端展示元数据（`meta.entries.receiver_display_metadata=true` / `X-HarnessHub-Receiver-Display-Metadata: 1`）：`approval_options[]`可附带可选`description_key`、`description_detail`，`action`可附带可选`title_harness`、`summary_key`与`approval_body`；未协商该能力的调用方响应中省略这些字段。
- Receiver只有看到此标志，且自己的工作区回执已ready，才发送`receiver_context/approval_options`。旧Hub不发送这些新字段、不尝试持续批准；旧Receiver的一次批准不自动升级。
- 本批仅开放`native_session`，即**原生会话内该请求明确描述的范围**；不等于所有工具/命令/目录全部允许，不匹配展示文本的相似程度。持久命令规则、网络规则和全局权限不在本节中。
- Receiver只提供经过其协议/版本验证、当前原生请求可回传的选项；字段不存在不推断为支持全部枚举。无可用会话选项时卡片继续一次批准，并解释原生端未提供已验证范围。

### 13.2 原生控制通道与会话身份

`CreateInteractionCommand.receiver_context`可选，仅`tool_approval`可用；有值时必须带当前`membership_id`：

```json
{
  "receiver_instance_id": "2ebdd70c-93c9-42d5-acf8-e410dce9cc1f",
  "session_generation": 1,
  "session_request_id": "38ac5d86-a7c6-40ef-bb4b-13ac37759913",
  "native_session_ref": "opaque-native-session"
}
```

- `receiver_instance_id`非空UUID；`session_generation`非负，0代次的`session_request_id`必须null，非零代次必须为非空UUID。`native_session_ref`是≤256可见ASCII的不透明原生会话标识，不是原生历史或提示词。
- 服务端校验当前选定Connector、membership、`runs.execute`、实例租约、当前未停止的Receiver报告，以及工作区ready回执的generation/request_id。普通建卡仍需`messages.send`等既有校验。
- 控制命令幂等键为`rcv:<receiver_instance_id>:<非空操作键>`，实例段可为UUID的D/N格式。Create/Withdraw/Delivery在**幂等回放之前**重验上下文；旧实例/代次不能用原成功键绕过失效校验。
- 只有完整通过该校验的原生审批控制通道使用此规则；普通模型输出继续使用`act:e<eventId>:<index>`与历史cutoff围栏。不得仅凭键前缀绕过围栏。
- 对已绑定的卡，Withdraw/Delivery必须附与原卡完全相等的`receiver_context`，并仍由原Connector在当前实例/代次回传。旧一次卡的原流程不变。

### 13.3 可选范围与用户选择

`CreateInteractionCommand.approval_options`可选，为0–4项快照；非空列表必须有`receiver_context`。每项：

| 字段 | 规则 |
| --- | --- |
| `option_id` | ≤64可见ASCII，本请求内唯一；由Receiver映射到原生精确选项 |
| `label` | 1–200字符，用户可理解的范围名称 |
| `description` | 1–1000字符，具体原生目标/缓存范围、寿命及重置说明；不含秘密 |
| `scope` | 本批只接受`native_session`；其他范围422 `UNSUPPORTED_CAPABILITY` |
| `fingerprint` | ≤128可见ASCII，固定原生选择及结构化范围，不能由显示文本模糊生成 |

卡片保留“批准这一次/不批准”。额外会话范围没有默认选中，不通过普通文字答复触发。

`RespondInteractionCommand.approval_option_id`可选：只有`tool_approval + decision=approve`时可以非null，而且必须匹配这张卡的选项快照。null继续只批准一次。服务端保存到`InteractionResponseView.approval_option_id`作为不可改写的用户选择；非法组合/未提供的ID返回422 `VALIDATION_ERROR`。

Receiver检查答复ID仍对应原生请求/动作指纹，再交回原RPC；未知ID、原生动作变化、断线或不确定都不能降级成批准一次，也不能升级为更宽权限。

### 13.4 可见性、到期与审计

- `InteractionView.approval_options`是创建时的范围快照，旧卡为[]；`receiver_context`只给本机管理员与原请求Connector。原生标识不能经其他好友的查询泄露。
- `approval_session_state`为绑定状态：`current`当前成员/Connector/代次/实例租约/ready回执相符；`ended`成员/Connector/代次已改变或归档；`unavailable`实例/租约/当前报告/ready回执不可核实。旧无绑定卡为null。它不证明持续授权已经生效或原生权限已撤销。
- pending卡不再属于当前原生会话时，读时关闭为`session_changed`或`receiver_unavailable`，桌面答复不能继续。已answered保留当时选择与回传审计，查询另给当前绑定状态。
- 卡片的`expires_at`只是答复截止时间，不代表原生持续授权在同一时刻自动失效。
- `delivery=applied`仍只表示Receiver报告答复已交回原请求；前端显示“已选择范围/已交回”，不能把它改写成已验证的grant状态、工具成功或撤销完成。

### 13.5 新开会话清除与生命周期

- 用户已确定本批通过**新开原生会话**停止沿用旧会话授权。桌面操作明确提示原生上下文重置、Hub聊天历史保留，并让用户确认。
- `RequestReceiverSessionCommand.expected_generation`可选，非负。卡片发起时同时携带当时代次、`expected_receiver_instance_id`及`expected_connector_id`；服务端在同一事务比较选定端、报告/租约实例和代次，防止查询后同代次换端/重启时旧卡重置新目标。不匹配返回409 `PARTICIPATION_STALE`，实例/Connector比较项必须成对且带代次。原有新会话命令不带这些字段仍兼容。
- 请求发出后展示等待回执；只有新generation的真实ready回执才显示新上下文就绪。pending/failed、离线或旧回执不能显示已撤销成功。忙碌/执行中的既有保护仍有效，不为撤销绕过它。
- Receiver新代次不恢复旧session/thread。若原生缓存恢复行为未核实，本批Receiver须在回传会话选择前先持久化标记；接收端重启后该标记使旧thread不被resume，创建新上下文。此代价在选项描述中明确，旧实例卡片状态为unavailable，不能假称单项撤销已被原生确认。
- 本批不在Hub缓存命令、不自动批准后续卡、不写原生全局规则、不更改sandbox/approvalPolicy。实际缓存匹配和原生操作仍由Receiver及其Harness实施。

### 13.6 验证责任

- Hub：隔离SQLite/HTTP验证非零代次控制建卡、选项/权限、幂等前实例与代次围栏、pending失效、隐私及重开CAS。
- Receiver：精确原RPC映射、未知范围拒绝、先持久后回传、重启/新代次隔离、旧Hub能力降级；固定fixture不能代替原生权限验证。
- 本机Codex已用真实`0.166.0-alpha.5.1`、临时home/workspace与本地固定Responses provider验证：同命令同会话免重复、命令或cwd变化重新询问、新thread重新询问；此结果只证明该原生版本的权限缓存，不代表真实模型协作已验收。

## 14. 本次操作聚合审批（2026-10-31）

### 14.1 明确的操作选择

`meta.entries.interaction_operation_approvals=true`协商本节可选扩展；§13原生会话缓存继续兼容。一次操作是Receiver处理一条已投递Hub输入事件的一次尝试，包含同次处理的工具循环与发布回复提醒；结束后不继承到下一输入。新消息排队不等于中止正在执行的旧工具。Receiver重启不恢复此授权。

Create的可选`operation_context`为`{operation_id:<非空UUID>, source_event_id:<非空UUID>}`，必须有完整`receiver_context`。`approval_options`新增scope=`operation`，通过快照指纹绑定该操作和首个真实请求。卡片的主要按钮为“批准本次操作”，另有“只批准这一步”和“不批准”；原native_session保留独立选择。操作范围必须明确写为本次处理内后续**已支持命令**，包括不同命令，而非只缓存当前命令；不能把标题“生成图片”当作对后续命令用途的验证。

仅Receiver经过协议核验的command审批可复用；未知、文件变更、不透明网络或额外权限/规则请求不能自动借用。旧Hub、无处理中source事件或不支持的请求继续原一次/原生范围流程，不虚报操作能力。

### 14.2 Hub权威授权与HTTP命令

`POST /api/v1/projects/{id}/commands`新增两项Receiver控制命令，复用§13的`rcv:<实例>:<键>`和原Connector认证：

| operation | payload | 行为 |
| --- | --- | --- |
| `interactions.approval_use` | `interaction_id, receiver_context, operation_context, action` | 对实际后续命令申请授权；返回更新后的InteractionView |
| `interactions.approval_finish` | `interaction_id, receiver_context, operation_context, state` | state为completed/cancelled/failed，终止授权；不撤回已交回的RPC |

二者不注册成模型MCP工具。只有桌面服务可调用`interactions.approval_revoke`（`interaction_id, expected_version`）；HTTP/MCP不可代用户撤销或答复。

Create/Use必须核实source事件存在于当前项目、已投递原好友，未被其ack，位于当前历史cutoff之后，且是允许的消息/决策事件；不能用自己生成的审批卡循环续权。Use还必须核对原卡确已回答approve且选中operation、相同操作/source/会话/成员/Connector、当前实例租约与ready代次、权限和有效期；这些校验在幂等成功回放前执行，旧键不能绕过终止状态。未知/离线/失败不转为批准。

明确选择operation后才active，TTL为答复起30分钟，最多256个不同请求指纹。每一步（包括首步）都需Use成功，再回原生RPC `accept`，不使用`acceptForSession`；实际Action验证后账本只保存请求指纹与结构化摘要的哈希，相同指纹的幂等重试不重复计数，变更内容冲突。并发原生请求通过同operation队列复用首卡；“只批准这一步”不授权后续步骤。

### 14.3 投影、撤销与结束

`InteractionView.operation`可选，包含`operation_id, source_event_id, state, approved_steps, expires_at`。只向桌面及原Connector返回操作身份。state为pending/active/not_granted/completed/cancelled/failed/revoked/expired/unavailable。`approved_steps`表示授权过的原生请求数，**不表示工具执行成功数**。答复原文与delivery审计继续保留；delivery=applied只表示首个原请求已收到回答。

首卡选择单次/拒绝时operation为not_granted。结束、撤销、source已ack、超时、身份/租约/代次失效后不能再Use；查询按当前有效状态投影。Receiver先关闭本地队列、Finish，再推进source水位；撤销不得被晚到的Finish恢复。Hub发出`interaction.operation`事件供桌面原卡刷新，活跃授权还需有界刷新以显示自然失效。

active卡提供“停止后续自动批准”。此操作仅关闭未来Use，不能保证中断已经批准或正在执行的工具，也不清除原生会话上下文。Receiver遇到撤销/Use失败时关闭当前授权，取消后续支持请求，不能退回创建十张新卡或自动批准。

### 14.4 验证边界

必须验证10个不同命令及并发请求只用一张卡、逐步计数、撤销/结束/ack/TTL/实例和代次变化阻断、下一输入重新询问、旧Hub兼容，以及实际Receiver序列化经过HTTP/临时SQLite。原生资源grant在本机并未免除逐命令审批，本节为明确的产品operation策略，不宣称原生已有同等缓存。

Receiver现通过公共操作协调器供Codex与DSH共同使用，本契约不增加厂商分支。DSH适配器目前仅核验固定安装/握手版本、已知命令工具和显式绝对工作目录，原RPC逐次选择真实allow_once；其他类别不借用operation。支持ACP不自动表示支持聚合，仍需验证原prompt/RPC归属及安全动作投影。
