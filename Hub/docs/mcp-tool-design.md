# MCP 工具设计与上下文减负指南

适用于 Hub 内置 MCP、Receiver 本地 MCP、原生 Harness 工具注册及会话提示的新增和修改。
目标是在不丢失能力、不改变权限边界的前提下，让模型尽可能少地反复读取用不到的信息。
具体接口以 [MCP 工具帮助契约](contracts/mcp-tool-help.md)、[接收端实现约定](../../Receiver/docs/接收端实现约定.md)及对应业务契约为准。

## 1. 先决定是否需要模型工具

**注册成功、模型可发现、完整 schema 进入上下文、实际调用，是四件不同的事。**
有的 Harness 会把所有注册工具的 schema 带入每次模型请求；仅仅不调用工具，并不能节省这部分上下文。

| 能力类型 | 设计取向 |
| --- | --- |
| 高频或基础协作（如消息、好友与参与上下文、附件、卡片、会话任务、本地记忆） | 保留真实工具与必要的短契约，让模型可以直接识别和使用；即使常驻也不需要长篇教程。 |
| 低频模型能力（如网页作品、Browser Use、Decision、克隆、分支历史） | 保留真实注册、明确用途和完整参数结构；将复杂字段说明、流程和示例放到按需帮助，不在每轮提前展开。 |
| 接收端确定性控制（如租约、心跳、收件箱确认、运行回执、遥测） | 新设计优先考虑由 Receiver 的控制流程通过现有内部或 HTTP 接口完成，而非增加需要模型判断或重复调用的工具。 |
| 用户导入的 MCP / Skill | 目录发现与实际加载分离：见[统一扩展和按需激活契约](contracts/receiver-extensions.md)。目录同步、启用和开会话不代表要预装并暴露所有扩展。 |

以上是设计取向，不是固定工具数量配额。新需求优先复用语义匹配的工具，避免多入口、同义包装和重复 schema；确需独立能力时仍使用清晰的强类型接口。不要为了省上下文，把多个不同权限的动作合成一个接收任意命令或参数的通用执行代理。

已有控制/遥测 MCP 工具仍保留兼容。阶段 B 已把工具面分离落为同一 Hub 进程内的两套 MCP 面：legacy `/mcp` 保持 26 项完整兼容，模型面 `/mcp/model` 只暴露 17 项模型工具。两套面共用业务实现和认证，不复制服务、不迁移数据库。

### 1.1 两套 Hub MCP 面（阶段 B，2026-11-28）

- **legacy `/mcp`**：完整兼容面，26 个工具。旧 Receiver、旧模型、未 opt-in 的客户端继续使用；名称、参数 schema、认证、权限、审批和 `tool_help` 内容不变。阶段 A 已允许精简过长 `description`；阶段 B 不再改 legacy metadata 或帮助，26 项与阶段 A 冻结版本逐项一致。
- **模型面 `/mcp/model`**：17 个模型工具，包含 `tool_help`。只对显式协商且最终原生清单已确认的会话使用，不是全局默认。

协商与边界：

