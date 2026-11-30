# Worker 侧桌面 HTTP 适配（Node 24 ESM）

把已合入的固定桌面 RPC dispatcher 接到 worker 内的 `/desktop/v1` HTTP 边界，负责：

- 协议版本与 opt-in 能力协商；
- 会话存在性、续租、释放；
- 有界请求体读取与严格 JSON 转交；
- `/connection` 探测投影；
- `/rpc/{service}` 分发接线；
- C# 形状的响应头与错误封套。

**不负责认证。** 上层已认证 worker 必须通过 `authorize(request)` 提供租户/身份上下文；本模块不读取 Bearer、不信任 `X-HarnessHub-Client-Id`，也不会在缺少可信上下文时伪造身份。

## 路由

| 方法 | 路径 | 行为 |
| --- | --- | --- |
| `GET` | `/desktop/v1/connection` | 调用 `getMeta`/`getApplicationInfo`，按 effective capabilities 投影 meta，返回 `{ meta, application_info, tenant_id }`。 |
| `POST` | `/desktop/v1/session/renew` | 要求有效 `X-HarnessHub-Desktop-Session`，刷新 45 秒租约，返回 `{}`。 |
| `DELETE` | `/desktop/v1/session` | 要求有效 session，释放 presence，返回 `{}`。 |
| `POST` | `/desktop/v1/rpc/{service}` | 读取受限 body，交给固定 dispatcher；保留其 404/422/413/500 等封套。 |

其他 `/desktop/v1` 路径返回 404；已匹配路径的错误方法返回 405。事件流、文件/附件、头像、浏览器帧、租户注册等非本切片端点不实现。

## 用法

```js
import http from 'node:http';
import { createDesktopHttpAdapter, createDesktopSessionRegistry } from './desktop/http/index.mjs';
import { createDesktopRpcDispatcher } from './desktop/rpc/index.mjs';

const adapter = createDesktopHttpAdapter({
  dispatcher: createDesktopRpcDispatcher({ handlers }),
  authorize(request) {
    // Upper worker already authenticated the request and resolved tenant/client identity.
    // Return { tenantId, clientId, requestId? } or null/throw on failure.
    return trustedIdentity;
  },
  getMeta: (context) => metaService.getMeta(context),
  getApplicationInfo: (context) => infoService.getApplicationInfo(context),
  sessions: createDesktopSessionRegistry(),
});

const server = http.createServer(adapter.handleRequest);
server.listen(0, '127.0.0.1');
```

`authorize` 的返回值必须是 `{ tenantId: UUID, clientId: UUID, requestId?: string, ... }`；两者均按 C# `Guid` 语义解析为非空 GUID（D/N/B/P 与首尾空白），缺失/非法/空 GUID 返回 401 `DESKTOP_UNAUTHORIZED`，发生在版本检查、body 读取和业务分发之前。上下文在 handler 中位于 `context.identity`，并展开为 `tenantId`/`clientId`；`authorize` 返回的其他字段会保留。

## 语义与边界

- **版本**：`X-HarnessHub-Desktop-Version` 必须为 `1`；缺失/错误返回 `400 UNSUPPORTED_CONTRACT_VERSION`（与直接 worker 端一致）。认证先于版本检查。
- **能力**：使用 `negotiateDesktopHeaders` 的 `effectiveCapabilities` 传给 dispatcher 和探测回调；不再把原始 opt-in 当成生效能力。
- **请求体**：默认 `BUSINESS_LIMITS.commandBodyBytes`（64 MiB）；声明 `Content-Length` 超限立即 413，chunked body 在跨过限制时停止，保留连接可写以刷新 413 后关闭/排空。测试可注入较小 `maxBodyBytes`。超出返回 `PAYLOAD_TOO_LARGE` 与 `details.limit_bytes`，不调用 dispatcher。
- **严格请求**：原始 body 原样交给 dispatcher 的 `strictParseJson`/DTO binder；adapter 不自行宽松解析。非 JSON、未知字段、参数错误由 dispatcher 返回 422。
- **取消**：每个请求创建 `AbortSignal`，在 request abort、未完成 body 的 close、以及响应提前 close 时中止；dispatcher/handler 收到同一 signal。
- **会话**：`touch` 创建/刷新，`renew` 刷新，`release` 删除；租约为 45 秒，`isActive/size/expire` 按访问惰性清理（没有后台计时器）。session 头按 C# `Guid.TryParse` 语义解析（D/N/B/P 与首尾空白），空 GUID/非法值在任意桌面路径返回 422 `VALIDATION_ERROR`（无 `details.field`，与 `RequireSession` 一致）。前台分支报告仍属于业务 handler，不在 registry 内模拟。
- **探测**：要求 `getMeta` 与 `getApplicationInfo`；没有默认假数据。provider 缺失、抛错、返回 null/非对象或缺 `MetaView` 必备字段（`product_name`/`application_version`/`contract_version`/`server_time`/`entries`/`limits`）或 `ApplicationInfo` 必备字段时返回 500，不输出缺字段的 200。meta 使用 `projectMetaCapabilities`，并按 C# `ResponseOptions` 在未协商 receiver group workflows 时移除 `receiver_endpoint_profiles`/`receiver_directory_verify`。
- **响应**：成功返回业务 DTO；错误为 `{ request_id, error: { code, message, details, retryable } }`；`X-Request-Id`、`Cache-Control: no-store`、`X-Content-Type-Options: nosniff`、JSON content type 均由 adapter 设置。未预期异常 500 通用消息。
- **不安装路由**：本模块只导出 request handler，不调用 `listen`；worker 负责 server/端口/TLS/上游认证。

## 未覆盖

- 无 Bearer 校验、Host/Origin、租户路由或 worker 凭据；由上层认证提供。
- 无真实业务 handler、完整 DTO、事件流/文件/头像/浏览器帧端点。
- 无桌面 session 的后台清理计时器或 foreground union 业务；只提供惰性 TTL 与 session id。
- 未修改 tenant/storage/rpc/contracts/package.json/C# 或生产入口。

## 对照与测试

- C# 参考：`DesktopEndpointExtensions`（版本、body limit、会话、probe、RPC）、`DesktopSessionPresence`（45s lease、touch/release）、`DesktopTransportTests`（会话续租/释放、版本、RPC 错误）。
- 测试：`node --test "test/desktop-http/*.test.mjs"`，使用真实 loopback `http.createServer` + `fetch` 与合成身份/handler。
