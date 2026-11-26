# Harness 实时活动接入契约 live.work.v1

状态：接收端内部契约 v1；Codex 为本次验证适配器，DSH 复用同一展示归约器。

本契约连接原生 Harness 适配器与公共工作面板，不新增 Hub HTTP/MCP 接口。Hub 仍只接收 `receiver_work` 的版本化整份快照；`common/work-log.mjs` 继续负责约 1 秒同步、持久化与最终脱敏。机器可读定义见 [live-activity.schema.json](live-activity.schema.json)，实现见 `common/live-activity.mjs`。

## 归属与职责

适配器先验证原生进程、会话/线程、当前执行及实际所有权，再创建一个 `LiveActivity(workLog, executionId, { secrets })`。不得根据收到的未知活动或旧回合自动创建新的执行。确认结束、取消、进程退出、归属替换时调用 `finish`；一个实例只能对应一个执行和一个 WorkLog。

`execution_id` 是该次真实原生执行的稳定标识；`sequence` 是适配器归并后实际投递的严格递增正整数，允许缺号。公共层拒绝版本错误、执行身份不符、重复/乱序事件及结束后的任何事件。重试或同会话下一轮使用新的原生执行标识，不能靠新序号复活旧执行。

适配器处理原生协议、可读摘要分段和最终项；公共层处理稳定活动 ID、展示状态、摘要限长、流式密钥遮盖和结束清理。命令审批、执行、任务清单和公开消息仍遵守原有契约。

若当前执行期间关闭采集，适配器必须保留终态围栏或封存本次执行，不能清空历史后在同一次执行重新采样。Codex 采用封存方式，重新开启仅作用于下一次原生执行。未配置本契约的独立旧运行时保留历史最终项投影；本契约的正文门控保证针对显式配置后的实时适配路径。

## 事件

所有事件都有 `version: 1`、`execution_id`、`sequence`、`type`。

| type | 其余字段 | 语义 |
| --- | --- | --- |
| `start` | `activity_id`, `kind`, `title?`, `work_item_id?` | 真实活动开始；同一执行内 ID 唯一，不允许重开已完成活动 |
| `update` | `activity_id`, `text?`, `title?` | 更新已开始的活动；`text` 仅允许可读思考摘要，是累计展示快照，不是追加片段 |
| `complete` | `activity_id`, `status`, `text?` | 原生活动终态；可读摘要最终文本权威替换已显示增量，空字符串表示明确清空 |
| `pulse` | `activity_id` | 已知、仍在运行的执行工具确实收到输出/进度；只更新时间，不附带原始输出 |
| `end` | `status` | 原生执行结束；关闭全部遗留活动，之后永久拒绝该实例的事件 |

`kind`：生成阶段为 `waiting`（真实原生生成已开始、等待增量）、`thought`、`reply`、`plan`、`tool_preparation`；实际执行为 `command`、`edit`、`read`、`search`、`fetch`、`tool`。生成回复/计划/工具参数不表示已经发消息、采用计划或执行工具；展示为普通元数据活动，绝不伪造文件变更或工具指标。

`status`：`completed`、`failed`、`cancelled`、`unknown`。成功的执行 `end` 不能替代尚未收到的工具 `complete`，遗留活动应标记 `unknown`；取消可标记 `cancelled`。

`activity_id` 只需在本次执行内唯一；公共层把执行 ID 和活动 ID 组合成 WorkLog 的稳定标识，因此不同执行复用本地 ID 不会修改历史活动。

原生执行工具仍由原有工作投影提供命令、路径、文件计数等权威字段。实时适配器在该投影旁用 `start.work_item_id` 显式关联其既有 WorkLog ID，从而允许 `pulse`；`work_item_id` 仅允许实际执行 kind，必须与该工具权威投影的会话内唯一 ID 一致。原生 ID 若会跨执行复用，权威投影也必须先用执行身份命名，再关联同一个 ID。不能用未知工具进度推断一次工具执行。公共层不会清除先前投影的命令/路径，不重复计入文件或原生运行指标。

## 文本、隐私与限制

- 只有 `thought` 可携带 `text`，且仅使用原生允许展示的摘要。Codex 的 raw reasoning、回复正文、工具输出、MCP 进度正文和未完成参数均不进入本契约。
- `receiver_work` 关闭时不采集增量；`receiver_thoughts` 或好友 `show_thoughts` 关闭时不读取/保存摘要正文。展示已有文本须同步移除。2026-11-08 按用户要求，无计划思考同样保留可读摘要，使用 Hub 已协商的 `unplanned_activity` 分组；之后创建计划不搬移既有思考，也不丢弃其后续摘要。未协商无计划活动时仍不发送该分组。
- `text` 最多 32768 个 UTF-16 单元；可用 `StreamingText` 合并最多 64 个原生摘要 section，并保留有界尾部。最终 WorkLog 仍按现有展示上限裁切并脱敏。
- 已知密钥的可能前缀若停在增量边界，须暂扣，等完整值可被 WorkLog 脱敏后再展示。公共 `safeStreamingText` 提供此处理。
- 原生 ID/执行 ID 最多 256 字符；标题最多 300 字符，均拒绝控制字符和不完整 Unicode。每执行最多追踪 1000 个活动，不淘汰已完成 ID 来容纳新活动，避免旧事件复活。
- 原生高频 delta 可在源端归并，但不得挤掉开始/结束事件或使序号倒退。未确认所有权时必须有界暂存，不把文本写进诊断日志或 durable inbox。
- 不制造计时器心跳：没有真实原生增量时不触发 `update`/`pulse`。Hub 发送频率由已有 WorkSync 统一控制。

## 示例

```json
{"version":1,"execution_id":"turn-1","sequence":1,"type":"start","activity_id":"reason-1","kind":"thought"}
{"version":1,"execution_id":"turn-1","sequence":2,"type":"update","activity_id":"reason-1","text":"已核对项目结构"}
{"version":1,"execution_id":"turn-1","sequence":3,"type":"complete","activity_id":"reason-1","status":"completed","text":"已核对项目结构，接下来运行检查。"}
{"version":1,"execution_id":"turn-1","sequence":4,"type":"end","status":"completed"}
```

## 后续 Harness 验收要求

每个适配器至少验证：提交前确有增量；原生最终内容对齐且只保留一条活动；输出/回复只作元数据信号；原生 item/turn 终态后增量不复活；早到事件确认归属后按序释放；其他会话/回合不能污染；关闭门控不读取正文；限长与分段密钥遮盖；取消/失败/换代清理；与旧版 Harness/Hub 的回退行为。

Codex 依据：[官方 App Server 文档](https://learn.chatgpt.com/docs/app-server) 的 item lifecycle/deltas，以及安装版离线生成的 schema。原生事件到本契约的映射由 `codex-app-server/src/native/live-activity.mjs` 负责；DSH 的版本/私有原生事件仍由自己的适配器处理。
