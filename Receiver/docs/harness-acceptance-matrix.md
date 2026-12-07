# Receiver 真实 Harness 验收矩阵

基线 `37cfa9ab194cec0cc36d3681a384677925e5c4a0`（2026-12-08）。本文是验收准备记录：把 cold / warm / busy、队列 / steer / cancel、原生首事件和 ACK 拆成可独立复核的观测点，区分已有真实 CLI 证据、确定性测试覆盖、明确不支持和无证据项。它不产生正式性能结论，也不关闭原专项未验项。

## 口径

- 真实 CLI 证据都使用隔离 `HOME` / 原生数据目录和 loopback 合成模型端点，均无真实账号、OAuth 或真实模型。隔离强度按实际证据区分：Codex / MiniMax 早期 smoke 与 DSH 探针另有 bwrap / unshare 网络隔离（E1、E3）；Claude 只把模型端点指向 loopback 合成服务，未做硬网络隔离（E2）。两者都只能证明协议与生命周期，不能证明真实模型质量、真实 Hub 联调或正式性能。
- `✅`：真实 CLI 且经连接器 / FakeHub 端到端观察到该行为。
- `🟦`：真实 CLI 直接协议或适配器 runtime 观察到，但未走完整 Hub / 连接器链路（无 ACK、队列等端到端观测）。
- `🟧`：只有确定性 fixture / mock 测试，未在真实 CLI 上重复。
- `⛔`：适配器明确不支持。
- `⬜`：无可用证据，保持未实测。

## 观测点与关联 ID

| 观测点 | 关联字段 | 产生位置 | 验收含义 |
| --- | --- | --- | --- |
| 输入事件 | `event_id`、`event_seq` | Hub Inbox | 投递与 ACK 的游标来源 |
| 动作 | `action_id` = `actionIdOf(event_id)`（`e` + 32 位 hex） | `common/prompts.mjs` | 报告、审批、回复共用的源动作 |
| 执行 | `execution_id` | `TurnControls.begin`，见报告 `active_turn` | stop / cancel 的精确目标 |
| 原生会话 | `threadId`（Codex thread、ACP session） | `runtime.open` | warm / resume 的身份 |
| 原生回合 | 适配器 turn id（Codex `turn.id`、steer target 等） | 各 `src/native/runtime.mjs` | steer 只能绑定当前回合 |
| 连接器提交边界 | 日志 `prompt-start`（`onInputSubmitted`） | `Connector.processItem` | 连接器已把输入交给 runtime，不等于原生已确认受理 |
| 原生确认受理 | `native-prompt-accepted`（按适配器语义） | Codex `_beginNativeTurn`、Claude lifecycle `started`、MiniMax 首个有效进展；DSH / Antigravity 无独立 accept | 适配器确认收到输入的时间点，与 `prompt-start` 分开记录；DSH / Antigravity 只能以首个进展或终态为准 |
| 原生首事件 | `native-prompt-first-progress`，`kind` ∈ `reasoning / reply / tool / plan` | 各 runtime 的分类回调 | 首个可见进展；15s 未到告警 `native-prompt-waiting` |
| 首事件回执 | `active_turn.native_progress_at` | `Connector.noteNativeProgress` | 只记录一次，且受动作 / 分支 / 请求 / 代次围栏 |
| 原生结束 | `native-prompt-ended`、`turn-done` | `common/prompt-timing.mjs`、`processItem` | 终态、`progressSeen`、outcome |
| ACK | `inbox.ack { through_event_cursor }`，key `ack:<project>:<cursor>` | `Connector.acknowledge` | 只推进到全部终态的游标；失败下个 tick 重试，不重复提交 |

## 生命周期矩阵

