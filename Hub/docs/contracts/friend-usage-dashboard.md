# 好友用量 Dashboard

## 桌面查询

桌面通过租户认证的 `/desktop/v1` RPC 调用 `IAdminService.GetUsageDashboardAsync(teamId, query)`。服务端检查团队归属。查询支持 `agent_ids`、`model_provider`、`model_id` 和 `include_archived`。好友筛选为空时选择团队中符合归档条件的已登记好友。已知模型按 `(provider, model_id)` 分组，无 provider 的模型保留其 ID。查询用 `model_id="__unknown__"` 选择缺模型归因的记录。

分支克隆的用量按来源链归入源好友，`friends` 每个源好友只返回一条记录。好友筛选可传源好友 ID，旧客户端传克隆 ID 时也归到对应源好友。同一好友的归档克隆仍计入历史和终身累计。`include_archived` 控制是否包含已归档的源好友。全局好友清单只返回登记好友，当前分支的成员查询仍包含该分支的克隆。

`from` 含边界，`to` 不含边界，传输绝对时间。桌面用本地日的起点计算这两个边界，并附上可选 `time_zone_id`（Windows 或 IANA 时区 ID）。网关按该时区生成用量和请求的日分组，并按当地日期校验最多 366 天。未传时区 ID 的查询沿用 UTC 日分组和原有范围校验。两个边界都省略时查询全部历史。普通聊天按原生轮次完成时间归日，遗留 Run 按开始时间归日。缺日期的记录在全历史查询中归入未知日期，带时间边界时排除并在说明中报告。

可选的 `selected_dates` 是 1 至 366 个本地日期（`yyyy-MM-dd`），去重后与时间边界取交集。用量、Run 和请求均在汇总前按所属日期筛选，排除无日期记录，累计费用仍按原口径计算。桌面端只在选择不连续日期时发送该字段，单日和连续范围沿用原查询。旧网关不支持离散日期时提示更新，避免把中间日期计入结果。

`friends`、`by_model` 和 `by_day` 采用同一用量度量。token 用已有 `UsageMetricSummary` 表达，明确区分已报告零值、未知值和部分统计。缓存输入与推理输出沿用各 Harness 的计数口径，聚合时避免重复加计。

- `cost_by_currency` 属于查询范围，由可归因到同一活动的估算汇总。每种币种独立保留精确十进制金额、来源和完整度。
- `lifetime_cost_by_currency` 复用好友累计估算，只受好友筛选影响。费用按原有计价快照保留。
- `sources` 标明桶内数据来自完成轮次或遗留 Run。覆盖同一活动的来源只计一次。尚未上报或没有可靠历史归因的部分通过 `missing_dimensions` 和 `notes` 表达。

桌面 Dashboard 使用欧洲央行的日参考汇率，将金额折算为用户选择的 CNY、USD 或 EUR。费用卡、排行和表格共用汇率快照，原币金额、汇率日期和来源可在悬浮提示查看。缺汇率时标记未知或部分折算。原币账本和查询响应保持各币种独立。

## 完成效率

同一查询范围内，`performance` 汇总有计量的整轮耗时、遗留任务 Run 耗时和吞吐样本。整轮耗时可能包含工具、审批、网络等待与接收端结算。Run 耗时单独展示。各计时平均值附样本数，缺失时保留空值。

吞吐按相同的 `scope`、`timing_basis` 与 `token_basis` 分组，用配对样本的总输出 token 除以总耗时。接收端可在完成轮次上报中提供 `turn_duration_ms` 和 `output_throughput`。吞吐只用同一结束轮次的完整样本，跳过进行中的采样点、单次调用和会话累计。首字时间待接收端提供可靠样本。

## 完成轮次上报

Hub 通过 `meta.entries.receiver_usage_ledger=true` 宣告 `POST /api/v1/receiver-usage/sync`。Receiver 使用现有 Connector 认证和活租约，按批提交 `ReceiverUsageSync`，从 ACK 确认待同步队列。每条 `ReceiverUsageEntry` 描述一个已结束的原生轮次，包含可得的模型、token、估算、归因时间和 `source_event_id`。会话、轮次和条目标识使用不透明哈希。原生身份、会话正文和提示词保留在 Receiver 侧。

Hub 从认证取好友身份，验证项目、分支、成员与可用的收件投递归属。以 `(connector_id, entry_id)` 去重。相同内容重放得到同一确认，不同内容使用同一个条目标识返回版本冲突。最新运行快照仍用于会话实时展示，累计费用快照单独按原有机制维护。