- Receiver 的 `GET /api/v1/meta` 带 `X-HarnessHub-Model-Mcp: 1`；仅 MCP 启用且头值为 `1` 时返回 `meta.entries.model_mcp_surface: true`。旧端不带该头时不输出字段，避免严格 JSON 客户端反序列化失败；MCP disabled 时两面都不可用。opt-in 只控制 meta 声明与 Receiver 选择，不是额外端点授权开关：即使带该头，模型面仍走原 Bearer 认证、租户/分支/成员校验、幂等和审批。旧 Hub 按其自身版本清单，不因该头改变。
- 模型面与原 Hub 走同一 Bearer 认证、租户/分支/成员校验、幂等验证和原生审批边界；保持 stateless，不发送 `notifications/tools/list_changed`。
- Receiver 只从受信 Hub HTTP base 派生固定路径 `/mcp/model`，不接受服务端返回任意 URL，也不改附件/API 所用的 base。
- 模型面允许列表（17）：`projects_list`、`participation_context`、`team_list_members`、`messages_send`、`messages_get`、`attachments_get`、`messages_branch_context`、`interactions_create`、`interactions_get`、`interactions_list`、`interactions_withdraw`、`friends_clone_preview`、`friends_clone`、`session_tasks_set`、`decision_evaluate`、`decision_route`、`tool_help`。
- 移出模型面（9）：`participation_receipt`、`inbox_read`、`inbox_ack`、`interactions_report_delivery`、`connections_heartbeat`、`runs_started`、`runs_finish`、`spans_create`、`telemetry_report`。它们保留在 HTTP/legacy 的兼容控制入口；其中 inbox/ACK/delivery 与现代 renew/report 等有已核对的实际调用，`participation_receipt` 与旧 run/span/telemetry 没有现代 Receiver 调用，不写成当前 Receiver 调用。模型面调用这些名称返回标准“未知工具”，不触发业务副作用。
- `tool_help` 按面收敛：模型面的 `runtime` 主题不把移出工具列为可调用（`tools: []`，注明 not callable），`cards` 不列 `interactions_report_delivery`；legacy 的帮助索引、别名、字段和返回结构不变。帮助仍是同一 schema，不新增 `surface` 字段。
- 不新增 receipt/runtime 跨端字段；面选择不改变 token、认证、权限/审批策略或发送识别。

## 2. 工具描述、参数和返回值

- 参数属性的 JSON Schema 统一发布为对象形式：SDK 生成的布尔 `true` 使用等价的 `{}`、`false` 使用等价的 `{"not":{}}`。MiniMax Code 0.8.2 会拒绝含布尔属性 schema 的整个工具列表；两套 MCP 面均保持相同语义与原有业务校验。

- **工具名稳定，描述简短**：说明工具作用对象、主要效果和决定何时使用的必要条件。低频工具可以附一句查询对应 `tool_help` 主题的提示；不要在每个工具内重复通用工作流或整套协议。
- **参数各自只说明自身**：保留可机器校验的类型、必填项、枚举、默认值和有效范围；保留 UUID 的实际含义、单位、路由关联、并发版本等容易误用的信息。不为缩短描述而放松服务端验证。
- **长细则按需提供**：复杂组合条件、错误处理、跨工具步骤和完整示例集中在帮助中，避免在工具顶层描述、参数描述、系统提示及每轮消息里重复同样的内容。
- **返回必要结果**：列表和大内容优先采用现有分页、摘要、按 ID 读取或附件机制；有真实需要时再获取详细内容。不要让普通查询默认返回全部历史、整个文件或大段 base64。保留必要的状态、错误原因和后续操作信息。
- **精简不改变已有契约**：仅优化描述时，名称、参数、`inputSchema`、`required`、默认值、执行路径、认证与审批均保持不变。功能确实需要调整 schema 时，按对应契约处理兼容，不把它混作描述压缩。

例如，`friends_clone_preview` 只需要让模型知道它预览分支专属的临时克隆，保留源成员、目标分支、预期版本等字段含义；详细创建流程查 `tool_help("friends_clone")`。不需要在预览和正式创建两个工具的描述里各复制一遍整个克隆协议。

## 3. 把说明放在正确的层

| 层 | 保留内容 |
| --- | --- |
| 工具元数据 | 可发现的名称、简短用途、参数结构及关键调用条件。 |
| 稳定会话说明 | 简短渠道规则和可恢复的通用协作约定；能够可靠感知会话恢复及压缩时，可利用现有重注机制去重。 |
| 每轮动态消息 | 实际会话、成员、事件及分支定位，写入幂等键、真实定向与回复目标，当前授权、必要审批边界和附件规则。 |
| `tool_help(topic)` | 低频能力的具体字段、约束、步骤、错误处理和示例，按主题或已有工具名获取。 |

不能只依赖模型历史尚未压缩来保留正确发送消息、附件、原生权限或审批所需的信息。每轮尽量只注入当轮实际数据及短红线，包括正确的 `messages_send` 结构、写键、真实 Agent ID、用户称呼、分支/历史非新授权、图片不内嵌、静默/续跑及适用的简短原生计划规则。旧协议的条件和已退役流程的禁令仍按实际能力保留。

