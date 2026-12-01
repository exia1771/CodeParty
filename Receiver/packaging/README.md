# Receiver npm 打包

**简体中文** ｜ 返回接收端文档：[../README.md](../README.md)

本目录把 `Receiver/` 打成 `@codeparty/receiver` tarball，并审计真实产物。它不参与运行时；安装后的 Receiver 仍从 `scripts/receiver-cli.mjs` 启动，配置和状态继续写包外用户目录。

## 命令

```bash
# 在 Receiver/ 目录执行
node packaging/pack.mjs                 # 使用已有 ui/dist 打包
node packaging/pack.mjs --build-ui      # 先 npm ci + build ui/app
node packaging/pack.mjs --json          # 只输出 manifest JSON
node packaging/pack.mjs --require-entry # 集成后要求 CLI 入口已存在
node --test packaging/test/             # 打包、安装、只读与降级验收
```

产物在 `packaging/out/`：`codeparty-receiver-<版本>.tgz` 与 `manifest.json`（SHA-256、文件清单、来源 commit、Node 版本、`publishable`、警告）。`packaging/.stage` 是临时白名单目录，默认打包后删除；`--keep-stage` 可保留检查。

默认产物的 `publishable` 为 `false`：源码 `package.json` 仍是 `private`，且 CLI 入口尚未合入时不会生成可发布包。`--release` 必须与本轮 `--build-ui` 同时使用：它会先拒绝 `private` 或未提交的运行文件，再重建 `ui/dist`；缺失 CLI 入口或构建不是本轮产物时不会生成可发布包。

## 包内范围

`packaging/files.mjs` 只从 **`git ls-files` 的已跟踪文件** 里按正向规则选取，再合并本轮干净构建的 `ui/dist`。未跟踪的本地文件（`token.env`、`secrets.env`、`proxy.env`、配置备份、编辑器状态、下载包）无论叫什么都不会进入 tarball；新增运行文件需要先提交/暂存，再由正向规则收录。直接 `npm pack` 会被 `prepack` 拒绝，`pack.mjs` 的 staging 是唯一正式产物路径。

当前正向范围：

- `scripts/**`（旧服务脚本与运行时模块；排除 `scripts/test/**`）
- `common/**`（含 `common/hub/**`、`common/browser-preview` 的 `package.json`/lock）
- `ui/server.mjs`、`ui/sudo-*.mjs`、预构建 `ui/dist/**`
- 四个适配器的 `src/**`、`service.conf`、`config.example.json`、`package.json`、`program-management.mjs`、`managed-install.mjs`；`claude-code/package-lock.json`
- 根 `package.json`、npm 专用的 `packaging/npm-README.md`（打包为根 `README.md`）以及仓库的 `LICENSE`。仓库开发指南不进入 npm 包根目录。

`**/test/**`、`**/e2e/**`、`ui/app/**`、`node_modules`、VCS/编辑器隐藏文件、`config.json`、`.env`/凭据、`*.pem`/`*.key` 与日志不会进入正向清单。新增运行文件需要同时满足目录/扩展名规则并已被 Git 跟踪。

`ui/dist` 不提交源码仓库；打包前必须构建，否则 `pack.mjs` 直接失败而不是生成缺管理页的包。

## 可选重依赖

包不声明 `dependencies`/`optionalDependencies`。`playwright-core`（约 14 MB）与 `@anthropic-ai/claude-agent-sdk`（linux-x64 原生包约 340 MB）改为显式、可选安装到同一 npm prefix：

```bash
npm install -g playwright-core@1.65.1
npm install -g @anthropic-ai/claude-agent-sdk@0.3.319
```

原因：默认安装不应为一个可选能力付出数百 MB；且 SDK 只有 Linux 原生组件。`common/browser-preview.mjs` 的 `browserPreviewStatus()` 与 `claude-code/src/sdk-package.mjs` 的 `claudeSdkStatus()` 只读解析并返回 `available`、`installedVersion`、`expectedVersion`、`code`、`reason`，供 CLI/管理页展示；不做隐式安装、不写程序目录。源码布局仍兼容：从适配器目录向上解析，`claude-code/node_modules` 与仓库检出照常可用。

## 验收与 CI

`packaging/test/package.test.mjs` 会：

1. 运行真实 `npm pack`，断言必需文件在、测试/前端源码/凭据不在，且体积合理；
2. 用真实 `npm install -g --prefix <隔离目录>` 装进全局布局，确认包位于 `lib/node_modules`（Windows 为 `node_modules`）、程序树自包含；
3. 在同一 prefix 放入 pinned 可选依赖，从任意 cwd 解析成功；在另一个 prefix 放置时断言明确缺失，不谎报；
4. 覆盖版本不匹配的 `VERSION_MISMATCH`；
5. 在 POSIX 把全局安装目录设为只读后再加载管理页入口与状态探测；
6. 运行 npm 生成的全局命令入口；`scripts/receiver-cli.mjs` 尚未合入时明确 skip，合入后执行 `--help`，并用 `up` 启动 loopback 管理页、读取构建后的静态资源后退出。

CI 的 Receiver Linux/Windows 任务在构建 `ui/dist` 后运行该测试。两分支集成后，用 `--require-entry` 再打一次包，确认 `bin` 指向的入口真实存在。

## 发布前检查

- `package.json` 版本、`engines` 与 `bin` 和最终 CLI 一致；`private` 在真正发布时移除。
- `node packaging/pack.mjs --require-entry` 通过，tarball 内 `scripts/receiver-cli.mjs` 存在且可执行。
- 在干净的 Linux 与 Windows 环境用 `npm install -g <tarball>` 安装，从任意 cwd 运行 `codeparty-receiver --help` 与 `up`（隔离数据目录、非默认端口）。
- 真实 Harness 联调不属于打包验收；不要把 mock 结果写成实际联调通过。
