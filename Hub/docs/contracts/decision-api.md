# Decision API（Hub 封闭式判定，v1）

2026-11-26 · 实施候选。仅提供外部 Provider 的结构化判定能力，不改变 Receiver 接入、原生会话、模型选择、工作分配消息或历史任务系统。

## 1. 能力与作用域

服务的既有 `MetaView.ui_capabilities` 列表包含 `decision-api/1`（`DecisionContract.Capability`）。该标记表示 API 与管理入口存在，不代表用户已配置或启用 Provider。旧 Hub 没有该标记；新版客户端只显示升级提示，并隐藏群聊 Decision 入口，本机连接代理仍可编辑。现有 contract_version 保持不变；不用未声明的新 Meta 字段破坏旧客户端严格 JSON 解析。

所有目录、代理、配置与外部调用在各自租户 worker 内处理。设置仅通过已经认证的桌面 `IAdminService` RPC 读写；Connector/MCP 不可读配置明文或修改配置。MCP 工具对当前项目有效成员开放，不新增“主策划”专属角色。工具返回建议/判断，不自动通知好友、创建任务或执行代码。

## 2. 管理接口

C# DTO 位于 `shared/HarnessHub.Contracts/Decisions/`，使用既有 HarnessJson 的 snake_case 规则；动态字段及选项 ID 保留原始大小写/Unicode。写请求沿用 CommandOptions 的幂等键及 CommandResult；`expected_version` 是必填 compare-and-set，冲突使用 VERSION_CONFLICT。初始目录、服务端代理和群规则版本为 0，新预设 expected_version 为 0，持久化首次为 1。

| IAdminService 方法 | 请求 / 返回 |
| --- | --- |
| GetDecisionProviderCatalogAsync | 本租户目录 version、active_provider_id（可空）、types、providers；enabled 从 active 指针派生 |
| SaveDecisionProviderAsync | provider_id 为空新建，非空编辑；expected_version、draft；返回完整目录 |
| SetActiveDecisionProviderAsync | provider_id 为 null 全停；expected_version；一次事务原子切换，返回目录 |
| DeleteDecisionProviderAsync | provider_id、expected_version；事务内删除目标 Provider 及其密文凭据；若正处于激活态则原子清空 active_provider_id（不自动切换其他 Provider），返回最新目录；经 `meta.ui_capabilities` 宣告 `decision-provider-delete/1` |
| TestDecisionProviderAsync | 已存 provider_id 或含 draft 的临时配置；返回 ok/error_kind/elapsed_ms/message/usage，不保存、不启停 |
| GetDecisionPresetsAsync(teamId) | 命名预设摘要、规则数、无效数、团队可选好友 |
| GetDecisionPresetAsync(teamId,presetId) | 详情、规则、版本和候选 |
| SaveDecisionPresetAsync(teamId,command) | preset_id 为空新建，name、rules、expected_version；返回详情 |
| DeleteDecisionPresetAsync(teamId,presetId,command) | expected_version；返回最新摘要目录，已导入群规则不受影响 |
| GetDecisionProjectRulesAsync(projectId,branchId) | 群规则版本、rules 和此分支候选 |
| SaveDecisionProjectRulesAsync(projectId,command) | branch_id、expected_version、rules；原子保存，返回视图 |
| ImportDecisionPresetAsync(projectId,command) | branch_id、preset_id、expected_preset_version、expected_version、mode(merge/replace)；返回 rules 视图、imported_count、skipped_count |
| GetDecisionServerProxyAsync / SetDecisionServerProxyAsync | 本租户出站代理 version、mode(direct/http)、address；写携带 expected_version |

Provider 类型描述（type_key、display_name、experimental、documentation_url、data_terms_url、capabilities、fields）供前端动态生成表单。字段含 key/label/kind/required/default/options/description。公共 draft 另含 name、type_key、values、secrets、proxy_mode(inherit/direct)、timeout_ms（1000–60000，默认 15000）。非密钥字段按类型校验，未指定的已存值保留，缺省应用描述默认值；显式 JSON null 清除值。已有配置不可切换 type。停用时允许缺必填字段，启用/测试须完整；已激活的配置不可保存成缺必填项。