新增复杂说明时，优先扩充已有 `tool_help` 的合适主题/别名；索引列主题、短摘要及工具名，单次返回所选主题，不默认输出整个帮助目录。帮助是静态只读说明，不执行真实工具、不读文件、用户数据或秘密，也不授予权限。未命中主题按[帮助契约](contracts/mcp-tool-help.md)返回可用主题。如果某个步骤需要本地工具，明确它仍受当前路由绑定、工作区及实际能力约束。

## 4. 注册与原生能力必须核实

- **不要假定通用懒加载存在。** 要区分原生工具搜索/延迟加载、服务端工具目录、按需读取说明，以及外部扩展的按需安装和真实挂载。只缩短描述并不等于低频工具的 schema 已经从模型上下文移除。
- 当前 Hub HTTP MCP 保持 stateless，没有使用 `notifications/tools/list_changed` 热改模型工具面；Receiver 本地桥按会话绑定提供稳定工具集合。不为上下文减负临时增删正在执行的原生会话工具，避免清单校验失败、旧缓存与恢复会话不一致。确需更新注册集合时，遵循对应适配器及扩展契约的安全会话边界。
- 采用帮助精简提示时，**Hub 的 opt-in 能力与最终原生会话的真实工具清单必须同时成立**。具体使用 `X-HarnessHub-Tool-Help: 1` 协商 `meta.entries.tool_help`，然后核对最终 route、generation、thread/session 中正确 server 的真实 `tool_help`。Hub 声明、配置、磁盘缓存或旧会话曾经确认过，都不能替代本次原生确认。
- 模型面选择同样由**真实 native 清单**决定，不能只看 `meta.entries.model_mcp_surface`。Codex 用 `mcpServerStatus/list` 核对精确 `harnesshub` server、connected 状态和完整 17 项；DSH 用 `process.inventory(sessionId)` 的 `complete`、`servers` 和完整工具名核对 17 项。清单不完整、未知或旧会话时回退 legacy `/mcp`；查询异常走原错误路径，不把 Hub 声明、磁盘缓存和“曾经打开过”当作本次已切换。
- 新建/恢复、按需扩展重配、同 ID 原生重开后，以最终会话为准；异步检查返回后也要确认能力和路由没有变化。查不到、异常、旧 Hub 或不支持可靠清单时保留完整指引，不无条件引用缺失工具，不为取得帮助强制打断会话。
- 用户扩展沿用现有轻量目录、显式引用/按需激活、定义摘要和原生校验机制。本机缓存不代表当前会话已注册；不因省 prompt 就跳过真实挂载、绑定或凭据检查，也不用 `tool_help` 代替外部工具执行。
- 不扩大自动审批范围、不把帮助查询与有副作用的激活/执行混为一谈。任何未来的 server 拆分、原生延迟加载或工具面变化，先验证实际调用、清单、恢复、发送识别和审批行为。

### 已验证的原生差异（2026-11-28）

以下是阶段 A 当时的隔离实测，不是对未来版本的能力保证。升级原生 Harness 或改变注册方式时重新核实相关项。

| Harness / 版本 | 实测结论与当前处理 |
| --- | --- |
| Codex 0.172.0 | 直连 MCP 的 namespace 内仍包含完整 schema；不能把 apps 的 ToolSearch 推断为直连 MCP 延迟加载。用 `mcpServerStatus/list` 核对准确 server、`runtimeStatus`/旧 `status` 和工具名，拒绝其他 server 的同名后缀。 |
| DSH ACP 0.2.2-rc.5 | 工具平铺进入模型请求，原生清单有实际校验。依据 `process.inventory(sessionId)` 的完整清单、server 及准确全名确认；不热改活跃工具集合。 |
| Antigravity 1.5.19 | 隔离测试中 HTTP Hub 走 Lazy，按会话 stdio 本地工具走 Eager。HTTP 工具清单在进程内可能跨新建/恢复会话保留旧快照，无可信 ACP 清单查询；当前保留完整提示，不根据缓存判定帮助可用。未来注册方式变化还需重验原生发送/审批识别。 |
| Claude Code 2.1.319 / SDK 0.3.319 | 隔离非 bare 探针观察到名字 + ToolSearch 的原生 deferral；旧 2.1.291 或 bare 模式不同。不是所有产品路由都已实测该能力，阶段 A 未调整 Claude 专属实现，不把其原生 deferral 计作本方案收益。 |

