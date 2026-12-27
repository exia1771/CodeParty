# 接收端管理页（前端源码 `Receiver/ui/app`）

**简体中文** ｜ [English](README.en.md) ｜ 返回接收端总览：[../../README.md](../../README.md) ｜ 返回总入口：[../../../README.md](../../../README.md)

本目录是 Receiver 本地管理页面（**Code Party · Receiver Web UI**）的前端源码，由 `harnesshub-receiver-console.service`（Linux / WSL2）或当前用户的登录后台进程（Windows）提供；手动 `bash scripts/service.sh ui` / `node .\scripts\windows-service.mjs ui` 仍可用于首次安装前或调试。（基于 Vite + Preact + `@preact/signals` + TypeScript）。页面完整支持**简体中文**与 **English**（默认跟随浏览器首选语言，手动切换持久化到 `localStorage['receiver-ui-lang']`，并支持 `?lang=en` / `?lang=zh-CN` 预览而不改写已保存偏好）。以下所有命令均在 **`Receiver/` 目录**下执行（从仓库根目录先 `cd Receiver`）。

首页提供接收端卡片和列表，可按状态筛选、按名称或最近活动排序。点击实例打开右侧抽屉，顶部可以切换实例或展开至全屏。按 Esc 返回首页，直接访问 `#/<目标>/<页签>` 仍打开对应实例。窄窗通过左上角按钮打开导航。主题、语言和快捷键位于右上角设置中。

## 构建与测试

**公开源码仓库不提交 `ui/dist/` 构建产物。** 首次启动管理页前，或修改本目录前端源码后，必须在 `Receiver/` 目录下执行构建：

- **Windows PowerShell**（使用 `npm.cmd` 避免 `npm.ps1` 执行策略限制）：
  ```powershell
  npm.cmd --prefix ui/app ci
  npm.cmd --prefix ui/app run build
  node --test ui/test/server.test.mjs ui/test/service.test.mjs
  ```
- **Linux / WSL2 Bash**：
  ```bash
  npm --prefix ui/app ci
  npm --prefix ui/app run build
  node --test ui/test/server.test.mjs ui/test/service.test.mjs
  ```

构建完成后无需重启已打开的管理页后台服务，直接刷新浏览器即可生效（`ui/server.mjs` 在每次请求时重新读取 `ui/dist/index.html`）。若修改了 `ui/server.mjs` 或 `scripts/` 后台脚本，Linux / WSL2 执行 `sudo systemctl restart harnesshub-receiver-console.service`；Windows 结束正在运行的 `node .../ui/server.mjs` 进程后重新执行 `install` / `start`（或重新登录）；手动前台启动时仍在原终端按 `Ctrl+C` 后重启。

## 独立演示服务（Mock Server）

如需在不连接真实系统服务、不触碰本机真实配置的前提下预览界面或调试中英文交互，可在 `Receiver/` 目录下运行内置演示服务（需先构建 `ui/dist/`）：

```bash
node ui/app/scripts/mock-server.mjs                                    # http://127.0.0.1:5629/
node ui/app/scripts/mock-server.mjs --empty --port 5630                # 预览首次使用的空状态引导页
node ui/app/scripts/mock-server.mjs --ready                            # 所有合成实例均为就绪状态
node ui/app/scripts/mock-server.mjs --lang en                          # 指定初始演示语言（auto | zh-CN | en，或访问 ?lang=en）
```

`scripts/mock-server.mjs` 使用纯内存模拟状态与演示动作，不会修改任何本机接收端实例。

## 可选浏览器验收检查

构建前端后，在 `Receiver/` 目录运行 `ui/test/admin-readiness-browser.test.mjs`，验证 420 CSS 像素窄窗中的实际渲染与操作。两个环境变量分别指向已有的本机 Playwright Core ESM 入口（`index.mjs`）和 Chromium 可执行文件；检查本身不安装依赖。