`has_secrets` 为按字段键的布尔 map。密钥写入 `secrets: { api_key: {action: "keep"|"replace"|"clear", value?: "..." } }`；省略字段视为 keep，replace 需非空新值，clear 不带值。读取、目录结果、命令重放、事件均无明文密钥；仅保存受独立服务密钥保护的密文。测试可临时使用新密钥，不写入库。日志和错误不打印 API Key、提交内容及上游回显。

服务密钥默认位于租户数据目录的同级 `harnesshub-decision-keys/<数据目录名>.key`；首次保存真实凭据时按受限 Windows ACL / Unix 权限创建，认证加密绑定 provider ID 和字段。显式 worker 可通过 `--decision-secret-key-file` 或 `HARNESSHUB_DECISION_SECRET_KEY_FILE` 设置独立路径，拒绝放在租户数据目录内；多租户网关不会将一个通用环境变量传给全部 worker。密钥路径在首次 Decision 凭据操作时解析，而不是 Hub 启动时。独立保管/备份密钥文件，勿与单租户数据库备份混放；丢失密钥后需重新录入受影响 Provider 的 API Key。此设计保护单独泄露的数据库，不宣称能抵抗已控制服务进程。

## 3. 规则、成员与代理

一套预设在团队内有唯一名称（去首尾空白、不区分大小写），规则草稿为 `{id, task_text, agent_id, additional_agent_ids?, target_text?}`。新规则使用空 UUID，服务生成稳定 ID。每规则集最多 256 行，同一任务键去首尾空白后不区分大小写唯一。全局候选是非归档且非临时分支克隆的常驻团队好友。群规则以 project_id 保存，读取时按明确 branch_id 投影；当前分支可显式选择临时好友。使用团队级 AgentId，不用 MembershipId 或显示名；好友改名实时解析，移除后重新加入同一 AgentId 可恢复可用。

### 多选推荐好友

服务在 `meta.ui_capabilities` 宣告 `decision-rule-multi-targets/1`，桌面端通过 `X-HarnessHub-Decision-Rule-Multi-Targets: 1` 声明支持。预设和群规则使用同一格式。

- 同一任务选中多位好友时仍为一行。首位沿用 `agent_id`，其余按选择顺序写入 `additional_agent_ids`。所有 ID 必须非空，行内不得重复。自由文本只能单独填写一个目标，不能与已选好友混用。
- 读取时首位沿用 `agent_id`、`agent_display_name`、`agent_state`，其余返回 `additional_agents: [{agent_id, agent_display_name, agent_state}]`。只有一位好友或填写自由文本时，读写均省略附加列表。
- 新增绑定逐一检查当前可选范围。原规则上的不可用好友可保留、调整顺序或移除，不能借其他规则的 ID 新增不可用绑定。预设摘要的 `invalid_rule_count` 按行计数，任一好友不可用或目标未绑定都计一行。导入按任务键整行复制或跳过，保留每位好友的 ID，并按目标分支重新计算状态。
- 未声明多选的桌面端只能读取首位好友，响应省略 `additional_agents`。服务端以 `UNSUPPORTED_CAPABILITY` 拒绝该端提交多选、保存含多选的预设或群规则、删除或导入多选预设、以 `replace` 覆盖含多选的群规则。仍可用 `merge` 导入普通预设，已存在的多选行保留。新版客户端连接缺少多选能力的 Hub 时沿用单选，不发送 `additional_agent_ids`。

### 自由文本与绑定状态

- **自由文本推荐好友与能力协商（`decision-rule-targets/1`）**：服务在 `meta.ui_capabilities` 额外宣告 `decision-rule-targets/1`，桌面端经 `X-HarnessHub-Decision-Rule-Targets: 1` 请求头声明支持。规则目标为互斥二选一：
  - 显式选择好友：`agent_id != 00000000-0000-0000-0000-000000000000` 且 `target_text` 省略（null），保留精确 ID 语义，不因重名好友改绑。
  - 自由文本目标：`agent_id == 00000000-0000-0000-0000-000000000000` 且提供 `target_text`（1–100 字符、无控制字符）。保存时仅在当前作用域的 `available` 候选中按去首尾空白、忽略大小写精确匹配：恰好唯一匹配 1 位有效好友时安全解析为该 `agent_id` 并清除 `target_text`；0 匹配或重名歧义时原样保存为未绑定提示（`agent_state = "unbound"`、`agent_display_name = target_text`），不伪造好友、不绕过候选范围，且**永不进入 `decision_route` 候选或推荐结果**。
