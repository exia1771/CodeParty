# Receiver 隔离浏览器预览引擎（`Receiver/common/browser-preview`）

**简体中文** ｜ [English](README.en.md) ｜ 返回公共层文档：[../README.md](../README.md) ｜ 返回接收端总览：[../../README.md](../../README.md)

本可选引擎用于在独立隔离的浏览器环境中打开当前绑定工作区内的指定本地 HTML 项目，并将其实时渲染画面同步到 Hub 的独立 **Browser Use** 观察窗口。它**不会**附着用户的日常浏览器、不访问任意外部网站、不暴露远程调试端口，也不读取用户的浏览器个人配置（Profile）。

在运行 Receiver 的主机上，进入 **`Receiver/` 目录**安装锁定的开源 Playwright Core 依赖：

- **Linux / WSL2 Bash**：
  ```sh
  npm ci --prefix common/browser-preview --ignore-scripts
  ```
- **Windows PowerShell**：
  ```powershell
  npm.cmd ci --prefix common/browser-preview --ignore-scripts
  ```

引擎优先使用已安装的 Playwright 隔离缓存 Chromium、Microsoft Edge 稳定版或 Google Chrome 稳定版。如果主机尚未安装兼容浏览器，可显式安装**隔离的 Playwright Chromium** 运行时（不会安装全局浏览器或触碰用户配置）：

```sh
npm exec --prefix common/browser-preview -- playwright-core install chromium
```

（Windows PowerShell 下将 `npm` 替换为 `npm.cmd`。）

在 Linux / WSL2 上，Chromium 需要常规宿主图形库与可用的 Chromium 沙箱；Receiver 不会自动安装系统级软件包或关闭浏览器沙箱，宿主依赖请参考 [Playwright 官方浏览器文档](https://playwright.dev/docs/browsers)。

准备完成后请重启对应接收端的原生会话。若未安装该可选依赖、缺少兼容浏览器、当前无绑定会话或 Hub 端不支持，`browser_open` 会明确返回不可用状态，而不会伪造渲染结果。
