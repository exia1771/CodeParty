# 自动接收端契约：交付边界、接收报告、消息定位与输出关联（ACP-C0 / C1 / v1.0）

2026-11-02可选扩展：[接收端工作区只读资源](receiver-resources.md)。meta `receiver_workspace_resources`协商`workspace_resources`能力与独立认证同步通道；文件内容仅回发起桌面，不进消息、运行报告、MCP或参与上下文。


2026-10-30可选扩展：[工作区绑定与原生会话代次](receiver-workspaces.md)。仅在meta.entries.receiver_workspaces协商后增加workspace_sessions能力与workspace回执；既有membership/lease/act输出规则继续有效，旧源事件不能写入新代次。

- 日期：2026-10-23
- 状态：**定稿**（2026-10-23 用户审定 §13 Q1–Q6，全部按默认）。共享 DTO 在 `shared/HarnessHub.Contracts/Receivers/ReceiverDtos.cs` 等；服务端 B1 / B2（迁移 `AddReceiverReports`、端点、MCP `messages_get`、meta）已实现。
- 依赖的既有契约：`automatic-participation.md`（membership / 选定参与端 / context / receipt）、`direct-conversations.md`（定向 inbox 路由、换端）、`harness-interactions.md`（卡片与回传）、`free-collaboration.md`（提案与执行授权）。本文只做增量，不改它们的规则。

## 1. 目标与边界

外部**接收端**（receiver）替一位好友持续收取 Hub 的定向事项，送进该好友的原生会话（首个目标是 ACP），模型经 Hub MCP 发布回复和卡片。本契约补齐：

1. **C0 交付边界**：通用参考组件放哪、谁启动、怎么停、数据和凭据放哪（§2）。
2. **Hub 实例标识**（§3）。
3. **接收存活与路由报告**：接收端如实告诉 Hub“我在不在、在排队、在回应、在等用户、受阻、结果不明”，WPF 据此显示，不再拿心跳冒充（§4–§6）。
4. **消息按 ID 读取**：`message.created` 没有正文，接收端必须准确读到被 @ / 被回复的那条（§7）。
5. **输出关联**：把源事件和模型实际写进 Hub 的对象可核实地连起来，用于“已处理但没有公开回复”和崩溃恢复（§8）。

不变的边界：

- Hub 不启动、不注入、不停止任何 Harness 或接收端；不调用模型；不解析 ACP 帧；不保存原生会话 ID。
- 报告是接收端**自述**的运行事实，不是授权来源。报告不能开出权限、不能代替 receipt / delivery / Run / 用量，也不产生 Task、Run、Token 或费用。
- 用户决定（提案同意、执行授权、卡片答复）仍只走桌面进程内命令；本文不开放任何远程决定入口。
- 本文不规定接收端的语言、进程模型或 ACP 细节；那些属于通用接入任务（E1–E5）与各 Harness 自接入任务。

## 2. ACP-C0：交付边界决定

