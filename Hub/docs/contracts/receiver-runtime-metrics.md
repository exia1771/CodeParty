# 接收端运行指标扩展约定（RRM / v0.2 草案）

2026-11-15 缓存命中展示补充（用户已确认）：客户端优先使用可计算的 `session_usage.cached_input_tokens / input_tokens`；会话累计不可用时，可回退可计算的最近一轮 `usage`，必须在可见标签、提示与读屏中明确“这一轮”。两个作用域的分子分母不能混用，未知数据不当作 0，不新增字段或计费用量。Antigravity agy 1.5.9 的原生 `inputTokens` 不含 `cachedReadTokens/cachedWriteTokens`，接收端须先归并这些互斥桶，再映射本契约包含缓存的 `input_tokens`；这一换算不适用于输入已包含缓存的原生端。

2026-10-31 RC4桌面展示补充：全景可以将当前群各好友本次会话的`session_usage`与同范围`cost_estimates.session`组成独立的已知展示合计，保留缺值/部分/过期/币种，不写回或混入项目业务用量账本，不改变本文counter或runtime覆盖语义；好友跨群终身累计仍独立。没有更改服务端或Receiver契约字段。

2026-10-31：RC2费用扩展已单独定稿于[receiver-cost-estimates.md](receiver-cost-estimates.md)，使用独立 `receiver_cost_estimates` gate；不启用本文草案patch语义，现行runtime仍整块覆盖。

- 日期：2026-10-24
- 状态：Phase 1 与 Phase 2 首批（`context.breakdown`、`turn.outcome`、`tools`）已按 [ACP §15](acp-participation.md) 实施。输出速度以[单独定稿的吞吐契约](receiver-output-throughput.md)为准。本文的 `performance`、Phase 3 与 patch 仍是草案。
- 审查修订：2026-10-24。现行 `acp-participation.md` §15.1 仍是整份覆盖；本文的部分更新必须独立协商，不能据本草案改变已发布行为。
- 项目：Code Party（契约 / 服务端 / 客户端）+ 各接收端（`dsh-acp`、`codex-app-server`、未来接入）
- 关系：扩展 `docs/contracts/acp-participation.md` §15.1 的 `receivers.report.runtime`。Phase 1（`session_usage`）已由用户确认；本文从 Phase 2 开始抽象，Phase 3 只登记，不实现。

## 1. 目标与边界

接收端（DeepSeek Harness、Codex 或未来任意原生端）在 `receivers.report` 里上报的 `runtime` 是**展示数据**，让桌面知道“这位好友的 Harness 现在用什么模型、上下文多满、这一轮/这个会话花了多少 Token、工具跑了多久”。它不是 Hub 的 Task / Run / 用量账本。

本约定要解决的是：Phase 2 及以后新增的指标如何**跨接收端通用**地表达，而不是为 DSH 造一套专属字段。

不变的边界：

- 只做展示：不产生 Task / Run / inbox 业务对象，不进入 `usage_groups` / 项目 Token 费用合计，不改变任务状态。
- 只上报聚合数据：不回传 Prompt、消息、思考、工具参数/结果、文件路径、子 Agent 输出。
- 原生端没有的指标就缺席或标 `unknown` / `unsupported`；只有确实观测到零才报 0，不能由字数估算冒充 reported。
- 接收端负责把原生数据映射成这里的字段；Hub 不解析原生日志、不推断原生状态、不调用模型。
- 旧接收端不报、旧 Hub 不认时，界面必须与现在一致。

## 2. 术语与作用域

| 术语 | 定义 |
| --- | --- |
| route | Hub 里一个“项目 + membership + 选定接收端”的路由；现行 runtime 覆盖写，本文拟协商部分更新后合并写，只存最新一份 |
| turn | 接收端发出一次 `session/prompt` 到收到结束原因（`stopReason` / turn end）的一轮；聊天里的“这一轮” |
| step | turn 内的一次模型调用（含工具循环）；一个 turn 可以有多个 step |
| session | 原生端为这条 route 建立的会话；可跨多个 turn，可 resume；聊天里的“本次会话” |
| latest turn | usage / turn 默认最近完成的轮，tools 可描述当前轮；正在回应只由 route.activity 判断，不能拿上一轮指标当当前轮 |
| session scope | 自原生会话创建以来的累计；`session_usage` 与 `performance` 的作用域 |
| current | 当前占用 / 当前状态（`context.used_tokens`、`tools.active`），不是累计 |
| receiver | 原生端旁边的通用接收组件；Hub 不认识它的厂商细节 |

同一份 `runtime` 里不同字段的作用域必须写清楚；UI 不能把 session 累计标成“这一轮”，也不能把 turn 差值标成“本次会话”。

## 3. 通用类型与数据质量

### 3.1 数值

- 所有计数、Token、毫秒都用**非负安全整数**（0–9007199254740991，JSON number；不用字符串、浮点、NaN、Infinity）；上下文窗口必须大于 0，求和/差值也检查溢出。
- 计数与测量统一用 `MeasuredValue`：

```json
{ "value": 12345, "quality": "reported", "source": "dsh.session_projcache.tokenUsage.totals" }
```

| 字段 | 规则 |
| --- | --- |
| `value` | 非负整数；`unknown` / `unsupported` / `not_applicable` 时必须为 `null` |
| `quality` | 普通计数沿用 CounterValue：reported、estimated、unknown、unsupported、not_applicable；只有 window 另允许 configured。模型/思考级别用 basis，不是计数的 quality |
| `source` | 稳定的来源标识，例如 `<receiver>.<native surface>`；不得含路径、正文、凭证或密钥。reported/estimated 时非空，长度沿用现行 Schema |