```bash
RECEIVER_UI_TEST_BROWSER_MODULE=/absolute/path/to/playwright-core/index.mjs \
RECEIVER_UI_TEST_BROWSER_BIN=/absolute/path/to/chromium \
node --test ui/test/admin-readiness-browser.test.mjs
```

Windows PowerShell 使用 `$env:RECEIVER_UI_TEST_BROWSER_MODULE`、`$env:RECEIVER_UI_TEST_BROWSER_BIN` 设置同名变量后运行 Node；WSL 的临时浏览器配置目录（`TMPDIR`）须位于 Linux 文件系统，勿使用 Windows 挂载盘。两个变量均未设置时明确跳过；均已设置时浏览器启动失败即为测试失败，不计作跳过。

检查通过实际本机 HTTP 服务提供构建产物，使用纯内存模拟动作，覆盖更新确认前键盘取消、明确未提交失败及原服务恢复、回执未确认时保留维护状态，以及跟随本机配置版本冲突后恢复保存且不自动重启。它不使用真实 Harness、凭证、公共下载、安装器或系统服务；实际 OS 输入/DPI、安装和系统托管仍须独立验收。

## 目录结构

| 位置 | 内容 |
| --- | --- |
| `src/store.ts` | 状态快照、当前选中实例与页签路由（`#/<目标>/<页签>`）、串行写操作与自动刷新、通知提示、确认弹窗与语言偏好。 |
| `src/drafts.ts` | 按「实例 × 编辑器」隔离保存未提交草稿，切换实例或页签不丢失，并在每次状态刷新时对账。 |
| `src/lib/draft.ts` | 草稿与配置版本（CAS）对账纯函数：未修改时自动跟随外部刷新，有本地修改且外部版本变化时提示冲突。 |
| `src/lib/settings.ts` / `extensions.ts` | 模型目录、费用单价、扩展定义与共享 MCP 本机绑定的表单 ↔ JSON 转换与前端校验。 |
| `src/lib/logs.ts` | 解析 `journalctl -o short-iso` 与接收端结构化 JSON 日志行。 |
| `src/tabs/` | 五个实例主工作区页签：概览、模型与费用、MCP 与 Skill、凭据与代理、日志。「MCP 与 Skill」里的原生扩展目录只在该接入声明支持时显示；来自 Hub 的共享 MCP 本机绑定不依赖原生扩展目录。 |
| `src/dialogs/` | 添加接收端、接收端凭证、程序更新、Linux 管理员授权、命令面板（`Ctrl+K`）、操作确认、最近操作与快捷键帮助（`?`）。 |

`src/lib/` 仅使用可擦除的 TypeScript 类型语法，便于 `ui/test/server.test.mjs` 直接由 Node.js 导入测试。

## 安全与界面约束

- **默认 Hub 地址与配对模式约束**：`AddReceiver.tsx` 仅在目标地址等于启动管理页时的默认 `HUB_URL`（未设置时为 `http://127.0.0.1:5617`）时开放 `hhr_`「发现好友」模式；在对话框中改为自定义地址将强制要求使用已有好友的「接入 Token」。
- **严格 CSP 与本地资源**：启用 `script-src 'self'; style-src 'self'; font-src 'self'`，不使用内联脚本或内联样式标签；字体（Outfit）随包提供，不请求外部 CDN。
- **凭据单向写入**：接收端凭证、接入 Token、API Key 与单次 sudo 密码仅通过带一次性令牌校验的本机 POST 请求传入后台进程，页面与接口从不回显或持久化明文密钥。
- **显式模态确认**：所有破坏性操作或服务状态变更均通过模态弹窗明确标注操作对象与影响范围。
- **可访问性与降级**：毛玻璃效果仅用于侧栏、顶栏、弹窗与提示条；表格、代码/JSON 编辑器与日志区域采用不透明背景，并支持 `prefers-reduced-motion`、`prefers-reduced-transparency` 与高对比度模式降级。
