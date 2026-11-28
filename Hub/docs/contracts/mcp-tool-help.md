# Hub MCP `tool_help` 与能力协商契约（阶段 A / B）

本契约定义 Hub MCP 固定只读帮助工具 `tool_help`、能力位 `meta.entries.tool_help` 的 opt-in 协商方式，以及阶段 A 的 25 个既有工具、阶段 B 的 legacy `/mcp` 26 项与模型面 `/mcp/model` 17 项的兼容约束。

关于未来工具描述、注册与提示设计和测量，另见 [MCP 工具设计与上下文减负指南](../mcp-tool-design.md)。

## 1. 能力协商与向后兼容

- **能力位**：`MetaEntriesView.ToolHelp` → JSON 字段 `meta.entries.tool_help`（布尔值，带 `JsonIgnoreCondition.WhenWritingDefault`，默认 `false` 时不序列化）。
- **请求头 opt-in**：`X-HarnessHub-Tool-Help: 1`（常量 `DesktopProtocol.ToolHelpHeader` / `DesktopProtocol.Version`）。
- **HTTP `/api/v1/meta` 与桌面 `/desktop/v1/connection`、`/desktop/v1/rpc/meta`**：
  - 未携带 `X-HarnessHub-Tool-Help: 1` 或版本值不为 `1` 时，响应中**不输出** `tool_help` 字段，避免旧版严格 JSON 客户端反序列化失败。
  - 携带 `X-HarnessHub-Tool-Help: 1` 且服务启用了 MCP（`options.McpEnabled == true`）时，输出 `"tool_help": true`。
  - `options.McpEnabled == false` 时，即使携带请求头也不输出 `tool_help`。
- **Stateless MCP 与会话边界**：
  - Hub HTTP MCP 保持 `HttpServerSessionMode.Stateless`，不推送 `notifications/tools/list_changed`。
  - `meta.entries.tool_help == true` 只表示 Hub 服务端已提供该工具，不代表已开启的旧原生会话已刷新工具清单；接收端仍须按各自原生会话/代次核实可见性，无法核实时安全回退原指引。

### 1.1 阶段 B 模型面能力协商

- **能力位**：`MetaEntriesView.ModelMcpSurface` → JSON 字段 `meta.entries.model_mcp_surface`（布尔值，默认 `false` 时不序列化）。
- **请求头 opt-in**：`X-HarnessHub-Model-Mcp: 1`（常量 `DesktopProtocol.ModelMcpSurfaceHeader` / `DesktopProtocol.Version`）。
- **HTTP `/api/v1/meta` 与桌面 meta**：未携带该头或版本值不为 `1` 时，响应中**不输出** `model_mcp_surface`；`options.McpEnabled == false` 时也不输出，且 `/mcp` 与 `/mcp/model` 两面均不可用。该字段只表示 Hub 模型面可用，不表示旧原生会话已切换。
- **固定路径**：legacy `/mcp` 与模型面 `/mcp/model` 由同一 Hub 进程、同一认证中间件和业务实现提供；模型面仍使用 Bearer 认证、租户/分支/成员校验、幂等与原生审批。Receiver 只从受信 Hub base 派生 `/mcp/model`，不接受服务端返回任意 URL。
- **opt-in 不是额外授权开关**：请求头只控制 meta 声明与 Receiver 选择；携带该头不会绕过原认证、权限或审批，也不会改变旧 Hub 按其自身版本提供的清单。
- **不做热切换**：两套面都是 stateless，不推送 `list_changed`；已活跃原生会话不因能力位出现或撤回而改写工具清单。

## 2. legacy 26 个 MCP 工具的兼容保证

- legacy `/mcp` 的 26 个 Hub MCP 工具（阶段 A 的 25 个既有工具 + `tool_help`）保持以下内容**完全不变**：
  - 工具名称
  - 参数名称、JSON Schema 类型、必填项列表与默认值
  - 认证、权限校验、应用层命令/查询验证与执行路径
  - 原生审批边界（不扩大自动审批范围，不新增通用执行代理）