- 派生值（缓存命中率、tok/s、百分比）由客户端计算，不落库、不当成 reported 的原始值。
- 缺失值：临时读不到就省略块/字段（Hub 保留旧值）；永久不支持时用 `unsupported` / 显式 `null` / `unknown`（按块是否有 coverage）；逐字段默认值见 4.4。
- 未知不是 0；未知也不等于“不提供”。`unknown` 与 `unsupported` 在界面上必须区分。

### 3.2 时间

- 时间戳用 RFC 3339 UTC，毫秒 `Z`；时长用整数毫秒。
- `turn.started_at ≤ turn.ended_at`；`duration_ms` 与两者之差不必严格相等（原生计时口径可能不同），但不能为负。
- 输入 observed_at 不得晚于 Hub 时间 5 分钟以上。现行整份覆盖按已存 observed_at 丢弃更旧快照；拟议 patch 使用独立内部水位，见 4.4，不能拿保守展示时间防乱序。

### 3.3 作用域与不重复

- `usage`：最近一轮；`session_usage`：本次会话累计；两者不能相加。
- `context.used_tokens`：当前占用，不是累计请求 Token。
- `performance`：会话统计；`tools`：默认最近一轮；如要会话累计，另加 `session_*` 字段，不能混用。
- 会话累计不进入项目用量；子 Agent 的用量单独聚合（Phase 3），不能重复计入主会话。

## 4. 数据结构

### 4.1 已有基线（Phase 1 及之前）

`runtime` 已有：`model`、`reasoning`、`context`、`usage`、`turn`、`observed_at`。Phase 1 计划增加：

- `session_usage`：与 usage 同形状，作用域为 session；通用语义是输入总量、其中缓存读取量、输出及其中推理量。DSH 的 bucket 求和公式只适用于第 9.1 节，其他原生端不得重复加已经包含缓存的 input；推理无来源时 unknown。
- 缓存命中由客户端按 cached_input_tokens / input_tokens 计算（1 位小数；部分命中不能四舍五入成 100%）；任一项未知或输入为 0 时不显示比例。
- `usage` 仍是最近一轮；旧接收端不发 `session_usage`。

### 4.2 Phase 2（本约定的主体）

下面所有块都是**可选**的；接收端只有拿到数据时才发，发的时候按第 5 节的能力开关门控。

#### A. `context.breakdown`

上下文构成，不是账单；通常是启发式估算。

```json
"context": {
  "used_tokens": { "value": 41250, "quality": "reported", "source": "native.prompt_usage" },
  "window_tokens": { "value": 131072, "quality": "reported", "source": "native.context_window" },
  "basis": "exact_window",
  "compaction_count": 2,
  "public_summary": null,
  "breakdown": {
    "system_tokens": { "value": 687, "quality": "estimated", "source": "dsh.contextBreakdown" },
    "tools_tokens": { "value": 8922, "quality": "estimated", "source": "dsh.contextBreakdown" },
    "message_tokens": { "value": 5701, "quality": "estimated", "source": "dsh.contextBreakdown" }
  }
}
```

- 三项不要求相加等于 `used_tokens`；它们是构成估计，允许与 provider 口径有差。
- 质量一般 `estimated`；只有原生明确给出精确构成时才可 `reported`。
- compaction_count 已存在于现行契约；统计本会话压缩成功次数，不能把开始/结束各算一次；未知 null，不是 0。public_summary 沿用现有结构，本扩展不采集原生正文。

#### B. `turn.outcome`

```json
"turn": {
  "started_at": "2026-10-24T12:00:00.000Z",
  "ended_at": "2026-10-24T12:00:12.000Z",
  "duration_ms": 12000,
  "outcome": "completed"
}
```

`outcome` 枚举：`completed` / `max_tokens` / `cancelled` / `blocked` / `error` / `unknown`。

- 只表示这一轮怎么结束，不表示任务是否完成。
- `blocked` / `error` 只给枚举，不带上游错误正文；具体错误走现有 `receivers.report.error` 或状态字段。
- 原生只能给粗粒度时，按最接近的枚举报；不知道就 `unknown`。

#### C. `performance`（session scope）

```json
"performance": {
  "turns": { "value": 7, "quality": "reported", "source": "native.session_stats" },
  "steps": { "value": 16, "quality": "reported", "source": "native.session_stats" },
  "llm_ms": { "value": 12345, "quality": "reported", "source": "native.session_stats" },
  "tool_ms": { "value": 6789, "quality": "reported", "source": "native.session_stats" },
  "ttft_ms": { "value": 1200, "quality": "reported", "source": "native.session_stats" },
  "ttft_steps": { "value": 4, "quality": "reported", "source": "native.session_stats" },
  "decode_ms": { "value": 9000, "quality": "reported", "source": "native.session_stats" },
  "decode_tokens": { "value": 10813, "quality": "reported", "source": "native.session_stats" }
}
```

- `turns` / `steps`：会话内已结束的轮/步计数；不是“当前进度”。
- llm_ms / tool_ms：会话内模型调用/配对工具耗时的累计，存在并行时不等于会话墙钟时间。ttft_ms 是已采集首字延迟的总和，ttft_steps 是相同样本计数；平均首字延迟 = ttft_ms / ttft_steps。decode_ms / decode_tokens 必须来自相同样本集合，速率是该集合的平均。
- 由 `decode_tokens / (decode_ms / 1000)` 得 tok/s，客户端算；`decode_ms = 0` 时不显示。
- 这些是原生统计口径，不保证与 Hub 的 `turn.duration_ms` 或 `usage` 完全对齐；不要互相校验成一致。
- 整个 performance 块可以省略；出现则八项齐全，长期缺项按 4.4 用 unknown/unsupported 测量对象，不能用 turn.duration_ms 反推 llm_ms / tool_ms。

#### D. `tools`（latest turn scope）