- **旧版兼容**：未携带 `X-HarnessHub-Decision-Rule-Targets: 1` 的旧客户端读取时，服务端省略 `target_text` 并将 `"unbound"` 降级为 `"unknown"`（保留 `agent_display_name`），满足旧端严格 `UnmappedMemberHandling.Disallow`；旧客户端试图保存已包含自由文本规则的规则集、提交 `agent_id == Guid.Empty`，或在导入预设时导入含自由文本的预设（`merge`/`replace`）或以 `replace` 覆盖已有自由文本群规则时，服务端均以 `UNSUPPORTED_CAPABILITY` 拒绝，防止未知导入或覆盖丢失。新版客户端连旧 Hub（无 `decision-rule-targets/1`）时不发送 `target_text`。

状态 `available / archived / not_in_project / not_in_branch / unbound / unknown` 由服务计算，和路由使用同一候选解析。不可用与未绑定规则保留（已有同一规则/好友绑定可编辑文本），不允许任意新增不可用好友。删除分支后拒绝该分支查询/调用；已退役克隆不参与路由。

导入是事务内复制，merge 默认只添加不存在的任务键，保留本群同键；replace 整份复制，未绑定自由文本原样保留。复制独立于源预设版本之后的变更，源/目标写入均用版本检查。群规则写入发 `decision.routing_rules.changed` 项目事件，只含版本，不发给好友作为任务/消息。全局目录在打开/重连/写入刷新，不新增租户级 SSE。

客户端代理仍为本机 connection.json / DesktopProxyOptions，抽出 UI 入口但不改变持久化或 loopback 直连行为；服务端代理独立，复用 `Contracts.Network.HttpProxyAddress.TryNormalize` 地址检查，直接指定 direct 或 HTTP host:port，不读取环境代理、不隐式直连回落。Provider 选择继承服务端代理或直连，不能将客户端 localhost 代理自动复制去远端 Hub。独立传输保持 TLS 校验、禁止重定向、总体超时与 4 MiB 响应限制。

## 4. MCP 工具

`decision_evaluate(project_id, input, questions, branch_id?)`：input 为显式提交的文本（最多 100000 字符），questions 是 JSON 数组，最多 50，具体可用能力和数量受 Provider 限制。每题 `id`、`kind: binary|choice|score`、`instructions`；binary 可有 true_description/false_description，choice 用 options [{id,description}]，score 用 levels [string]（低到高）。题目和选项 ID 不必符合 Google 键语法，适配器内部映射后还原。示例问题：

```json
[
  {"id":"is_done","kind":"binary","instructions":"Is the synthetic report complete?"},
  {"id":"choose","kind":"choice","instructions":"Choose a category.","options":[{"id":"A","description":"Writing"},{"id":"B","description":"Layout"}]},
  {"id":"quality","kind":"score","instructions":"Rate completion.","levels":["Incomplete","Complete"]}
]
```

结果 answers[] 按题返回 id/kind、probability_true / selected_option_id / expected_score、confidence、可用的 probabilities/legend；usage 为真实提供的 input/output/total token 数（缺失为 null），不估算模型价格。Hub 同时限制组合内容长度 250000 字符，禁止自动追加聊天、附件、私有思考。

`decision_route(project_id, branch_id, task_text, context?, min_confidence?, min_margin?)`：仅群聊，branch_id 必须明确；检查认证 Connector 的团队、项目 allowlist、当前成员、分支资格/现有绑定。普通 evaluate 不使用预设或好友信息，合法群聊/单聊均可调用。选定的自动参与 Connector 在提供分支时必须使用其有效会话；不得借省略 branch_id 获取另一分支的规则或临时成员。

Route 将每行的任务描述分配给该行所有可用好友，按 AgentId 合并同一好友的描述。首位不可用时其余可用好友仍参与判定，选择顺序不影响优先级。选项使用内部别名与工作描述，始终追加 unmatched。零候选不请求外部 API；单候选可与 unmatched 比较；Google 最多 254 好友+unmatched，超限报错不截断。每次至多返回一位推荐好友，结果状态如下。
- matched：推荐 ID、各候选概率及配置描述、置信度、有则附 usage。
- no_match：unmatched 获胜，推荐为空。
- low_confidence：胜出概率/置信度低于默认 0.60、与第二项概率差低于默认 0.15，或者请求期间规则变化/推荐对象失去资格，推荐为空；可查看仍有效的候选结果。
- no_candidates：无有效成员，推荐为空。

