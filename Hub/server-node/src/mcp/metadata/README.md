# Hub MCP 双面契约元数据（Node 24 ESM）

从 `4d5588c` 的 C# MCP 实现冻结出来的只读元数据模块，供第二阶段 Hub Node.js 服务复用：

- legacy `/mcp`：26 个工具的完整兼容面；
- 模型面 `/mcp/model`：17 个模型工具；
- `tool_help`：12 个规范主题、别名、按面可见的工具与内容。

本目录只有数据与纯查询函数，**不含**授权、路由、传输、业务处理或伪成功端点。真正接入服务时，必须由服务端把描述符绑定到与 C# 相同的认证、租户/分支/成员校验、幂等和审批实现。

## 文件

| 文件 | 内容 |
| --- | --- |
| `surfaces.mjs` | `/mcp`、`/mcp/model` 路径常量，17 项模型 allowlist，9 项机器控制工具，`isModelSurface`。 |
| `tools.mjs` | legacy 26 个 `{ name, description, inputSchema }`，逐字来自真实 C# `tools/list`。 |
| `topics.mjs` | `tool_help` 的 12 个规范主题、标题、摘要、工具、别名、规则与字段。 |
| `help.mjs` | 只读解析：索引、别名、未知主题、按面隐藏机器控制工具并收敛规则/字段。 |
| `index.mjs` | 公共入口：面注册表、工具查询、按面帮助与常量。 |
| `freeze.mjs` | 递归冻结，防止跨请求修改共享元数据。 |

## 用法

```js
import {
  LEGACY_TOOL_COUNT,
  MODEL_TOOL_COUNT,
  SURFACES,
  getTool,
  getToolHelp,
  getToolHelpIndex,
  isModelSurface,
  listTools,
  listToolNames,
} from './mcp/metadata/index.mjs';

listTools('legacy');            // 26 个冻结工具描述符
listToolNames('model');         // 17 个模型面工具名
getTool('model', 'inbox_read'); // null（模型面不暴露）
getToolHelp('model', 'runtime');// tools: []，注明不可调用
getToolHelpIndex('legacy');     // 12 个主题索引
isModelSurface('/mcp/model/');  // true
```

`resolveToolHelp(topic, availableTools)` 由 `help.mjs` 导出，不在 `index.mjs` 中（`index.mjs` 的 `getToolHelp` 是面绑定封装），便于将来把实际已注册的工具集合传入：

```js
import { resolveToolHelp } from './mcp/metadata/help.mjs';
```

`availableTools == null` 表示不做面过滤。Receiver 本地工具（`attachments_*`、`web_*`、`browser_*`、`memory_*`、`extension_activate`）在帮助中始终视为需绑定后才能声明可用，模块本身不探测能力。

## 来源与更新

- 来源提交：`4d5588ce870114a32c95102ecbde3caa98122312`。
- 对照 C#：`HarnessHubMcpSurfaces.cs`、`HarnessHubMcpTools*.cs`、`McpToolHelpCatalog`，以及
  `McpModelSurfaceTests` / `McpToolHelpTests` 与 `Hub/docs/contracts/mcp-tool-help.md`。
- `tools.mjs` 与 `topics.mjs` 由真实 C# 输出生成，**不要手工编辑条目**。重新抓取并重建：

  ```bash
  node Hub/server-node/test/mcp-metadata/capture-csharp-snapshots.mjs --source-commit <SHA>
  node Hub/server-node/test/mcp-metadata/generate-metadata-modules.mjs
  node Hub/server-node/test/mcp-metadata/generate-metadata-modules.mjs --check
  ```

  快照、校验和与限制见 [`test/mcp-metadata/README.md`](../../../test/mcp-metadata/README.md)。

## 边界

- 不定义 HTTP/MCP 路由、鉴权、会话、幂等或审批；不提供 `handler`/`execute`/endpoint 字段。
- 不修改 `package.json`；文件使用 `.mjs`，在 Node 24 下独立可加载。
- 与**冻结快照**的等价性由对照测试保证；C# 侧后续漂移不会自动发现，必须重新抓取并审查 diff。真实服务接线、认证和调用行为仍须在接入切片中验证。
