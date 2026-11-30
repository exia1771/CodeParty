# Hub Node.js S2.3 根网关模块 (`src/gateway/`)

本目录实现第二阶段 Hub Node.js 迁移中的 **S2.3 多租户根网关真实宿主组合**，严守 `TenantGateway.cs` 与 `Program.cs` 的隔离契约，不接管现行 C# / CLI 入口、SCM/systemd 服务、运维脚本或生产数据目录，亦不修改 `tenant/`、`storage/` 或并行分支负责的桌面/查询模块。

## 模块分工

| 文件 | C# 对照源码 | 核心职责 |
| --- | --- | --- |
| [tenant-gateway.mjs](tenant-gateway.mjs) | `TenantGateway.cs`、`Program.cs`、`ServerStopSignal.cs` | 回环 HTTP/HTTPS 宿主组装：先校验监听 URL（拒绝明文非回环地址于落盘之前），再建立受保护根目录、独占根 `server-instance.lock` 与根 `desktop-access-token`、初始化 `TenantRegistry` 与 `TenantWorkers`（零预启 Worker，永不打开遗留根库）；由宿主直接挂载 `createServerStopSignal` 在收到 `SIGTERM`/`SIGINT` 或 Windows 命名事件时触发整体 `stop()` 收口，停止中拒绝新写入并等待在途注册收敛，仅在 Worker 与监听器全部收口确认后才释放尚持有的根锁（清理失败保留可重试与锁定状态），启动失败清理亦保留原始及清理失败追踪 |
| [http-guards.mjs](http-guards.mjs) | `TenantGateway.ValidateHostAndOrigin`、`RequireVersion`、`Bearer`、`ClientId`、`PublicMeta`、`HopHeaders` | Host 白名单与非空 Origin 拦截（`403`）、64 MiB 全局 / 4 KiB 注册体积限流（`413`）、桌面协议版本（`409`）与 `X-HarnessHub-Client-Id`（`401`/`403`）校验、逐跳与伪造 `X-HarnessHub-Worker-Key` 头剥离、公共 `MetaView`（如实声明未启能力） |
| [worker-proxy.mjs](worker-proxy.mjs) | `TenantGateway.RouteAsync` | 经 `TenantWorkers.getWorker()` 获取按指纹 Pinning 的回环 HTTPS Agent 与单次随启随生成 `X-HarnessHub-Worker-Key`，转发受认证的 `/desktop/v1/*` 请求，并对 `GET /desktop/v1/connection` 响应二次核对 `probe.tenant_id === tenant.tenant_id`（不匹配即 `503` 拒放行） |
| [errors.mjs](errors.mjs) | `TenantGateway.WriteErrorAsync`、`ServiceText.LocalizeGatewayMessage` | 统一 `{ request_id, error: { code, message, retryable } }` 响应格式、`Cache-Control: no-store` 与 `Accept-Language`（`zh-CN` / `en`）错误消息本地化，绝不外泄令牌、路径或异常栈 |

## 已交付能力 vs 明确留后续边界（不伪造成功）

- **S2.3 已交付**：
  - `GET /health/live`（`{ status: "alive", mode: "tenant_gateway" }`）与 `GET /health/ready`（`{ status: "ready", mode: "tenant_gateway", database: "not_applicable" }`；停止或失锁返回 `503`）
  - 未带 `Authorization` 的 `GET /api/v1/meta` 公共探针（含版本 limits 与诚实能力位：`http/mcp/event_stream/a2a` 为 `false`，未实现更新时不输出 `updates` 字段）
  - `GET /desktop/v1/tenants/bootstrap`（根令牌 Bearer + 版本头校验）
  - `POST /desktop/v1/tenants/enroll`（4 KiB 与严格 JSON 校验、`Client-Id` 头/体一致性核对、幂等注册与原证核验）
  - `/desktop/v1/*` 桌面鉴权（`hht.` 令牌 + `Client-Id` + 版本 `1`）、受控租户 Worker 懒启/隔离、逐跳剥离与受认证 HTTPS 转发、`/desktop/v1/connection` 租户身份复核
- **明确留后续（S2.4–S2.8）**：
  - `/updates/latest.json`、`/updates/portable/latest.json`、`/updates/packages/*`：返回 `501 NOT_IMPLEMENTED`
  - 带 `Authorization` 的 `/api/v1/*` 与 `/mcp*`：先对缺失令牌、根令牌及 `hht.` 桌面令牌执行 fail-closed `401 UNAUTHENTICATED`，其余连接器/Receiver 凭证在 `NativeCredentialResolver` 与业务路由就绪前明确返回 `501 NOT_IMPLEMENTED`（绝不拉起 Worker 或盲扫 SQLite）
  - WebSocket 升级（Browser Preview）：先执行 `Host`/`Origin` 与凭据校验，随后返回 `501 Not Implemented`
  - 网关入口 CLI 接管与真实 Worker 桌面 RPC 业务处理由后续独立切片接入（当前以 `startStorageWorkerHost({ onRequest })` 对接合成与真实探针 Worker）