| 场景 | Codex | Claude Code | DSH | MiniMax Code | Antigravity |
| --- | --- | --- | --- | --- | --- |
| Cold：新会话首输入 | 🟦 E1 | 🟦 E2 | ✅ E3 | 🟦 E1（仅 CLI `exec`；ACP `session/new` 仍 `AUTH_REQUIRED`） | ⬜（仅 `initialize`，E2） |
| Warm：同会话第二输入 | 🟦 E1 | 🟦 E2 | ✅ E3 | 🟦 E1 | ⬜ |
| Warm resume：Receiver 重启后恢复 | 🟧 E4 | 🟦 E2（CLI `--resume`；adapter `savedThreadId`） | ✅ E3 | ⬜ | ⬜ |
| Busy queue：活跃回合 + 普通第二条 | 🟧 E4 / E5 | 🟧 E8（runtime 明确拒绝并发；连接器 FIFO 由通用用例覆盖，未端到端） | ✅ E3 | ⬜ | ⬜ |
| Busy steer：活跃回合 + steer 标记 | 🟦 E1（真实 steer 受理）+ 🟧 E4 | 🟧 E8 | 🟧 E9 | ⛔（`steeringUnsupported = true`，无 `steer`） | 🟧 E11 |
| Busy cancel：精确 execution 停止 + 后续输入 | 🟧 E4 / E6 | 🟧 E8 / E6 | ✅ E3 | 🟧 E10 / E6 | 🟧 E11 / E6 |

## 首事件与 ACK 矩阵

| 观测 | Codex | Claude Code | DSH | MiniMax Code | Antigravity |
| --- | --- | --- | --- | --- | --- |
| 原生首事件分类与顺序 | 🟦 E1（仅原始事件顺序：`turn/started` → `item/started`；`userMessage` 是回显）+ 🟧 E4 | 🟧 E8 | 🟧 E7（连接器侧；真实日志未记录首事件字段） | 🟧 E7（runtime 已接线，无适配器专项用例） | 🟧 E11 |
| 首事件只记一次、身份围栏 | 🟧 E7 | 🟧 E7 | 🟧 E7 | 🟧 E7 | 🟧 E7 |
| ACK 只在终态后推进 | 🟧 E4 | 🟧 E4（共享连接器） | ✅ E3（`acksThroughCursor: 7`） | 🟧 E4 | 🟧 E4 |
| ACK 同一游标失败不置位、原键重试 | 🟧 E13 | 🟧 E13 | 🟧 E13 | 🟧 E13 | 🟧 E13 |

> E1 的 `item/started` 包含 `userMessage` 回显，只证明真实原始事件顺序，不是有效首进展；分类与首进展时间戳以 E4 / E7 / E8 / E11 的确定性用例为准。


## 确定性检查入口

在 `Receiver/` 下执行；本阶段实际运行结果见交付记录。

| 覆盖 | 命令 / 用例 |
| --- | --- |
| ACK 发送、去重、失败重试、401 | `node --test common/test/inbox-ack.test.mjs` |
| 队列、steer 成功 / 丢失降级、warm ACK 延后 | `node --test common/test/delivery-criticalpath.test.mjs`（含新增 `a steer the native runtime rejects or cannot confirm stays queued and runs once as a normal turn`） |
| stop 精确 execution、失败回执重试、分支隔离 | `node --test common/test/turn-controls.test.mjs` |
| 首事件分类与报告围栏 | `node --test common/test/prompt-progress-filter.test.mjs common/test/turn-progress-report.test.mjs` |
| Codex stop / queued 后继 / 首事件日志 / ACK 游标 | `node --test --test-name-pattern="manual stop|turn timing|acknowledged through the cursor|steering requires" codex-app-server/test/connector.test.mjs` |
| Claude steer / cancel / 首事件 | `node --test claude-code/test/steering.test.mjs` |
| Antigravity steer / stop / 首事件 | `node --test antigravity/test/steering.test.mjs` |
| DSH 队列 / stop / 恢复与投递 | `node --test dsh-acp/test/delivery-reliability.test.mjs` |
| MiniMax cancel / 权限 | `node --test minimax-code/test/runtime-and-permissions.test.mjs` |

## 本次实际验证（2026-12-08，WSL）

- 环境：Node `v24.21.0`，隔离临时目录，未使用真实账号 / 凭据 / 系统安装，未启动正式 benchmark。
- 结果：上述 9 组用例（6 条命令）合计 **79 PASS / 0 FAIL / 0 SKIP**；原始日志在 `.agent/Tasks/2026_12_08_ReceiverHarnessAcceptance/`（`common-targeted.log`、`codex-targeted.log`、`claude-steering.log`、`antigravity-steering.log`、`dsh-delivery-reliability.log`、`minimax-runtime.log`）。
- 只跑针对性用例，未重跑各适配器全量 suite；全量回归结论沿用 `37cfa9ab` 的既有证据。

## 本阶段补的缺口

盘点后，cold / warm / busy、队列、cancel 和首事件大多已有共享连接器或适配器用例，未重复补测。确认缺失两处：

