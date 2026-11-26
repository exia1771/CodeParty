# 接收端聊天费用估算 RC2

2026-10-31补充：用户新增“挂在好友上直到删除前的全部费用”。跨会话/接收端终身累计使用独立[好友累计费用契约](friend-lifetime-costs.md)，不从这里的最新runtime快照推算增量；本轮/会话scope仍各自独立，不与终身总额相加。

- 日期：2026-10-31
- 状态：实施中；用户已确认价格规则
- 调用方：Receiver 经 `receivers.report` 写入，桌面经既有成员查询读取。

## 配置和计算

Receiver 按不透明模型 ID 配置每百万 Token 的普通输入、输出、缓存读取、缓存写入单价及三位大写币种。不内置价格，不换汇。空单价未知，显式 `0` 才表示免费。单价用非负十进制字符串，最多18位整数、6位小数，无指数。规范化单模型配置的 SHA-256 是价格版本；改价空闲重启后应用。

输入已包含缓存读取和写入，普通输入为 `input - cache_read - cache_write`；三项不得重复收费。推理输出已包含于输出，不另收费。只有经原生来源核实的计数才参与估算；缺计数或价格的部分保持未知。已知部分可展示为部分估算，不把部分估算当完整账单。

每次原生回合按当时实际模型及价格快照计算，历史不随改价或切模型重算。接收端持久化累计及去重信息，重启/报告重放不重复累计。恢复时不能证明的历史、失败回合和采样缺口降低完整度，不追溯用现价填历史。新原生会话/工作区代次使用新累计，保留 Hub 聊天历史。最近一轮和会话累计不可相加。

## 可选扩展与兼容

只有 `meta.entries.receiver_cost_estimates=true` 才发送：

- `runtime.cost_estimates`，包含可选 `latest_turn`、`session`；至少一个非空。
- `runtime.usage.cache_write_input_tokens` / `session_usage.cache_write_input_tokens`，可选 CounterValue。已有四个必填计数不变。缺席不意味着零；读取与写入都是互斥输入子集，已知时两者之和不超过输入。

旧接收端可完全省略；旧 Hub 不发布 gate 时新 Receiver 移除这两类字段。展示数据继续只归属当前路由和原有可见性，不进 `usage_groups`、委托账本或预算控制，不新增 HTTP/MCP 入口和数据库表。

每个 Estimate 的结构：

```json
{
  "amounts": [{"currency": "USD", "amount": "0.123456789012"}],
  "quality": "estimated",
  "completeness": "partial",
  "source": "receiver.configured_prices",
  "model_id": "example-model",
  "pricing_version": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
}
```

`amounts`最多32项、币种唯一；金额是非负十进制字符串，最多18位整数、12位小数，无指数。金额不是实际支付金额。`quality`仅 `estimated` / `unknown`；`completeness`仅 `complete` / `partial` / `unknown`。空 amounts 必须同时为 unknown/unknown；非空必须 estimated，完整度 complete 或 partial。显式已知零可以 estimated/complete。

`source`固定 `receiver.configured_prices`，不能含路径/消息/凭证。可选 `model_id`（非空、至多512字符、无控制符）与 `pricing_version`（64位小写十六进制）一起提供，用于最近一轮价格来源；跨模型/价格版本的会话累计省略这两项。未知模型/价格时不能伪造来源。

## 错误和验证

结构、金额、币种、重复项、质量组合、来源、计数子集非法返回既有 422 `VALIDATION_ERROR`，错误仅描述字段规则、不回显输入。认证/路由/代次/幂等沿用 `receivers.report`。较旧 observed_at 的完整runtime仍丢弃，缺runtime沿用旧快照，估算不会绕过已有围栏。

验收覆盖缓存拆分、免费与未知、部分计数、多模型/多币种/改价、重复报告和重启、新会话隔离、旧Hub gate、真实SQLite投影和可见性，以及原生WPF未知/部分/过期显示。没有真实模型联合验证不得称为账单精确或完整原生验收。
