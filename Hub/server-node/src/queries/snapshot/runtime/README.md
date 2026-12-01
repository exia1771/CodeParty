# 快照运行时聚合（Node 24 ESM）

`GetSnapshotAsync` 的运行时只读聚合，对齐 `QueryService.Runtime.cs`、`UsageAggregation.cs`、
`TelemetryFreshness.cs` 和 `QueryService.TurnControls.cs`：

- `active_runs`：项目内 `Accepted/Running/CancelRequested/Unknown` 运行，按 `started_at`
  升序取前 16 个，构建完整 `RunTreeView`（spans、latest report、freshness、quality、
  children_visibility、over_limit、children）。`latest` 会按 C# `RuntimeReport` DTO 显式补齐
  `model.display_name`、`activity.summary`、`used_tokens.source`、`cost.basis` 等 null 字段，
  `extensions` 仅在非 null 时输出；
- `usage`：项目作用域（`scope='project'`、`scope_id=projectId`、`activeOnly=false`）的
  `UsageSummaryView`，按 C# 的 self/subtree coverage、unknown/partial 传播和精确十进制成本聚合；
  计数使用 BigInt，超出 IEEE-754 安全整数时输出原始 JSON 整数（如 `9007199254741123`）；
- `active_receiver_turns`：复用已迁移的 members/receiver 投影，取 `status='live'` 且有
  `active_turn` 的成员，补 `project_name`/`root_task_id`/`can_stop`/匹配的 `turn_stop`，
  按 `started_at`、project id、agent id 排序。

## 接口

```js
import { buildSnapshotRuntime } from './src/queries/snapshot/runtime/index.mjs';

const { active_runs, usage, active_receiver_turns } = await buildSnapshotRuntime(db, {
  project, // 已加载的 projects 行（id/name/team_id/conversation_kind/group_project_id/root_task_id）
  nowMs,
  principal,
  telemetry: { staleSeconds: 30, unavailableSeconds: 90 }, // 可选；也接受 telemetryStaleSeconds/telemetryUnavailableSeconds
  env, // 可选：platform/hostName/pathExists/localDirectoryMissing
});
```

`db` 必须是快照已经打开并处于同一读事务的 `DatabaseSync`；函数不创建事务、storage runtime 或
监听器。`buildSnapshotRuntime` 为 async（active receiver turns 复用 members 投影），调用方需
`await`。另导出：

- `buildActiveRuns(db, projectId, nowMs, telemetry)`
- `buildProjectUsage(db, projectId, nowMs)`
- `buildActiveReceiverTurns(db, project, nowMs, principal, env)`

## 旧库降级

缺少 `runs`/`tasks` 时 `active_runs: []`；缺少 telemetry/spans 时运行树 root 为空；
缺少 `runs`/`tasks` 时 `usage` 返回未知空汇总（`value:null`、`completeness:'unknown'`）；
缺少成员/Receiver 表时 `active_receiver_turns: []`。列级缺失由 `selectColumns` 回退处理。

## 对照与测试

- C#：`QueryService.Runtime.cs`（`BuildActiveRuns`/`BuildUsage`/`BuildActiveReceiverTurns`）、
  `UsageAggregation.cs`、`TelemetryFreshness.cs`、`Projections.ToView(Run/RuntimeReport)`。
- 测试：`node --test "test/project-snapshot-runtime/*.test.mjs"`；使用真实
  `WorkerStorageRuntime`、非空运行/用量/活动 Receiver 与最小历史库降级用例。