Receiver 优先上报触发该轮次的投递分支。旧 Receiver 省略 `branch_id` 时，Hub 可从该成员的克隆分支或同一 Connector、成员的原始投递补全。补全后的分支用于存储和重放校验。

## 验证

使用测试租户跑两轮普通聊天，核对按好友、模型和日期的归因。重放两轮并重启 Receiver，核对数值保持一致。缺模型和缺日期各覆盖一条，验证筛选以及全历史桶。核对终身累计估算的原币金额与折算显示、日期筛选不改变终身口径，以及跨租户访问被拒绝。

## 模型请求明细（部分覆盖）

完成轮 ledger 和请求 ledger 是两个独立统计口径。请求行只能来自可识别的原生模型请求/响应，不能按轮数、token 总量、工具数或聊天消息拆分。首期支持已有完成轮的部分真实请求；没有响应身份、未完成/失败/取消的父轮、旧 Receiver、无法稳定归因的请求不产行。没有样本不是 API 请求数为零。请求行不叠加到轮、Run、终身用量/费用。

### Receiver 上报

新 Receiver 读取 `GET /api/v1/meta` 时带 `X-HarnessHub-Request-Usage: 1`，仅在 `entries.receiver_request_usage=true` 时使用 `POST /api/v1/receiver-request-usage/sync`。缺少 opt-in 时 Hub 省略新 meta，兼容严格旧 DTO；旧 Hub 不提供标志，新端继续现有轮账。

`ReceiverRequestUsageSync` 每批 0–64 行，限 1 MiB，使用当前 connector 认证与活租约 `receiver_instance_id`。每行：

- `entry_id`：已 ACK 的完成轮 ID。请求在本地可靠队列中与同一轮的原生身份或 ledger 已分配的持久序号关联；先轮 ACK 后请求。缺父返回 NotFound，本地保留待发，不伪造轮 completion。Hub 从已验证父轮继承项目、成员、好友、分支、connector 和团队，禁止移动到另一轮。
- `request_key`：SHA-256 小写十六进制，带来源命名空间的稳定 native request/response ID 的散列；不允许凭轮 ID、SDK 合成 UUID 或单次轮内计数猜测身份。`request_id=SHA256(session_key + ":" + request_key)`，以 authenticated connector + request_id 去重，与重连/receiver instance 无关。
- `revision`：正 JS 安全整数，首次为 1，更新内容才递增。完整快照；相同 revision+相同内容 ACK，相同 revision+不同内容冲突，旧 revision 不覆盖新数据（ACK 返回当前 revision）。父轮、request_key、source 不可变。重发不得重新生成 observed_at 或 revision。
- `source`：固定、可追溯的本机投影标识；不含 native ID/路径/凭据/请求或响应正文。`model` 仅真实该请求模型；缺省未知。
- `started_at` / `occurred_at`：确实可观测到的请求开始/终止时间（原生事件可观测终止，非 HTTP 服务端时间），未知 null。`observed_at` 是采样时间，不能替代请求时间。普通请求日期按 occurred_at，按绝对时间比较 [from,to)。缺时间全历史保留、日期筛选排除并统计 unknown_dates_excluded。
- `usage`：现有 ReceiverRuntimeUsage, coverage=self，逐请求 counter 含 value/quality/source，未提供为 unknown/unsupported+null，真实 0 可报告。缓存和推理分别为子集，不重复叠加。禁止用 session/turn 累积值或相邻快照差冒充请求。
- `duration_ms`、`ttft_ms`、`http_status`：nullable CounterValue。非空值只接受 reported；duration 是真实完整请求开始到结束，TTFT 是真实请求开始到首 token，HTTP status 仅真实 100–599。缺数据 null；不使用轮耗时、首条 Hub 文字、响应阶段耗时、轮完成->200。status=unknown/succeeded/failed/cancelled，须有该请求真实终态证据，与 HTTP code 独立。
- `cost`：可空 ReceiverCostEstimate，仅真实逐请求 token 和配置计价快照计算的估算；不是 provider 实际账单。不分摊轮总价，未知 null。

ACK 为 `{connector_id,accepted:[{request_id,revision}]}`。失败 ACK 不删本地 pending。Hub 请求表仅存上述安全计量或身份散列，不存模型输入输出、推理正文、credential 或原始 native IDs。

### 桌面查询

