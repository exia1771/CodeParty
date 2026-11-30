# Hub 桌面 RPC 分发与绑定（Node 24 ESM）

基于 `main=ea483c6` 已合入的固定桌面契约，实现**库级** RPC 切片：

- 仅允许 `DesktopProtocol.Services` 中已注册的 service + CLR `MethodKey`；
- 严格解析 `DesktopCall`，精确校验参数数量并注入 `CancellationToken`；
- 对原始 JSON 与 DTO 做严格绑定，未注册的复杂 DTO **显式不支持**；
- 输出 C# 形状的成功结果或 `{ request_id, error }` 错误封套；
- 支持 `meta` 与消息回执两类按生效能力裁剪的响应；
- 仅执行调用方显式注册的 handler，没有反射、任意方法查找或伪成功。

本目录不安装 HTTP 路由、认证、会话、租户路由、请求体限制或业务服务。这些仍由后续网关切片负责。

## 文件

| 文件 | 内容 |
| --- | --- |
| `call.mjs` | 严格 `DesktopCall` 解析（仅 `method`/`arguments`，拒绝注释、尾逗号与多余字段）。 |
| `binding.mjs` | CLR 参数绑定、UUID/数字/数组/可空/DTO binder、取消令牌注入。 |
| `dispatcher.mjs` | 固定 allowlist handler 注册、分发、错误封装与响应投影。 |
| `projections.mjs` | `meta` 能力字段/附件限额裁剪、消息回执包装。 |
| `errors.mjs` | 成功/错误封套与 request id。 |
| `index.mjs` | 公共入口。 |

## 用法

```js
import {
  createBinderRegistry,
  createDesktopRpcDispatcher,
  defineDto,
  stringBinder,
} from './desktop/rpc/index.mjs';

const command = defineDto({
  name: 'HarnessHub.Contracts.Receivers.AddReceiverSkillCommand',
  fields: {
    path: { binder: stringBinder },
    display_name: { binder: stringBinder, required: false, allowsNull: true },
  },
});
const binders = createBinderRegistry({
  'HarnessHub.Contracts.Receivers.AddReceiverSkillCommand': command,
});

const dispatcher = createDesktopRpcDispatcher({
  binders,
  handlers: [{
    service: 'admin',
    methodKey: 'AddReceiverSkillAsync(System.Guid,HarnessHub.Contracts.Receivers.AddReceiverSkillCommand,HarnessHub.Contracts.Commands.CommandOptions)',
    handle(args, context) {
      // args follows the full CLR parameter list, including the injected AbortSignal.
      return { path: args[1].path, request_id: context.requestId };
    },
  }],
});

const result = await dispatcher.dispatchRaw('admin', rawText, {
  requestId: 'req-...',
  capabilities: effectiveCapabilities, // from negotiateDesktopHeaders
  cancellationToken: request.signal,
  // Additional gateway-owned tenant/auth context is forwarded untouched.
});
// result => { status: 200, body } or { status, body: { request_id, error } }
```

## Handler 合约

- 注册项：`{ service, methodKey, handle, response? }`；`service`/`methodKey` 必须存在于合入的固定 allowlist，重复或未知目标直接拒绝。
- `handle(fullArguments, context)` 可同步或异步；`fullArguments` 与 C# 参数列表等长，`CancellationToken` 位于反射位置（`GetProjectsAsync` 的取消令牌在第一位，多数方法在最后）。
- `context` 至少含 `requestId`、`service`、`methodKey`、`method`、`capabilities`、`cancellationToken`，并保留网关传入的其他字段；不含凭据解析逻辑。
- `response`：`'json'`（默认，直接输出）、`'meta'`、`'message'`、`'message_page'` 或自定义 `project(result, context)`。
- handler 返回 `undefined` 且方法为 `Task`（void）时输出 `{}`，对齐 C#。

## 支持的类型与限制

