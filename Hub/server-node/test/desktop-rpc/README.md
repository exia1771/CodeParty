# 桌面 RPC 接线测试

本目录用**合成 handler** 验证 `src/desktop/rpc/` 的真实分发/绑定/封套行为。它不启动 HTTP 服务，不调用任何真实业务方法，也不代表业务迁移完成。

## 运行

在 `Hub/server-node/` 下：

```powershell
node --test "test/desktop-rpc/*.test.mjs"
```

```bash
node --test test/desktop-rpc/*.test.mjs
```

基础工程 `package.json` 仍只匹配 `test/*.test.mjs`；本工作包按约束未修改它，接入阶段需把本目录纳入测试 glob。

## 合成服务

`test/desktop-rpc/synthetic-service.mjs` 提供可复用 harness：

- `queries/GetProjectsAsync(System.Boolean)`：验证取消令牌在第一位时的注入、严格布尔绑定；
- `queries/GetMessageAsync(Guid,Guid)`：验证单条消息回执包装；
- `queries/GetMessagesAsync(Guid,String,Guid?)`：验证可空参数、分页消息回执与 history cards；
- `meta/GetMeta()`：验证能力字段和 attachment limit 裁剪；
- `admin/SetForegroundBranchesAsync(Guid,IReadOnlyList<Guid>)`：验证 UUID 列表绑定、取消令牌与 void Task 的 `{}` 响应。

`wiring.test.mjs` 另外注册真实的 `AddReceiverSkillCommand` + `CommandOptions` 合成 DTO binder，验证严格 snake_case DTO 字段、未知字段拒绝和完整分发链路。

## 覆盖

| 断言 | 说明 |
| --- | --- |
| 注册仅限固定 service/MethodKey，未知/重复/非法 response 拒绝 | `dispatcher.test.mjs` |
| `DesktopCall` 仅允许 `method`/`arguments`，拒绝注释、尾逗号、多余字段与错误类型 | `call`/`dispatchRaw` |
| 参数数量、必填 null、UUID（仅 D 格式）、原始数字词法（`1` 可，`1.0`/`1e0`/字符串拒绝）、数组、可空参数与 DTO 严格绑定 | `binding.test.mjs` / `dispatcher.test.mjs` |
| 未注册 DTO 类型返回 `UNSUPPORTED_CAPABILITY`，handler 不执行 | `binding`/`dispatcher` |
| 取消令牌按反射位置注入，void Task 输出 `{}` | `dispatcher.test.mjs` |
| 未注册/未迁移方法明确失败，无任意方法执行 | `dispatcher.test.mjs` |
| 业务错误保留 code/message/details/status；未预期错误 500 且不泄漏 | `dispatcher.test.mjs` |
| `meta` 每个能力字段、updates 基线语义、attachment staging 字段与 limits 按 effective capabilities 裁剪且不修改输入 | `projections.test.mjs` |
| history cards 同时要求 receipts/history/conversation_features，未实现裁剪时省略而非泄漏 | `projections.test.mjs` |
| Decimal/JsonElement 明确不支持，Double 原始数值边界固定 | `binding.test.mjs` |
| 非 void undefined 返回 500；合法 nullable null 成功；void Task 始终 `{}` | `dispatcher.test.mjs` |
| 消息回执只在生效时包装；history cards 需 page + receipts + history 生效 | `projections.test.mjs` |
| 合成 DTO handler 端到端分发 | `wiring.test.mjs` |

测试共 34 项。

## 未覆盖 / 后续接线

- 未实现 HTTP 路由、Bearer/Host/Origin、会话存在性与续租、租户路由、请求体上限；由后续网关负责。
- 未迁移真实业务 handler；所有合成 handler 仅为测试替身。
- 未为全部复杂 DTO 定义 binder；当前只支持 `SUPPORTED_PARAMETER_TYPES` 与调用方显式 `defineDto`。真实 DTO 需在迁移对应方法时按 C# 字段逐个定义并测试。
- 未实现所有 C# 响应投影；仅 `meta`、`message`、`message_page`。其余响应的 `response` 必须由 handler 显式提供 `project`。
- `int64` 限制在 JavaScript 安全整数范围；超出时明确失败，不静默截断。
- 未修改契约快照、其他模块或 `package.json`；未合并/推送。