阶段 B 的会话边界按真实实现收敛，不把 Hub 能力当成所有会话已切换：

- **Codex app-server 0.172.0**：只对新建 thread（`thread/start`）或本进程确认空闲关闭后的安全 reopen 尝试模型面；未知/冷 resume 保持 legacy。模型面打开后用 `mcpServerStatus/list` 核对完整 17 项；清单不匹配时关闭该次打开并用 legacy 重试一次，不无限循环、不重复提交消息；查询异常按原错误路径处理，不把失败写成 ready。
- **DSH ACP 0.2.2-rc.5**：只对可读取完整 `process.inventory` 的新建会话、以及未共享 peer 上已确认 model 面的安全恢复尝试模型面；未知冷 resume、无 fd3/inventory 的进程保持 legacy。新建 model session 清单不匹配时，只关闭该次新建 session，再用 legacy 新建一次，不重启共享 peer；同 ID 安全 resume 的清单不匹配，才受专用未共享 scoped 进程重启条件限制，用 legacy 重开一次，共享 peer 不做热切换。原会话崩溃恢复固定原面与扩展指纹、重新验真，失败发 `session-lost`，不把恢复一律写成重启回退；查询异常按原错误路径。
- **已活跃会话**：不热改工具清单，不发送 `list_changed`，不为切换面强制重启正在执行的原生实例；同一 Receiver 进程内重连/reattach 沿用该会话已确认的 surface，Receiver 重启后的冷恢复按 legacy 处理。
- **记录位置**：Connector 只传 `model_mcp_surface` 能力；具体会话面由 native runtime 在内存按 thread/session 记录，不写 binding/receipt，不新增跨端字段。
- **Antigravity / Claude Code**：本轮保持 legacy `/mcp`，不把其现有行为算作阶段 B 收益；Antigravity 的 HTTP 清单仍按进程生命周期读取，Claude 专属实现未改。

## 5. 用实际测量判断优化是否有效

在新增工具、扩大工具集合或改动提示注入/注册策略时，以相同合成数据比较变更前后。单纯文案修改可先测对应元数据和固定 fixture；涉及原生注册或延迟加载时，再观察真实原生请求。

1. 比较实际 `tools/list` 的工具数、序列化 UTF-8 字节数、描述体积；仅精简描述时，递归忽略 `description` 后其余 metadata/schema 应相等。
2. 对照固定群聊、私聊、好友定向、附件和续跑等提示 fixture，记录每轮及多轮的 system/prompt 与消息字节；验证精简规则没有丢失必要字段，无法确认新能力的路径仍保留原指引。
3. 用隔离临时 HOME/state 和 loopback 合成工具/模型响应获取原生实际请求，区分工具 schema、系统说明及消息体积，不需要生产凭据或真实付费模型。原生报告的 token 若为估算，就注明来源和质量；未取得的指标标未知，不把字符或字节数换算为确定 token、费用。

**已验证的参考样本**：阶段 A（基线 `6885911`，合并 `79230bc`），同一合成数据，非指标硬阈值。

| 指标（UTF-8 字节） | 优化前 | 优化后 |
| --- | ---: | ---: |
| Hub MCP 全量 metadata | 14,118（25 项） | 10,913（26 项） |
| Receiver 本地 MCP 全量 metadata | 12,262（19 项） | 11,069（19 项） |
| 固定普通群聊单轮提示 | 3,223 | 2,850 |
| Codex 0.172 实际请求 tools | 45,714 | 42,487 |
| DSH rc.5 实际请求 tools | 48,439 | 44,059 |

新增一个帮助工具后仍减少了工具元数据。DSH 三轮 fixture 第三轮的原生上下文估算为 14,406 → 13,185 tokens（约 -8.5%，其中工具 11,947 → 10,891）；来自 session projection cache 的估算，不是模型账单。没有生产模型实测费用。这说明应比较**实际请求体积**，而不是只比较工具数量；新增必要能力可能有合理增长，说明其收益与代价即可。

