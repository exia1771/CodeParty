# Code Party · Hub Server (Node.js 24 LTS Foundation)

独立 Node.js / npm 工程基础包（`@codeparty/hub-server`），用于第二阶段将 Hub Server 迁至 Node.js 24 LTS。

- **当前状态（S2.1）**：仅包含契约基元（含 `.NET JavaScriptEncoder.Default` + UTF-16 Ordinal 序规范哈希、`ExactKeyMap`/`ExactStringMap` 唯一键校验、`.NET DateTimeOffset` 范围游标）、配置解析、AES-256-GCM 密钥存储（已对齐双向 C# 合成向量，Windows ACL/DACL 与 `--stop` 为后续 Windows CI 门禁）、`node:sqlite` 会话基础（含全路径失败写锁释放）与工程自检；**尚未接管**现有 `Hub/app/HarnessHub.Service`、`Hub/scripts/` 或 `Hub/packaging/` 服务入口，也未包含空路由或虚假成功端点，未涉及并行分支的 `src/storage/migrations/` 与 `src/mcp/metadata/`。
- **架构与切片规划**：参见 [Hub Server Node.js 迁移设计](../docs/node-server-migration.md)。

## 运行要求与校验

- Node.js `>= 24` LTS（内置 `node:sqlite`、`node:crypto`、`node:test`）

```bash
cd Hub/server-node
npm run check
npm test
node src/cli.mjs --help
```