`IAdminService.GetRequestUsageAsync(teamId, RequestUsageQuery)` 由独立桌面认证 RPC 调用。桌面 meta 同 header opt-in。查询继承 UsageDashboardQuery 的日期、模型、好友（克隆向源好友聚合、旧 clone 筛选兼容）、归档口径；offset>=0，limit 1–500（默认 100）。响应 RequestUsageView 的 coverage 固定 partial，Totals / Friends / ByModel / ByDay 按已匹配的完整数据集聚合，不随分页改变；Rows 按 occurred_at 降序、connector_id/request_id 稳定排序分页，带父轮关联与实际 agent_id/source_agent_id。*count 指已观察请求样本*，status_counts/http_status_counts 分别聚合（缺状态为 unknown），耗时平均仅按非空 reported 样本并附 sample_count。费用按币种分别汇总、缺样本标 partial；没有币种数据不造 0。请求模式只呈现这些指标，不与旧轮/Run/lifetime 合计。查询不要求存在请求数据，旧历史无样本应明确部分覆盖。

### 首期 native evidence

| Harness | 可观察请求身份/用量 | 计时、状态与限制 |
| --- | --- | --- |
| Claude SDK 0.3.319 / native 2.1.319 | main-thread API assistant message body.id + 最终逐 message usage；合成隔离原生 probe 10 个调用对应 10 个 message.id/message_start/final usage | 未见请求开始/HTTP code；TTFT/完整请求 duration 未知。轮 result duration_api_ms/cost/api_error_status 非请求字段。无 response ID 的失败/重试不计、subagent 不冒计。 |
| Codex | threadId/turnId + last/total usage snapshot | 无已核实稳定请求 ID，不产行。 |
| Antigravity agy 1.5.28 | usage_update used/size、result usage 轮累计（multi calls 合成 probe 已核实） | 无逐请求 ID，不产行；TUI 分类不等于 ACP 分类。 |
| MiniMax Code 0.8.2 | usage_update 上下文、session/prompt 轮级 usage | 无已核实逐请求 ID，不产行。 |
| DSH ACP | ttftMs/ttftSteps 乃会话累计 | 非逐请求，不产行。 |

原生探针是隔离 HOME 的合成 loopback 模型服务，不是真实账号或网络计费验收。现有轮/请求各自独立；首期明确不覆盖父轮失败/中断时的已发生请求，后续如有真正证据可新增独立历史归因，不改变完成轮语义。

## 缓存命中（C16）

桌面 opt-in：`X-HarnessHub-Cache-Usage: 1`，meta `entries.usage_cache_hits=true`。未声明 header 的旧端在 meta 及所有嵌套用量响应中均不接收新字段。旧 Hub 不返回能力或摘要时显示未知，不影响既有请求、轮与 Run 数据。

`UsageDashboardTotals` 与 `RequestUsageTotals` 新增可空 `cache_hits`（`UsageCacheHitSummary`），适用于当前筛选范围整体及各好友、模型、日分组：

- `hit_rate` 为 0..1 的加权比例（非逐行百分比平均），`input_tokens` 和 `cached_input_tokens` 是配对样本的精确非负整数字符串。仅同一观测记录有 reported/estimated 的两项且 input>0、0<=cached<=input 才计入；真实缓存读 0 合法，缓存写不计命中。无样本时三者 null。
- `sample_count` / `record_count` 是有效配对 / 当前范围观测记录数；`estimated_sample_count` 是至少一项估算的配对数；`quality` 为 reported、estimated（至少一个估算样本）或 unknown；`completeness` 为 complete、partial 或 unknown，仅描述已观测记录的配对覆盖，不代表全部 native 请求。 `sources` / `estimated_sources` 分别列出参与有效配对 / 估算配对的数据来源（receiver_usage_ledger、run_telemetry、receiver_request_usage）。
- 概览沿用现有轮与 Run 去重口径，排除 CoveredByRun 轮。Run 仅在完整可比的同覆盖树中参与：subtree 抑制子节点；self 要求完整子树且每个组成有合法配对，零输入零缓存的组成可累加，但整 Run 输入必须大于 0。缺失或局部 Run 不以不完整独立和推断命中。既有轮/Run、费用及终身账字段不变。
- 请求模式的汇总使用所有匹配记录，分页只改变行；每行按自身 input/cached 计算，未知或不兼容显示未知。请求原有 partial 覆盖保持，绝不与轮/Run 相加。
