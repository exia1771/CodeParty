# 租户运行时基础测试说明

本测试套件独立位于 `Hub/server-node/test/tenant-runtime/`，不改动 `package.json`。

## 运行方式

```bash
cd Hub/server-node
npm run check
npm test
node --test "test/tenant-runtime/*.test.mjs"
```

所有测试均使用 `os.tmpdir()` 下的合成凭据与隔离临时目录，并在结束或异常时自动销毁子进程与临时目录，不接触既有 C# 运行数据目录。

- **`windows-security.test.mjs`**：同时覆盖跨平台脚本/命令/stdin 秘钥隔离与 fail-closed 单测（Linux 与 Windows 均执行），以及原生 Windows NTFS DACL、`icacls` 拒绝宽权限和 junction 拦截集成测试（仅 Windows 宿主机执行）。
- **`stop-signal.test.mjs`**：覆盖 `ServerStopSignal.cs` 事件名哈希对齐、Windows 命名事件/进程树 PowerShell 脚本（含 `WaitForExit` / `HasExited` / `remaining` 失败传递）与脱敏单测、进程身份隔离与 PID 重用防护、POSIX `SIGTERM` 停机，以及原生 Windows `EventWaitHandle` 同会话 `--stop` 信号集成测试（仅 Windows 执行）。
- **`tenant-workers-lifecycle.test.mjs`**：覆盖冷启动隔离、默认生产配置（不强制开启 `alwaysSweepDescendants`）下的优雅退出/超时强杀/管道孤儿回收/崩溃清理及外部无关进程隔离、以及合成故障注入（根进程强杀失败、`remainingPids`/树清理失败保留 `slot.worker` 并阻断维护重入、诊断流有界收敛销毁、`#waitReady` + 停机双故障信号量释放与 `stopAll` 重试恢复）。

