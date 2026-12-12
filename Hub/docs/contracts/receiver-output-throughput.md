# 接收端输出吞吐样本（OT-C1，2026-11-09）

- 日期：2026-11-09
- 状态：定稿。2026-12-13 补充工作中的快照上报、降级顺序和五端映射，沿用原有字段与能力开关。
- 关系：扩展 `acp-participation.md` §15.1 的 `receivers.report.runtime`；不启用 `receiver-runtime-metrics.md` §4.2 C 的草案 `performance` 块，也不启用 `receiver_runtime_patch`。现行 runtime 仍是整份覆盖写。
- 项目：Code Party（契约 / 服务端 / 客户端）+ 各接收端

## 1. 目标与边界

让桌面显示 Harness 的输出吞吐，并明确它是整轮平均、本轮采样平均、API 平均还是纯解码速度。接收端上报**同一样本**的输出 token 数与耗时；Hub 只校验、存储和投影，客户端派生 `tokens/s`。

- 只做展示：不产生 Task / Run / inbox 对象，不进入 `usage_groups`、token 或费用账本。
- 不接收 Prompt、消息、思考、工具参数、文件路径、凭证或原生会话路径；`sample_id` 只是不透明关联标识。
- 不用字符数、chunk 数、推理摘要长度、工具耗时相减或整轮耗时减工具耗时伪造生成速度。
- 不用 `duration_api_ms - ttft_ms` 当作解码耗时；多请求、重试、首字定义和样本范围都可能不一致。
- 没有可靠来源时省略块或明确 `unknown` / `unsupported`，不能用 0 代替。

## 2. 样本块

`meta.entries.receiver_runtime` 与 `meta.entries.receiver_output_throughput` 均为 `true` 时，`receivers.report` 的 `runtime` 可带一个 `output_throughput`。未协商的字段在旧 Hub 上可能触发 422。

`turn_elapsed` 另需 `meta.entries.receiver_output_throughput_checkpoints = true`。该开关与单次调用开关相互独立。

`scope = call`（单次模型调用）另需 `meta.entries.receiver_output_throughput_call = true`，且同时满足基础开关。该范围只接受 `timing_basis = decode`；旧 Hub 不认识该范围，Receiver 未看到开关时继续只发 `turn` / `session`。

