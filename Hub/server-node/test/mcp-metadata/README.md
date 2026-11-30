# Hub MCP 元数据等价测试与 C# 快照

本目录验证 `src/mcp/metadata/` 与捕获自 `4d5588c` 的真实 C# MCP 输出逐项等价，而不是只核对工具数量。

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
| 面查找只接受 `legacy`/`model`；空值、大小写变体、原型链键等一致抛 `RangeError`，`getTool` 非字符串名称抛 `TypeError` | 本工作包的输入验证约定 |
| 描述符与帮助结果递归冻结，无 handler/endpoint 字段 | 本工作包的非目标约束 |
| 快照 SHA-256、字节数、来源提交与数量清单一致 | `fixtures/capture.json` |
| 已提交的 `tools.mjs` / `topics.mjs` 与生成器从快照重建的结果逐字节一致 | `generate-metadata-modules.mjs --check` 等价断言 |

测试共 32 项。这些断言会发现 **Node 元数据相对冻结快照** 的任何变化；C# 侧后续漂移不会被自动发现，
必须按下一节重新抓取并审查 diff。

## fixtures 来源

`fixtures/` 是**真实 C# 运行输出**，不是手写样例：

- `csharp-tools-{legacy,model}.json`：官方 `ModelContextProtocol` 客户端在隔离合成
  `ServerTestFixture` 世界上调用 `ListToolsAsync()`，按名称排序后保存
  `{ name, description, inputSchema }`。
- `csharp-tool-help-{legacy,model}.json`：同一客户端对索引和 12 个规范主题调用
  `tool_help`，保存原始响应对象（各 13 份）。
- `capture.json`：来源提交、C# 文件、抓取方式、日期、逐文件 SHA-256/字节数与数量。

## 重新抓取（可复现，无 CI）

抓取模板与脚本都在本目录内，不修改版本化的 C# 测试项目：

- `capture/CaptureMcpMetadataSnapshots.cs.txt`：临时 xUnit 测试模板，动态读取索引里的全部主题；
- `capture-csharp-snapshots.mjs`：把模板复制为 `TempMcpMetadataDumpTests.cs`，只运行该测试，
  然后在 `finally` 删除复制文件；
- `generate-metadata-modules.mjs`：从四个快照重建 `src/mcp/metadata/tools.mjs` 与 `topics.mjs`。

在仓库根依次执行：

```bash
# 1. 重新生成真实 C# 快照；显式记录来源提交，避免 provenance 漂移
node Hub/server-node/test/mcp-metadata/capture-csharp-snapshots.mjs \
  --source-commit <40 位 C# 提交 SHA> --captured-at <YYYY-MM-DD>

# 2. 从快照重建冻结的数据模块
node Hub/server-node/test/mcp-metadata/generate-metadata-modules.mjs

# 3. 只检查数据模块是否与快照一致（不改文件）
node Hub/server-node/test/mcp-metadata/generate-metadata-modules.mjs --check

# 4. 运行等价断言
cd Hub/server-node
node --test "test/mcp-metadata/*.test.mjs"
```

说明与限制：

- 需要 .NET 10 SDK 与 Node.js 24；抓取使用真实 SQLite/Kestrel 测试基础设施，写入系统临时目录。
- `--source-commit` / `--captured-at` 省略时保留 `capture.json` 中已有值；更新提交后还需同步
  `src/mcp/metadata/index.mjs` 的 `SOURCE_COMMIT`，测试会核对两者一致。
- 抓取脚本会重写四个 fixtures 与 `capture.json` 的 SHA-256/字节数/数量；必须审查这些 diff。
- 新增或删除帮助主题时，`generate-metadata-modules.mjs` 会拒绝生成并以明确错误提示先维护
  `topics.mjs` 的别名表，避免静默丢别名。
- 测试会拒绝被篡改、未登记或校验和不符的 fixture；不会因为只改数量断言而通过。

## 未覆盖 / 后续接入

- 未启动 Node MCP 传输、未接入认证/租户/分支/幂等/审批，也未执行任何真实工具；这些属于后续服务切片。
- 未在 Node 侧重新生成 schema（那样会偏离 C#）；schema 以快照为准。
- 未修改 `package.json`：接入 `Hub/server-node` 后，需要把
  `test/mcp-metadata/*.test.mjs` 加入该工程的 `npm test` glob（例如 `test/**/*.test.mjs`），
  并让服务入口从 `src/mcp/metadata/index.mjs` 读取描述符。
- 快照是静态契约：C# 元数据变更后必须重新抓取并审查 diff，不能只改数量断言。