```json
"tools": {
  "calls": { "value": 3, "quality": "reported", "source": "acp.tool_call" },
  "failed": { "value": 0, "quality": "reported", "source": "acp.tool_call" },
  "total_ms": { "value": 1200, "quality": "estimated", "source": "receiver.tool_timing" },
  "active": { "kind": "shell", "since": "2026-10-24T12:00:05.000Z" },
  "last": { "kind": "shell", "status": "completed", "duration_ms": 800 }
}
```

- `kind` 是**粗分类**，固定枚举：`shell`、`file_read`、`file_write`、`search`、`network`、`hub`、`delegate`、`other`、`unknown`。接收端把原生工具名映射到这个枚举；**默认不上报原始工具名**，避免泄露意图或供应商细节。`other` 表示确认有工具但不在上述分类；`unknown` 表示有活动工具但分类不出来，二者不能混。
- last.status 枚举：completed / failed / cancelled / unknown；运行中只由 active 表示。last.duration_ms 未知可为 null，不能填 0。
- 只报计数、分类、状态、耗时；**绝不报工具参数、命令文本、结果内容**。
- `active` 为 null 表示当前没有工具在跑；`last` 为 null 表示本轮还没有工具。
- 按原生 tool_call_id 去重，增量 update 不增加 calls，同一失败只计一次；并行调用 total_ms 为各调用耗时之和。active 展示最近开始且仍运行的一个工具；last 是最近终态工具，status 只允许 completed/failed/cancelled/unknown。新轮清空上一轮工具状态；只有覆盖本轮全部事件才能报完整计数，丢帧/resume 无法重建时省略块。通知接收时间计时通常标 estimated；结束时清空 active，未知结束不能伪造 completed。

#### E. `model` / `reasoning` 的 effective

- 不新增字段：现有 `model` / `reasoning` 已支持 `basis = effective` / `configured` / `unknown`。
- 原生能给出**实际执行路由**时，报 `effective`，`source` 写原生来源；只能给配置时报 `configured`，不能把配置写成实际。
- 一个 turn 内有多次尝试/路由切换时，报最后一次完成的 actual route；多路由列表属于 Phase 3。

#### F. `usage.reasoning_output_tokens`

- 原生能单独报推理 Token 时填入；它是 `output_tokens` 的子集，不能超过 output。
- 会话累计的 reasoning 只有原生给累计时才填；否则 `unknown`，不要用 turn 推理 Token 累加成会话值。

### 4.3 Phase 3（登记，不实施）

以下只记录形状与来源，等真正需要时再定稿；不要提前在 Hub DTO 里加空字段。

| 块 | 建议形状 | 说明 |
| --- | --- | --- |
| `subagents` | `{ active, total, models[], tokens, last_outcome }` | session scope；主会话 `session_usage` 不含子 Agent；聚合时避免重复；不报子 Agent 输出 |
| `routes` | `[{ provider, id, attempts }]` | 一个 turn 内多路由/重试；替代 Phase 2 的单一 effective route |
| `retries` | `{ count, last_reason }` | `last_reason` 只用枚举（`rate_limit` / `timeout` / `upstream_error` / `unknown`），不带错误正文 |
| `approvals` | `{ requested, waiting, approved, rejected, wait_ms }` | session scope；与现有 `tool_approval` 卡片分开，后者是交互对象 |
| `jobs` | `{ active, total, failed, total_ms }` | 后台任务；不带命令文本/输出 |
| `plan` | `{ active, todos_open, todos_done, goal_active }` | 只报计数与状态，不报计划/待办/目标文字 |
| `permissions` | `{ sandbox, approval }` | 接收端当前的配置模式；枚举，不含密钥 |
| `session` | `{ started_at, age_ms, current_turn, current_step }` | 会话年龄与当前进度；缓存节流时可能滞后 |
| `message_usage` | 每条回复的 per-turn Token | 需要消息级存储/新命令，不是 `runtime` 块；单独设计 |
| `cost` | 现有 `cost` 形状 | 只有原生给出货币计价或用户明确给价格表时才报，必须带 `basis` / `source`；不得凭空估算成 reported |

### 4.4 采集不到时上报什么（默认值矩阵）

**适用前提**：本节是未发布的 patch 设计，必须同时协商 receiver_runtime 与 receiver_runtime_patch。现行 Hub 仍按 acp §15.1 整份覆盖；未协商 patch 时只能发送现行完整快照或省略整个 runtime，不能假定缺字段保留。runtime:null 沿用现行“不更新”，不表示清空整份快照；本节的字段级 null 仅在 patch 中有效。

原则：能报就报；**临时读不到就省略，让 Hub 保留旧值**；原生永久没有就用 `unsupported` / 显式 `null` / `unknown`（按块是否有 coverage）；真实没有才报 0；绝不为了填满字段而报 0、估算或编造。

五种情况：

| 情况 | 判定 | 上报 |
| --- | --- | --- |
| 临时读不到 | 缓存/日志读失败、超时、JSON 损坏、这一轮还没结束、观察暂时不可信 | 省略对应块/字段；Hub 保留旧值；不要发 unknown 占位，更不要用 0 |
| 永久不支持 | 原生协议/版本明确没有这个能力 | 有 quality 的字段用 `unsupported`；`usage` / `session_usage` 用 `coverage:"unsupported"`；没有 coverage 的块发显式 `null` 清空（部分字段永久缺失时可在块内用 `unsupported`） |
| 尚未观测 | 新会话/新 turn 还没有值，且没有旧值 | 省略块/字段；UI “未提供” |
| 真实 0 | 确实观测到“没有” | `value:0, quality:"reported"`；普通计数直接 `0`；只在这种情况下用 0 |
| not_applicable | 指标对当前模型/会话不适用 | `value:null, quality:"not_applicable"`（块出现时） |