- 允许精简既有工具和参数的冗长 `description` 文本，保留足以判断调用时机与核心契约的短描述；深层字段规则、限制与工作流细则统一收敛到 `tool_help(topic)`。该精简属于阶段 A 的历史规则；阶段 B 不再改 legacy 的工具 metadata 或帮助内容，legacy 26 项应与阶段 A 冻结版本逐项一致。
- 模型面 `/mcp/model` 只注册其中 17 项（见 §4）；移出项的名称、schema 和业务实现仍在 legacy `/mcp` 与 HTTP 命令中保留，不做删除或改名。

## 3. `tool_help` 工具契约

- **工具名**：`tool_help`
- **认证**：与其他 MCP 工具相同，走 `/mcp` 或 `/mcp/model` 的 Bearer 认证中间件。
- **参数**：
  - `topic`（可选 `string`）：主题 ID、别名或已有 Hub / Receiver 本地工具名；省略、空白或传 `"index"` / `"list"` / `"topics"` / `"help"` / `"tool_help"` 时返回主题索引。
- **纯静态只读约束**：
  - 仅查询内存静态目录，不接收或执行任意工具参数，不访问数据库、文件系统、环境变量、凭据或消息内容，不产生任何状态变更。
  - 输入超过 128 字符或未命中已知主题/别名时，返回 `found: false`、`kind: "unknown"` 和 `available_topics` 列表，**不回显**未信任的原始输入，不做猜测或外部读取。
  - 涉及 Receiver 本地工具（如 `attachments_send`、`attachments_cache`、`web_*`、`browser_*`、`memory_*`、`extension_activate`）的主题，必须通过 `local_tools_note` 明确说明其受当前绑定、工作区范围与协商能力位约束，未声明时不得假称可用。

### 3.1 响应格式（`help_version = "1"`）

- **索引响应**（`kind = "index"`）：
  ```json
  {
    "help_version": "1",
    "kind": "index",
    "found": true,
    "read_only": true,
    "note": "...",
    "topics": [
      { "topic": "messages_send", "summary": "...", "tools": ["messages_send", "team_list_members", "attachments_send"] }
    ]
  }
  ```
- **主题响应**（`kind = "topic"`）：
  ```json
  {
    "help_version": "1",
    "kind": "topic",
    "found": true,
    "read_only": true,
    "topic": "cards",
    "matched_alias": "interactions_create",
    "title": "Interactions & Cards",
    "tools": ["interactions_create", "interactions_list", "interactions_get", "interactions_withdraw", "interactions_report_delivery"],
    "local_tools_note": "...",
    "rules": ["..."],
    "fields": ["..."]
  }
  ```
  `matched_alias` 仅在通过别名或工具名命中时出现；`local_tools_note` 仅在涉及本地工具的主题中出现。`cards` 示例是 legacy `/mcp` 的完整工具列表；模型面会移除 `interactions_report_delivery`，只保留 4 个可调用卡片工具，并在规则/字段中注明该控制项不可调用。
- **未知主题响应**（`kind = "unknown"`，`isError = false`）：
  ```json
  {
    "help_version": "1",
    "kind": "unknown",
    "found": false,
    "read_only": true,
    "message": "...",
    "available_topics": ["messages_send", "attachments", "cards", "web", "browser", "decision", "friends_clone", "branch_context", "plan", "memory", "extensions", "runtime"]
  }
  ```

### 3.2 主题清单（12 个规范主题）