1. **steer 在 native 拒绝（`false`）或抛错（未确认）后的降级路径**：fixture 证明的是——连接器把消息放回队列、不发布 steering 回执，并在当前回合结束后作为普通回合**再调用一次**（`runtime.prompts` 仅一次）。不能据此推断回执丢失时真实 native 未曾接收该输入；真实端仍需用原生回执与幂等核对（`delivery-criticalpath.test.mjs`）。
2. **ACK 发送契约**：同一游标去重、失败不置位并按原键重试、无租约不发送、401 上抛。原键重试只适用于**同一游标**；游标前进后是新的累计 ACK，不是对旧游标的重复。此前只有间接的“终态后 ACK 一次”断言，失败路径无专项用例（新增 `inbox-ack.test.mjs`）。

## bench 口径

`common/test/delivery-criticalpath-bench.mjs` 提供 cold、cold+attachment、resume、warm、warm+mounted extension、busy queued、busy steer（仅 Codex flavor）分段的合成计时；`hub_ack` 只是计数，不构成 ACK 验收。它可用于验收前确认链路能跑通，但本阶段不启动正式 benchmark，任何 incidental elapsed 不作为性能结论。

## 仍需真实环境关闭

1. Codex / Claude / MiniMax 的真实 cancel；Claude / DSH / Antigravity 的真实 steer（E1 只记录了 Codex 的 steer 受理）。
2. MiniMax ACP `session/new` 与 Antigravity `session/new` 的认证阻塞；没有 Exia 明确授权的真实账号 / OAuth 不关闭。
3. Codex / Claude / MiniMax / Antigravity 的真实端到端 ACK 游标与首事件时间戳。
4. 真实 Hub（非 FakeHub）、真实模型和真实账号范围。
5. Windows 原生 CLI 生命周期；正式低负载性能窗口与 8×2s CPU 门禁（延期规则不变）。

## 证据索引

| 键 | 路径 | 内容 |
| --- | --- | --- |
| E1 | `.agent/Tasks/2026_12_07_CliIsolationSmoke/run-meta.json` | Codex app-server cold/warm/steer、Codex/MiniMax CLI 合成 exec、MiniMax ACP `AUTH_REQUIRED`、边界与清理 |
| E2 | `.agent/Tasks/2026_12_07_ClaudeRealCLI/{README.md,summary.json}` | Claude CLI 冷 / 暖、adapter cold/warm/busy 拒绝、Antigravity `initialize` 与认证阻塞 |
| E3 | `.agent/Tasks/2026_12_06_CrossEndGate/evidence-37cfa9ab-dsh-probe/partC-cold-warm-busy.log` | DSH + FakeHub：cold / warm / resume、busy 队列、cancel + 后续、ACK 游标 |
| E4 | `Receiver/codex-app-server/test/connector.test.mjs` | stop 只目标一个输入且队列后继继续、首事件日志顺序、steer 标记、ACK 游标不重复、重启后保留队列与 native 映射 |
| E5 | `Receiver/common/test/delivery-criticalpath.test.mjs` | warm 期间 ACK 延后、busy steer / 非 steer FIFO、新增丢失 steer 降级 |
| E6 | `Receiver/common/test/turn-controls.test.mjs` | stop 精确 execution、未确认失败回执重试、跨分支隔离 |
| E7 | `Receiver/common/test/prompt-progress-filter.test.mjs`、`turn-progress-report.test.mjs` | 首事件只一次、空增量过滤、身份围栏 |
| E8 | `Receiver/claude-code/test/steering.test.mjs` | 首事件与 queued 输入区分、steer 生命周期、cancel、取消的 steer 不视为已提交 |
| E9 | `Receiver/dsh-acp/test/delivery-reliability.test.mjs`、`branches.test.mjs` | DSH 队列、stop、恢复与投递失败路径 |
| E10 | `Receiver/minimax-code/test/runtime-and-permissions.test.mjs` | MiniMax cancel、权限与 usage |
| E11 | `Receiver/antigravity/test/steering.test.mjs` | Antigravity 首事件、steer、stop 取消未确认 steer |
| E12 | `Receiver/common/test/delivery-criticalpath-bench.mjs` | 分段合成 bench 场景与计数（非正式性能） |
| E13 | `Receiver/common/test/inbox-ack.test.mjs` | ACK 游标去重、失败不置位与原键重试、无租约、401 上抛 |