**临时失败与永久不支持必须分开：** 读缓存失败、超时、格式不认识、这一轮还没结束 → 临时，省略并保留旧值；原生根本没有这个能力 → 永久：有 `coverage` 的块用 `unsupported`，没有 `coverage` 的块显式 `null` 清空。不要用 `unknown` 覆盖已有的旧值；`unknown` 只用于“原生支持、永久只缺部分字段、块仍然出现”的情况。

块级规则：

- `runtime` 完全不可信/没有新信息 → 整个省略；Hub 保留旧快照。
- 合并边界：runtime 顶层按字段 patch；model/reasoning/usage/session_usage/turn/performance/tools 是原子块，出现就完整替换，不在块内递归合并。context 是唯一按直属字段 patch 的对象；used_tokens/window_tokens 和 breakdown 各为原子值/块，basis/compaction_count/public_summary 为标量。MeasuredValue 必须同时给 value/quality/source，不能拼出旧 value + 新 quality。缺失合并单元保留，显式 null 清空；不是所有叶子都允许 null（usage 四 counter 必须是完整对象）。context 合并后还须通过跨字段校验。
- model/reasoning 临时缺失则省略整个原子块，出现时按原类型提供完整值；永久不支持用相应 basis 对象。context 可缺直属字段，永久不支持给对应 unsupported 值或显式 null；unknown 不得覆盖临时失败前的已知值。
- usage/session_usage 出现时 coverage + 四 counter 齐全；turn 包含 started_at/ended_at/duration_ms，outcome 按 v2 门控。performance 八个字段、breakdown 三项、tools 五项在块出现时齐全；单项长期缺失用 unknown/unsupported 测量对象。active/last 为 null 只表示真实“没有”，无法判断时省略整个 tools。Phase 3 未定稿，不能依本节提前发送。
- 可选块只在至少一个字段是本次新观测（含真实 0）时出现；不要用 unknown 占位去“凑”一个块。
- **0 不是缺省值**：只有确实观测到“这一轮没有工具 / 这个会话没有压缩 / 这个会话还没有 turn”时才用 0；没观测到就省略。
- `tools.active` / `tools.last` 的 `null` 是真实“没有”，不是 unknown；临时无法观察工具就省略整块，不能把“没看到”写成 null。
- 没有 `coverage` 的块（`performance`、`tools`、Phase 3 各块）永久不支持时发显式 `null` 清空；不要靠省略（省略 = 临时读不到，会保留旧值）。UI 显示“未提供”，不强行造空块。
- 展示时间与排序分开：内部为各合并单元保留观测时间，快照 observed_at 取仍保留的非空单元的最早时间（保守）；最老单元刷新/清空后才能前进，全部为空时用本次清空时间。另存 last_accepted_observed_at 作输入水位，低于水位的 patch 整块忽略，其余报告照常接受；相同时间按现有已接受的 receiver seq 顺序处理。不得用保守展示时间充当水位。例如保留 A@12:00、更新 B@12:10 后，B@12:05 必须被拒，尽管展示仍为 12:00。

字段矩阵：

| 字段 | 临时读不到（省略，保留旧值） | 永久不支持（块内 unsupported / 显式 null） | 真实 0 的条件 |
| --- | --- | --- | --- |
| `runtime` | 整个省略 | 不适用 | 不适用 |
| `observed_at` | 输入为本次观测时间；展示取保留单元的最早时间，独立输入水位防乱序 | 不适用 | 不适用 |
| `model` | 省略字段 | `basis:"unknown"` 的对象（model 没有 unsupported） | 不适用 |
| `reasoning` | 省略字段 | `basis:"unsupported"`；确实不适用用 `not_applicable` | 不适用 |
| `context.used_tokens` | 省略字段 | `quality:"unsupported"` | 原生报告 0 才可 0；没报告不能填 0 |
| `context.window_tokens` | 省略字段 | `quality:"unsupported"` | 窗口 0 无效，不能报 0 |
| `context.basis` | 省略字段 | `"unknown"` | 不适用 |
| `context.compaction_count` | 省略字段 | `null`（无 quality 字段） | 确实没有压缩过：`0` |
| `context.breakdown` | 整个省略 | `null` 清空；若块出现则缺的字段 `unsupported` | 某个部分确实为 0 才 `0` |
| `usage` | 整个省略 | 保留块：`coverage:"unsupported"` + 四个 `null/unsupported` | 只有 provider 报 0 才 0 |
| `usage` 四个 counter | 随 `usage` 省略；若块出现（永久部分缺失）用 `unknown` | `{value:null,quality:"unsupported"}` | 只有 provider 报 0 才 0 |
| `session_usage` | 整个省略 | 保留块：`coverage:"unsupported"` + 四个 `null/unsupported` | 只有原生报 0 才 0 |
| `turn` | 整个省略（没有完成的 turn，或时长暂不可信） | 不适用 | `duration_ms:0` 只在原生真报 0 时；否则不要发 `turn` |
| `turn.outcome` | 随 `turn` 省略 | `"unknown"`（`turn` 出现时） | 不适用 |
| `performance` | 整个省略 | `null` 清空；若块出现则缺的字段 `unsupported` | 原生明确 0（例如还没有 turn/step）才 0 |
| `performance` 各字段 | 随块省略；若块出现（永久部分缺失）用 `unknown` | `{value:null,quality:"unsupported"}` | 原生明确 0 才 0 |
| `tools` | 整个省略（无法观察工具） | `null` 清空 | 可观察且本轮没有工具：计数 0、`active:null`、`last:null` |
| `tools.calls/failed/total_ms` | 随块省略；若块出现（永久部分缺失）用 `unknown` | `{value:null,quality:"unsupported"}` | 可观察且没有工具：`0` |
| `tools.active` | 无法可靠观察 → 省略整块；分类不可信用 `kind:"unknown"` | 不适用 | 没有活动工具：`null` |
| `tools.last` | 无法可靠观察 → 省略整块；分类/状态不可信用 `unknown` | 不适用 | 本轮没有工具：`null` |
| `usage.reasoning_output_tokens` | 随 `usage` 省略；若块出现（永久缺失）用 `unknown` | `{value:null,quality:"unsupported"}` | 只有原生报 0 才 0 |
| effective model/reasoning | 省略字段 | `basis:"unknown"` / `configured` | 不适用 |
| Phase 3 `subagents` | 整个省略 | `null` 清空 | 可观察且没有子 Agent：`active:0,total:0` |
| Phase 3 `retries/approvals/jobs/plan` | 整个省略 | `null` 清空 | 可观察且没有：对应计数 0 |
| Phase 3 `permissions/session` | 整个省略 | `null` 清空 | 不适用（枚举/时间没有 0 缺省） |
| Phase 3 `message_usage/cost` | 省略 | `null` 清空 | 不适用；cost 没有来源就绝不 0 |

