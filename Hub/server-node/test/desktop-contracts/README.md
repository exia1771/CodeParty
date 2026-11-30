# 桌面 RPC 契约等价测试与 C# 反射快照

本目录验证 `src/desktop/contracts/` 与 `99b367e` 的真实 C# 桌面 RPC 边界逐项等价，而不是只核对数量。

## 运行

在 `Hub/server-node/` 下执行（Node.js 24）：

```powershell
node --test "test/desktop-contracts/*.test.mjs"
node test/desktop-contracts/verify-desktop-contracts.mjs
node test/desktop-contracts/generate-desktop-contracts.mjs --check
```

```bash
node --test test/desktop-contracts/*.test.mjs
node test/desktop-contracts/verify-desktop-contracts.mjs
node test/desktop-contracts/generate-desktop-contracts.mjs --check
```

基础工程的 `package.json` 仍只匹配 `test/*.test.mjs`；本工作包按约束未修改它，接入阶段需把
`test/desktop-contracts/*.test.mjs` 加入测试 glob。

## 覆盖

| 断言 | 对照来源 |
| --- | --- |
| 6 个服务键、契约类型、155 个允许方法、48 个排除方法与反射快照逐项一致 | `DesktopProtocol.Services`、`IsDesktopMethod` |
| 每个 MethodKey 可由方法名 + 非取消令牌参数类型重建，重载不混淆 | `DesktopProtocol.MethodKey` |
| 参数名称/CLR 类型/顺序/CancellationToken/可选性/默认值/可空性一致 | C# 反射 `ParameterInfo` + `NullabilityInfoContext` |
| `Task<T>` 结果类型、`Task`、同步缓存方法标记一致 | C# 返回类型与 `RemoteServiceProxy` 缓存分支 |
| admin 已退役任务会话方法、commands 非三项方法、resources `SyncAsync` 不在 allowlist | `IsDesktopMethod` 与 `DesktopTransportTests` |
| 协议路径、版本、契约版本、会话/客户端/全部 opt-in 头常量准确 | `DesktopProtocol`、`DesktopMessageReceipts`、`AttachmentUploadProtocol` |
| 24 个协商头的版本、能力位与响应裁剪分组可追溯，且引用真实 `MetaEntriesView` 字段 | `DesktopEndpointExtensions.DesktopMeta/ResponseOptions` |
| 版本缺失/错误、opt-in 缺失/错误、大小写头名、`declared` 与 `effective` 分离 | `negotiateDesktopHeaders` 与 C# 头比较/版本门槛 |
| 仅 history cards、两者同时、receipts only、版本不支持时的生效结果 | `history_cards.requires` 与 C# 消息回执依赖 |
| client ID 的直连测试/多租户网关/注册端点/worker 情境要求 | `TenantGateway.ClientId`、注册一致性校验、`Program.cs` worker 校验 |
| 服务/方法/参数/返回值描述符递归冻结，无 handler/route/endpoint 字段 | 本工作包的非目标约束 |
| 已提交 `constants.mjs`/`methods.mjs` 与生成器逐字节一致，fixture 哈希/来源提交一致 | `generate-desktop-contracts.mjs`、`fixtures/capture.json` |

测试共 24 项；`verify-desktop-contracts.mjs` 额外提供可重复的独立校验程序（6 服务 / 155 方法 /
48 排除 / 3+24 头 / 77 能力字段）。

## fixtures 来源

`fixtures/csharp-desktop-contract.json` 是**真实 C# 反射输出**：

- 枚举 `DesktopProtocol.Services` 的接口方法，按 `IsDesktopMethod` 分成允许/排除两组；
- 记录 `MethodKey`、声明类型、返回类型、`Task`/结果类型、参数 `ParameterInfo` 与可空性；
- 反射三个协议类的 `const` 字段、`MetaEntriesView` 的 JSON 字段名与契约版本。

`capture/CaptureDesktopContract.cs.txt` 是临时 xUnit 模板；`capture-csharp-contract.mjs` 自动复制为
`TempDesktopContractDumpTests.cs`、只运行该测试并在 `finally` 删除。**不修改版本化 C# 测试项目。**

重新抓取（仓库根）：

```bash
node Hub/server-node/test/desktop-contracts/capture-csharp-contract.mjs \
  --source-commit <40 位 C# 提交 SHA> --captured-at <YYYY-MM-DD>
node Hub/server-node/test/desktop-contracts/generate-desktop-contracts.mjs
node Hub/server-node/test/desktop-contracts/verify-desktop-contracts.mjs
```

- 需要 .NET 10 SDK 与 Node.js 24；抓取只运行反射测试，不使用真实数据库或网络。
- 脚本重写 fixture 与 `capture.json` 的 SHA-256/字节数/数量；必须审查 diff，并同步
  `src/desktop/contracts/index.mjs` 的 `SOURCE_COMMIT`。
- 生成器会校验 fixture 中每个 MethodKey 能由参数类型重建；手工改 fixture 不能绕过测试。

## 未覆盖 / 后续接入

- 未实现 `/desktop/v1/rpc/{service}` 路由、Bearer/Host/Origin、会话存在性、请求体限制、DTO 严格反序列化、
  幂等、业务服务或响应裁剪；这些属于后续服务切片。
- 未为每个 DTO 生成 JSON Schema；参数/返回形态停留在 CLR 类型与可空性层面，避免复制 C# 契约定义。
- 未映射非 RPC 桌面端点（连接探测、会话、事件流、文件/附件分片、头像、浏览器帧、租户注册）与普通请求头
  （如 `Authorization` / `Accept-Language`）；本工作包只覆盖 `POST /desktop/v1/rpc/{service}`。
- 协商表是人工维护的语义映射：测试只校验常量、版本与 `MetaEntriesView` 字段引用，不能自动证明
  每个 `responseTrims` 路径与 C# 投影逐字段一致；C# 漂移需重新抓取并审查。
- 未修改 `package.json`、未启动服务、未推送或合并。
