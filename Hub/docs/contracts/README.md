# 契约文档

**简体中文** ｜ [English](README.en.md) ｜ 返回 Hub 文档：[../../README.md](../../README.md)

本目录是文档契约，不是 Harness 驱动，也不是已实现的服务。运行状态 Schema、私聊、交互卡片、自动参与和协作权限都以本目录文件为准。

新增或调整 MCP 工具时，先参考 [MCP 工具设计与上下文减负指南](../mcp-tool-design.md)；`tool_help` 的实际协议见下表。

| 文件 | 用途 |
| --- | --- |
| [linked-devices.md](linked-devices.md) | 已连接设备、一次性邀请、原空间只读会话、即时撤销与兼容 |
| [friend-usage-dashboard.md](friend-usage-dashboard.md) | 好友完成轮用量与独立的部分覆盖请求明细、去重、查询与兼容 |
| [receiver-memory-management.md](receiver-memory-management.md) | Receiver 本地 Memory 总开关与三级范围、设置同步、旧目录/正文读取退场和旧端降级 |
| decision-api.md | Hub Decision API v1：租户单活 Provider、命名预设、群规则与独立代理、桌面管理/RPC、MCP 封闭判定及兼容/错误语义 |
| key-vault.md | Hub Key Vault v1：租户独立主密钥与 AES-GCM 密文隔离存储、网站账号域名归类与起源绑定、桌面管理员按分类查看用户名、好友受控引用创建与元数据维护、好友/用途/会话授权范围、密码与密钥只写、活跃租约与不可变审计 |
| mcp-tool-help.md | Hub MCP 只读 `tool_help(topic)` 与 `meta.entries.tool_help`（`X-HarnessHub-Tool-Help: 1` opt-in）、12 个静态主题格式；阶段 B 的 legacy `/mcp` 26 项与模型面 `/mcp/model` 17 项（`X-HarnessHub-Model-Mcp: 1` / `model_mcp_surface`）兼容契约 |
| runtime-report.schema.json | Draft 2020-12，全量节点快照的结构、类型和空值约束 |
| runtime-report.example.json | 一个有模型、思考级别、上下文、累计用量与估算 Cost 的示例 |
| runtime-report.unknown.example.json | 接入端缺少指标时的合法表示，不能用零填充 |
| usage-scenarios.json | 前后端共用的计量边界样例，约定输入和预期结果 |
| direct-conversations.md | 私聊复用 Project 的类型 / 固定好友、打开与选端、定向消息路由、访问隔离和兼容规则；人工契约 |
| harness-interactions.md | Harness 主动提问 / 选项 / 确认 / 一次工具批准的卡片、状态机、回传与应用确认；人工契约 |
| [acp-participation.md](acp-participation.md) | 自动接收端契约。§9 规定收件箱唤醒、分支投递、插入回执和连续 ACK，§15 规定运行指标与能力开关。新 Harness 参阅[接入及验收指南](../../../Receiver/docs/contracts/harness-inbox-and-runtime.md)。 |
| receiver-discovery.md | 接收端发现与凭证（RD-C1，2026-10-24）：团队接收端凭证、`POST /api/v1/receivers/announce` 报到、桌面“发现好友”一键加为好友并绑定接收端自报的 Token、`DISCOVERY_CONFLICT`；人工契约 |
| conversation-receivers.md | 好友接收端与会话路由：好友配对与端点档案同步、建群选端与目录浏览（`X-HarnessHub-Receiver-Directory-V2: 1`）、既有会话切端与选径（`X-HarnessHub-Conversation-Receiver-Workspaces: 1`）、好友默认接收端 `default_connector_id`（`X-HarnessHub-Friend-Default-Connector: 1`）及旧客户端兼容；人工契约 |
| conversation-archive.md | 删除群聊 / 隐藏会话 / 置顶（CA-C1，2026-10-24）：`archived_at` / `pinned_at` / `hidden_at`、桌面归档 / 恢复 / 置顶 / 隐藏方法、删除好友连带归档私聊、归档后 404；人工契约 |
| team-roles.md | 团队角色（TR-C1，2026-10-24）：`team_roles` 与内置种子、四个权限预设、桌面角色管理方法、`ROLE_IN_USE`、参与上下文的 `role` 与扩充提示词顺序；人工契约 |
| connector-secrets.md | **已废止（2026-10-24）**，仅存历史。接入端密钥（S-C1，2026-10-23）：桌面按接入端保存模型 Key（DPAPI）、接收端经 `GET /api/v1/connector/secrets/{name}` 按名字读取、`SECRET_UNREADABLE`、同一信任域限制；人工契约 |
| non-executing-collaboration.md | 非执行型协作的最小权限、owner / 目标资格、错误矩阵、幂等重放与在途收尾；人工契约，不是机读 Schema |
| conversation-branches.md | 会话分支（CB-C1，2026-11-04）：项目级活动分支、消息归属、新建/切换=全员带分支的会话代次、原生会话恢复回执、@分支上下文读取与提示文本、`BRANCH_CONFLICT`；人工契约 |
| branch-sessions.md | 分支会话（CB-C2，2026-11-05，草案）：同一会话的多个分支各开原生会话、同时运行；主分支、发送即激活、按分支落点与收件箱筛选、`branch_id` 贯穿参与上下文 / 报告 / 同步通道、前台上报与后台空闲关闭、后台审批 10 分钟自动拒绝、旧端只在主分支；修订 conversation-branches.md；人工契约 |
| session-tasks.md | 会话任务（2026-11-05）：每个会话（群 / 私聊 × 好友 × 分支）的当前任务与任务历史；Harness 用 HTTP / MCP `session_tasks.set` 声明 / 切换 / 结束，Hub 按 receivers.work 计划变化推断（标“推断”）；`meta.entries.session_tasks`、表 `session_tasks`（每会话 100 条）、桌面 `GetSessionTasksAsync`；人工契约 |
| receiver-background-tasks.md | 后台任务（2026-11-05）：receivers.work 快照可选 `background_tasks`（Harness 自发的子 Agent / 后台命令）、`meta.entries.receiver_background_tasks`、按分支持久历史、live 判定、桌面按浏览分支读取与搜索；取代已退役的委托；人工契约 |
| [chat-timeline-activities.md](chat-timeline-activities.md) | 聊天列表：桌面专用的有界工具观察和真实计划调整摘要；真实身份、归属、独立序号分页、partial 覆盖、旧版能力协商；复用已有消息/审批/任务来源 |
| receiver-route-model-settings.md | 会话级模型/思考级别覆盖（RC4，2026-11-04；2026-11-07 可选 provider，见 receiver-model-settings.md §Provider）：按（Project, membership）覆盖好友级设置、同步通道route_overrides/route_receipts、桌面选择器读取；人工契约 |
| receiver-quotas.md | 好友剩余额度（RQ-C1，2026-11-07，Hub 已实现）：账号级额度快照按 Connector 经 `POST /api/v1/receiver-quotas/sync` 整份覆盖（meta `receiver_quotas`）；余额 / 5 小时 / 周额度 / 积分统一为额度项（kind / unit / remaining / limit / resets_at / level / quality）；桌面 `AgentAdminView.quota` / `MemberView.quota` 投影与四处显示槽位；人工契约 |
| receiver-runtime-metrics.md | **v0.2 草案（2026-10-24）**：Phase 1（`session_usage`、缓存命中、精确上下文）与 Phase 2 第一批（`context.breakdown` / `turn.outcome` / `tools`）的 Hub 侧已实施并写入 `acp-participation.md` §15.1，DSH 接收端已实现并单测通过；Phase 2 其余（performance / compaction / effective model / reasoning tokens）与 Phase 3、patch 语义仍未生效（patch 独立协商，现行整份覆盖行为不变） |
| [receiver-output-throughput.md](receiver-output-throughput.md) | 输出速度（OT-C1）。工作中按新用量快照上报阶段平均或单次解码，结束后上报整轮平均。含独立开关、五端映射与缺值规则。 |

`seq` 表示同一 span 的快照顺序；不是累计量，也不是 SSE 序号。Schema 必须启用 format 校验，额外使用严格类型校验防止字符串/布尔值被转换为数字。

JSON Schema 无法单独证明权限、父子归属、累计量单调、计量去重和任务完成。实现时仍须应用后端文档第 9 节规则，并测试实际数据库事务。

本目录审查过的 JSON Schema 是运行报告的跨入口结构契约；实现使用共享 C# DTO、System.Text.Json 与严格校验，不由 WPF ViewModel 另建一套报告类型。选择支持 Draft 2020-12 与 format 校验的 .NET 验证器并锁定版本；序列化特性和数据注解不能替代完整 Schema 校验。

CI 对官方样例、边界样例、C# 序列化输出及非法输入执行契约测试，并检查必填、未知字段、空值、枚举、数字类型和范围。桌面进程内入口与 HTTP / MCP 使用相同应用校验。变更不能只改 C#、只改 JSON 或只改界面类型；字段语义变更先更新文档和样例。技术栈切换不改变业务 `contract_version=1.0`。

样例 model/provider/cost 是演示值，不能用于模型推荐或实际费用计算。`source` 是接入端对来源的描述，不代表平台独立认证了提供方。
