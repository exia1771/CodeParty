# 桌面 Worker 独立进程测试

本目录启动**真实子进程** tenant worker（`startStorageWorkerHost` + 桌面 HTTP adapter），使用临时
合成租户、受保护 token 文件、worker distribution key、临时 ECDSA 证书和 TLS pinning 客户端验收
probe/session/RPC。不会启动现行服务、读取真实租户或访问生产数据。

## 运行

在 `Hub/server-node/` 下：

```powershell
node --test "test/desktop-worker/*.test.mjs"
```

```bash
node --test test/desktop-worker/*.test.mjs
```

基础工程 `package.json` 仍只匹配 `test/*.test.mjs`；按约束未修改，接入阶段需纳入测试 glob。

## 验收内容

| 断言 | 位置 |
| --- | --- |
| worker 用真实 storage 启动并进入 `/health/ready` | `worker.test.mjs` |
| 临时租户 token 文件必须受保护且与 tenant 绑定 | 子进程启动环境 |
| 缺少 worker distribution key 返回 401 | `worker.test.mjs` |
| 错误证书的 pinning 客户端被拒绝 | `worker.test.mjs` |
| `/desktop/v1/connection` 返回真实版本、时间、storage hub instance、limits、tenant | `worker.test.mjs` |
| 77 个能力字段与 C# 反射快照精确一致；`http`/`delegation_retired` true，其余未实现能力 false | `probe.test.mjs`/`worker.test.mjs` |
| `MetaQuery` 必备字段与 `MetaLimits` 使用真实常量/readiness；body limit 跟随 adapter | `probe.test.mjs`/`worker.test.mjs` |
| storage 未 ready、hub_instance_id 缺失/非法、invalid now、缺少 storage 时 probe 失败 | `probe.test.mjs` |
| session renew/release 与 RPC 分发在独立进程中工作 | `worker.test.mjs` |
| 非 `/desktop/v1` 路径不由桌面 adapter 接管 | `probe.test.mjs` |
| 子进程 stdin EOF 正常退出（SIGTERM/SIGKILL 有界 fallback） | `worker.test.mjs` |

测试共 7 项。

## 合成环境

- 临时目录 + 私有 data 目录 + `hht.<tenantN>.<hex64>` token；
- 临时 ECDSA P-256 worker 证书，私钥仅存内存；
- 随机 64 hex worker key，子进程通过环境变量接收；
- pinned agent 以证书 SHA-256 校验，错误证书请求失败；
- 子进程优先关闭 stdin 验证正常退出，超时再用 SIGTERM/SIGKILL 有界清理；测试结束清理临时目录。

`worker-process.mjs` 是唯一测试进程入口，只注册 `GetProjectsAsync` 合成 handler；不代表业务迁移。

## 未覆盖

- 生产 CLI/gateway、真实 tenant registry、真实 Token/ACL 管理、WPF 端到端。
- 真实业务 handler、完整 DTO、事件流/MCP/A2A/附件/浏览器/key-vault 端点。
- session 后台清理计时器、foreground union；worker 组合依赖已合入的 HTTP adapter 的惰性租约。
- 未修改 storage/tenant/rpc/contracts、`package.json`、C# 或生产入口；未合并/推送。
