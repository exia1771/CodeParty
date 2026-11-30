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