| 编号 | 决定 | 理由 / 约束 |
| --- | --- | --- |
| C0-1 | 通用参考组件放新顶层目录 `connectors/acp/`，负责人为“通用接入负责人”。计划含：`HarnessHub.Acp`（类库：JSON-RPC peer、进程传输、能力协商、会话策略、持久队列、Hub HTTP 客户端）、`HarnessHub.Acp.Bridge`（可选参考接收程序，按 profile 运行）、`connectors/acp/tests/HarnessHub.Acp.Tests`（确定性假 ACP 进程）。**E1 开工时才建项目**，不预建空工程 | 与 Hub 产品解耦；不放进 `app/` / `server/`，不成为第二个产品入口 |
| C0-2 | `connectors/*` 只允许引用 `shared/HarnessHub.Contracts`；`app/`、`client/`、`server/` 不得引用 `connectors/*`。架构检查脚本新增这两条规则；`connectors/` 的项目可进 `HarnessHub.slnx` 参与构建 / 测试，但不进 Hub 的打包和安装 | 复用同一份 DTO；Hub 运行时不因接收端多出依赖 |
| C0-3 | 参考组件首版**不新增 NuGet 依赖**：JSON-RPC 用 `System.Text.Json` 手写，HTTP 用 `HttpClient`，SSE 自行解析 | 依赖少、锁文件不动 |
| C0-4 | 参考组件是**可选**的。Harness 可以用任何语言自建接收端，只要遵守本契约与 E 系列行为要求；可选组件不免除持续收取、幂等、权限和真实验收 | 对齐“具体接入由 Harness 自己做” |
| C0-5 | 接收端由用户或 Harness 自己的机制启动；Hub 不提供“启动接收端”按钮，不写自启动项。参考程序的“随登录自启”默认关闭，由用户在该程序自己的配置里打开 | Hub 不管理外部进程 |
| C0-6 | Hub 不可达（宿主退出 / 重启 / 断网）时，接收端停止送新 prompt，按退避重连；在途一轮允许结束，但其发布若失败标 `unknown`；空闲超过宽限（参考默认 10 分钟，可配）后关闭**自己创建**的会话和子进程。Hub 恢复后重新发现、按能力恢复会话 | 不因宿主短暂重启丢上下文，也不无限占资源 |
| C0-7 | 接收端自身停止时：对在途 prompt 发取消、最多等 10 秒（可配）、对支持的会话发 close、终止自己创建的进程树（Windows 用 Job Object，WSL 侧按自有进程组），最后调用 `receivers.release`（§5.4）。只管理自己创建的进程，不按进程名扫杀用户 Harness，不附着用户已有的 Web / 交互会话 | ACP-A10 |
| C0-8 | 运行数据放本机非同步目录：参考程序为 `%LOCALAPPDATA%\HarnessHub.Receivers\<hub_instance_id>\<connector_id>\`（WSL 内运行时为 `$XDG_STATE_HOME/harnesshub-receivers/...`）。目录内持久保存 `installation_id`（§4.1）；锁文件 + 命名互斥保证**同一操作系统环境内**同 Connector 只有一个实例。Windows 与 WSL 的锁 / 互斥互不可见，两者之间只靠 §5.3 的协作式租约区分 | 不写仓库、不写 OneDrive；诚实说明本地排他范围 |
| C0-9 | Connector Token 只以**凭据引用**出现在配置里（Windows 凭据管理器 / DPAPI 加密文件；WSL 内为 0600 文件）。交给原生会话挂载 Hub MCP 时，经 stdio 会话参数（如 HTTP MCP headers）传入，不进命令行、环境变量转储、群聊或日志。原生端是否把 MCP headers 写进自己的会话存储 / 日志，作为兼容矩阵的必查项。原生 Harness 需要的模型 Key 由接收端自己保管（例如 0600 文件或环境变量），只放进原生子进程环境，同样不进日志 / 状态文件 / 报告；Hub 不保管模型 Key（`connector-secrets.md` 已于 2026-10-24 废止）。接收端也可以不预先持有 Connector Token，而是持团队的接收端凭证报到、由用户在 Hub 里加为好友（`receiver-discovery.md`） | 凭据与日志隔离 |
| C0-10 | 接收端与它为模型挂载的 Hub MCP **必须使用同一个 Connector**（可以是同一 Connector 的不同 Token）。§8 的输出关联、`membership_id` 路由都依赖这一点 | Hub 的幂等键按 Connector 主体隔离 |
| C0-11 | 首版传输只有 stdio；Windows 上的参考程序启动 WSL 内的 Harness 时，用 `wsl.exe` 加结构化参数（发行版、目标侧绝对 cwd、可执行文件、argv），不拼 shell 字符串 | 承接 C2 启动层约定；Windows 路径不直接当 WSL cwd |

## 3. Hub 实例标识

接收端的游标、队列和会话绑定必须区分“哪一个 Hub”，否则删库重建后旧游标会错配。

- `GET /api/v1/meta` 增加 `hub_instance_id`（UUID）：数据目录首次初始化时生成并持久化，之后不变；换数据目录即是另一实例。不是秘密也不是认证；meta 仍是未认证只读入口。
- 接收端发现 `hub_instance_id` 变化：丢弃该实例下的游标 / 会话绑定 / 未完成队列（标 `skipped`，原因 `hub_instance_changed`），重新发现；不得把旧实例的事件 ID 拿去新实例 ACK。
- 恢复数据目录备份时 `hub_instance_id` 不变但事件 seq 可能倒退：接收端发现本地拉取游标大于该项目当前最新 seq（snapshot 的 `event_cursor`）时，按“实例变化”同样处理并重新同步，不能静默跳过新事件。

## 4. 概念与对象

### 4.1 三个标识

| 名称 | 生成 | 用途 |
| --- | --- | --- |
| `installation_id` | 接收端安装 / 数据目录首次初始化时生成，持久保存在 C0-8 目录 | 区分“同一台机器同一份安装崩溃后重启”和“另一份安装”；同一 `installation_id` 的新进程可立即接管租约 |
| `receiver_instance_id` | 接收进程每次启动新生成 | 一次进程生命周期；`seq` 只在它内部比较 |
| `connector_id` | 由认证主体推导，不在 payload 里 | 租约作用域 |

### 4.2 路由

一条路由 = (项目, `membership_id`)，即接收端为该好友在一个群 / 私聊里维护的处理线。只有该成员的**选定参与端**（`participation_connector_id`）能报告，且必须带当前 `membership_id`。未启用自动参与的成员没有接收报告。

### 4.3 存活与路由状态分离

- **存活**由 Connector 级租约表示（§5.3），靠低频 `receivers.renew` 续期，不写事件。
- **路由报告**（§4.4）只在可见内容变化时提交，写无收件人事件刷新 UI。
- 一条路由是否“当前有效”= 报告的 `receiver_instance_id` 正持有未过期租约，且报告的 `connector_id` 仍是该成员当前选定端、未撤销（§6）。

### 4.4 `receivers.report` payload

```json
{
  "membership_id": "6f0c3c1e-7c43-4a7e-9a7c-0c1f6a9d1e11",
  "installation_id": "9a3d2c10-55e1-4c8b-9f02-7d1b2e3f4a50",
  "receiver_instance_id": "1b7f3a52-2d4e-4f0a-9a55-4b9a1c0c7e21",
  "instance_started_at": "2026-10-23T09:12:03Z",
  "seq": 42,
  "ttl_seconds": 90,
  "receiver": {
    "implementation": "harnesshub-acp-bridge",
    "implementation_version": "0.1.0",
    "profile_id": "deepseek-harness-acp",
    "profile_version": "1",
    "agent_name": "deepseek-harness",
    "agent_version": "0.2.1-rc.2",
    "transport": "stdio",
    "protocol_version": "1"
  },
  "capabilities": {
    "chat": { "state": "supported" },
    "hub_publish": { "state": "supported" },
    "resume": { "state": "supported" },
    "load": { "state": "unsupported", "reason": "not_declared" },
    "close": { "state": "supported" },
    "cancel": { "state": "unverified", "reason": "untested" },
    "multi_session": { "state": "limited", "reason": "untested" },
    "native_permission": { "state": "unverified", "reason": "untested" },
    "structured_question": { "state": "unsupported", "reason": "not_declared" },
    "rich_content": { "state": "unsupported", "reason": "not_implemented" }
  },
  "session": "ready",
  "activity": "responding",
  "activity_since": "2026-10-23T09:20:11Z",
  "waiting_interaction_ids": [],
  "queue": { "queued": 1, "in_flight": 1, "waiting_user": 0, "failed": 0, "unknown": 0 },
  "last_received_event_seq": 1288,
  "last_handled_event_seq": 1281,
  "last_outcome": {
    "event_id": "0d3c9f4e-8a8b-4f39-9f51-1c6a1f0f2a10",
    "action_id": "e0d3c9f4e8a8b4f399f511c6a1f0f2a10",
    "outcome": "replied",
    "at": "2026-10-23T09:19:58Z"
  },
  "error": null
}
```

Connector / Agent 从认证主体推导，payload 不得携带 `agent_id` / `connector_id`。未知字段一律 422（严格 JSON 在反序列化阶段就会拒绝，早于其他校验），不接受任意 JSON blob。

### 4.5 字段规则

| 字段 | 类型 / 取值 | 规则 |
| --- | --- | --- |
| `membership_id` | UUID | 当前归属；过期 409 `PARTICIPATION_STALE` |
| `installation_id` / `receiver_instance_id` | UUID | 见 §4.1 |
| `instance_started_at` | timestamp | 展示与冲突提示；唯一的排序用途是同一安装内：较早启动的实例不能从较新的实例手里抢回租约（§5.3） |
| `seq` | int64 ≥ 1 | 同一 `receiver_instance_id` 内跨所有路由及 renew / release 单调递增 |
| `ttl_seconds` | int 30–300 | 本次请求要求的租约时长；服务端以**接收时刻**加 ttl 计算，不信任接收端时钟 |
| `receiver.implementation` | 可见 ASCII 1–64 | 接收端实现名 |
| `receiver.implementation_version` / `profile_version` | 可见 ASCII 1–64 | 原样展示 |
| `receiver.agent_version` / `profile_id` / `agent_name` | 可见 ASCII 1–64，可空 | 未知时为 null，不填猜测值；**Hub 和 WPF 不得按它们分支行为** |
| `receiver.transport` | `stdio` | 首版唯一值 |
| `receiver.protocol_version` | 可见 ASCII 1–32，可空 | 协商后的原生协议版本；未完成初始化为 null |
| `capabilities` | 对象，键为 §4.6 固定集合 | 缺省的键视为 `unverified`；不认识的键 422 |
| `session` / `activity` | §4.7 | |
| `activity_since` | timestamp | 进入当前 `activity` 的时间 |
| `waiting_interaction_ids` | UUID 数组，0–20 个 | `activity = waiting_user` 时必填非空，其他状态必须为空；每个 ID 必须是**本 Connector 在本项目创建的** interaction（任何状态，避免与关闭竞态），否则 422 |
| `queue` | 五个 int 0–10000 | 真实计数；不知道时不得报 0（应报 `session: failed` + `error`） |
| `last_received_event_seq` / `last_handled_event_seq` | int64?，≥ 0 | 已持久接收 / 已处置的定向事件水位；未收过为 null |
| `last_outcome` | 对象?，§4.8 | |
| `error` | 对象?，§4.9 | |

一致性：`activity = blocked` 必须有 `error`；`activity = idle` 时 `queued` 与 `in_flight` 必须为 0；违反 422。

### 4.6 能力键与状态

能力是“该接收端 + 当前协商结果 + 本地策略”的**有效**能力，不是原生声明的原样转录。

| 键 | 含义 |
| --- | --- |
| `chat` | 能新建会话、送入 prompt，并经 Hub 发布公开回复（端到端完成过才算 `supported`） |
| `hub_publish` | 原生会话已挂载 Hub MCP（Streamable HTTP 或经验证的转接） |
| `resume` | 重启后无历史重放地恢复原会话 |
| `load` | 重启后带历史重放地恢复，且接收端能识别并丢弃重放区间（不重发旧消息、不重做旧工具） |
| `close` | 能单独关闭一个会话而不影响其他会话 |
| `cancel` | 能取消在途一轮并确认结果 |
| `multi_session` | 同一原生进程可并发多个会话；`limited` 表示采用一会话一进程等保守策略 |
| `native_permission` | 原生一次性工具许可能映射为 Hub `tool_approval` 卡并回传 |
| `structured_question` | 原生结构化提问（如 elicitation）能映射为 Hub 卡片 |
| `rich_content` | 能把图片 / 资源等非纯文本材料交给模型 |

状态：`supported` / `limited` / `unsupported` / `unverified`；非 `supported` 可带 `reason`：`not_declared`、`version_unsupported`、`not_implemented`、`policy_disabled`、`failed_check`（声明了但实测失败 / method-not-found）、`untested`。

- 握手成功不等于 `chat: supported`。
- 能力只用于展示和接收端自身决策；Hub 业务规则不读能力。

### 4.7 会话与活动状态

`session`：`none`（尚无原生会话）/ `starting` / `ready` / `needs_auth`（原生要求登录，不自动重试 prompt）/ `needs_new_session`（无法恢复，需新会话，上下文会变化）/ `failed`（原因见 `error`）/ `closed`（成员移出、策略关闭或实例停止）。

`activity`：

| 值 | 含义 | 可报条件 |
| --- | --- | --- |
| `idle` | 待命 | 无排队、无在途 |
| `queued` | 有事项排队，原生尚未开始 | 已持久接收但未送入 prompt |
| `responding` | 原生正在处理一轮（含在途执行锁/停止控制范围） | 已进入原生处理或已分配在途执行；**展示“工作中”仍须 `active_turn.native_progress_at != null`（缺失时 UI 退化为“处理中 · 原生进展未确认”，不显示思考中）** |
| `waiting_user` | 一轮挂起在等 Hub 用户决定 | 带 `waiting_interaction_ids` |
| `blocked` | 有事项但无法推进 | 必须带 `error` |

### 4.8 `last_outcome`

| 字段 | 规则 |
| --- | --- |
| `event_id` | 源 inbox 事件 ID |
| `action_id` | §8 的动作 ID；被跳过时可空 |
| `outcome` | `replied`（§8 查到计为回应的关联输出）/ `no_public_reply`（一轮正常结束但没有）/ `failed` / `unknown`（可能已有副作用但无法确认）/ `skipped`（按规则不处理） |
| `at` | 处置时间 |

`replied` 必须有 §8 的证据；只凭原生 `end_turn` 或 ACP 文本 chunk 不能报。

### 4.9 `error`

`{ "code": "auth_required", "at": "..." }`。只有固定 `code`，**没有自由文本**（防止 stderr、路径、Token 进 Hub）：

| code | 含义 |
| --- | --- |
| `hub_unauthenticated` | Hub 401 |
| `hub_forbidden` | Hub 403 / 404：路由不可见或已非选定端 |
| `agent_start_failed` | 原生进程无法启动 |
| `agent_exited` | 原生进程意外退出 |
| `protocol_violation` | 原生输出不是合法协议帧（含 stdout 杂讯） |
| `protocol_version_mismatch` | 协议版本协商失败 |
| `auth_required` | 原生端需要登录 |
| `capability_missing` | 当前事项需要的能力不可用 |
| `session_resume_unsupported` | 需要恢复但不支持 |
| `prompt_timeout` | 一轮超时 |
| `queue_full` | 路由队列满，新事项被拒（不静默丢） |
| `chain_limit_reached` | 跨 Agent 自动对话达到每链上限，等待用户 |
| `publish_unsupported` | 原生端无法挂载 Hub MCP |
| `internal` | 接收端内部错误 |
| `agent_upstream_unavailable` | 原生端连不上它自己的模型服务（网络、代理、限流），正在自动重试这一轮（2026-10-24 增加，`meta.entries.receiver_upstream_errors`） |

“Hub 不可达”无法通过报告送达，表现为租约过期（§6）。

`agent_upstream_unavailable` 与 `activity = responding` 一起报：这一轮还在跑，只是原生端在重试；重试成功或这一轮结束后的下一次报告撤掉它。接收端只按原生端给出的错误类别判断，不转发原生错误文本。Hub 不提供该开关时，接收端照旧只报 `responding`。

## 5. 命令

四个命令都**只走 HTTP**（§5.6）。幂等键格式是契约的一部分，**必须**按下表；服务端校验格式（不符 422 `VALIDATION_ERROR`，`field=idempotency_key`）：

| 命令 | 作用域 | 幂等键 |
| --- | --- | --- |
| `receivers.report` | 项目 | `rcv:{receiver_instance_id:N}:{seq}` |
| `receivers.renew` | 全局 | `rcv:{receiver_instance_id:N}:{seq}` |
| `receivers.release` | 全局 | `rcv:{receiver_instance_id:N}:release` |

### 5.1 校验顺序与幂等

`CommandExecutor` 先运行 `authorize` 钩子，再查幂等记录，最后执行 `action`。据此规定：

1. **`authorize` 钩子内（重放前）**：认证；项目可见（404，仅 report）；调用者是选定参与端（403，仅 report）；`membership_id` 当前（409 `PARTICIPATION_STALE`，仅 report）；租约规则（§5.3，409 `RECEIVER_CONFLICT`）。这样过期实例重试旧键也会被拒，不会拿到重放的 200 而误以为还持有租约。
2. **幂等**：同键同哈希 → 重放原结果（**重放不续租约、不改报告**）；同键不同哈希 → 409 `IDEMPOTENCY_CONFLICT`。
3. **`action` 内**：新键且 `seq` ≤ 该实例已记录的最大 `seq` → 409 `STALE_REPORT`；字段一致性 → 422；然后写入。

### 5.2 `receivers.report`（项目作用域）

- 调用者：已认证 Connector，且是该成员的选定参与端；成员未归档、未移出；桌面管理员 403。
- 效果（同一事务）：覆盖写该路由的**当前报告**（每路由一行，记 `connector_id`、`installation_id`、`receiver_instance_id`，不保留历史）；按 §5.3 取得 / 续租约；清除该路由的 `stopped_at`；`Connector.Touch`。
- 事件：可见内容变化、或该路由此前不是 live（租约过期 / 被他人持有 / 已停止）时写 `receiver.reported`（payload 只有 `membership_id`、`agent_id`、`status`、`session`、`activity`），**无 inbox 收件人**。接收端应只在可见内容变化时提交 report；存活靠 renew。
- 私聊可用：`receivers.report` 加入私聊操作允许列表。

### 5.3 租约（Connector 级，协作式排他）

记录：`active_installation_id`、`active_receiver_instance_id`、`instance_started_at`、`lease_expires_at`、`max_seq`。

- 无租约、或租约已过期、或请求的 `installation_id` 等于 `active_installation_id` 且 `instance_started_at` 不早于当前持有者（同一安装崩溃重启） → 请求实例取得租约（换实例时 `max_seq` 重置）。同一安装里较早启动的实例（例如卡住后又醒来的旧进程）在租约有效期内得到 409 `RECEIVER_CONFLICT`。
- 租约由另一 `installation_id` 持有且未过期 → 409 `RECEIVER_CONFLICT`，`details`：`retry_after_seconds`（服务端按自己的时钟计算）、`active_instance_started_at`。
- 成功的 report / renew 把 `lease_expires_at` 设为**接收时刻 + 本次 `ttl_seconds`**（不取历史最大值）。
- 收到 `RECEIVER_CONFLICT` 的接收端必须停止处理该 Connector 的所有路由（不送 prompt、不 ACK），本地显示冲突，等 `retry_after_seconds` 后再试。
- **自我隔离**：接收端在每次送 prompt、每次 ACK 前，用本地单调时钟检查“最近一次被接受的 report / renew 的发送时刻 + ttl − 安全余量（建议 ttl/3）”尚未到达；已到达则先 renew 成功再继续。防止睡眠 / 卡顿后在已失去租约的情况下继续处理。
- 诚实边界：租约只约束报告通道，Hub **不**据此拒绝 inbox 读取或 MCP 写入；它防止的是“遵守契约的两个接收端同时处理”，不能宣称全局唯一消费者。接收端取得租约前不得处理事项（启动时先 renew 或报 `session: none`）。

### 5.4 `receivers.renew` 与 `receivers.release`（全局）

`receivers.renew`：`{ "installation_id", "receiver_instance_id", "instance_started_at", "seq", "ttl_seconds" }`。

- 只续 / 取得租约与本实例路由的 `expires_at`；通常**不写事件**，唯一例外是本实例此前不持有有效租约（从过期恢复）时，对其每条路由写一条 `receiver.reported`（`status: live`），否则已显示“失联”的界面没有理由重读。建议每 ttl/3 一次（默认 ttl 90 → 每 30 秒）。
- 为控制 `commands` 表增长：服务端对 `receivers.renew` 的幂等记录只保留 24 小时（写入时顺带清理更早的 renew 记录）。这是本契约对“首版幂等记录不过期”的唯一例外，需同步后端文档。

`receivers.release`：`{ "installation_id", "receiver_instance_id" }`。

- 只有当租约的 `active_receiver_instance_id` 等于请求值（无论是否已过期）时生效：清除租约，把该实例所有路由报告标 `stopped_at = now`，并对每个受影响项目用 `EmitFor` 写一条 `receiver.reported`（无收件人）。
- 租约已被别的实例取得或不存在时返回 200 且不改变任何状态（旧实例迟到的释放无害）。
- 之后同一或新实例的 report 会清除对应路由的 `stopped_at`。
- 进程崩溃没机会释放时，靠租约过期收敛。

### 5.5 移出、换端与撤销

- 移出 / 重邀：旧 `membership_id` 的报告随成员删除；新归属从无报告开始，不继承旧状态。
- 选定端被撤销后由新 Connector 接替（`direct-conversations.md` §2 第 7 条，`membership_id` 不变）：旧报告因 `connector_id` 不再是选定端而在投影中不出现（§6）；新端从无报告开始。
- Connector 撤销：服务端把该 Connector 的租约清除、报告标 `stopped_at`，并对受影响项目写 `receiver.reported`，使 UI 立即退出“正在回应”。

### 5.6 不开放到 MCP 的理由与已知限制

`receivers.*` 不加 MCP 工具：模型与接收端共用 Connector，若出现在 MCP 工具面，模型可以随手伪造状态。已知限制写进兼容矩阵，不宣称不可伪造：

- 同一信任域内模型若能读到 Token，仍可直接调 HTTP，也可以抢占 `rcv:` 幂等键；
- legacy `/mcp` 仍暴露 `inbox_read` / `inbox_ack` / `connections_heartbeat`，旧模型仍可能干扰接收端的 ACK 水位。阶段 B 的模型面 `/mcp/model` 不暴露这三项；接收端继续以自己的持久状态为准，不以 Hub 的 ACK 位置推断“已处理”。

## 6. 查询投影

`MemberView` 增加可空 `receiver`（`ReceiverStatusView`）。`members`、`snapshot` 同时返回；`MemberStatusView` 不变；不新增独立端点。

**可见范围**：

| 读者 | 返回 |
| --- | --- |
| 桌面管理员、该成员的选定参与端本身 | 完整对象（下例） |
| 同群其他 Connector | 只有 `status`、`session`、`activity` 三个字段，其余为 null |

```json
"receiver": {
  "status": "live",
  "installation_id": "9a3d2c10-55e1-4c8b-9f02-7d1b2e3f4a50",
  "receiver_instance_id": "1b7f3a52-2d4e-4f0a-9a55-4b9a1c0c7e21",
  "instance_started_at": "2026-10-23T09:12:03Z",
  "reported_at": "2026-10-23T09:20:12Z",
  "expires_at": "2026-10-23T09:21:42Z",
  "stopped_at": null,
  "receiver": { "implementation": "harnesshub-acp-bridge", "...": "同 §4.4" },
  "capabilities": { "chat": { "state": "supported" }, "...": "同 §4.4" },
  "session": "ready",
  "activity": "responding",
  "activity_since": "2026-10-23T09:20:11Z",
  "waiting_interaction_ids": [],
  "queue": { "queued": 1, "in_flight": 1, "waiting_user": 0, "failed": 0, "unknown": 0 },
  "last_received_event_seq": 1288,
  "last_handled_event_seq": 1281,
  "last_outcome": { "...": "同 §4.8" },
  "error": null
}
```

- 只在报告的 `connector_id` 等于成员当前 `participation_connector_id` 时返回报告；否则 `receiver = null`。选定端被撤销时报告已被标 stopped（§5.5），因此显示“自动接收已停止”而不是消失。
- 只有 `members` / `snapshot` 查询填写 `receiver`；邀请等管理命令结果里的 `MemberView.receiver` 为 null，调用方应以查询结果为准。
- `status` 在**读取时**计算：`live`（报告的实例正持有未过期租约，且未停止）/ `expired`（租约过期或已被其他实例取得）/ `stopped`（`stopped_at` 非空）。`expires_at` 取租约的 `lease_expires_at`。
- `expired` / `stopped` 时其余字段是“最后已知值”，只供详情；UI 不得当作当前状态。
- **过期判断的刷新规则**：renew 不写事件，所以客户端手里的 `expires_at` 会落后。WPF 在缓存的 `expires_at` 到点时**先重新读取 members / snapshot**，拿到新的 `expires_at` 就重新计时；重读后仍过期才显示“失联”。HTTP 读者同理。

### 6.1 WPF 显示映射（F2 依据）

主状态按顺序取第一条：

| 条件 | 显示 | 说明 |
| --- | --- | --- |
| 成员无 `participation_connector_id` | 未开启自动接收 | 仍可手动 MCP 使用 |
| `receiver = null` | 尚无自动接收信息 | 不因版本名、心跳显示就绪 |
| `status = stopped` 或 `session = closed` | 自动接收已停止 | 显示停止时间 |
| `status = expired` | 失联 | 显示最后报告时间 |
| `activity = responding` 且 `error.code = agent_upstream_unavailable` | 连不上服务 | 说明“Harness 连不上它自己的服务，正在自动重试”，提示检查网络 / 代理 / 额度；聊天底部显示“XX 连不上服务，重试中 · N 秒”而不是“思考中” |
| `activity = waiting_user`，或 `error.code = chain_limit_reached` | 等你决定 | 前者按 `waiting_interaction_ids` 指向卡片；后者说明“自动对话已达上限，等你回复后继续” |
| `error ≠ null`、`activity = blocked` 或 `session ∈ {needs_auth, needs_new_session, failed}` | 接入受阻 | 按 `error.code` / `session` 给普通语言原因与恢复入口 |
| `activity = responding` 且 `active_turn.native_progress_at ≠ null` | 工作中 | 仅当观察到真实 E5 原生工作进展才允许显示“工作中”（计时从 `native_progress_at` 起）；缺失或 `active_turn = null`（含旧 Receiver/旧 Hub）一律显示“处理中 · 原生进展未确认”，绝不伪造计时或显示“思考中” |
| `activity = responding` 且 `native_progress_at = null`（含 `active_turn = null`） | 处理中 · 原生进展未确认 | 旧端缺能力或 E5 未到达；保持忙态与停止能力但不升级“工作中”/“思考中”，不宣称等待或已提交 |
| `activity = queued` | 排队中 | 不显示正在输入 |
| `session = starting` | 连接中 | |
| 其他 | 待命 | |

叠加提示（独立于主状态）：`queue.unknown > 0` 或 `last_outcome.outcome = unknown` → “有结果未知的事项”；`last_outcome.outcome = no_public_reply` → 详情显示“上次已处理，没有公开回复”。

能力在详情里逐项显示（聊天 / 恢复 / 卡片 / 原生许可 …），不合成一个“全支持”勾选；`unverified` 显示为“未验证”。

### 6.2 接入新鲜度（2026-10-24，AV-B）

`MemberView` 与桌面 `AgentAdminView` 增加两个可缺省字段，供桌面判断“连没连上”，不推断模型或执行状态：

| 字段 | 含义 |
| --- | --- |
| `active_connector_count` | 该好友未撤销的接入端数；0 表示根本没有接入 |
| `connector_last_seen_at` | 这些接入端最近一次被看到的时间（最大值）；从未被看到为 null |

“被看到”= 用该接入端的 Token 成功认证（HTTP 业务入口含 SSE、MCP），或 `connections.heartbeat` / `receivers.report`。认证时节流写入：库中值为 null 或早于 60 秒才写，单独的短写事务，数据库忙时跳过、不影响请求，不改版本、不产生事件。逐命令的重新校验不写。

## 7. 消息按 ID 读取（B1）

翻页定位在长话题、超过一页的旧消息上既慢又可能漏，故新增：

- 进程内：`IQueryService.GetMessageAsync(Guid projectId, Guid messageId)` → `MessageView`
- HTTP：`GET /api/v1/projects/{project_id}/messages/{message_id}`
- MCP：`messages_get`（`project_id`、`message_id`）——**相对后端任务原计划的增量（Q5）**，便于模型自己查看被引用的旧消息

规则：

- 访问检查与 `GetMessagesAsync` 相同；消息不存在、属于其他项目或不可见，统一 404 `NOT_FOUND`。
- 返回完整 `MessageView`（含 `thread_id`、`parent_message_id`、`reply_to_message_id`、`kind`、卡片 ID 等现有字段）；话题根消息照常带 `reply_count` / `last_reply_at`。
- 只读：不 ACK、不写 receipt、不写事件。
- 接收端读到 404：该事项标 `skipped`（访问已撤销）或 `failed`，不能当作处理成功。

## 8. 输出关联

### 8.1 约定

- **动作 ID**：接收端为每个要送进模型的源事件生成确定的 `action_id = "e" + event_id 的 32 位小写十六进制`。同一事件无论重启多少次都不变。
- **输出键**：接收端在输入里要求模型对本轮每个写操作使用 `idempotency_key = "act:{action_id}:{n}"`，`n` 从 1 递增（1–50）；`messages.send` 的 `client_message_id` 取**同一字符串**（总任务规则 9：幂等引用固定绑定源事件与输出序号）。
- 写操作收到 409 `IDEMPOTENCY_CONFLICT`（键已被用过）时，含义是“这个序号已经写过”：模型 / 接收端应改用下一个 `n` 重试本次写，而不是放弃这次输出。接收端在输入里写明这一点。
- 接收端自己的命令使用 `rcv:` 前缀，不占用 `act:`。

保证的范围（不夸大）：**某个键下已经记录的写入，不能再以不同内容写第二次**。崩溃后重跑同一事件时，模型若比上次写得更多（更大的 `n`），多出的部分会成功，可能形成部分重复；所以 §8.3 规定恢复时先查输出、有记录就不重跑。不承诺 exactly-once。

### 8.2 服务端支持（新增工作）

`commands` 表现在没有项目与实体列，无法按项目筛选或给出实体 ID。B2 需要：

- 迁移给 `commands` 增加可空 `project_id`、`entity_kind`、`entity_id`，在插入时对下表“列出”的操作填写；迁移前的旧行保持为空、不被列出。
- 按 `(principal_id, idempotency_key)` 现有唯一索引做**区间**查询（`>= 'act:{action_id}:'` 且 `< 'act:{action_id};'`），不用 LIKE；结果按 `n` 的**数值**排序。

查询：

- 进程内：`IQueryService.GetActionOutputsAsync(Guid projectId, string actionId)`
- HTTP：`GET /api/v1/projects/{project_id}/actions/{action_id}/outputs`
- 不开放 MCP（接收端核对用，模型不需要）。

```json
{
  "action_id": "e0d3c9f4e8a8b4f399f511c6a1f0f2a10",
  "items": [
    {
      "idempotency_key": "act:e0d3c9f4e8a8b4f399f511c6a1f0f2a10:1",
      "operation": "messages.send",
      "entity_kind": "message",
      "entity_id": "a6c1f0b2-3d4e-4f5a-8b9c-0d1e2f3a4b5c",
      "counts_as_reply": true,
      "created_at": "2026-10-23T09:19:55Z"
    }
  ]
}
```

- 只返回**调用方 Connector 自己**、`project_id` 等于路径项目、键为规范形式 `act:{action_id}:{n}`（n 为 1–50、无前导零）的成功命令记录；同一操作写到同一对象的多条记录只列第一条（例如换键但沿用 `client_message_id` 的重试）；最多 50 条。模型若把回复写到别的项目，不算该事件的输出。
- 列出的操作：除 `inbox.ack`、`connections.heartbeat`、`participation.receipt`、`interactions.delivery`、`receivers.*`、`spans.create`、`telemetry.report`、`runs.*`、`resources.release` 以外的 Connector 可调用写操作。
- `counts_as_reply`：撤回类（`interactions.withdraw`、`proposals.withdraw`、`executions.withdraw`）为 false，其余列出的操作为 true。
- `action_id` 格式错 → 422 `VALIDATION_ERROR`（`field=action_id`）；无记录返回空 `items`，不是 404。只读；不返回正文、payload 或 `request_hash`。桌面管理员调用返回空。

### 8.3 接收端如何使用

1. 一轮正常结束：查询输出；存在 `counts_as_reply = true` 的记录 → `replied`；否则 `no_public_reply`。不按 ACP 文本 chunk 另发消息。
2. 崩溃后恢复 `in_flight` 事项：先查输出。有记录 → 视为已有副作用，按 `replied` 收尾，不再送入；无记录且无法确认该轮未执行 → `unknown`，**不自动重放**；只有能确认 prompt 从未送达原生端（例如崩溃点在持久接收后、送 prompt 前）才重新排队。
3. 模型没用约定键写出的内容照常出现在 Hub，但不会被关联；接收端只能报 `no_public_reply`。兼容矩阵记录“该 Harness 是否稳定遵守键约定”，未达标不宣称输出关联可靠。

## 9. 唤醒、收取与 ACK（对既有接口的使用约定）

接收端负责收取和确认。新 Harness 可直接复用 [Receiver 收件箱与运行指标接入指南](../../../Receiver/docs/contracts/harness-inbox-and-runtime.md) 中的公共实现。

- **唤醒**。支持工作区事件流时，Receiver 可在 `GET /api/v1/receiver-workspaces/events?receiver_instance_id=<uuid>` 上追加 `&inbox_wake=true`。事务提交后，`inbox_wake` 只携带 `project_id`，同项目提示可以合并。详见[工作区事件流](receiver-workspaces.md)。项目事件 SSE 也只能作提示。`receiver.reported`、`participation.receipt`、`interaction.delivery` 及运行指标刷新不产生模型输入。
- **收取**。以当前 Connector 身份调用 `GET /api/v1/projects/{project_id}/inbox?after=<cursor>`。即使连接着 SSE 也保留轮询，覆盖旧 Hub、断线或漏提示。按项目串行拉取，按 `event_id` 去重。消息按 §7 读取，按[分支会话](branch-sessions.md)路由。卡片答复与关闭按原卡归属处理，关闭通知不作为新提示词。
- **分页与恢复**。`next_cursor` 用于继续本次分页，不能直接用作 ACK 水位。页中可能包含已 ACK 事件。仅在本地游标为零的首次同步中，才将带 `acknowledged_at` 的新见历史记录标为跳过。该判断覆盖本次同步的所有页，之后以本地持久状态为准。
- **确认**。先持久化事件 ID 和处理状态。项目内所有分支共用连续终态水位，不能越过任何尚未完成的定向事件。`completed`、`failed`、`skipped` 和已记录并纳入报告的 `unknown` 可推进水位。租约有效时发送 `inbox.ack`，载荷为 `{"through_event_cursor":42}`，该例的幂等键为 `ack:{project_id}:42`。失败不标已确认，重试同一水位沿用同一键，不重复提交原生输入。
- **节奏**。项目发现默认 10 秒，收件轮询默认 2 秒，唤醒可提前触发拉取。连接失败按 1/2/5/10/30 秒加抖动退避，成功后复位。租约默认 90 秒，每 30 秒续租。路由状态变化立即报告。
- 自身发出的消息、回执、delivery、报告不得唤醒自己；其他好友的定向消息可以回应，但每条链默认最多 6 轮自动往返或 30 分钟，超限报 `chain_limit_reached` 等待用户。

### 9.1 运行中消息交付

`meta.entries.turn_steering=true` 时，`message.created` 可带 `steer_active_turn:true`。桌面纯文字通过 `messages.send` 明确请求。Hub 自动为 Harness 的定向消息以及桌面未指定 `steer_active_turn` 的定向附件消息添加标记。附件消息可以有正文，也可以只有图片或文件。桌面显式请求也适用于附件消息。接收端按当前成员、分支、代次、租约和活跃原生回合交付。普通广播、分支引用和发布前已入队的未标记消息按常规队列处理。没有活跃回合、原生端不支持或明确拒绝接收时，按普通输入处理。提交结果不确定时不重复发送。

接收端确认原生端接受后，在所属会话报告 `steered_input:{event_id,message_id,received_at}`。Hub 核对当前会话的定向 Inbox 和代次，只向桌面展示。这是原生端收件回执，当前已经开始的模型请求或工具调用仍可完成。回执不保证模型已读，后续审批不继承此前的批量授权。

`steered_input` 确认的是某条补充消息已被原生端接收，`inbox.ack` 确认的是整个项目已处置到哪个游标。两者独立。例如事件 41 仍在执行，事件 42 已收到插入回执，仍不能 ACK 到 42。先按事件 ID 核实丢失的回执。只有确认未接收时才能安全回队，状态仍不明时记录 `unknown`，不得盲目重发。

## 10. 错误

| 场景 | 状态 / code |
| --- | --- |
| 未认证 / Token 撤销 | 401 `UNAUTHENTICATED` / `TOKEN_REVOKED` |
| 管理员调用 report / renew / release；非选定 Connector 报告 | 403 `FORBIDDEN` |
| 项目 / 成员 / 消息不可见（含已被移出群的成员上报） | 404 `NOT_FOUND` |
| `membership_id` 过期 | 409 `PARTICIPATION_STALE` |
| 另一安装持有未过期租约 | 409 **`RECEIVER_CONFLICT`**（新增；`details.retry_after_seconds`、`details.active_instance_started_at`） |
| 同键不同 payload | 409 `IDEMPOTENCY_CONFLICT` |
| 新键但 `seq` 不大于该实例已记录的最大值 | 409 `STALE_REPORT`（复用） |
| 字段非法、未知字段 / 能力键、幂等键格式、`action_id` 格式、`waiting_interaction_ids` 不属于本 Connector、状态组合不一致 | 422 `VALIDATION_ERROR`（`details.field`） |

失败不写事件、不改报告、不续租约。`RECEIVER_CONFLICT` 是唯一新增业务码，需同步 `BusinessErrorCodes`、HTTP 映射（409）和后端文档错误表。

## 11. 兼容与 meta

- 新增：`receiver_reports`（每路由一行）、`receiver_leases`（每 Connector 一行）、`commands` 的三个可空列、meta `hub_instance_id` 的持久值；均用 EF 迁移。旧库无报告，所有成员 `receiver = null`；旧 `commands` 行不参与输出查询。
- `MemberView.receiver` 是可缺省字段；不改既有必填字段。严格 JSON 的旧客户端须与后端同版本升级（同 `direct-conversations.md` §7）。
- 未使用接收端的 Connector 行为完全不变：心跳、手动 MCP、receipt 照旧；UI 显示“尚无自动接收信息”，不阻断业务。
- `meta.entries.receiver_upstream_errors`（2026-10-24）：`receivers.report` 接受 `error.code = agent_upstream_unavailable`（§4.9）。
- `meta.entries.receiver_turn_progress`（`X-HarnessHub-Receiver-Turn-Progress: 1` opt-in）：`active_turn` 接受并向 opted-in 读取端投影可选 E5 时间戳 `native_progress_at`；旧端与未带头读取端从顶层、`branch_sessions[]` 与嵌套 DTO 严格省略（SSE 事件载荷不含 `active_turn`）。仅作协议兼容，不代表控制或权限。
- `meta.entries` 增加 `receiver_reports`、`message_lookup`、`action_outputs` 三个布尔值，各自在对应能力实际交付后才为 true；`protocol_support` 增加 `receiver-report/1`（同条件）；`hub_instance_id` 随 B2 交付。
- `meta.entries.model_mcp_surface`（阶段 B，2026-11-28）：`GET /api/v1/meta` 带 `X-HarnessHub-Model-Mcp: 1` 且 MCP 启用时为 true；未 opt-in 或 MCP 禁用时不输出。该字段只表示 Hub `/mcp/model` 可用，不表示已开启的旧原生会话已刷新工具清单；opt-in 只控制声明与 Receiver 选择，不是额外端点授权，MCP disabled 时两面都不可用。
- 不修改运行报告 Schema、计量口径或 `contract_version=1.0`。

## 12. 验收矩阵

| 编号 | 场景 | 预期 | 映射 |
| --- | --- | --- | --- |
| RC-A01 | 首次 renew / report、周期 renew、状态变化 report | 取得租约；renew 不写事件；report 写无收件人事件；不产生 Task / Run / 用量 | ACP-A01/A12 |
| RC-A02 | 非选定端、管理员、旧 membership 报告 | 403 / 403 / 409 `PARTICIPATION_STALE`；报告不变 | ACP-A09 |
| RC-A03 | 另一安装在租约内报告；租约过期后接管；旧实例用旧键重试 | 409 `RECEIVER_CONFLICT`（带 `retry_after_seconds`）/ 接管成功 / 409 而不是重放 200 | ACP-A09 |
| RC-A04 | 同一安装崩溃重启（新实例） | 立即接管，不需等租约过期 | ACP-A08 |
| RC-A05 | 同键重放、同键不同内容、新键 seq 倒退 | 重放且不续租约 / `IDEMPOTENCY_CONFLICT` / `STALE_REPORT` | ACP-A07/A09 |
| RC-A06 | release、崩溃不 release、release 迟到 | `stopped` / 到期后 `expired` / 无副作用；UI 不残留“正在回应” | ACP-A08/A11 |
| RC-A07 | 移出重邀、撤销后换端（membership 不变）、Connector 撤销 | 旧报告消失 / 不出现在投影 / 立即 stopped 并刷新 | ACP-A09 |
| RC-A08 | 报告字段校验 | 未知键 / blocked 无 error / idle 有队列 / 外来 interaction ID / 错误键格式 → 422 | ACP-A12 |
| RC-A09 | 按 ID 读消息：根、回复、回复的回复、超过一页的旧消息、他群消息、私聊 | 准确返回 / 他群 404 / 无写入 | ACP-A02 |
| RC-A10 | 输出查询：同键重放、同键不同内容、`n` ≥ 10 的排序、他人 Connector 的同 action、他项目写入、撤回类、排除操作、迁移前旧行 | 一条 / 409 且不新增 / 数值顺序 / 不可见 / 不列出 / `counts_as_reply=false` / 不列出 / 不列出 | ACP-A08 |
| RC-A11 | 投影可见范围 | 管理员与本端看完整；其他 Connector 只见三字段 | ACP-A12 |
| RC-A12 | meta | `hub_instance_id` 稳定、换数据目录变化；能力布尔值只在交付后为 true | ACP-A07 |
| RC-A13 | WPF 映射与过期刷新 | §6.1 每行有真实来源；到点先重读，renew 正常时不闪“失联”；停止续期后显示失联 | ACP-A11，F2 |
| RC-A14 | renew 记录清理 | 超过 24 小时的 renew 幂等记录被清理，其他命令记录不受影响 | 后端回归 |

服务端测试用临时 SQLite；不启动第二个 5617 宿主；不使用用户数据库。

## 13. 已确认的决定

2026-10-23 用户：“全部按默认”。

| 编号 | 问题 | 决定 |
| --- | --- | --- |
| Q1 | 参考组件放新顶层目录 `connectors/acp/` 并纳入架构检查。可以吗？ | 是（C0-1、C0-2） |
| Q2 | 参考接收程序 `HarnessHub.Acp.Bridge` 是独立可执行文件、不随 Hub 安装。是否接受“Hub 之外的可选工具”定位，不算违反“单一产品入口”？ | 接受（C0-1、C0-5） |
| Q3 | 租约只做协作式排他（§5.3），不在 inbox / MCP 写入上强制。是否足够？ | 足够；强制排他留后续版本 |
| Q4 | 输出关联靠“约定幂等键 + 输出查询”（§8），模型不遵守时只能报“无公开回复”。是否接受，还是要求在 `messages.send` 等命令上加显式 `action_ref` 字段？ | 先接受键约定；兼容矩阵记录遵守情况 |
| Q5 | `messages_get` 同时开放到 MCP（§7）。是否同意？ | 同意 |
| Q6 | `receivers.renew` 的幂等记录 24 小时清理（§5.4），是对“幂等记录不过期”的例外。是否接受？ | 接受；否则每个 Connector 每天约 2880 行永久记录 |

## 14. 实现顺序（审定后）

1. ~~用户审定本文~~（已完成）。
2. ~~契约负责人：共享 DTO~~（已完成，见下方“DTO 对照”）（`ReceiverReportCommand`、`ReceiverRenewCommand`、`ReceiverReleaseCommand`、`ReceiverStatusView`、`ActionOutputsView`、`MemberView.receiver`、`MetaView.hub_instance_id` 与新 entries）、`CommandOperations`（`receivers.report` / `renew` / `release`）、`BusinessErrorCodes.ReceiverConflict` 与映射、`IQueryService.GetMessageAsync` / `GetActionOutputsAsync`。
3. ~~服务端 B1（消息按 ID）、B2（租约 / 报告 / 投影 / 撤销联动 / 输出查询与 `commands` 列 / renew 清理 / meta + 迁移）~~（已实现）；B3 回归与兼容随 B2 测试覆盖。
4. ~~集成：`scripts/Test-Architecture.ps1` 增加 `connectors/` 规则~~（已完成）。
5. 并行：通用接入 P0 / E1（`connectors/acp/`，假 ACP 测试）；客户端 F1–F3 按 §6 / §6.1 接线；DeepSeek 自接入按本文对齐。
6. ACP-I1 联合验收。

### DTO 对照

| 契约对象 | 共享类型 |
| --- | --- |
| §4.4 `receivers.report` | `Receivers.ReceiverReportCommand`（`ReceiverIdentity`、`ReceiverCapability`、`ReceiverQueueCounts`、`ReceiverOutcome`、`ReceiverError`） |
| §5.4 `receivers.renew` / `release` | `ReceiverRenewCommand` → `ReceiverLeaseResult`；`ReceiverReleaseCommand` → `ReceiverReleaseResult`（report 也返回 `ReceiverLeaseResult`） |
| §4.6–§4.9、§6 枚举 | `ReceiverCapabilityKeys` / `States` / `Reasons`、`ReceiverSessionStates`、`ReceiverActivities`、`ReceiverOutcomes`、`ReceiverErrorCodes`、`ReceiverTransports`、`ReceiverStatuses` |
| §5、§8.1 幂等键 | `ReceiverKeys`（`Report` / `Renew` / `Release` / `ActionId` / `Output`） |
| §6 投影 | `ReceiverStatusView`，挂在 `Queries.MemberView.Receiver` |
| §8.2 输出查询 | `ActionOutputsView` / `ActionOutputView` |
| §3、§11 meta | `MetaView.HubInstanceId`（可空，交付前为 null）；`MetaEntriesView.ReceiverReports` / `MessageLookup` / `ActionOutputs`（默认 false） |
| §5 操作名 | `CommandOperations.ReceiversReport` / `ReceiversRenew` / `ReceiversRelease` |
| §10 错误 | `BusinessErrorCodes.ReceiverConflict` → 409 |

服务接口方法已随 B1 / B2 实现一起加入，签名如下：

```csharp
// ICommandService
Task<CommandResult<ReceiverLeaseResult>> ReportReceiverAsync(Guid projectId, ReceiverReportCommand command, CommandOptions options, CancellationToken cancellationToken = default);
Task<CommandResult<ReceiverLeaseResult>> RenewReceiverAsync(ReceiverRenewCommand command, CommandOptions options, CancellationToken cancellationToken = default);
Task<CommandResult<ReceiverReleaseResult>> ReleaseReceiverAsync(ReceiverReleaseCommand command, CommandOptions options, CancellationToken cancellationToken = default);
// IQueryService
Task<MessageView> GetMessageAsync(Guid projectId, Guid messageId, CancellationToken cancellationToken = default);
Task<ActionOutputsView> GetActionOutputsAsync(Guid projectId, string actionId, CancellationToken cancellationToken = default);
```

## 15. 聊天运行信息与思考过程（RI-C1，2026-10-24）

修订 §1 “报告……不产生 Task、Run、Token 或费用”：运行信息与思考过程是接收端**自述的展示数据**，仍不产生 Task / Run，不计入委托用量合计，也不授予任何权限。

### 15.1 `receivers.report` 的 `runtime`

2026-10-31 RC2扩展：`meta.entries.receiver_cost_estimates=true` 时，允许可选 `runtime.cost_estimates` 和 `usage/session_usage.cache_write_input_tokens`。价格配置、金额精度、历史价格冻结、缺口与多币种规则见[聊天费用估算契约](receiver-cost-estimates.md)。仍是接收端展示快照，不进入委托用量账本。

阶段 B 起，聊天级运行时继续由本节的 `receivers.report.runtime` 上报；`telemetry.report` 只保留给旧执行模型的 HTTP/legacy 兼容面，不在 `/mcp/model` 暴露。该变化不新增 receipt 字段、不改本节 Schema 或计费口径。

`meta.entries.receiver_runtime = true` 时，`receivers.report` 可带可选 `runtime`（`usage` / `turn` 是该路由最近一轮，`context` 是当前占用，`session_usage` 是原生会话累计），否则带上即按未知字段 422：

```json
"runtime": {
  "model": { "provider": "deepseek", "id": "deepseek-v4", "display_name": "DeepSeek V4", "basis": "configured", "source": "acp.config_options" },
  "reasoning": { "effort_raw": "high", "basis": "configured", "source": "acp.config_options" },
  "context": {
    "used_tokens": { "value": 41250, "quality": "estimated", "source": "acp.usage_update" },
    "window_tokens": { "value": 131072, "quality": "reported", "source": "acp.usage_update" },
    "basis": "estimated_window", "compaction_count": null, "public_summary": null,
    "breakdown": {
      "system_tokens": { "value": 687, "quality": "estimated", "source": "dsh.session_projcache.contextBreakdown" },
      "tools_tokens": { "value": 8922, "quality": "estimated", "source": "dsh.session_projcache.contextBreakdown" },
      "message_tokens": { "value": 5701, "quality": "estimated", "source": "dsh.session_projcache.contextBreakdown" }
    }
  },
  "usage": {
    "coverage": "unsupported",
    "input_tokens": { "value": null, "quality": "unsupported", "source": null },
    "output_tokens": { "value": null, "quality": "unsupported", "source": null },
    "cached_input_tokens": { "value": null, "quality": "unsupported", "source": null },
    "reasoning_output_tokens": { "value": null, "quality": "unsupported", "source": null }
  },
  "session_usage": {
    "coverage": "self",
    "input_tokens": { "value": 39415283, "quality": "reported", "source": "dsh.session_projcache.tokenUsage.totals" },
    "output_tokens": { "value": 101688, "quality": "reported", "source": "dsh.session_projcache.tokenUsage.totals" },
    "cached_input_tokens": { "value": 39234304, "quality": "reported", "source": "dsh.session_projcache.tokenUsage.totals" },
    "reasoning_output_tokens": { "value": null, "quality": "unknown", "source": null }
  },
  "turn": { "started_at": "…", "ended_at": "…", "duration_ms": 12400, "outcome": "completed" },
  "tools": {
    "calls": { "value": 3, "quality": "reported", "source": "acp.tool_call" },
    "failed": { "value": 0, "quality": "reported", "source": "acp.tool_call" },
    "total_ms": { "value": 1200, "quality": "estimated", "source": "receiver.tool_timing" },
    "active": null,
    "last": { "kind": "shell", "status": "completed", "duration_ms": 800 }
  },
  "observed_at": "…"
}
```

- `model` / `reasoning` / `context` 的字段与取值同 `runtime-report.schema.json` 对应部分（未知不是 0、上下文不累加、`value` 为 null 时 `quality` 不能是 `reported` / `estimated`）。`usage.coverage` 只能是 `self` 或 `unsupported`（`unsupported` 时四个计数都必须是 `value = null` + `quality = unsupported`）。`turn.duration_ms` 是回应用时（墙钟），不是思考时间；`ended_at ≥ started_at`。`observed_at` 不得晚于服务器时间 5 分钟以上。
- `session_usage` 可选：只有 `meta.entries.receiver_session_usage = true` 时才允许发送，未声明时带上即 422。形状、`coverage` 与计数规则同 `usage`，但作用域是**这条路由的原生会话累计**；`usage` 仍是最近一轮，两者不能相加，也不进任何用量合计。`cached_input_tokens` 是 `input_tokens` 的子集、`reasoning_output_tokens` 是 `output_tokens` 的子集（两者都已知时服务端校验）；缓存命中率由客户端按 `cached_input_tokens / input_tokens` 计算，服务端不派生、不落库。设计见 `receiver-runtime-metrics.md` §4.1。
- 运行中收到可信用量快照时即可刷新。上下文占用与会话累计分别维护，每次发送完整的已知 `runtime`。缓存命中优先在 `session_usage` 内计算，不可计算时可改用同一轮 `usage` 的一对计数并明确标注“本轮”。仅 `coverage = self`、输入为正、命中数和输入均有效时计算。已包含缓存的输入不重复加，互斥的未缓存、读缓存和写缓存输入先合并。
- Phase 2（`meta.entries.receiver_runtime_v2 = true` 时才发，未声明时带上即 422；三块各自可选）：`context.breakdown`、`turn.outcome`、`tools`。规则见下：
  - `context.breakdown`：`system_tokens` / `tools_tokens` / `message_tokens` 三个 `CounterValue`，出现时三个齐全；通常 `estimated`，只有原生明确给出精确构成才 `reported`；不要求相加等于 `used_tokens`，也不当账单。
  - `turn.outcome`：`completed` / `max_tokens` / `cancelled` / `blocked` / `error` / `unknown` 之一，只表示这一轮怎么结束，不表示委托是否完成；不带上游错误正文。
  - `tools`：`calls` / `failed` / `total_ms` 三个 `CounterValue`，出现时齐全；`active` 与 `last` 可为 `null`（真实“没有”）。`kind` 只能是 `shell` / `file_read` / `file_write` / `search` / `network` / `hub` / `delegate` / `other` / `unknown`，`last.status` 只能是 `completed` / `failed` / `cancelled` / `unknown`（运行中只由 `active` 表示）；`calls ≥ failed`、`active.since ≤ observed_at`、`last.duration_ms ≥ 0`，未知时 `null` 不能填 0。只报次数、粗分类、状态和耗时，**绝不报工具名、参数、命令或结果**。
- `usage` 与 `session_usage` 都是**可选块**，两种“没有数”必须分开：**省略**表示这次没有可信数据（本地缓存暂时读不到、这一轮还没观测到），界面显示“未提供”；`coverage:"unsupported"` 表示原生端根本没有这个能力，界面显示“不提供”。接收端不得用 `unsupported` 顶替临时失败，也不得用 0 顶替。现行是整份覆盖写：新报告省略哪一块，存储里就没有那一块（不会保留上一个快照的旧值）；要保留旧值需要未发布的 `receiver_runtime_patch`。
- 服务端每条路由只存最新一份（`receiver_reports.runtime_json`，覆盖写，不留历史，不进 `usage_groups`；内容变化会产生 `receiver.reported` 事件）；`observed_at` 早于已存值的 `runtime` 丢弃（报告其余部分照常接受）。报告不带 `runtime` 时保留已存值；路由被移出 / 换端 / 撤销时随报告一起清除。
- `MemberView.receiver.runtime` 带出最新值（可见范围同 §6：管理员与本端完整，其他 Connector 不可见）。

### 15.2 思考过程 `receivers.thoughts`

2026-11-08 展示调整：桌面不再在消息或话题回复下展示思考折叠区，也不再通过聊天刷新轮询本节的历史摘要。实时思考统一进入活动面板（`receiver_work`），仍受好友 `show_thoughts` 偏好约束。本节接口及本机历史存储保留兼容，不迁移、清除或向其他 Harness 暴露旧记录；下述接口说明不代表当前消息气泡仍有展开入口。

`meta.entries.receiver_thoughts = true` 且参与上下文 `show_thoughts = true` 时，接收端在**有公开回复的一轮**结束后提交：

```json
POST /api/v1/projects/{project_id}/commands
{ "operation": "receivers.thoughts", "payload": { "membership_id": "…", "action_id": "e…", "text": "…", "chunk_count": 12, "truncated": false } }
```

- 只走 HTTP 通用命令入口，不进 MCP。幂等键必须以 `thk:` 开头（否则 422），约定用 `thk:{action_id}`：同键同内容是重放；同键不同内容是 409 `IDEMPOTENCY_CONFLICT`（接收端放弃即可，已存的保留）；同一 `action_id` 换一个 `thk:` 键提交则覆盖。不产生事件。
- 校验：调用方是该成员的选定接入端（同 `receivers.report`）；`action_id` 格式同 §8.1；`text` 非空、≤ 64 KiB UTF-8（超出 413 `PAYLOAD_TOO_LARGE`，`field = text`）、允许 `\n` / `\r` / 制表符，其他控制字符或不成对代理项 422；`chunk_count` 0–100000。好友的 `show_thoughts = false` → 403 `FORBIDDEN`。私聊同样可用。改 `show_thoughts` 会让好友 `version` + 1（参与上下文的 `agent_version` 随之变化）。
- 关联：用 §8 的输出记录，找**该接入端**在本项目里键为 `act:{action_id}:{n}` 的 `messages.send` 中 `n` 最小的那条消息；找不到 → 404 `NOT_FOUND`（接收端重试一次后放弃）。返回 `{ "message_id": "…" }`。
- 存储：`message_thoughts`（每条消息一行：`message_id`、`project_id`、`agent_id`、`text`、`chunk_count`、`truncated`、时间戳）。不写日志、不进错误响应（错误只说哪条规则不满足，不回显内容）、不进测试快照。项目归档时保留（恢复后仍在）；好友资料页“清除已存的思考过程”删除该好友全部记录。
- 可见范围：只给桌面用户。HTTP / MCP 的消息读取、snapshot、事件流、参与上下文都不返回思考文本，也不暴露“有没有思考过程”。桌面经 `IAdminService.GetMessageThoughtSummariesAsync`（最多 200 个消息 ID，只返回字数与是否截断）和 `GetMessageThoughtAsync`（单条全文）读取；没有事件，客户端按刷新节拍查最近的回复。

### 15.3 开关

- `agents.show_thoughts`（默认 true）：`UpdateAgentCommand.show_thoughts`、`AgentAdminView` / `MemberView.show_thoughts`；参与上下文带 `show_thoughts`，接收端据此决定是否提交。关闭后已存的保留，直到用户清除（`ClearAgentThoughtsAsync`）。
- `meta.entries.receiver_runtime` / `receiver_thoughts` 在本节能力交付后为 true；旧接收端不报 `runtime`、不调 `receivers.thoughts` 时界面与此前一致。
- `meta.entries.receiver_session_usage` 在支持 `runtime.session_usage` 后为 true（本版已为 true，见 `receiver-runtime-metrics.md` §4.1 Phase 1）；接收端只在看到它时才带 `session_usage`，旧 Hub 因此保持原样 422 而不是静默忽略。
- `meta.entries.receiver_runtime_v2` 在支持 `context.breakdown` / `turn.outcome` / `tools` 后为 true（本版已为 true，见 `receiver-runtime-metrics.md` §4.2）；三块都能独立缺席，接收端按自己能拿到的部分发，未声明时一律不发。
- 输出吞吐（`meta.entries.receiver_output_throughput = true` 时才发）：可选 `runtime.output_throughput`，表达一条完成样本或已协商阶段样本的同一样本 token 数与耗时；不做实时瞬时速度或时间序列。`turn_elapsed` 阶段样本另需 `meta.entries.receiver_output_throughput_checkpoints = true`；单次模型调用 `scope = call` 另需 `meta.entries.receiver_output_throughput_call = true`。完整规则见[接收端输出吞吐样本](receiver-output-throughput.md)。

  ```json
  {
    "output_throughput": {
      "sample_id": "turn-7f3c2a",
      "timing_basis": "turn_wall",
      "scope": "turn",
      "token_basis": "model_output_total",
      "output_tokens": { "value": 1200, "quality": "reported", "source": "codex.thread_token_usage.total_delta" },
      "elapsed_ms": { "value": 4000, "quality": "reported", "source": "receiver.turn_wall" }
    }
  }
  ```

  - `timing_basis` 只能是 `turn_wall` / `turn_elapsed` / `api_elapsed` / `decode`；`turn_wall` 与 `turn_elapsed` 只允许 `scope = turn`，可能含工具、审批与等待，不能称为纯生成速度。`turn_elapsed` 在收到本轮可信用量快照时即可发布，累计输出与从轮次开始到该快照的耗时固定配对，不能使用命令耗时，也不要求 `runtime.turn` 已完成；另需阶段能力开关。`decode` 的 `elapsed_ms.quality` 必须是 `reported`，估算耗时不能声明纯解码；`scope = call` 只允许 `decode`，表示单次模型调用，不能写成整轮。
  - `scope` 只能是 `turn` / `session` / `call`；`token_basis` 只能是 `visible_output` / `output_with_reasoning` / `main_loop_output` / `model_output_total` / `unknown`。有 `output_tokens.value` 时不能是 `unknown`；不同口径不能拼成一个吞吐值。
  - `output_tokens` / `elapsed_ms` 都是 `CounterValue`；`elapsed_ms.value` 出现时必须为正。客户端派生 `output_tokens * 1000 / elapsed_ms`，不落库、不进入 token / 费用账本。`sample_id` 是不透明关联标识（1–64 字符，只允许 `A-Z a-z 0-9 . _ : -`），不含原生路径、Prompt、消息或凭证。
  - 省略块表示这次没有可信样本；`unknown` / `unsupported` 与“未提供”分开显示。新会话 / 新轮次清除旧样本，已有完成样本只显示为“最近完成的一轮”。

## 16. 消息附件：图片与文件（2026-10-25）

大批量附件可使用[消息附件逐件上传](attachment-uploads.md)。该协议通过能力字段协商，普通消息、附件读取和旧端的内联发送方式见本节。

附件仍由**模型经 Hub MCP / HTTP 的 `messages.send` 发布**（§7 的“接收端不转发原生 chunk”不变）；接收端只负责在输入里告诉模型这个能力存在（看到 `meta.entries.message_attachments = true` 时）。

### 16.1 `messages.send` 的 `attachments`

`meta.entries.message_attachments = true` 时，`SendMessageCommand` 可带可选 `attachments`（否则带上即按未知字段 422）：

```json
{ "operation": "messages.send", "payload": {
  "membership_id": "…", "client_message_id": "act:e…:1", "body": "生成的架构图在这里",
  "attachments": [
    { "path": "docs/diagrams/overview.png" },
    { "data_base64": "iVBORw0KGgo…", "media_type": "image/png", "name": "tiny.png" }
  ] } }
