# 独立租户 Worker 业务入口测试

本目录启动**真实子进程** `src/standalone/worker.mjs`（`startStorageWorkerHost` + 固定桌面
HTTP adapter + 五个项目／成员／团队只读 RPC handler），用临时合成租户、受保护 token 文件、
worker distribution key、临时 ECDSA 证书和 TLS pinning 客户端验收。不会启动现行服务、读取
真实租户或访问生产数据。

## 运行

在 `Hub/server-node/` 下：

```bash
node --test test/standalone-worker/worker.test.mjs
```

`package.json` 的 `test/**/*.test.mjs` glob 会自动纳入本目录，无需修改脚本。

## 验收内容

| 断言 | 说明 |
| --- | --- |
| 非空合成库可读 | 启动前用 `WorkerStorageRuntime` 建库并写入团队、成员、群项目、分支、消息、归档项目、任务与运行记录 |
| 真实 probe 与身份 | `/health/ready` 与 `/desktop/v1/connection` 的 `tenant_id`、`client_id`、`hub_instance_id` 来自真实 storage readiness |
| 能力声明保持 | `http`/`delegation_retired` 为 true，`mcp`/`a2a`/`event_stream`/`tool_help`/`updates` 等未实现能力为 false，limits 使用共享常量 |
| 桌面身份中间件 | `/desktop/v1/*` 缺少或伪造 `X-HarnessHub-Client-Id` 返回 401，不进入 adapter |
| 五个只读 handler | `GetProjectsAsync`、`GetMembersAsync`、`GetMemberStatusAsync`、`GetTeamsAsync`、`GetArchivedProjectsAsync` 均返回真实行 |
| 团队好友列表 | `admin/GetTeamAgentsAsync` 返回非空团队好友（`Alice`、`Bob`）、角色显示名、presence、`10^12` 成本、quota 及 `X-HarnessHub-Receiver-Display-Metadata` 裁剪，缺失团队返回 `404 NOT_FOUND` |
| 团队连接器列表 | `admin/GetTeamConnectorsAsync` 返回连接器、有效令牌计数、在线租约、endpoint profile 及 `X-HarnessHub-Receiver-Group-Workflows` 裁剪，缺失团队返回 `404 NOT_FOUND` |
| 项目快照 | `queries/GetSnapshotAsync` 返回项目、成员、任务、近期消息（含精确整数 `byte_size`）、游标、能力头裁剪及未知项目 `404 NOT_FOUND` |
| 消息读取 | `queries/GetMessagesAsync` 返回根/回复、`reply_count` 与 `desktop_receipt_version`/`history_cards`，卡片 `version=7` 精确，`byte_size=9007199254740993` 原文精确 |
| 会话 | `session/renew`、RPC 与 `session` 释放走同一进程内 session registry |
| 未支持方法 | 未注册的 `GetBranchMembersAsync(System.Guid,System.Guid)` 返回 `422 UNSUPPORTED_CAPABILITY`，不静默回退 |
| 停机与复用 | stdin EOF 退出码 0；同一 data dir/token 重启后实例 ID、身份与数据仍可用（证明实例锁已释放） |
| 入口错误输出 | 启动失败只输出 `standalone worker failed: code=<受控错误码>`；未知异常归为 `UNKNOWN`，不输出原始 message、路径或栈 |
| 管道与失败报告 | 持续排空 stdout/stderr，stderr 仅保留 512 字符扫描窗口；启动失败只报告 exit/signal/code，不拼接子进程 stderr |
| 合成库释放 | 建库/种子/readiness 放在 `try/finally` 中关闭 `WorkerStorageRuntime`，断言或种子失败时也释放实例锁 |

## 合成环境

- 临时目录 + 私有 data 目录 + `hht.<tenantN>.<hex64>` token；
- 临时 ECDSA P-256 worker 证书，私钥仅存内存；
- 随机 64 hex worker key，子进程通过环境变量接收；
- pinned agent 以证书 SHA-256 校验；
- 子进程优先关闭 stdin 验证正常退出，超时再用 SIGTERM/SIGKILL 有界清理；测试结束清理临时目录。

## 未覆盖

- 根网关注册／转发、两租户隔离与 Windows WPF 端到端由组合验收覆盖；
- 未迁移的写业务、事件流、MCP/A2A、附件、浏览器与 key-vault 端点；
- 未修改 `package.json`、C# 或生产入口。
