# 新 Harness 接入指南 · 收件箱与运行指标

适用 Code Party Receiver 的 Node.js 适配器。Hub 的线上字段以 [ACP §9、§15](../../../Hub/docs/contracts/acp-participation.md) 和[输出吞吐契约](../../../Hub/docs/contracts/receiver-output-throughput.md)为准。下文的驼峰字段和错误码用于 Receiver 内部，不能照搬进 HTTP 载荷。

## 1. 接入边界

| 负责方 | 工作内容 |
| --- | --- |
| [公共连接器](../../common/connector.mjs) | 发现能力、维护租约、收件、持久化、去重、分支分派、ACK 和运行报告。新适配器复用这些流程。 |
| Harness 描述符与原生 runtime | 打开或恢复原生会话，提交输入，确认原生回合及插入消息的归属，提取可验证的计数与计时。 |
| 每条路由的 insights | 保存本轮基线、当前上下文和最近样本，根据协商结果生成完整的 `runtime`。参考 [RouteInsights](../../codex-app-server/src/insights.mjs)。 |
| Hub 桌面 | 由同范围的分子和分母计算缓存命中率和 tok/s。 |

**轮询收件箱、读取本地计数和刷新报告都不需要调用 LLM。** 实际投递新消息、插入追问或触发[追问提醒](../../common/README.md)可能使模型继续工作。不要为查询指标发送额外提示词。

## 2. 接收和确认

1. 在有效租约下按项目收取。公共连接器在 `receiver_workspaces` 和 `receiver_workspace_events` 开启时复用[工作区 SSE](../../../Hub/docs/contracts/receiver-workspaces.md)，请求参数 `inbox_wake=true`。它是查询参数，接入方无需新增同名的 meta 能力。事件只提示项目有更新，同项目多个分支共享拉取。保留默认 2 秒轮询以覆盖漏提示和旧 Hub。
2. `pullInboxNow` 按 `event_id` 去重，保存对象 ID 和必要的路由信息。消息正文投递前按 ID 读取。保留 `branch_id`、卡片归属、重试关联和 `history_after_event_seq` 边界。首次同步只跳过服务端已确认的历史事件。后续按本地处理记录判断。不得把另一分支或旧工作区的输入交给当前会话。
3. 分清下一页位置、持久游标和原生收件回执。假设持久游标为 40，分支 A 的事件 41 正在执行，分支 B 的 42 已完成，即使已经翻到 42 也只能确认到 40。41 终态落盘后才可发 `inbox.ack` 到 42。ACK 失败只重试确认，不能重新提交已完成的原生请求。

### 忙时插入

没有原生插入能力时保留普通排队。支持插入时实现 `steerTarget(threadId)` 与 `steer(threadId, expectedTurnId, text, options)`。公共层在 `turn_steering` 开启、消息带 `steer_active_turn` 且路由可用时尝试插入。原生端仍要在提交前核对目标回合。处理附件前核实本端支持的类型，不能静默丢弃附件。

| 原生证据 | 适配器返回 | 公共层处置 |
| --- | --- | --- |
| 原生确认本条输入 | `true` | 记录 `completed`，在仍有效的路由报告 `steered_input`。回执只表示已收件。 |
| 明确未接收或不支持 | `false` | 保留普通排队，不再向本回合重复插入。 |
| 明确未接收且仍在打开目标回合 | 抛出 `STEER_NOT_READY` | 保留原事件，稍后在同一回合重试。 |
| 提交后断线或超时，按事件 ID 核实后仍无法确认 | 抛出 `STEER_UNCONFIRMED` | 记录 `unknown`，不发成功回执，不再自动投递。 |

默认串行。只有原生端能按每个事件独立确认时才考虑 `concurrentSteering`。审批授权不能跨输入继承。原生回执、项目 ACK 和公开答复分别验证，公开答复按动作输出确认。

### 五端如何判断原生收件

| 适配器 | 可参考的确认依据 |
| --- | --- |
| [Codex](../../codex-app-server/src/native/runtime.mjs) | `turn/steer` 返回的 `turnId` 必须与请求中的 `expectedTurnId` 一致。 |
| [Claude Code](../../claude-code/src/native/runtime.mjs) | 依赖 `msg_lifecycle_v1`，按输入 UUID 关联 `command_lifecycle` 回执。明确取消该输入时回队。 |
| [MiniMax Code](../../minimax-code/src/native/runtime.mjs) | `mcode/session/steer` 携带事件 ID 作为 `clientRequestId`。回执须有 `mode = steered` 和非空 `turnId`。区分尚未就绪和目标已变化。 |
| [Antigravity](../../antigravity/src/native/runtime.mjs) | 绑定活跃请求，按补充内容回显、[无回显版本的请求切换](antigravity-receiver.md)或对应替换 RPC 的终态确认。原生端可能在取消时保留已接收的输入，需分别判断收件和执行结果。 |
| [DeepSeek](../../dsh-acp/src/acp/extension-inventory.mjs) | 私有桥按事件 ID 追踪每条输入。仅进入原生队列时仍是 `queued`，匹配到 `user/message` 后才是 `accepted`。 |