以下仅摘录报告中的阶段样本。桌面由同一快照算出约 30 tok/s。发送时还需按 [ACP §15.1](acp-participation.md#151-receiversreport-的-runtime) 组装其余字段。

```json
{
  "runtime": {
    "turn": null,
    "output_throughput": {
      "sample_id": "progress-7f3c2a",
      "timing_basis": "turn_elapsed",
      "scope": "turn",
      "token_basis": "model_output_total",
      "output_tokens": { "value": 120, "quality": "reported", "source": "codex.thread_token_usage.total_delta" },
      "elapsed_ms": { "value": 4000, "quality": "estimated", "source": "receiver.turn_elapsed" }
    },
    "observed_at": "2026-12-13T01:00:04.000Z"
  }
}
```

| 字段 | 规则 |
| --- | --- |
| `sample_id` | 必填，1–64 字符，只允许 `A-Z a-z 0-9 . _ : -`，首字符为字母或数字。只用于证明 token 与耗时属于同一样本；不得含原生路径、Prompt、消息正文、思考或凭证。同一完成的样本重复上报时保持不变。 |
| `timing_basis` | 必填，`turn_wall` / `turn_elapsed` / `api_elapsed` / `decode`。 |
| `scope` | 必填，`turn` / `session` / `call`。统计范围，不能把会话累计标成这一轮，也不能把单次模型调用标成整轮。`call` 只允许 `decode`，需另开能力开关。 |
| `token_basis` | 必填，`visible_output` / `output_with_reasoning` / `main_loop_output` / `model_output_total` / `unknown`。 |
| `output_tokens` | 必填 `CounterValue`；数值为非负安全整数。有数值时 `token_basis` 不能是 `unknown`。 |
| `elapsed_ms` | 必填 `CounterValue`；有数值时必须为正整数。 |

### 2.1 计时口径

| `timing_basis` | 计算依据 | 显示含义 |
| --- | --- | --- |
| `turn_wall` | 同一完整轮次的输出 token 数 / 整轮墙钟耗时 | 整轮平均输出率，可能含工具、审批、网络等待与接收端结算；不是纯生成速度。只允许 `scope = turn`。 |
| `turn_elapsed` | 本轮截至最近可信用量快照的累计输出 / 从轮次开始到收到该快照的耗时 | 仅 `scope = turn`，需阶段开关。按接收时间估算时标 `estimated`，可能含工具、审批与网络等待。 |
| `api_elapsed` | 同一批模型请求的输出 token 数 / 对应 API 耗时 | API 平均输出率；可能含首字等待、重试与请求开销，不得声称排除了它们。Claude 不发布该口径：`duration_api_ms` 与 `result.usage` 对重试、子 Agent、累计历史的同范围证据不足；Receiver 保留字段采集待核验。 |
| `decode` | 同一次模型调用的输出 token 数 / 对应解码耗时；`scope = call` 表示单次调用，`scope = turn` 表示本轮累计 | 纯生成速度；必须有可靠原生计时或已核实的完整采集。`elapsed_ms.quality` 必须是 `reported`，估算值不能声明 `decode`。单次调用的增量不能标成 `scope = turn`。 |

### 2.2 Token 口径

| `token_basis` | 含义 |
| --- | --- |
| `visible_output` | 可见回复文本的输出 token，不含推理与工具调用生成。 |
| `output_with_reasoning` | 输出 token 含推理，不含工具调用生成。 |
| `main_loop_output` | 主 Agent 循环的输出 token，通常含推理，不含子 Agent 与辅助调用。 |
| `model_output_total` | 原生端报告的全部模型输出 token，可能含推理、工具调用生成或子 Agent；以原生端的定义为准。 |
| `unknown` | 无法确定口径；不得同时给出 `output_tokens.value`。 |

不同 `token_basis` 或不同 `scope` 的样本不能拼成一个吞吐值。接收端应选择自己能证明的**同一样本**口径，不能把主循环 token 与含子 Agent 的耗时混在一起却声称纯生成。

### 2.3 计算与显示

- `tokens_per_second = output_tokens.value * 1000 / elapsed_ms.value`，只在分子存在、分母为正、`scope` 与 `token_basis` 可用时由客户端计算。
- 派生浮点速度不落库，不作为 `reported` 原始值，不进入 token / 费用账本。
- 真实 0 输出 token 且正分母显示 0 tok/s；0 分母不显示速度。`unknown` / `unsupported` 与“未提供”分开显示。
- 只显示最近一个完成样本或已协商的阶段样本；不显示实时瞬时速度、时间序列或跨样本算术平均。阶段样本是本轮累计到采样点，彼此重叠，不能相加。需要会话汇总时只能对互不重叠且范围一致的样本使用总 token / 总耗时。

### 2.4 工作中的阶段样本

1. 收到可归属当前会话和轮次的新用量快照时即可上报，工具完成不是前提。分子取原生本轮累计输出、按主循环响应 ID 去重的本轮输出合计，或同一会话累计值减轮前基线。只有明确新建且没有历史的首轮才能从零估算。恢复会话缺历史时，仍可采用明确的本轮计数。
2. 用单调时钟记录轮次开始和快照到达时刻。分母截止快照到达，接收端估算的耗时标为 `estimated`。快照重放、工具完成、心跳或延迟上报沿用原来的 `sample_id`、计数和耗时。新采样点使用新 ID。缺可靠计数、归属不明、差值回退或耗时非正时不生成样本。
3. 当前调用有可信解码数据且已协商单次能力时，优先发 `decode / call`。否则有阶段能力和有效快照时发 `turn_elapsed / turn`。两者均不可用时省略速度块，仍可刷新上下文和用量。每次报告最多一个样本。
4. 工作时 `runtime.turn` 可为 null。轮次结束清除阶段和单次样本，当前五端有有效整轮计数与正耗时时改发 `turn_wall / turn`。阶段样本互相重叠，不能累加、结算或据此判断完成。

### 2.5 单次模型调用样本

- `scope = call` 表示一次模型调用（一个 step）的增量：分子是该次调用的输出 token 数，分母是同一调用从首 token 到消息完成的解码耗时；两者必须来自同一次调用，不能拿上一次的 token 配下一次的耗时。
- 只在每次模型调用结束后发布；下一次调用会替换它，整轮结束后仍由 `turn_wall` 完成样本替换。`runtime.turn` 在轮次进行中可为 null，不影响合法 `call` 样本。
- 单次调用样本彼此是不同调用，不能相加，也不能当成整轮平均或会话累计；客户端按“最近一次模型调用”显示。
- 没有可靠的原生首 token / 完成时间或输出 token 时，省略样本，不估算、不用命令耗时替代。

## 3. 质量与缺值

`output_tokens` 与 `elapsed_ms` 都是 `CounterValue`，各自带 `value` / `quality` / `source`：

- `reported` / `estimated` 时 `value` 必填，`source` 非空且不超过 200 字符；来源是稳定标识（例如 `codex.thread_token_usage.total_delta`、`claude.sdk.result.duration_api_ms`、`receiver.turn_wall`），不含路径、正文或凭证。
- `unknown` / `unsupported` / `not_applicable` 时 `value` 必须为 null；不能用 0。
- 临时读不到：省略整个 `output_throughput`（现行整份覆盖下会清掉旧块；这是现行行为，不引入 patch 保留）。
- 永久不支持：可发 `output_tokens` / `elapsed_ms` 的 `unsupported`，或省略块。界面显示“不提供”与“未提供”不同。
- 样本范围不匹配（例如 `turn_wall` 或 `turn_elapsed` + `scope = session`）、非法负数、溢出、非法质量或来源、`decode` 用估算耗时，均由服务端 422 拒绝。

## 4. 关联与生命周期

- 每条路由只存最新一份完整 runtime（`receiver_reports.runtime_json`，覆盖写）。新报告带 `output_throughput` 就替换旧样本；省略就按现行整份覆盖清掉。
- `observed_at` 早于已存值的 runtime 整块丢弃（报告其余部分照常接受）；重复、乱序、跨会话、跨代次、换端和重启不会把旧样本拼到当前轮。
- 切换会话或开始新一轮时清除旧样本。界面区分“本轮截至最近用量快照”“最近一次模型调用”和“最近完成的一轮”。
- 路由被移出、换端或撤销时随报告清除。

## 5. 兼容与能力

- `meta.entries.receiver_output_throughput` 是独立开关，不推断 `receiver_runtime_v2` 已包含此能力。
- `meta.entries.receiver_output_throughput_checkpoints` 是新增 `turn_elapsed` 的独立开关；仅基础开关启用的旧 Hub 不接收该枚举。阶段能力开关隐含基础吞吐能力，但 Receiver 仍核对两者。
- `meta.entries.receiver_output_throughput_call` 是新增 `scope = call` 的独立开关；仅基础开关启用的旧 Hub 不接收该范围。`call` 能力隐含基础吞吐能力，但 Receiver 仍核对两者。
- 新 Receiver 只在开关为 true 时发 `output_throughput`；旧 Hub 收到未声明字段仍按既有规则 422。
- 新 Hub 接受旧 Receiver 缺块的快照，界面显示“未提供”，行为与之前一致。
- 契约版本仍是 `contract_version = 1.0`；这是 receiver runtime 的可选块，不改变运行报告 Schema 的必填字段。

## 6. 五个接收端的实现对照（2026-12-13）

| Harness | 阶段与整轮的 `token_basis` | 工作中取数与结算区别 |
| --- | --- | --- |
| Codex app-server | `model_output_total` | `thread/tokenUsage/updated` 通知到达即刷新。用累计输出相对轮前基线的差值估速，确认全新首轮时可用首轮累计。 |
| Claude Code | `main_loop_output` | 工作中按本轮主线程 assistant 响应 ID 保留最新用量，排除子 Agent 和后台通知轮。结束时改用当前输入触发的各个去重 result 的 `usage.output_tokens` 之和，缺任一计数则省略整轮速度。 |
| DeepSeek Harness ACP | `main_loop_output` | 收到 `usage_update` 后读同一代投影缓存。只有 `ttftSteps` 前进一次且 `decodeTokens`、`decodeMs` 增量有效时才报单次解码。阶段与整轮用 `tokenUsage` 差值，完成轮需确认结算边界。 |
| MiniMax Code | `model_output_total` | 工作期间每 2 秒只读当前会话数据库。能配对单次输出和原生解码耗时时发 `decode / call / main_loop_output`，阶段与整轮另取会话输出差值。 |
| Antigravity | `model_output_total` | ACP 的本轮快照按最新值替换，最终用量不重复相加。历史累计未知时仍可用本轮计数，不能据此补出会话累计。 |

新适配器按自身证据选择口径。接入步骤和验收用例见 [Receiver 接入指南](../../../Receiver/docs/contracts/harness-inbox-and-runtime.md)。
