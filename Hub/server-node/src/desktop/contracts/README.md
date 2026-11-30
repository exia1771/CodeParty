# Hub 桌面 RPC 契约映射（Node 24 ESM）

从 `99b367e` 的真实 C# 桌面边界冻结出来的只读契约映射，供第二阶段 Hub Node.js 服务复用：

- 固定 6 个服务、155 个允许方法、48 个显式排除方法；
- 每个方法的 CLR `MethodKey`、参数顺序/类型/可选性/默认值/可空性、`Task<T>`/`Task`/同步缓存返回形态；
- 桌面协议路径、版本、会话/客户端头，以及 24 个 opt-in 协商头的能力位与响应裁剪映射。

本目录**只有数据与纯查询函数**，不含 HTTP 路由、鉴权、会话、DTO 校验、业务处理、工具执行或伪成功实现。

## 文件

| 文件 | 内容 |
| --- | --- |
| `constants.mjs` | 由 C# 反射生成的协议常量（`DesktopProtocol`、`DesktopMessageReceipts`、`AttachmentUploadProtocol`）与 `CONTRACT_VERSION`。 |
| `methods.mjs` | 由 C# 反射生成的服务/方法 allowlist、MethodKey、参数与返回形态、排除方法。 |
| `protocol.mjs` | 语义化的路径/版本/封套、核心头、24 个协商头映射与纯 `negotiateDesktopHeaders`。 |
| `index.mjs` | 公共入口：服务/方法查询、MethodKey 重建、wire 参数、常量与协商函数。 |
| `freeze.mjs` | 递归冻结共享元数据。 |

## 用法

```js
import {
  DESKTOP_PROTOCOL,
  DESKTOP_SERVICE_KEYS,
  buildMethodKey,
  getMethod,
  getMethodsByName,
  getService,
  listMethods,
  negotiateDesktopHeaders,
  wireParameters,
} from './desktop/contracts/index.mjs';

DESKTOP_SERVICE_KEYS;                         // ['admin','queries','commands','meta','application','resources']
listMethods('commands').map((m) => m.methodKey);
getMethod('queries', 'GetParticipationContextAsync(System.Guid,System.Guid)');
getMethodsByName('queries', 'GetParticipationContextAsync'); // 重载
wireParameters(method);                       // 去掉 CancellationToken 的 wire 参数
buildMethodKey('GetMeta', []);                // 'GetMeta()'
negotiateDesktopHeaders(requestHeaders);      // 分别返回 declared / effective 能力，不执行调用
```

`cachedSync: true` 的 `meta/GetMeta()` 与 `application/GetApplicationInfo()` 在 C# 客户端由上次 Probe 缓存返回，不发起 RPC；未来服务端仍须按 C# 行为处理，不能把该标记当作可省略的授权或业务校验。

## 边界与后续接线约束

- **固定 allowlist**：服务键和方法键来自 `DesktopProtocol.Services` + `IsDesktopMethod`；拒绝任意 CLR 方法或实现类型名。未知服务在 C# 返回 `NOT_FOUND`，未允许方法返回 `UNSUPPORTED_CAPABILITY`。
- **MethodKey**：`Name(Type,Type,...)`，参数类型使用 CLR `Type.ToString()`，排除 `CancellationToken`。重载只能靠 MethodKey 区分；Node 侧应按映射查找，不按方法名模糊匹配。
- **参数形态**：`parameters` 保留反射顺序（含 `CancellationToken`）与 `position`；wire 参数按原顺序去掉取消令牌。必填/null/默认值规则须与 C# `DesktopCall` 绑定保持一致，但本模块不执行反序列化。
- **版本/协商**：`X-HarnessHub-Desktop-Version` 必须为 `1`；缺失或不匹配在 C# 返回 `UNSUPPORTED_CONTRACT_VERSION`。其余 opt-in 头按 `NEGOTIATED_HEADERS` 映射能力位与响应投影。
  `negotiateDesktopHeaders` 明确区分 `declaredCapabilities`（头值匹配，原始声明）与 `effectiveCapabilities`（版本受支持、依赖也生效）：版本不匹配时 declared 仍反映发送值，但 effective 全为 `false`；`history_cards` 只有在 `message_receipts` 同时生效时才 effective。缺失或无效声明表示关闭，不等同于授予权限。
- **Client ID 边界**：`CORE_HEADERS.client_id` 标为 `contextual`，不是所有传输都 optional。直连 `MapHarnessHubDesktopEndpoints` 的测试传输可省略；现行多租户根网关对 `/desktop/v1` 的正常桌面访问要求稳定 GUID，缺失/非法返回 `401 DESKTOP_UNAUTHORIZED`；租户注册端点允许省略该头，但提供时必须可解析且与请求体 `client_id` 一致；不匹配为 `403 FORBIDDEN`，缺失/非法身份仍按 `401 DESKTOP_UNAUTHORIZED`；worker 直连还要求与 worker 的 client ID 一致。映射只描述边界，不实现校验或路由。
- **未实现的 C# 行为**：Bearer 桌面令牌、Host/Origin、请求体上限、会话存在性与续租、DTO 严格反序列化（未知字段拒绝、数字不转字符串）、幂等、业务校验、错误信封和按头裁剪响应，都必须在接入切片中复用等价实现，不能由本模块伪造成功。
- `DESKTOP_RPC_ENVELOPE` 仅描述 `POST /desktop/v1/rpc/{service}` 的 `{ method, arguments }` 形状；未接入路由。
- `responseTrims` 是便于接线的语义分组名，不是 JSON Pointer；逐字段投影仍以 C# 实现为准。
- **范围仅限 RPC**：连接探测、会话续租/删除、事件流、文件/附件分片、头像、浏览器帧、租户注册等非 RPC 端点不在本映射内；`Authorization`、`Accept-Language` 等请求头也不属于 opt-in 协商表。
- 不修改 `package.json`，不启动服务，不读取凭据或用户数据。

## 来源与更新

- 来源提交：`99b367efe81064bfdb70133fc41de8940cf8b75f`。
- 对照 C#：`DesktopProtocol.cs`、`DesktopMessageReceipts.cs`、`AttachmentUploads.cs`、`IMetaQuery.cs`、`DesktopEndpointExtensions.cs`、`RemoteServiceFactory.cs` 与 `DesktopTransportTests.cs`。
- 重新抓取并重建（仓库根执行）：

  ```bash
  node Hub/server-node/test/desktop-contracts/capture-csharp-contract.mjs --source-commit <SHA>
  node Hub/server-node/test/desktop-contracts/generate-desktop-contracts.mjs
  node Hub/server-node/test/desktop-contracts/verify-desktop-contracts.mjs
  ```

- `constants.mjs` / `methods.mjs` 是生成文件，**不要手工编辑**。`protocol.mjs` 中的协商表是人工语义映射，测试只用 C# 常量与能力字段校验其引用，C# 行为变化仍须重新抓取并审查。