以下是结构片段/伪代码，用于说明 patch 合并；不是可直接发送的 JSON 请求。正式机读样例须在契约定稿时补齐并验证。

```json
// 临时读不到 cache：省略 session_usage / usage，Hub 保留上一次的值
{
  "model": { ... },
  "reasoning": { ... },
  "context": { ... },
  "tools": { ... },
  "observed_at": "2026-10-24T12:00:00.000Z"
}

// 永久不支持 usage：块出现，明确写 unsupported，UI 说“不提供”
"usage": {
  "coverage": "unsupported",
  "input_tokens": { "value": null, "quality": "unsupported", "source": null },
  "output_tokens": { "value": null, "quality": "unsupported", "source": null },
  "cached_input_tokens": { "value": null, "quality": "unsupported", "source": null },
  "reasoning_output_tokens": { "value": null, "quality": "unsupported", "source": null }
}

// 永久只提供部分 counter：coverage self，缺的 counter 用 unknown
"usage": {
  "coverage": "self",
  "input_tokens": { "value": 1234, "quality": "reported", "source": "native.usage" },
  "output_tokens": { "value": null, "quality": "unknown", "source": null },
  "cached_input_tokens": { "value": 900, "quality": "reported", "source": "native.usage" },
  "reasoning_output_tokens": { "value": null, "quality": "unknown", "source": null }
}

// 可观察且本轮没有工具：0 是真实值
"tools": {
  "calls": { "value": 0, "quality": "reported", "source": "acp.tool_call" },
  "failed": { "value": 0, "quality": "reported", "source": "acp.tool_call" },
  "total_ms": { "value": 0, "quality": "reported", "source": "acp.tool_call" },
  "active": null,
  "last": null
}
```

作用域重置是发布 patch 的必要条件：同 route 新建原生 session 必须清除旧 session_usage/performance/context 及轮次数据；resume 同一 session 才可保留。新 turn 不得把旧 usage/turn/tools 标成本轮：保留的旧轮指标只能显示“上轮/上次已知”，工具实时状态必须撤掉。实施前须定稿不透明会话代次、轮次关联或等价 reset 机制（不得直接暴露原生 sessionId/路径）；新会话必须能在没有任何新指标时单独表达 reset。接收端重启、换端及租约接管同样要验证重置，不能靠观测时间猜。该机制未定稿前不开放 patch 开关。

## 5. 能力协商与兼容

### 5.1 meta 开关

Hub 在 `GET /api/v1/meta` 的 `entries` 里声明；接收端只在开关为 true 时发送对应块。建议按版本分组的布尔开关：

| 开关 | 覆盖 |
| --- | --- |
| `receiver_runtime` | 已发布基线，所有 runtime 上报均需为 true；仍是整份覆盖 |
| `receiver_runtime_patch` | 拟新增：4.4 的部分更新、清空、独立排序水位与作用域重置；不得由其他开关推断 |
| `receiver_session_usage` | Phase 1 的 `session_usage` |
| `receiver_runtime_v2` | Phase 2 新字段 context.breakdown、turn.outcome、performance、tools；不重复门控现有字段 |
| `receiver_runtime_v3` | Phase 3 的 `subagents` / `routes` / `retries` / `approvals` / `jobs` / `plan` / `permissions` / `session` |

- 所有新开关都以 receiver_runtime=true 为前提，并独立判断；不要假设 v2/session_usage 自动包含 patch。effective model/reasoning、reasoning_output_tokens、compaction_count 已在现行 DTO/Schema 中，不需要 v2；它们只是接收端采集计划的 Phase 2。
- meta 仅声明 Hub 能力，不能改变所有接收端的报告语义。必须先定稿发送方显式选择 patch 的可识别机制；旧接收端不选择时继续覆盖写。该选择机制与 scope reset 一起列为开放 patch 的前置条件，不能只看全局 meta 自动切换。
- 接收端可以只实现 v2 的一部分：v2 为 true 时，发它有数据的块即可；所有块 optional。
- 以后在 v2 内新增字段会破坏“旧 Hub 严格 JSON 拒绝未知字段”的兼容性，所以新增字段要么放 v3，要么加新开关；不要静默扩 v2。

### 5.2 兼容规则

- 旧接收端：不发新块，Hub 行为不变。
- 旧 Hub：接收端看不到新开关，不发新块；不能“先发再说”，否则旧 Hub 422。
- 新 Hub + 新接收端：按开关逐块发；Hub 只保存、投影、展示。
- 业务 contract_version 可保持 1.0，但 patch 是显式协商的语义变化，不能声称原语义不变。旧 Hub 不认识新字段或 patch 时回到现行整份快照，不能只省略 usage/session_usage 并假定保留；新接收端在协商后才启用新行为。
- 不接受“同一字段在不同版本语义漂移”；需要改语义时开新字段或新开关。

## 6. 校验规则

Hub 对每个块做**可选、严格、可回退**的校验：