| 主题 ID | 覆盖工具（Hub / 本地） | 主要别名 | 本地工具边界说明 |
| --- | --- | --- | --- |
| `messages_send` | `messages_send`, `team_list_members`, 本地 `attachments_send` | `messages`, `mentions`, `send`, `team_list_members` | 有（`attachments_send`） |
| `attachments` | `messages_get`, `attachments_get`, 本地 `attachments_send`, `attachments_cache` | `attachment`, `messages_get`, `attachments_get`, `attachments_send`, `attachments_cache` | 有（`attachments_send`/`attachments_cache`） |
| `cards` | legacy：`interactions_create`, `interactions_list`, `interactions_get`, `interactions_withdraw`, `interactions_report_delivery`；模型面：前 4 项 | `interactions`, `interaction`, `card` 及 5 个工具名 | 无 |
| `web` | 本地 `web_draft_open`, `web_draft_close`, `web_artifact_publish`, `web_artifact_receive` | `web_draft`, `web_artifact`, `hhweb`, `html` 及 4 个工具名 | 有（全部为本地工具） |
| `browser` | 本地 `browser_open`, `browser_snapshot`, `browser_click`, `browser_fill`, `browser_scroll`, `browser_reload`, `browser_close` | `browser_use`, `preview` 及 7 个工具名 | 有（全部为本地工具） |
| `decision` | `decision_evaluate`, `decision_route` | `decisions`, `route`, `evaluate`, `decision_evaluate`, `decision_route` | 无 |
| `friends_clone` | `friends_clone_preview`, `friends_clone` | `clone`, `friend_clone`, `friends_clone_preview` | 无 |
| `branch_context` | `messages_branch_context`, `participation_context`, `projects_list`, `team_list_members` | `branches`, `branch`, `context`, `messages_branch_context`, `participation_context`, `projects_list` | 无 |
| `plan` | `session_tasks_set`（及宿主原生计划工具规则） | `session_tasks`, `session_tasks_set`, `task`, `tasks`, `todo` | 有（原生计划工具归宿主） |
| `memory` | 本地 `memory_save`, `memory_list`, `memory_search`, `memory_read`, `memory_delete` | `memories`, `notes` 及 5 个工具名 | 有（全部为本地工具） |
| `extensions` | 本地 `extension_activate` | `extension`, `extension_activate`, `mcp`, `skill`, `skills` | 有（`extension_activate`，不扩自动审批） |
| `runtime` | legacy：`participation_receipt`, `inbox_read`, `inbox_ack`, `runs_started`, `runs_finish`, `spans_create`, `telemetry_report`, `connections_heartbeat`；模型面：无（`tools: []`，注明 not callable） | `telemetry`, `inbox`, `runs`, `spans`, `heartbeat` 及 8 个工具名 | 无 |

## 4. 阶段 B 模型面 `/mcp/model`

Hub 在同一 stateless MCP server 上按请求路径选择工具集合：legacy `/mcp` 保留全部 26 项；模型面 `/mcp/model` 只保留下列 17 项，不修改全局注册、不复制业务服务。

| 类别 | 工具 |
| --- | --- |
| 保留（17） | `projects_list`, `participation_context`, `team_list_members`, `messages_send`, `messages_get`, `attachments_get`, `messages_branch_context`, `interactions_create`, `interactions_get`, `interactions_list`, `interactions_withdraw`, `friends_clone_preview`, `friends_clone`, `session_tasks_set`, `decision_evaluate`, `decision_route`, `tool_help` |
| 移出（9） | `participation_receipt`, `inbox_read`, `inbox_ack`, `interactions_report_delivery`, `connections_heartbeat`, `runs_started`, `runs_finish`, `spans_create`, `telemetry_report` |

- 模型面对移出工具的直接 `tools/call` 返回标准 MCP “未知工具”（`-32602`），不进入业务实现、不产生副作用。
- `tool_help` 的 schema、`help_version` 和主题 ID 两面一致，但内容按面收敛：模型面 `runtime` 主题 `tools: []`，规则/字段注明这些是兼容/接收端内部控制、不可在此调用；`cards` 只列 4 个可调用工具并注明 `interactions_report_delivery` 不可调用。legacy 的索引、别名、工具列表和字段不变。
- 模型面不新增 `surface` 字段、receipt 字段或 runtime 字段；能力位只用于端点选择。认证、权限、幂等、审计和审批语义与 legacy 相同。
- 旧 Hub、旧 Receiver、未携带 `X-HarnessHub-Model-Mcp: 1` 的客户端继续只看到 legacy `/mcp` 26 项；旧原生会话保持原清单。