阈值允许 0–1 的单调用覆盖，默认值是初始启发式，不宣称已经用生产样本校准。结果返回前重新检查成员及分支资格，不保持写事务跨网络。在显式成功或匹配结果外，无自动任务分发。

## 5. 错误、配额与首个 Provider

使用现有业务错误体；MCP 的 error.business_code 与 HTTP code 同义。DECISION_NOT_CONFIGURED、DECISION_UNSUPPORTED_CAPABILITY、DECISION_INVALID_REQUEST、DECISION_CONTENT_BLOCKED、DECISION_PROVIDER_AUTH_FAILED、DECISION_PROVIDER_CONFIG_ERROR、DECISION_RATE_LIMITED、DECISION_PROVIDER_UNAVAILABLE、DECISION_PROVIDER_TIMEOUT、DECISION_PROXY_ERROR、DECISION_PROVIDER_PROTOCOL_ERROR 均为稳定类别。配置无效/内容拦截、401/403/404/407 等不盲目重试；外部 401 不等同 Hub 身份未认证。取消与总体超时区分。默认一次请求，无自动重发。并发/速率限制按 tenant 及 agent（每分钟 240/40、并发 16/4），仅真实 Provider 调用占用额度；429 类错误可带 retry_after_seconds。

首个类型 `google_decisions`：直接使用 [Google Decisions API REST](https://aistudio.google.com/docs/decisions-api)，固定 HTTPS 官方 v1beta endpoint 与当前支持的 gemini-decision-1，header x-goog-api-key。binary 映射 noul，choice 和 score 各 2–255 项（[模型规格](https://aistudio.google.com/docs/models/gemini-decision-1)）。解析与验证厂商回包和错误，不生成解释文字，输出 token 0；数据条款见 [官方条款](https://aistudio.google.com/docs/terms)，界面只提示实际发送必要数据，不推断计费档位。

## 6. 验证和兼容承诺

业务/持久化使用隔离真实 SQLite；适配与传输使用注入假 HTTP、回环代理，不让 CI 访问真实 Google。覆盖单活版本竞争、草稿测试、秘密零回读、预设复制、跨分支/跨租户资格、空/单候选/低置信、旧客户端能力解析、真正的桌面 RPC 和 MCP 工具清单。WPF 保持列表只读、编辑弹窗、代理旧状态与旧 Hub 降级。真实 API 可用性与生产密钥联调只有实际测试后才能标称已通过。

真实服务宿主的隔离/重启回归使用 `python3 scripts/Test-TenantIsolation.py --executable <构建后的 HarnessHub.Service> --decision-only --output-dir <私有临时目录>`。它启动两个临时租户 worker，保存不同的合成 Provider 凭据、代理、预设与群规则；核对各自 SQLite 密文和独立密钥、网关不继承共享密钥路径、Unix 0600，以及重启后恢复并重新启用 Provider。此回归不调用真实 Provider；只有生成的 `result.json` 可作为普通测试结果分享，私有 `runtime/` 不属于交付附件。

## 7. 客户端实验室开关与界面联动（2026-11-28）

- 桌面客户端在全部设置 → **实验室**提供本地持久化的 `Decision API` 开关（存于本机应用数据目录 `client-labs.json`，默认关闭，不影响其他端与远端配置）。
- 开关关闭或所连 Hub 未声明 `decision-api/1` 时：隐藏左侧 Decision 导航与搜索结果、隐藏聊天工具栏的群聊 Decision 规则按钮，并在网络设置中隐藏仅用于 Decision 的服务端出站代理卡片；**本机连接代理**始终保留可用。
- 关闭实验室开关仅隐藏桌面入口，不删除已保存的 Provider/预设/群规则/服务端代理配置，也不自动停用服务端已激活的 Provider。
- Provider 新建/编辑弹窗中的类型下拉由服务端 `Catalog.Types` 动态驱动；当服务端宣告 `decision-provider-delete/1` 时，Provider 列表支持行内二次确认删除（与预设列表一致），旧版 Hub 下隐藏删除入口并拒绝猜测调用。