- 未知块/字段：按现有严格 JSON 拒绝（422），`details.field` 指到具体路径；接收端不应发送未协商的字段。
- MeasuredValue 按 3.1 的五种 counter quality 校验，reported/estimated 必须有值且 source 非空，其余三种必须 value=null；窗口额外支持 configured。模型/思考使用各自 basis 枚举，不能改成 quality。
- 子集：两值均已知时校验 cached_input_tokens ≤ input_tokens、reasoning_output_tokens ≤ output_tokens；session_usage 同样适用。
- 时间：`ended_at ≥ started_at`；`duration_ms ≥ 0`；`observed_at` 允许的最大时钟偏差沿用 §15.1。
- `context.breakdown`：三项各自合法；不强制相加等于 `used_tokens`；不因为不相等而拒绝。
- performance 各字段独立校验，允许真实零值和部分可得；分母为 0/未知或样本不匹配时不计算平均 TTFT/tok/s，不拒绝合法原始计数。ttft_steps=0 不得搭配正的 ttft_ms；不强制 llm_ms + tool_ms = turn.duration_ms。
- tools 的 kind/status/时间合法；仅在两计数都已知时校验 calls ≥ failed；active.since 不得晚于当前观测时间，last 为最近终态，不得 status=running。
- `turn.outcome`：枚举；`unknown` 允许；不带上游错误正文。
- 缺失值：临时读不到就省略块/字段，Hub 保留旧值；永久不支持时，有 coverage 的块用 `coverage:"unsupported"`，没有 coverage 的块发显式 `null` 清空（部分永久缺失的字段用 `unsupported`）。禁止为了填充报 0 或估算。
- patch 校验顺序：认证、租约、seq 与能力 → 合并单元结构 → 输入时间水位 → 作用域 reset/合并 → 完整快照跨字段校验 → 原子保存；失败不提交部分指标。展示时间与水位分开，具体边界见 4.4；未协商仍整份覆盖。
- `usage` / `session_usage` 的 `coverage:"unsupported"` 必须四个 counter 全 `value:null, quality:"unsupported"`；`coverage:"self"` 时允许部分 counter `unknown`。
- 合并写：每条 route 只存合并后的最新一份；不保留历史；路由移除 / 换端 / 撤销时清除。

## 7. 显示约定

- 分区：**这一轮**（`usage`、`turn`、`tools`）、**本次会话**（`session_usage`）、**会话统计**（`performance`）、**上下文**（`context` + `breakdown` + `compaction_count`）。
- 质量文案：`reported` 直接显示；`estimated` 加“约”；`configured` 写“配置为”；`unknown` 写“未提供”；`unsupported` 写“不提供”；`not_applicable` 写“不适用”。
- 未知不显示 0；不把 `unknown` 和 `unsupported` 混成一句“不提供”。
- 块缺失：有旧值就显示“上次已知/上次更新”，没有旧值才“未提供”；`unsupported` = “不提供”；`0` 只在确实观测到 0 时显示。UI 不能把保留的旧值说成本次新观测，也不能为了填满画 0。
- 保留的块不能当实时状态：`tools.active` 不能显示成“正在运行”，`turn` 不能显示成正在进行的一轮；需要实时状态时等新报告。
- 总量：输入 + 输出；缓存读取是输入的子集，不能再加；缓存命中 = 缓存读取 / 输入，1 位小数，部分命中不能四舍五入成 100%。
- 工具：显示粗分类（“命令 / 读文件 / 搜索 / 网络 / Hub / 委派 / 其他”）；`unknown` 显示“未知工具”；不显示原始工具名、参数、命令、结果。
- 性能：累计耗时标“LLM 累计 / 工具累计”；首字标“平均首字延迟”，按 ttft_ms/ttft_steps 算；解码按相同样本的 decode_tokens/decode_ms 算。零/未知分母不显示派生值，缺项不补 0。
- 上下文构成：用条形/标签显示 system / tools / messages；标“估计”，不暗示账单。
- 可访问性：所有数值都有文字标签，不只靠颜色/图形；实时更新节流，减少动态效果时不播放动画；读屏只在关键值变化时播报。
- 所有运行信息都标“接收端自述，不计入委托用量合计”。

## 8. 隐私与安全

**允许上报**：Token/计数/耗时/上下文占用与构成、模型与思考级别（configured/effective）、工具粗分类/状态/耗时、会话统计、子 Agent 数量与聚合、重试/审批/后台任务计数、计划/待办计数、权限模式。

**禁止上报**：

- 用户/系统消息、Prompt、assistant 正文、思考/推理文本（思考只走 `receivers.thoughts` 的开关通道）。
- 工具参数、命令文本、工具结果、文件路径、工作目录、子 Agent 输出、压缩摘要正文、会话标题。
- 计划/待办/目标文字、审批理由正文、后台任务命令/输出。
- Token 明文、API Key、接收端凭证、原始 ACP 帧、完整 session log、原生错误正文。
- 费用：没有原生计价或用户明确价格来源时不做数值；更不能用公开价格假装 reported。

其他：

- 运行指标可见范围沿用 §15.1：管理员与上报本端完整可见，其他 Connector 不可见。思考文本仍仅桌面可见，不随指标经 HTTP/MCP 返回给任何 Harness。
- 接收端读原生本地缓存/日志时，只按 key 取聚合字段，不序列化、不写日志、不进状态文件、不进测试快照。
- 错误信息不回显原生内容；测试用固定假数值/假文本。

## 9. 接收端映射

### 9.1 DSH（dsh-acp）

Phase 2 来源与映射：

