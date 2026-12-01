# 快照运行时聚合对拍测试

对 `src/queries/snapshot/runtime/` 的真实 SQLite 只读聚合做 C# 形状断言。

## 运行

在 `Hub/server-node/` 下：

```bash
node --test test/project-snapshot-runtime/runtime.test.mjs
```

`package.json` 的 `test/**/*.test.mjs` glob 会自动纳入。

## 覆盖

| 断言 | 说明 |
| --- | --- |
| 非空 active_runs | 两个活跃运行，按 `started_at` 升序；root/child span、`freshness=current`、quality、`children_visibility`、`over_limit`、child 递归完整；`latest` 显式 null 字段与 C# DTO 键集一致 |
| 无 span 的活跃运行 | 仍出现在 `active_runs`，root 为 null |
| usage 聚合 | 三个运行（含终态与无 span）input 175 / output 55 / total 230；estimated 向上传播；unknown 使 completeness 为 partial；`as_of` 取最新 report 时间 |
| 成本精度 | USD `0.002` 与 EUR `0.00025` 按币种升序，quality/completeness 对齐 C# |
| Int64 精确 | 根报告 `input_tokens=9007199254740993` 在 `latest` 与聚合 `usage` 中保持原值，total 精确为 `9007199254741123` |
| active_receiver_turns | live + active_turn + lease 的成员；project/agent/connector/membership/instance/generation/can_stop/turn_stop 匹配；排序稳定 |
| 单函数导出 | `buildActiveRuns`/`buildProjectUsage` 对同一打开连接返回相同形状 |
| 历史库降级 | 只有 `projects` 表时 `active_runs=[]`、unknown usage、无 active receiver turns，不抛错 |

## 合成环境

每个用例使用临时 `WorkerStorageRuntime` 目录，写入团队、项目、分支、任务、运行、
`execution_spans`/`telemetry_reports`、`receiver_reports`/`receiver_leases`/
`receiver_turn_stops`；结束后关闭运行时并清理目录。历史库用例使用独立内存 SQLite。