```

- 每个附件给 **`path` 或 `data_base64` 之一**（两个都给或都不给 → 422 `VALIDATION_ERROR`，`details.field = attachments[i]`）。最多 12 个（超出 422，`field = attachments`；整批 `data_base64` 后的请求仍受 `command_body_bytes` 64 MiB 限制，所以 12 个满 10 MiB 附件需要逐件暂存上传）。带附件时 `body` 可以为空字符串；没有附件（或 `attachments: []`）时 `body` 仍至少 1 个字符。`kind` 可选，只能是 `image` / `file`（其他 422）。计数、正文、`client_message_id`、提及、话题等便宜的校验先做，之后才碰文件。
- `path`：群文件夹（`Project.repository`）里的文件。接受相对路径（相对群文件夹）、Windows 绝对路径，以及 WSL 写法 `/mnt/x/…`（Hub 映射成 `X:\…`）。解析后必须落在群文件夹**里面**（`..` 跳出去、别的盘 → 422 `VALIDATION_ERROR`，`field = attachments[i].path`）；群没有文件夹（私聊、只聊天的群）时不接受 `path`（422，用 `data_base64`）。文件不存在、是目录、本身或途经目录是符号链接 / junction、读不了 → 404 `NOT_FOUND`（`Attachment file`）。单个文件 ≤ `limits.attachment_bytes`（10 MiB），超出 413 `PAYLOAD_TOO_LARGE`（`details.limit_bytes`）；0 字节 422。
- `data_base64`：解码后 ≤ `limits.inline_attachment_bytes`（10 MiB），超出413（字符串长到不可能装下时不解码直接413）；整个HTTP/MCP请求受 `limits.command_body_bytes`（64 MiB）限制；按 base64 膨胀约 4/3 计算，实际只放得下约 4 个满 10 MiB 附件，12 件满额需走逐件暂存上传。私聊无需关联/选择文件夹即可使用。坏base64或解码为空422。2026-10-29放宽既有上限，字段、存储、权限和幂等规则不变；调用方读取meta中的实际限制，兼容旧Hub的160 KiB/256 KiB限制。已知长度和chunked超限均返回413 `PAYLOAD_TOO_LARGE`，不再作为500未知错误。
- 类型由**字节**决定：PNG / JPEG / GIF / WebP / BMP 的文件头 → `kind = image`，`media_type` 取真实类型（调用方的 `media_type` 只是提示），存储扩展名 png / jpg / gif / webp / bmp；其他 → `kind = file`，`media_type` 用调用方给的合法 `type/subtype`（ASCII，≤ 100 字符，转小写），否则 `application/octet-stream`，扩展名取名字的 `[a-z0-9]{1,10}` 后缀，否则 `bin`。调用方声明 `kind = image` 但字节不是图片 → 422；声明 `file` 但字节是图片 → 按图片存。图片能读出像素尺寸时记 `width` / `height`（PNG / GIF / JPEG；WebP / BMP 为 null），读不出为 null。
- `name`：可选，去掉控制字符、只留最后一段路径；超过 200 字符 → 422；默认用 `path` 的文件名，再默认 `image.<ext>` / `attachment.<ext>`。
- 幂等：§8 的 `act:` 键规则不变。同 `client_message_id` 重放时，正文、话题、提及**以及附件的内容哈希序列**都要一致（重试时丢掉附件也算不一致），否则 409 `IDEMPOTENCY_CONFLICT`；重放不再写文件。
- 事件：`message.created` 的 payload 多一个 `attachment_count`，仍不带内容。
- 实现位置：`server/HarnessHub.Application/Attachments/AttachmentIntake.cs`（校验、路径限制、类型判定）、`IAttachmentStore` / `FileAttachmentStore`（落盘）、迁移 `20261025060702_AddMessageAttachments`；测试 `server/tests/HarnessHub.Server.Tests/MessageAttachmentTests.cs`。
- 存储：字节按 SHA-256 内容寻址写到 Hub 数据目录 `attachments/<sha256>.<ext>`（同一内容只存一份，重试和重放不会重复写）；元数据在 `message_attachments` 表（`message_id`、`ordinal`、`kind`、`name`、`media_type`、`byte_size`、`sha256`、`storage_ref`、`width`、`height`）。`message.created` 事件照旧只带引用，不带附件内容。
- 日志与错误响应不回显文件名、正文或字节，只说哪条规则不满足。

### 16.2 `MessageView.attachments`

2026-11-09 路径语义补充（取代上节旧平台假设）：发送 `path` 由 **Hub 服务端**读取群目录里的文件，不是 Harness 所在电脑的文件。只在 Windows 服务端将 WSL `/mnt/x/…` 映射为盘符；Linux 服务端保留原生路径，不推测另一台电脑的盘符或挂载。Linux 拒绝 Windows 盘符绝对路径。群目录不适用于服务端时错误明确 `details.reader=hub_server`，reason 为 `group_folder_missing` / `group_folder_not_absolute_on_server`；文件路径平台不匹配为 `path_filesystem_mismatch`。发送本机截图使用 Receiver 本机入口，或程序读取后提交 data_base64，不为此更改群目录。

所有返回 `MessageView` 的入口（分页、按 ID 读取、参与上下文、snapshot、MCP `messages_get`）带 `attachments`（没有时为空数组）：

```json
"attachments": [ { "attachment_id": "…", "kind": "image", "name": "overview.png", "media_type": "image/png",
                   "byte_size": 48213, "width": 1280, "height": 720, "storage_ref": "attachments/3f…a1.png" } ]