| 块 | DSH 来源 | 映射 | 风险 |
| --- | --- | --- | --- |
| `context.breakdown` | `session_projcache` 的 `contextBreakdown` | 三项 `estimated`；`source = dsh.session_projcache.contextBreakdown` | 内部缓存；版本校验 |
| `context.compaction_count` | session log `compaction/*` | 计数；未知 `null` | 需要拆分多帧 zstd 日志；实测一轮没有 compaction 事件，暂不解析 |
| `turn.outcome` | ACP `stopReason`（已实现，粗粒度）；日志 `turn/end.reason` 更细 | 映射到枚举；细节不知道就 `unknown` | 已用 ACP；日志更细但未解析 |
| `performance` | `sessionStats` 投影（需接收端 profile 挂载）；或 session log 重算 | turns/steps/llm/tool/ttft/decode | **实测接收端 `acp` profile 不产出该行**；未挂载、未实现 |
| `tools` | ACP `tool_call` / `tool_call_update` + 接收端时间 | 名称映射到粗分类；耗时 `estimated` | 不碰参数/结果 |
| effective model / reasoning | 投影 `modelSelection.lastUsed`（`provider` / `model` / `reasoningEffort`）或 session log | `basis=effective` | **实测接收端 `acp` profile 不产出 `modelSelection`**；日志只有 `request/context` 的 provider/model、没有 effort；未实现 |
| reasoning tokens | session log `assistant/message.data.usage` | 填 `usage.reasoning_output_tokens` | **实测该版本 usage 只有 input/output/cacheRead/cacheWrite/totalTokens**，没有 reasoning → 只能 `unknown` |
| `session_usage` | `session_projcache.tokenUsage.totals` | Phase 1 | 内部缓存；`turn/end` 写 |

**实测（2026-10-25，一轮真实 DSH 对话）**：Hub 收到 `session_usage` 760,273 / 11,665 / 716,672、本轮 `usage` 72,467 / 404 / 71,680（缓存 71,680）、`context` 36,440 / 1,000,000（`reported` / `exact_window`）、`context.breakdown` 687 / 9,012 / 17,294（`estimated`）、`turn.outcome = completed`（2,924 ms）、`tools` 1 次 / 0 失败 / 31 ms（`estimated`，粗分类 `other`），全部通过校验并投影到桌面。接收端 DSH home（`<receiver-home>/profiles/acp`）由 `@deepseek-ai/dsh-base` + `@deepseek-ai/dsh-acp-app` 组成，projcache 里**没有** `sessionStats` / `modelSelection` 行（用户自己的 `web` profile 才有）；会话日志是多帧 zstd（实测 118 帧，可按帧拆分），事件里有 `turn/start`、`turn/end`、`step/start`、`step/end`、`assistant/message`（usage 四个 bucket + total）、`tool/call`、`tool/result`、`request/context`（provider/model），但**没有** compaction 事件，也没有 reasoning 字段。因此 `performance` / `compaction_count` / effective model / reasoning tokens 在 DSH 0.2.1-rc.2 的接收端 profile 下没有可靠来源：不实现、不伪造；要拿到 `performance` 需给接收端 profile 挂 `@deepseek-ai/dsh-session-stats`（本次未安装）。

Phase 3 来源：`subagent/*` + 子会话 cache；`llm/retry*`；`approval/*`；`job/*`；`plan` / `todos` / `goal` 投影；`permissions` 投影；`identity.createdAt`；`turnBoundary`；per-message usage 需要新的消息级存储。

通用约束：缓存/日志都是 DSH 内部格式，版本不符、文件缺失、坏 JSON 时省略对应块（保留旧值）；只有原生明确没有该能力时才 `unsupported` / 对没有 coverage 的块显式 `null`，不让整份报告 422；只按 key 取数值，不读正文/思考。

上述块级省略/清空仅适用于已显式选择且协商的 patch；未协商时回退完整快照或省略整个 runtime。DSH 输入映射为 uncachedInputTokens + cacheReadTokens + cacheWriteTokens，缓存读取为 cacheReadTokens；基线与结束快照必须同会话且轮边界有效，求和/差值检查安全整数；确认边界后 totals 相等可是真实零。

### 9.2 Codex（codex-app-server）

- 已有 `thread_token_usage` 类数据可映射 Token；工具事件可映射 `tools`；本轮结束原因可映射 `turn.outcome`。
- 没有的原生指标就不发；不要为了填满 schema 而估算。
- Codex 侧具体映射在接收端仓库的 Codex 任务里定，Hub 不写厂商分支。

### 9.3 其他接收端

- 任何接收端都可以实现 v2 / v3 的子集；Hub 只按开关和字段校验。
- 原生字段多、但不能低风险映射时，宁可不报；不要为了“全”而把正文/路径带出来。

## 10. 测试与验收

实施时必须覆盖：

- **接收端单测**：每个块的映射、缺失/部分/坏数据、版本不符、`unknown` 不填 0、`estimated` 与 `reported` 的区分；合成 fixture，不读真实用户数据。
- **Hub 服务端测试**：可选块、严格未知字段、`MeasuredValue` 规则、子集、时间、`tools` 枚举、`turn.outcome`、部分更新合并、旧接收端不带块、旧 Hub 开关门控。
- **契约样例**：至少一份完整 `runtime` 样例、一份只有 Phase 1 的样例、一份“原生不给”的 unsupported 样例；如果加 JSON Schema，样例必须通过 Schema。
- **客户端**：分区显示、质量文案、缓存命中舍入、未知不显示 0、工具粗分类、性能缺项、无内容泄露；截图存任务附件。
- **跨接收端**：至少 DSH + 一个其他接收端（Codex 或合成接收端）映射同一套块；缺块不报错。
- **隐私**：grep 日志 / 状态 / 测试快照，确认正文、参数、路径、Token、Key 不出现。
- **联调**：隔离 Hub + 真实接收端；`session_usage` / `context` / `tools` / `performance` 与原生界面一致；旧 Hub / 旧接收端行为不变。

## 11. 分阶段落地

