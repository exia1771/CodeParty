# S2.3 根网关测试说明 (`test/gateway/`)

本测试套件验证 `Hub/server-node/src/gateway/` 在多租户回环宿主组合下的行为，独立使用 `os.tmpdir()` 临时目录与合成数据，不接触现行 CLI/服务脚本或生产目录。

## 测试覆盖

- **[http-guards.test.mjs](http-guards.test.mjs)**：非回环明文监听在落盘前拒绝、Host 白名单与 Origin 阻断、协议版本（`409`）/Bearer/Client-Id 校验、逐跳与 `X-HarnessHub-Worker-Key` 剥离注入、公共 `MetaView` 不伪造未启能力，以及 `Accept-Language` 本地化与 `retryable` 错误格式。
- **[tenant-gateway.test.mjs](tenant-gateway.test.mjs)** + **[synthetic-gateway-worker.mjs](synthetic-gateway-worker.mjs)** + **[synthetic-gateway-runner.mjs](synthetic-gateway-runner.mjs)**：基于真实 `startStorageWorkerHost({ onRequest })` 启动受控 SQLite 租户 Worker，端到端验证根锁互斥、遗留根库哨兵不被修改、`bootstrap`/`enroll` 幂等与权限隔离、零预启 Worker、双租户桌面探测与 SQLite 隔离、`hub_instance_id` 重启保持、`/desktop/v1/connection` `tenant_id` 防串租户、禁止绕过网关直连 Worker、未实现端点（`/updates/*`、认证 `/api/v1/*`、`/mcp*`、WS 升级）诚实返回 `401`/`501` 且不误启 Worker、`stop()` 清理失败保留根锁与可重试性、停止中拒写及在途注册收敛后再放锁、启动回滚异常保留，以及默认配置下 POSIX `SIGTERM` 与 Windows 命名停机事件自动完成整体（Worker、监听器、根锁）收口。

## 运行方式

```bash
cd Hub/server-node
npm run check
node --test "test/**/*.test.mjs"
```
