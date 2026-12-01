# 独立根网关入口与隔离验证 (`test/standalone-gateway/`)

本目录验证 `Hub/server-node/src/standalone/gateway.mjs` 根网关入口的参数校验、默认 `worker.mjs` 路径解析、可重复隔离启动命令、租户注册、桌面请求转发、优雅停机、根锁释放与重启复用。

## 可重复隔离启动命令

```bash
cd Hub/server-node
node src/standalone/gateway.mjs --data-dir <隔离数据目录> --urls http://127.0.0.1:0
```

- 默认绑定动态回环端口 `http://127.0.0.1:0`，就绪后向 `stdout` 输出单行 JSON（包含 `url`、`port`、`pid`、`data_directory`、`token_file`、`worker_entry_path`，不含任何令牌或密钥正文）。
- 默认懒启动同目录约定的 `src/standalone/worker.mjs`；在本分支尚未合入兄弟分支的 `worker.mjs` 前，`gateway.test.mjs` 会同时验证缺失默认 worker 时的 fail-closed 行为，并通过独立测试夹具 [test-desktop-worker.mjs](test-desktop-worker.mjs) 验证完整租户隔离与 SQLite 查询转发链路；合入后自动切换验证默认 `worker.mjs` 端到端链路。
- 停机方式：POSIX 发送 `SIGTERM` / `SIGINT`，Windows 同会话执行 `node src/standalone/gateway.mjs --stop --data-dir <隔离数据目录>`；停机后自动关闭所有已启动租户 Worker、关闭 HTTP 监听并释放根 `server-instance.lock`，随后可用同一命令在原目录重复启动并复用已有租户与 SQLite 数据。

## 运行测试

```bash
cd Hub/server-node
npm run check
node --test test/standalone-gateway/*.test.mjs
```