1. **Phase 1（Hub 侧已实施；接收端采集中）**：`session_usage`（会话累计）+ 现有 `usage` 差值 + 缓存命中 + 精确上下文；meta `receiver_session_usage`。Hub 的契约、服务端校验/存储/投影与客户端“本次会话”卡片已落地（见 `acp-participation.md` §15.1）；DSH 接收端读取 `session_projcache` 的映射由接收端仓库任务实施，联调前不代表已显示真实数据。
2. **Phase 2（Hub 与 DSH 首批已实施并经过真实一轮验证）**：`context.breakdown` / `turn.outcome` / `tools` 的 Hub 契约、服务端、客户端与 DSH 上报都已落地；`compaction_count` / `performance` / effective model & reasoning / reasoning tokens 在 DSH 0.2.1-rc.2 的接收端 profile 下没有来源（见 9.1 实测），暂不实现、不伪造；挂 `@deepseek-ai/dsh-session-stats` 后才可能补 `performance`。meta `receiver_runtime_v2`。
3. **Phase 3（只登记）**：`subagents` / `routes` / `retries` / `approvals` / `jobs` / `plan` / `permissions` / `session` / `message_usage` / `cost`；meta `receiver_runtime_v3`；按需再开任务和实施。

顺序：Hub 契约 + 服务端 + 客户端先接受/存储/展示（旧接收端行为不变），接收端再按开关发；最后联调。不要先让接收端发、再补 Hub。

版本：业务 contract_version 保持 1.0；新增字段和 patch 语义分别用 meta 协商。patch 必须先定稿作用域重置与新鲜度投影，不得静默改变现行覆盖行为。

## 12. 待定问题

1. 开关粒度：**已定（2026-10-24）：按版本组**，`receiver_runtime_v2` / `v3` 各一个布尔；组内新增字段要么升 v3，要么加新开关，不静默扩 v2。
2. 块缺失保留旧值的需求已定；patch 需独立开关和发送方显式选择机制，按 4.4 的合并单元执行。作用域 reset/轮次关联的具体 wire 格式及限制、逐合并单元时间存储与桌面“上次已知”的投影须先定稿，未完成不开放 patch。
3. 工具分类枚举：**已定（2026-10-24）：固定九个**（`shell` / `file_read` / `file_write` / `search` / `network` / `hub` / `delegate` / `other` / `unknown`），**不开放**自定义 `other:<tag>`（会泄露意图与供应商细节）。
4. 会话累计是否包含子 Agent：本文建议主会话只算主会话，子 Agent 单独聚合，避免双计；UI 要分开写。
5. per-message usage 放在 `MessageView` 还是新命令 `receivers.turn_usage`；需要消息级存储，Phase 3。
6. `cost` 是否永远不做，还是只在用户提供价格表时做 estimated。
7. `performance` 每个字段：**已定（2026-10-24）：都用 `MeasuredValue`**，便于部分未知、不把缺失当 0。
8. 机读 JSON Schema：**暂缓（2026-10-24）**；`context.breakdown` / `turn.outcome` / `tools` 由服务层按本节规则校验，C# DTO 是唯一结构来源。以后要加 schema 时样例与 DTO 必须同步。

## 13. 进度 / 交接

- 2026-10-24 起草（分支 `receiver-runtime-metrics`，worktree `.worktrees/receiver-runtime-metrics`）。只写约定与调研，不改代码、不改现有契约。
- 2026-10-24 用户补充：临时读不到指标时要保留旧值。4.4 已改为部分更新——缺块/缺字段保留旧值，显式 `null` 清空，永久不支持才 `unsupported` / `null`；`observed_at` 在保留旧值时沿用旧快照时间。
- 下一步：用户/契约负责人确认第 12 节其余待定问题后，先做 Phase 1，再按第 11 节排 Phase 2；Phase 3 等需要时再开。
- 2026-10-24 审查修订 v0.2：patch 独立门控、合并边界、防乱序水位、会话/轮次重置前置条件、既有字段门控、性能平均值/真实零、上下文样例和可见范围。只修文档，未发布新能力。
- 追加未来验收：未协商 patch 的旧 Hub；context 单项缺失/null/非法组合；A@12:00 + B@12:10 后拒 B@12:05；新 session/reset 与 resume；新 turn 不沿用旧工具；丢帧计数未知；真实零耗时与平均 TTFT/吞吐分母为零。
- 2026-10-24 实施 Phase 1 的 Hub 一侧：`ReceiverRuntime.session_usage`、meta `receiver_session_usage`、服务端校验（coverage self/unsupported、四个计数、cached ≤ input、reasoning ≤ output、子集与字段路径）、沿用 `runtime_json` 覆盖写与 `MemberView.receiver.runtime` 投影、客户端“Token（本次会话）”卡与缓存命中。接收端采集由接收端仓库另一个任务实施，本次未做真机联调。Phase 2 与 patch 语义仍未定稿、未实施。
- 2026-10-24 Phase 2 第一批完成（§12 第 1/3/7 条已定，第 8 条暂缓）：Hub 契约新增 `context.breakdown` / `turn.outcome` / `tools`，meta `receiver_runtime_v2`，服务端校验（counter 规则、枚举、`calls ≥ failed`、`active.since ≤ observed_at`、`last.duration_ms ≥ 0`）与客户端展示；DSH 端从 projcache `contextBreakdown` + ACP `tool_call` 事件 + `stopReason` 上报。`performance` / `compaction_count` / effective model / reasoning tokens 等日志解析项未做。
- 2026-10-25 真实一轮验证：DSH 接收端上报 `session_usage` / `context.breakdown` / `turn.outcome` / `tools`，Hub 接受并投影（数值见 9.1 实测段）。同时确认 `performance` / `compaction_count` / effective model / reasoning tokens 在该版本接收端 profile 下不可得，按“缺席 / unknown”处理，不安装额外插件。