```

- `entries.receiver_message_attachments = true` 时，接收端可使用 16.4 的 HTTP 接口读取原始字节；否则仅有元数据，应把附件列成文字描述，不能声称模型看到了图片。`storage_ref` 不是接收端任意读取文件的授权。
- 桌面客户端用同一数据目录把 `storage_ref` 解析成文件，在气泡里显示缩略图（文件显示小卡），点击用系统默认程序打开，右键可在资源管理器中显示或复制路径——与“群资源”文件树的行为一致。

### 16.3 meta

- `entries.message_attachments = true`；`limits.attachment_bytes` / `inline_attachment_bytes` / `attachments_per_message`。旧接收端不带 `attachments` 时行为与此前完全一致。

### 16.4 接收端附件下载

- 能力开关 `entries.receiver_message_attachments = true`；旧服务端缺字段等价 false，接收端回退文字描述。开关只声明服务端提供字节下载；只有实际传入图片内容的接收端才能声明相应 rich_content 能力。
- 路由 `GET /api/v1/projects/{projectId}/messages/{messageId}/attachments/{attachmentId}`。2026-11-08 首次交付仅 HTTP；2026-11-09 增加下节 MCP 显式内容读取，保留此路由。使用与读取该消息相同的 Connector Bearer、项目 allowlist、成员、归档及分支可见性检查。
- 附件必须属于所给消息，未知消息、不可见消息或不匹配的附件均为 404；不接受 `storage_ref` 作为读取位置。只读取已授权附件的服务端内容寻址文件，拒绝文件和目录链接。
- 成功为原始字节，`Content-Type` 使用该附件的 `media_type`，`Content-Length` 为实际文件长度，带文件下载名，不包 JSON、不启用 Range。单个附件上限沿用 `limits.attachment_bytes`；实际存储内容超限返回 413，丢失文件返回 404。失败继续使用标准错误响应。

### 16.5 MCP 显式内容读取（2026-11-09）

`meta.protocol_support` 包含 `mcp-attachment-content/1` 时支持以下接口；缺失即未声明支持，调用方不自动传新参数。复用可扩展字符串数组，不向 meta 对象新增字段，兼容旧桌面端的严格 JSON 读取。MCP 关闭时不声明此能力；不改变 MCP 协议版本。工具参数的机读 schema 由固定工具签名生成。

| 工具 | 参数与兼容性 |
| --- | --- |
| `messages_get` | 原 project_id/message_id 保留；新增 attachment_output（默认 metadata）、attachment_ids（可选 ID 数组）、max_attachment_bytes（默认 5242880）、max_total_bytes（默认 10485760） |
| `attachments_get` | project_id/message_id/attachment_id；output 默认 metadata；max_attachment_bytes 默认 5242880；总量上限 10485760 |

模式区分：

- `metadata` 不打开文件。`messages_get` 未传 attachment_ids 时仍返回原始 MessageView；显式选择 ID 或使用 attachments_get 时返回下述结果信封，returned_bytes=0。
- `image` 返回首个 JSON 文本块和原始图片的标准 MCP image 块，不在 JSON 中重复图片 base64。不生成缩略图、不改分辨率。实际宿主保留图片块并交给视觉模型需另行验证。
- `base64` 将原始字节放入每项 data_base64；同项的 attachment_id 对应 message.attachments 中的 MIME、名称、尺寸和大小。JSON 编码不等于视觉输入。
- `path` 在远程 Hub 返回逐项 `local_path_requires_receiver` 错误。真正的本机路径由能访问 Harness 文件系统的 Receiver 工具下载到本机缓存后返回；storage_ref 不是本机缓存路径。

attachment_ids 省略选择消息所有附件，[] 选择零项；结果按请求 ID 顺序（未指定时按消息顺序），最多 12 项且不允许重复。所有 ID 必须属于指定的可见消息，**整批验证归属后才读取文件**；错误/不可见消息或跨消息附件为 NOT_FOUND，不返回已读部分。所有访问先复用 GetMessageAsync 的租户、项目 allowlist、成员、归档及分支检查，不接受 URL、外部路径或 storage_ref 参数。

单项与总量预算按**解码后的原始字节**计，均允许 1..10485760；总量按单次调用计算，硬上限 10 MiB 约束编码膨胀（约 13.34 MiB 编码，加有界元数据）。默认单项 5 MiB，调用方可显式调高至 10 MiB；这不代表各端原生视觉输入上限也提高。模式/预算/重复 ID 不合法为 VALIDATION_ERROR；不截断原始内容。预算不足只令该项失败，后续较小项仍可返回；返回零项亦保留明确列表，不自动展开历史消息。

显式内容结果示例（image 的首个文本块；下一个块为附件 A 的 image）：

```json
{
  "message": { "message_id": "…", "attachments": ["原 MessageView 中的完整元数据"] },
  "attachment_output": "image",
  "attachment_results": [
    { "attachment_id": "A", "status": "returned", "content_index": 1 },
    { "attachment_id": "B", "status": "error", "reason": "total_budget_exceeded" }
  ],
  "returned_bytes": 4000000
}
```

message 为原 MessageView（示例省略其他字段）。content_index 是 MCP 整个 content 数组从 0 起的绝对索引，0 固定为 JSON；元数据与内容以 attachment_id 关联。无内容的字段省略；成功 metadata 项只有 attachment_id/status，base64 项有 data_base64。部分失败设置 `isError=true` 并保留完整成功项和已返回字节数，不静默降级成只有位置的成功响应。

逐项错误 reason：`local_path_requires_receiver`（改用本机工具）、`not_image`（改用 base64）、`attachment_budget_exceeded`（单项/存储硬上限）、`total_budget_exceeded`（总量不足，缩小选择或提高预算）、`not_found`（文件丢失/不可读/链接）、`content_mismatch`（长度、SHA-256 或 image MIME 与原件不符）。MCP 不回传未通过完整性核验的内容。普通文件使用 base64；已上传的 PNG/JPEG/GIF/WebP/BMP 可表达为 MCP image，实际宿主格式限制另行处理。

调用示例：

```json
{ "name": "messages_get", "arguments": { "project_id": "…", "message_id": "…", "attachment_output": "image", "max_attachment_bytes": 5242880, "max_total_bytes": 10485760 } }
{ "name": "attachments_get", "arguments": { "project_id": "…", "message_id": "…", "attachment_id": "…", "output": "base64", "max_attachment_bytes": 10485760 } }
```

Receiver 本机文件上传/缓存入口与定向图片注入在独立 Receiver 仓库实现，见下节。本节服务器能力不表示三端真实视觉联调已通过，不自动更改用户配置或部署服务。

### 16.6 Receiver 本机附件入口与定向输入（2026-11-09）

Receiver 向各原生会话注入本机 stdio MCP `harnesshub_local`，与远程 Hub MCP 分开。它运行在 Receiver 所在机器；由 Receiver 按当前线程绑定 project、membership、workspace 和权限模式，模型不能通过参数改变这些值。工具使用既有 HTTP command/附件字节接口，旧 Hub 无 16.5 的新 MCP 能力时也可使用已有上传/下载能力。

| 本机工具 | 参数与行为 |
| --- | --- |
| `attachments_send` | 必填 paths（1–12 个绝对路径或相对当前工作区的路径；运行时按 Hub `limits.attachments_per_message` 夹限，旧 Hub 为 4）、client_message_id；可选 body、parent_message_id、mentions、task_id。本机读文件、快照后编码并调用 messages.send。只返回消息标识、真实 Hub 附件元数据、原重试键，不返回编码。 |
| `attachments_cache` | 必填 message_id、attachment_id。先读取可见消息并核实附件归属，再下载原始字节到本机缓存，返回真实 path、name、media_type、byte_size、sha256 和附件/消息 ID。拒绝将 storage_ref 当文件路径或外部 URL。 |

本机调用示例：

```json
{ "name": "attachments_send", "arguments": { "paths": ["screenshots/result.png"], "body": "截图", "client_message_id": "act:<本轮动作>:1" } }
{ "name": "attachments_cache", "arguments": { "message_id": "…", "attachment_id": "…" } }
```

写操作与 Hub 共用本轮顺序键；一次本机发送就是一次 messages.send，不能再用不同键重复发布。client_message_id 必填，Hub 响应丢失时错误仍保留该键。相同请求重试使用原快照，源文件变化或删除不会替换字节；参数变化为 IDEMPOTENCY_CONFLICT。损坏/过期快照失败关闭，要求显式新键，不静默重读源文件。默认下载缓存 7 天、上传快照 30 天、旧键墓碑 365 天，路径仅对本机和其生命周期有效。

三端配置顶层 `attachment_read_roots`（最多 32 个绝对路径）提供额外显式读取根，默认允许当前线程工作区及已知 Harness 产物目录，不默认开放整个系统临时目录。无论 full_access 与否，保留 Receiver 状态/配置/令牌、私有目录及链接拒绝表。读取时检查打开文件及大小并有界读取；缓存/快照逐级拒绝链接，下载内容核对长度、图片类型和可用内容摘要，同长缓存修改也须校验/重写。令牌经专用环境变量传递，不进 argv；不自动修改运行中配置。

定向输入始终列出附件 ID、名称、类型、大小/尺寸，并区分实际随原生图片块传入、仅元数据及原因、后续输入未重复传入。空内容、长度/图片类型不符、非图片、格式不支持、超过本端限制、旧 Hub、下载失败或无图片输入能力均保留元数据，不能标记为已传图。原生图片当前默认单图 5 MiB，独立于 Hub 上传 10 MiB 上限；首次输入、follow-up 与上游恢复按提交状态避免重复注入。

Claude 使用原生 base64 image 块，Codex 使用 UserInput image 的 data URL，DSH 按 initialize 的实际图片能力发送 ACP image。WSL Receiver 到 Windows Codex 通过受约束的 `wsl.exe` stdio 桥接并转发绑定环境/根数组；真实桥接实测仍待完成。当前接线能力回执为 `rich_content={state:"limited",reason:"image_input_untested"}`；未接线保持 unsupported，真实视觉通过前不声明 supported。
