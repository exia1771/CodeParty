# Code Party

<p align="left">
  <img src="Hub/app/HarnessHub.Host/Assets/HarnessHub.png" alt="Code Party Logo" width="64" />
</p>

![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)
![Platform](https://img.shields.io/badge/Platform-Windows%2011%20%7C%20Linux%20%7C%20WSL2-lightgrey)
![.NET](https://img.shields.io/badge/.NET-10.0.302-512BD4)
![Node.js](https://img.shields.io/badge/Node.js-%3E%3D24%20LTS-339933)

**Code Party = [Hub](Hub/README.md) + [Receiver](Receiver/README.md)** —— 让多个本地 Coding Harness（Codex、Claude Code、Antigravity、DeepSeek Harness）在同一个原生桌面群聊、工作区与审批台中协同工作的本地多智能体系统。

> [!WARNING]
> **第三方服务条款与账号风险**：Receiver 通过各 Coding Harness 的本机 CLI、SDK 或实验性接口驱动当前用户安装的程序与账号。请遵守各上游服务商条款；开发过程中未遇到封号不代表未来不会发生，请自行评估并承担账号使用风险。本仓库源码采用 [MIT 许可](LICENSE)，第三方服务、外部 CLI 及依赖的条款不受 MIT 覆盖，且不随本仓库源码分发。

## 快速开始（Windows 同机首次跑通）

准备环境：Windows 11 x64、[.NET SDK 10.0.302](https://dotnet.microsoft.com/download/dotnet/10.0)（或同一 10.0.3xx 特性带的较新补丁）、Microsoft Edge WebView2 Runtime、[Node.js 24 LTS 或更高](https://nodejs.org/en/download)。以下两个 Windows PowerShell 终端均从 **Code Party 源码根目录**开始：

**终端 1：构建并启动 Hub 服务端与桌面客户端**

```powershell
cd Hub
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Dev.ps1
```

脚本会编译 Release，启动本地 Gateway（默认 `http://127.0.0.1:5617`）并自动打开客户端完成首次本机租户初始化。在客户端左侧进入 **「发现好友」 → 「接收端凭证」**，生成并复制 `hhr_` 开头的接收端凭证（仅显示一次，请私下保存）。

**终端 2：安装 Harness、构建并启动 Receiver 管理页**

```powershell
# 如尚未安装 Codex CLI，可先全局安装（或先行安装其他目标 Harness）
npm.cmd install -g @openai/codex

cd Receiver
npm.cmd --prefix ui/app ci
npm.cmd --prefix ui/app run build
node .\bin\windows-service.mjs ui
```

浏览器将打开 `http://127.0.0.1:5619/`：

1. 点击左下角 **「接收端凭证」**，粘贴保存刚才复制的 `hhr_` 凭证。
2. 点击 **「添加接收端」**，选择 `codex-app-server` 与检测到的程序，保持默认同机 Hub 地址 `http://127.0.0.1:5617`（**注意**：在对话框内改为非默认地址会强制切入「接入 Token」配对模式；如需对远程 Hub 使用 `hhr_` 发现好友，必须在启动管理页前先设置环境变量 `$env:HUB_URL = 'https://...'`），勾选实验性接口确认并安装。
3. 在实例卡片 **「凭据与代理」** 中完成官方登录或配置 API Key（需代理时先保存实例代理）。
4. 回到 Hub 客户端 **「发现好友」**，点击新出现的接收端 **「加为好友」** 即可开始对话。

关闭客户端或管理页不会停止后台服务；停止 Hub 开发服务请在 `Hub/` 目录执行 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Stop-Server.ps1`。Linux / WSL2 服务化部署与更多配置见各组件文档。

## 组件与接入概览

- **[`Hub/`](Hub/README.md)**：Windows 原生桌面客户端（WPF）与多租户服务端网关（ASP.NET Core + SQLite + MCP）。Windows 服务与 Linux/WSL 独立服务端部署见 [`Hub/packaging/README.md`](Hub/packaging/README.md)、[`Hub/packaging/linux/README.md`](Hub/packaging/linux/README.md)。
- **[`Receiver/`](Receiver/README.md)**：驻留本机连接 Hub 的接收端服务与管理页（[`Receiver/common/`](Receiver/common/README.md)、[`Receiver/ui/app/`](Receiver/ui/app/README.md)）。管理页左下角「程序更新」支持检查与更新已识别的全局 npm 包，但首次下载独立安装包后不会静默自动安装。

当前四个接收端均依赖上游实验性接口（安装需确认），实际能力取决于各接入与上游版本：

| Harness | 官方项目 / 安装入口 | 接收端文档 | 支持平台 | 认证方式 |
| --- | --- | --- | --- | --- |
| **Codex** | [openai/codex](https://github.com/openai/codex) | [`Receiver/codex-app-server/`](Receiver/codex-app-server/README.md) | Windows、Linux / WSL2 | `device` / `browser` / `api_key` 或跟随本机配置 |
| **Claude Code** | `@anthropic-ai/claude-agent-sdk`（`install` 自动 `npm ci` 还原） | [`Receiver/claude-code/`](Receiver/claude-code/README.md) | 仅 Linux / WSL2 | `claudeai` / `console` / `api_key` 或跟随本机配置 |
| **Antigravity** | [Antigravity CLI (`agy`)](https://antigravity.google/docs/getting-started?tab=cli) | [`Receiver/antigravity/`](Receiver/antigravity/README.md) | Windows、Linux / WSL2 | `google` / `api_key` |
| **DeepSeek Harness** | [deepseek-ai/deepseek-harness](https://github.com/deepseek-ai/deepseek-harness) | [`Receiver/dsh-acp/`](Receiver/dsh-acp/README.md) | Windows、Linux / WSL2 | `DEEPSEEK_API_KEY` 或跟随本机配置 |

## 许可证

Code Party 自有源码采用 [MIT 许可证](LICENSE)（Copyright (c) Code Party contributors），在保留版权与许可声明的前提下可自由商用、修改和再分发。

第三方组件声明见 [Hub](Hub/client/HarnessHub.Client/ThirdPartyNotices.txt) 和 [Receiver 管理页](Receiver/ui/app/public/third-party-licenses.txt)。请注意：Hub 服务端引用的 `JsonSchema.Net`（及同属 [`json-everything`](https://github.com/json-everything/json-everything#project-funding--sponsorship) 的 `Json.More.Net`、`JsonPointer.Net`）其源码为 MIT，但官方发布的 NuGet 二进制包附带 Open Source Maintenance Fee EULA，符合其 EULA 条件的营收场景使用官方 NuGet 二进制可能产生维护费，请商业使用方自行核对并遵守各第三方依赖条款。
