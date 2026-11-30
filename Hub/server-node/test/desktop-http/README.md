# 桌面 HTTP 适配测试

本目录用真实 loopback Node HTTP server、真实 `fetch` 客户端、合成身份上下文和合成 RPC handler 验证 `src/desktop/http/`。不启动生产服务、不读取真实凭据、不调用真实业务。

## 运行

在 `Hub/server-node/` 下：

```powershell
node --test "test/desktop-http/*.test.mjs"
```

```bash
node --test test/desktop-http/*.test.mjs
```

基础工程 `package.json` 仍只匹配 `test/*.test.mjs`；按约束未修改，接入阶段需把本目录纳入测试 glob。

## 覆盖

| 断言 | 位置 |
| --- | --- |
| 未认证/空 GUID 身份上下文在 probe、body 读取与 RPC 前返回 401 | `adapter.test.mjs` |
| 缺失/错误版本返回 400 `UNSUPPORTED_CONTRACT_VERSION`，认证优先 | `adapter.test.mjs` |
| worker 身份上下文优先于伪造的 Client-Id 头，并传入 handler | `adapter.test.mjs` |
| tenant/client 必须是非空 GUID；`/connection` 返回 tenant、application info 与按 effective capability 裁剪的 meta；provider 缺失/坏返回 500 | `adapter.test.mjs` |
| 未协商 group workflows 时移除 `receiver_endpoint_profiles`/`receiver_directory_verify` | `adapter.test.mjs` |
| session renew/release 要求有效头（D/N/B/P/空白 Guid.TryParse 形式）、刷新/释放 presence；RPC 会 touch | `adapter.test.mjs`/`session.test.mjs` |
| 无效 session 头在桌面路径返回 422 | `adapter.test.mjs` |
| 已知/未知 service、未支持方法、坏 JSON、错误方法分别返回 404/422/405 | `adapter.test.mjs` |
| 声明与真实 chunked body 上限；超限 413 且不 dispatch，服务器随后仍可用 | `adapter.test.mjs`/`body.test.mjs`/`limits.test.mjs` |
| 客户端 abort 会中止 dispatcher signal；上传中 abort 不启动 handler 且服务器仍可用 | `adapter.test.mjs`/`limits.test.mjs` |
| 45 秒租约 touch/renew/release/expire 与无效配置 | `session.test.mjs` |

测试共 20 项。

## 合成数据

`harness.mjs` 创建：

- 最小 `createDesktopRpcDispatcher`，包含 `GetProjectsAsync` handler；
- 固定的非空 GUID tenant/client 身份；
- 可替换的 `getMeta`/`getApplicationInfo` 与临时 session registry；
- `127.0.0.1:0` 的真实 HTTP server 和 `fetch` 辅助函数。

认证失败通过把 `authorize` 返回值设为 `null` 模拟；身份上下文与业务 handler 都是合成数据，不代表真实租户或生产凭据。

## 未覆盖

- 真实 Bearer/Host/Origin/租户路由认证、TLS、worker 凭据；由上层负责。
- 真实业务 handler、完整 DTO、事件流/文件/附件/头像/浏览器预览端点。
- foreground union / session 后台清理时钟；只验证惰性 45s 租约。
- 未修改 `package.json`、现有 rpc/contracts、tenant/storage、C# 或生产入口；未合并/推送。