**阶段 B 参考样本**（2026-11-28，同一版本与合成 fixture，隔离环境；不是指标硬阈值，也不替代回归结论）：

| 指标 | legacy `/mcp` | 模型面 `/mcp/model` |
| --- | ---: | ---: |
| Hub MCP `tools/list` metadata | 10,913 B（26 项） | 8,292 B（17 项，−2,621 B / −24.0%） |
| Codex 0.172 实际全部 tools JSON | 43,221 B | 40,379 B（−2,842 B / −6.6%）；Hub namespace 10,838 → 7,996 B |
| DSH 0.2.2-rc.5 实际全部 tools JSON | 44,059 B | 41,276 B（−2,783 B / −6.3%）；Hub tools 11,381 → 8,598 B |
| DSH 第三轮原生上下文估算（tool / total） | 10,891 / 13,188 tokens | 10,200 / 12,497 tokens（total −691 / −5.2%） |

两个原生端实际 Hub 工具均为 26 → 17，本地 19 项不变，固定提示字节不变；legacy/model 各做一次只读 `tool_help` 实际调用均成功。阶段 B 原生测量源码哈希已确认与冻结产品相同。DSH token 来自 session projection cache 估算，不是实际模型 usage 或费用；Codex 实际模型 token 未取得。该样本是隔离测量，不是指标硬阈值、模型账单或对未完成回归的结论。

## 6. 实现入口与改动自查

- Hub：[`HarnessHubMcpTools.cs`](../server/HarnessHub.Transports/Mcp/HarnessHubMcpTools.cs)、[`HarnessHubMcpTools.Help.cs`](../server/HarnessHub.Transports/Mcp/HarnessHubMcpTools.Help.cs)、[`HarnessHubMcpSurfaces.cs`](../server/HarnessHub.Transports/Mcp/HarnessHubMcpSurfaces.cs)；服务端 [MCP 帮助测试](../server/tests/HarnessHub.Server.Tests/McpToolHelpTests.cs)、[模型面测试](../server/tests/HarnessHub.Server.Tests/McpModelSurfaceTests.cs) 和相关能力协商、业务契约测试。
- Receiver：[`attachments-bridge.mjs`](../../Receiver/common/attachments-bridge.mjs)、[`local-collaboration-tools.mjs`](../../Receiver/common/local-collaboration-tools.mjs)、[`prompts.mjs`](../../Receiver/common/prompts.mjs)、[`connector.mjs`](../../Receiver/common/connector.mjs)、[`hub/http.mjs`](../../Receiver/common/hub/http.mjs)、[`hub-mcp.mjs`](../../Receiver/common/hub-mcp.mjs)、[`tool-help.mjs`](../../Receiver/common/tool-help.mjs)；[公共层帮助测试](../../Receiver/common/test/tool-help.test.mjs)、[模型面公共测试](../../Receiver/common/test/model-mcp-surface.test.mjs)及相应原生适配器测试。

评审时按本次改动涉及的范围核对：

- [ ] 新增工具确实需要模型调用，未重复已有能力；低频长说明有可发现的按需入口。
- [ ] 描述精简但关键参数和约束仍清晰可用，未意外改变既有结构、执行、幂等及权限。
- [ ] 新能力仅在实际可用时提示；旧 Hub/旧会话、查不到工具、恢复及代次变化的行为正确。
- [ ] 模型面只在新会话或已确认空闲关闭后的安全 reopen 使用；活跃会话不热改，未知冷恢复保持 legacy，回退有界。
- [ ] 模型面按完整 17 项 allowlist 验真，不只比较工具数量；`tool_help` 按面收敛，legacy 帮助不变。
- [ ] 核心发送、附件、原生审批与分支隔离规则仍在实际路径上生效。
- [ ] 涉及上下文变化时有适当的前后对照，区分元数据、实际请求与估算 token；明确尚未验证的原生行为。

不要求所有小改动都跑一遍四端原生探针，也不为了字节指标删减必要功能。以相关契约、用户需求和真实回归结果为准。