**已有适配器的差异**。DeepSeek 私有桥按事件 ID 查询投递状态。若始终无法确认，[原生实现](../../dsh-acp/src/native/runtime.mjs)可能抛出 `STEERING_UNCONFIRMED`，与公共层识别的 `STEER_UNCONFIRMED` 不同。[现有测试](../../dsh-acp/test/branches.test.mjs)覆盖了回队另开一轮的行为，存在重复投递风险。新适配器应按上表区分明确拒绝与未知结果。

## 3. 工作中刷新

在描述符中提供 `createInsights`。恢复会话时，已有历史快照可通过 `getMetadata(threadId)` 交给 `setMetadata`。轮次开始固定基线。只有当前会话和回合的快照可以产生阶段样本。更换会话、分支或代次时丢弃旧回调，结束时停止采样。

下面是复用 `RouteInsights` 时的一条合成事件。假设原生端同时提供了会话累计、本轮计数与当前上下文，三者分别映射。只传确实拿到的值。

```js
this.emit('usage', {
  threadId, turnId, runtimeRefresh: true, receivedTick: performance.now(),
  tokenUsage: {
    last: { totalTokens: 3200 },
    modelContextWindow: 128000,
    total: { inputTokens: 10000, cachedInputTokens: 7000, outputTokens: 900 },
  },
  turnUsage: { inputTokens: 2000, cachedInputTokens: 1000, outputTokens: 120 },
});
```

上例显示上下文 3200 / 128000、会话命中率 70%。若历史累计未知，省略 `total`，仍可用明确的本轮计数显示本轮命中率 50%。本轮开始 4 秒时收到该快照，阶段速度约为 30 tok/s。即使工具又运行 6 秒，重发同一快照仍显示约 30 tok/s。

- **触发刷新**。原生用量通知优先。公共层收到 `runtimeRefresh: true` 后合并短时间内的报告，当前延迟 250 ms。仅本地存储可用时可在工作期间只读采样，MiniMax 的 2 秒间隔并非跨端要求。不要把内部标记或原始协议帧发给 Hub。
- **计数与上下文**。按最新快照替换同一轮的进度。会话累计、当前上下文和本轮数据独立保存。输入已含缓存时直接用，互斥桶才相加。只把缓存读取计为命中。缺失保留未知，真实零保留零。上下文更新不能清空仍有效的累计值，累计 Token 不能代替当前上下文。
- **估速与结算**。按[单次解码、阶段估算、整轮平均规则](../../../Hub/docs/contracts/receiver-output-throughput.md)选一个样本。可复用 [turnCheckpoint](../../common/prompt-timing.mjs)。累计回退或跨代不得求差。展示预览不代替权威结算，临时计数不能直接写入账本。取消、失败和缺失终态分别验证，不能沿用上一轮的速度。
- **完整快照**。报告中带 `runtime` 时整块替换。按最新 `meta.entries` 过滤可选字段，旧 Hub 不支持速度时仍刷新其支持的上下文与用量。只使用稳定的来源名和不透明样本 ID，不上报提示词、原始消息、隐藏推理、凭据或路径。

| 上报内容 | 所需开关，均以 `receiver_runtime` 为前提 |
| --- | --- |
| 上下文、可用的本轮 `usage`、完成轮次 `turn` | 无额外开关 |
| `session_usage` | `receiver_session_usage` |
| `context.breakdown`、`turn.outcome`、`tools` | `receiver_runtime_v2` |
| `cache_write_input_tokens`、费用估算 | [`receiver_cost_estimates`](../../../Hub/docs/contracts/receiver-cost-estimates.md) |
| 完成轮次的 `output_throughput` | `receiver_output_throughput` |
| `turn_elapsed / turn` | 基础吞吐开关和 `receiver_output_throughput_checkpoints` |
| `decode / call` | 基础吞吐开关和 `receiver_output_throughput_call` |

## 4. 验收

在 `Receiver/` 下使用 Node.js 24 和隔离数据运行以下参考用例。新增适配器时另在自己的 `test/` 验证原生映射，区分模拟测试和[真实 Harness 验收](../harness-acceptance-matrix.md)。

```sh
node --test common/test/inbox-wake.test.mjs common/test/inbox-batch-ingest.test.mjs common/test/inbox-ack.test.mjs common/test/steering-replies.test.mjs common/test/event-retry.test.mjs
node --test codex-app-server/test/throughput-checkpoints.test.mjs antigravity/test/usage.test.mjs dsh-acp/test/output-throughput.test.mjs claude-code/test/connector.test.mjs minimax-code/test/connector-integration.test.mjs
```

- [ ] 断线漏提示能恢复，重复唤醒不重复提交。并发分支互不串投，未完成事件阻止游标越过。进程重启和 ACK 失败不重放已完成输入。
- [ ] 模拟忙时接受、明确拒绝、目标切换、回执丢失与审批等待。分别断言原生提交次数、事件终态、收件回执和 ACK 水位。
- [ ] 挂起长回合，在结束前检查模拟 Hub 收到的上下文、缓存计数和速度。重放快照不改变样本 ID 或分母。无解码证据时不发单次速度。
- [ ] 验证首次会话、恢复且无历史、换端、取消及能力开关切换。缺值不补零，预览不重复计费，完成后不残留阶段速度。
