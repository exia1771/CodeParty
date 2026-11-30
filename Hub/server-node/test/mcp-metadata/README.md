# Hub MCP 元数据等价测试与 C# 快照

本目录验证 `src/mcp/metadata/` 与 `4d5588c` 的真实 C# MCP 输出逐项等价，而不是只核对工具数量。

## 运行

在 `Hub/server-node/` 下执行（Node.js 24，内置 `node:test`）：

```powershell
node --test "test/mcp-metadata/*.test.mjs"
```

```bash
node --test test/mcp-metadata/*.test.mjs
```

基提交尚无 `Hub/server-node/package.json`；模块与测试全部使用 `.mjs`，因此不依赖 `"type": "module"`
也能独立运行。本工作包**未**创建或修改 `package.json`。

## 覆盖

| 断言 | 对照来源 |
| --- | --- |
| legacy 26 个工具的名称、描述、`inputSchema` 逐字段等于快照 | 真实 C# `tools/list`（`/mcp`） |
| 模型面恰好 17 个 allowlist 工具，且描述/schema 与 legacy 逐项相同 | `HarnessHubMcpSurfaces.ModelAllowlist`、`McpModelSurfaceTests.Model_surface_exposes_exact_allowlist_preserves_schemas_and_keeps_legacy_unchanged` |
| 26 = 17 + 9，机器控制工具不泄漏到模型面 | 同上 |
| 每个 schema 为 object、`required` 可解析、UUID 格式、数组 items、payload 保持无类型 | C# 参数签名与 `HarnessJson` 契约 |
| `decision_evaluate.questions` 是 typed array（id/kind/instructions 必填，options 含 id/description） | `EnsureTypedDecisionQuestionsSchema` 与模型面测试 |
| `tool_help` 索引 + 12 个主题的完整响应逐字段等于快照（两面各 13 份） | 真实 C# `tool_help`（`/mcp`、`/mcp/model`） |
| 模型面 `cards` 只剩 4 项、`runtime` 为 `[]` 并注明 not callable；legacy 保持 5/8 项 | `McpToolHelpTests`、`Tool_help_adapts_to_surface_without_changing_schema` |
| 省略/空白/index 别名返回同一索引；主题别名返回 `matched_alias` 且内容一致 | `McpToolHelpCatalog.Resolve` |
| 未知主题、超 128 字符不回显输入，固定返回 12 个可用主题 | `mcp-tool-help.md` §3 |
| 本地工具主题保留绑定/能力声明；`tool_help` schema 两面一致且无 `surface` 字段 | 契约 §3、§4 |
| 路径识别覆盖 `/mcp/model`、尾斜杠、大小写、查询串与非法子路径 | `IsModelSurface` |
| 描述符与帮助结果递归冻结，无 handler/endpoint 字段 | 本工作包的非目标约束 |
| 快照 SHA-256、字节数、来源提交与数量清单一致 | `fixtures/capture.json` |

测试共 27 项；任一 C# 描述、schema、帮助文本或面可见性变化都会使对照失败。

## fixtures 来源

`fixtures/` 是**真实 C# 运行输出**，不是手写样例：

- `csharp-tools-{legacy,model}.json`：官方 `ModelContextProtocol` 客户端在隔离合成
  `ServerTestFixture` 世界上调用 `ListToolsAsync()`，按名称排序后保存
  `{ name, description, inputSchema }`。
- `csharp-tool-help-{legacy,model}.json`：同一客户端对索引和 12 个规范主题调用
  `tool_help`，保存原始响应对象（各 13 份）。
- `capture.json`：来源提交、C# 文件、抓取方式、日期、逐文件 SHA-256/字节数与数量。
- 抓取使用临时 xUnit 测试，输出目录由 `HH_MCP_SNAPSHOT_DIR` 指定；该临时测试不进入交付，
  避免在 Node 工作包中引入 C# 测试依赖。抓取命令：

  ```bash
  HH_MCP_SNAPSHOT_DIR=<本目录>/fixtures \
    dotnet test Hub/server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj \
    --filter FullyQualifiedName~TempMcpMetadataDumpTests
  ```

重新抓取后必须同步更新 `capture.json` 的校验和；测试会拒绝被篡改或未登记的 fixture。

## 未覆盖 / 后续接入

- 未启动 Node MCP 传输、未接入认证/租户/分支/幂等/审批，也未执行任何真实工具；这些属于后续服务切片。
- 未在 Node 侧重新生成 schema（那样会偏离 C#）；schema 以快照为准。
- 未修改 `package.json`：接入 `Hub/server-node` 后，需要把
  `test/mcp-metadata/*.test.mjs` 加入该工程的 `npm test` glob（例如 `test/**/*.test.mjs`），
  并让服务入口从 `src/mcp/metadata/index.mjs` 读取描述符。
- 快照是静态契约：C# 元数据变更后必须重新抓取并审查 diff，不能只改数量断言。
