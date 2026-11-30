# 桌面 Worker 组合（Node 24 ESM）

把已合入的 `startStorageWorkerHost`、`createDesktopHttpAdapter` 与固定 RPC dispatcher 组合成真实
tenant worker 的 `/desktop/v1` 入口，并生成**真实**的探测数据：

- `MetaView`：版本、当前服务器时间、来自实际 storage readiness 的 `hub_instance_id`、真实
  `MetaLimits`，以及只声明已实现能力的 `entries`；
- `ApplicationInfo`：当前构建的 `Code Party` / `1.0`；
- 身份只来自 worker host 已认证并绑定的 `tenantId`/`clientId`，不从请求头推导；
- storage 未 ready 或 provider 错误时 probe 失败（500），不返回缺字段的 200 或伪造 ready。

## 使用

```js
import { startStorageWorkerHost } from './storage/runtime/index.mjs';
import { createDesktopRpcDispatcher } from './desktop/rpc/index.mjs';
import { createDesktopWorkerOnRequest } from './desktop/worker/index.mjs';

const dispatcher = createDesktopRpcDispatcher({ handlers: migratedHandlers });
await startStorageWorkerHost({
  onRequest: createDesktopWorkerOnRequest({ dispatcher }),
  watchStdin: true, // production worker host should keep its normal lifetime wiring
});
```

`startStorageWorkerHost` 负责 worker key/证书、受保护 token、实例锁、storage 与 HTTPS listener；
`createDesktopWorkerOnRequest` 只接管 `/desktop/v1`，健康检查仍由 host 处理。`dispatcher` 必须由接入方
提供；本模块不注册任何业务方法。

## 探测能力

`DESKTOP_WORKER_CAPABILITIES` 覆盖 `MetaEntriesView` 的全部 76 个字段，默认全部 false；只有 `http`
为 true（worker 暴露 HTTPS 传输）。`mcp`、`a2a`、`event_stream`、`tool_help`、附件/事件/浏览器/
key-vault 等能力均为 false，不宣称未实现能力。

worker 没有 update/event 端点，因此会忽略 `X-HarnessHub-Updates` 的 opt-in，避免通用投影把
`updates` 声明为 true；其他未实现能力保持 false。

`MetaLimits` 使用 `BUSINESS_LIMITS` 的共享值：page 默认 50 / 最大 100、team 16、active runs 16、
root descendants 500、span depth 8、spans/run 128、command body 64 MiB；未挂载附件/分支端点，相关
限制为 0。`ui_capabilities` 与 `protocol_support` 为空数组。

## 边界

- 不实现真实业务 handler；未注册的方法由已合入 dispatcher 明确返回 `UNSUPPORTED_CAPABILITY`。
- 不安装 HTTP 路由、CLI、tenant/registry、storage 或 C# 入口；worker 的租户/证书/锁由 host 提供。
- 不提供事件流、MCP、A2A、附件、浏览器预览或 key-vault 端点。
- 不读取 `X-HarnessHub-Client-Id` 或 Bearer；worker host 的 distribution key 与绑定身份才是信任源。
- 仍为库级组合；生产 CLI/gateway 接线和真实业务 DTO 另切片。

## 对照与测试

- C# 参考：`MetaQuery`（版本/时间/entries/limits/ui/protocol）、`ApplicationInfoQuery`、
  `startStorageWorkerHost` 的 tenant/client 绑定。
- 测试：`node --test "test/desktop-worker/*.test.mjs"`；真实独立 worker 进程通过 HTTPS pinning
  验证 probe、session、RPC 与身份。