`SUPPORTED_PARAMETER_TYPES` 是唯二无需 DTO 定义即可绑定的类型集合：

- `System.Guid`、`System.String`、`System.Boolean`、`System.Int32`、`System.Int64`、`System.Double`；
- `IReadOnlyList<Guid>`、`IReadOnlyList<String>`；
- 对应的 `Guid?`、`Int64?`、`Boolean?`。

`System.Decimal` 与 `System.Text.Json.JsonElement` **不在支持列表**：前者无法用 JS `Number` 保持定点精度，后者会丢失原始数字词素/大整数；当前明确返回 `UNSUPPORTED_CAPABILITY`，待精确定点/原始 JSON 表示接入后再支持。复杂契约 DTO 必须由调用方用 `defineDto` 注册精确字段，未注册类型同样明确拒绝。`int64` 超出 `Number.MAX_SAFE_INTEGER` 会被拒绝，避免静默精度损失；原始 JSON 的 `1.0`/`1e0` 不能绑定整数（与 `System.Text.Json` 一致），解析为对象的调用则由调用方保证数字形态。UUID 仅接受 `D` 形式（可大写）并归一化为小写；`N/B/P` 与 `System.Text.Json` 一样拒绝。

DTO binder 拒绝未知字段、缺失必填字段、必填 null 与类型不匹配；可选字段省略时保持省略。测试中的 DTO 是合成定义，不代表已迁移该业务 DTO。

## 错误与响应

- 成功：HTTP 200，body 为业务 DTO 本身（不额外包 `{data}`）；合法 nullable 结果可以是 `null`。
- 非 void handler 返回 `undefined` 视为接线错误，返回通用 500，不能以 200 缺失结果伪装完成；void `Task` 始终输出 `{}`，与 C# 相同。
- 错误：`{ request_id, error: { code, message, details, retryable } }`，状态由 `BusinessErrorStatus` 映射（如 `NOT_FOUND=404`、`VALIDATION_ERROR=422`、`UNSUPPORTED_CAPABILITY=422`、`INTERNAL_ERROR=500`）。
- 未知 service：`404 NOT_FOUND`；不在 allowlist 的方法：`422 UNSUPPORTED_CAPABILITY`；在 allowlist 但没有注册 handler：`422 UNSUPPORTED_CAPABILITY` 且消息明确 `not implemented`。
- 未预期异常只返回通用 500，不泄漏堆栈/原始消息；可选 `onInternalError` 仅用于本地诊断。
- `AbortError` 会重新抛出交给网关处理，不伪造成成功或普通业务错误。

## 能力输出

- `meta`：按 effective capabilities 清除 `MetaEntriesView` 能力字段；`attachment_staging` 未生效时同时清 `entries.attachment_staging` 并把四个 staging limit 置 0。`updates` 按 C# 特殊处理：effective header 时置 true，header 缺失/无效时保留业务基线，不按普通关闭能力清 false。
- `message` / `message_page`：`message_receipts` 生效时包装 `desktop_receipt_version`、`data`、`client_message_ids`；仅 `message_page` 且在 `history_cards` 与 `conversation_features` 都生效时附加 `history_cards`。C# 在 conversation_features 缺失时仍返回裁剪后的 history cards；本切片尚未实现 `InteractionView` 的裁剪，因此选择**省略**而不是泄漏未裁剪字段，需精确 history cards 的 handler 暂不接线。
- 其他 C# 响应投影（分支工作区、模型设置、后台任务详情、接收端组字段、决策规则、Key Vault 网站字段等）**未实现**，handler 必须显式提供 `project`，否则不要接线。

## 来源与更新

- 契约来源：`main=ea483c6`，固定映射见 `src/desktop/contracts/`。
- 本模块不修改契约快照；契约变化后先按 `test/desktop-contracts/README.md` 重新抓取，再调整 handler/binder。
- 测试：`node --test "test/desktop-rpc/*.test.mjs"`（在 `Hub/server-node/` 执行）。
