# Code Party

<p align="left">
  <img src="Hub/app/HarnessHub.Host/Assets/HarnessHub.png" alt="Code Party Logo" width="64" />
</p>

**简体中文** ｜ [English](README.en.md)

![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)
![Platform](https://img.shields.io/badge/Platform-Windows%2011%20%7C%20Linux%20%7C%20WSL2-lightgrey)
![.NET SDK](https://img.shields.io/badge/.NET_SDK-%3E%3D10.0.103-512BD4)
![Node.js](https://img.shields.io/badge/Node.js-%3E%3D24%20LTS-339933)

> [!NOTE]
> **坦白局**：我太懒了，所以这个项目从代码、测试到你现在看到的这篇文档，**全部都由 AI 生成**（没错，就是让它们在 Code Party 里自己写自己）。

与其在十几个终端标签页之间来回切窗口、复制报错和上下文，不如把你常用的 Coding Harness 请进同一个房间。

**Code Party = [Hub](Hub/README.md) + [Receiver](Receiver/README.md)**。在这里，不同的本地 Coding Harness 像性格各异的队友一样坐进同一处 Windows 原生桌面群聊：你可以 `@` 一位好友定下架构方案，让另一位接手前端或复核改动；在侧栏实时查看各自的工作面板、思考进度、分支 Worktree 与文件 Diff；遇到越界命令或敏感写入时，在聊天流里用一张审批卡当场拍板。

- **真机原声，不套壳模型**：每个 [Receiver](Receiver/README.md) 直接驱动你本机安装的官方 CLI 或 SDK，沿用各自的原生工具链、沙箱和账号体系，由好友通过 Hub MCP 工具亲自在群里发言。
- **同桌协作，边界分明**：群聊共享上下文与任务脉络，但每位好友拥有独立的配置目录、会话工作区、模型/思考档位和额度面板；还可以在多分支会话中并行推进不同思路。
- **中英双语，开箱即用**：Hub 桌面客户端与 Receiver 管理页均完整支持**简体中文**与 **English**。默认跟随系统或浏览器语言（中文环境显示中文，其余语言环境自动使用英文），也可随时在设置中手动切换。

## 目录

- [支持的接收端](#支持的接收端)
- [部署拓扑](#部署拓扑)
- [发布包下载](#发布包下载)
- [快速开始](#快速开始)
  - [启动 Hub 服务端](#启动-hub-服务端)
  - [启动 Hub 桌面客户端](#启动-hub-桌面客户端)
  - [启动 Receiver 管理页](#启动-receiver-管理页)
  - [添加接收端并加为好友](#添加接收端并加为好友)
- [更新并重启](#更新并重启)
- [界面掠影](#界面掠影一场-code-party-是如何运转的)
- [组件与开发文档](#组件与开发文档)
- [许可证](#许可证)

## 支持的接收端

以下接入均基于上游实验性接口（安装时需确认），实际能力随本机安装的 Harness 版本演进：

| Harness 好友 | 上游项目 / 安装入口 | 接收端文档 | 实际支持平台 | 认证方式 |
| --- | --- | --- | --- | --- |
| <img src="docs/images/icon-codex.svg" alt="" width="20" /> **Codex** | [openai/codex](https://github.com/openai/codex) | [`Receiver/codex-app-server/`](Receiver/codex-app-server/README.md) | Windows、Linux / WSL2 | `device` / `browser` / `api_key` 或跟随本机配置 |
| <img src="docs/images/icon-antigravity.svg" alt="" width="20" /> **Antigravity** | [Antigravity CLI (`agy`)](https://antigravity.google/docs/getting-started?tab=cli) | [`Receiver/antigravity/`](Receiver/antigravity/README.md) | Windows、Linux / WSL2 | `google` / `api_key` |
| <img src="docs/images/icon-deepseek.svg" alt="" width="20" /> **DeepSeek Harness** | [deepseek-ai/deepseek-harness](https://github.com/deepseek-ai/deepseek-harness) | [`Receiver/dsh-acp/`](Receiver/dsh-acp/README.md) | Windows、Linux / WSL2 | `DEEPSEEK_API_KEY` 或跟随本机配置 |
| <img src="docs/images/icon-minimax.svg" alt="" width="20" /> **MiniMax Code** | [MiniMax-AI/minimax-code](https://github.com/MiniMax-AI/minimax-code) | [`Receiver/minimax-code/`](Receiver/minimax-code/README.md) | Windows（实验性接线，未实机验证）、Linux / WSL2（协议探测） | `cn` / `global` 账号或 `api_key`（已实现，未实机验证） |

> MiniMax Code 的 Windows 平台已加入兼容 fixture，但尚未在真实 Windows 主机验证；Linux / WSL2 仅验证协议握手、`session/new` / `close`、MCP 校验、模型目录读取与假 peer 测试，真实账号 LLM 回合、`resume` / `cancel`、权限卡、图片和 OAuth 仍待验证。

> [!WARNING]
> **上游条款与账号风险**：Receiver 通过各 Coding Harness 的本机 CLI、SDK 或实验性接口驱动当前用户自己安装的程序与账号。请遵守各上游服务商条款并自行评估账号使用风险（开发过程中未遇到封号不代表未来不会发生）。本仓库自有源码采用 [MIT 许可](LICENSE)；第三方服务、外部 CLI 及依赖的条款不受 MIT 覆盖，也不随本仓库分发。

## 部署拓扑

![Code Party 部署拓扑图](docs/images/deployment-topology.png)

## 发布包下载

从 [GitHub Releases](https://github.com/exia1771/CodeParty/releases) 下载独立的自包含发布包：

| 文件 | 用途 |
| --- | --- |
| `HarnessHub-Portable-<版本>-win-x64.zip` | Windows 10/11 x64 便携桌面客户端；解压到当前用户可写目录，运行 `HarnessHub.Host.exe` |
| `HarnessHub-Server-<版本>-win-x64.zip` | Windows x64 独立服务端；解压后在终端运行 `HarnessHub.Service.exe` |
| `HarnessHub-Server-<版本>-linux-x64.tar.gz` | Linux x64 / WSL2 独立服务端；解压到 Linux 原生目录，运行 `./HarnessHub.Service` |

三个包均自带 .NET 运行时，桌面客户端还需要 WebView2 Runtime。不再发布 Windows 安装器；Receiver 单独通过 npm 安装（`npm install -g @codeparty/receiver`）。Windows 10 为目标平台，实际运行需满足 .NET 10 与 WebView2 系统要求。

普通安装请继续阅读[快速开始](#快速开始)，源码开发参见下方组件文档。

## 快速开始

普通用户直接使用上面的发布包与 npm 包，无需克隆仓库、编译源码或安装 .NET SDK。桌面客户端需要 Windows 10/11 x64 和 WebView2 Runtime；服务端运行在 Windows x64 或 Linux x64 / WSL2；Receiver 需要 Node.js 24+ 与 npm。各组件可部署在同一电脑或不同电脑。

### 启动 Hub 服务端

已有可连接的 Hub 服务端时跳过此步骤。选择对应系统的服务端发布包，完整解压到独立目录。

**Windows PowerShell**（在解压目录中）：

```powershell
.\HarnessHub.Service.exe
```

**Linux / WSL2**（在 Linux 原生目录中解压并运行）：

```bash
mkdir -p ~/harnesshub-server
tar -xzf HarnessHub-Server-0.1.0-linux-x64.tar.gz -C ~/harnesshub-server
cd ~/harnesshub-server
./HarnessHub.Service
```

请按实际下载版本替换文件名，提前创建解压目录。默认地址 `http://127.0.0.1:5617`，默认数据目录为 Windows 的 `%LOCALAPPDATA%\HarnessHub` 或 Linux 的 `~/.local/state/harnesshub`。终端实时显示日志，按 `Ctrl+C` 停止。自定义地址、数据目录、可选系统服务及 HTTPS 配置见 [Windows 部署](Hub/packaging/README.md) / [Linux 部署](Hub/packaging/linux/README.md)。

### 启动 Hub 桌面客户端

1. 下载 Windows Portable Client ZIP，完整解压到当前用户可写目录，双击 `HarnessHub.Host.exe`（需要 WebView2 Runtime）。
2. 打开 **全部设置 → 连接服务**，填入服务端地址；同机运行默认填 `http://127.0.0.1:5617`。
3. 将服务端数据目录生成的 `desktop-access-token` 文件内容填为初始凭据，点击「测试连接」，再点击「保存并连接」。凭据务必保密；跨电脑连接需配置 HTTPS。

以后直接打开客户端即可，已保存的连接无需重复注册。退出客户端不会停止服务端。

### 启动 Receiver 管理页

在安装了 Node.js 24+ 的电脑上执行：

**Windows PowerShell**

```powershell
npm.cmd install -g @codeparty/receiver
codeparty-receiver.cmd up
```

**Linux / WSL2**

```bash
npm install -g @codeparty/receiver
codeparty-receiver up
```

打开默认管理地址 `http://127.0.0.1:5619`。如果同机 Windows 和 WSL2 同时运行 Receiver，可为其中一个指定 `up --port 5620`。保持终端打开，按 `Ctrl+C` 停止。

远程或自定义端口的 Hub 可在启动时指定 `up --hub-url <url>`，或设置 `HUB_URL`。老版本系统服务应先停止，避免同一实例被重复接管。更多用法见 [Receiver 文档](Receiver/README.md)。

### 添加接收端并加为好友

1. 在 Hub 桌面客户端左侧打开 **「发现好友 → 接收端凭证」**（**Discover Friends → Receiver Credential**），生成并复制 `hhr_` 开头的凭证（仅显示一次）。
2. 在 Receiver 管理页左下角打开 **「接收端凭证」**，粘贴并保存该凭证。
3. 点击 **「添加接收端」**（**Add Receiver**），选择 Harness 类型及程序路径，将配对模式选为 **「发现好友」**（**Friend Discovery**），确认实验性接口并安装。
4. 在实例的 **「凭据与代理」**（**Credentials & Proxy**）完成官方登录或录入 API Key（如需代理，先保存代理设置）。
5. 回到 Hub 客户端 **「发现好友」**，点击 **「加为好友」**（**Add Friend**）即可开始聊天。

无图形环境可[直接使用 Receiver 命令行安装和登录](Receiver/README.md#linux--wsl2-命令行管理)。

### 停止服务与日常使用

- 关闭客户端或管理页不会停止服务端或 Receiver。重新打开客户端 EXE 或管理页即可。
- 前台 Hub Server、Receiver 分别在对应终端按 Ctrl+C 停止；系统服务按部署文档管理。

## 更新并重启

- **Hub Client**：在「全部设置 → 应用更新」检查更新，或下载新 Portable ZIP 解压到可写目录。应用内更新只替换客户端程序文件。
- **Hub Server**：停止旧服务，备份数据目录，从 Release 下载对应平台的新 Server 包，解压到新程序目录后使用原数据目录启动。系统服务更新前先停止并备份，详见部署文档。
- **Receiver**：停止前台 Receiver 后执行 `npm install -g @codeparty/receiver@latest`（Windows PowerShell 使用 `npm.cmd`），再执行 `codeparty-receiver up`。程序更新保留本地配置与数据。

源码开发及未发布版本的构建方式见 [Hub 开发文档](Hub/README.md) 和 [Receiver 打包文档](Receiver/packaging/README.md)。

## 界面掠影：一场 Code Party 是如何运转的

![Hub 群聊协作主界面（浅色主题）](docs/images/hub-chat-light.png)

在 **Hub 桌面端**，聊天流只是冰山一角。右侧的**实时工作面板**会把每位好友当前的任务步骤（如 `Step 3 of 8`）和改动文件的行级增删实时铺开；想尝试另一种解法时，无需打断正在干活的队友，随时拉起**多分支并发会话**各自推进：

| 实时工作面板与改动文件统计 | 多分支并发会话与好友状态 |
| --- | --- |
| ![Hub 工作面板与改动文件](docs/images/hub-workspace-light.png) | ![Hub 多分支并发会话](docs/images/hub-branches-light.png) |

在 **「全部设置 → 外观」** 中，主题、毛玻璃材质与**界面语言（跟随系统 / 简体中文 / English）**一处直达，切换后即时刷新中英文界面：

| 全部设置 · 外观（简体中文） | All Settings · Appearance (English) |
| --- | --- |
| ![Hub 全部设置与语言选项（简体中文）](docs/images/hub-settings-light.png) | ![Hub All Settings & Language (English)](docs/images/hub-settings-en-light.png) |

Browser Use 实时观察为默认关闭的实验性功能，可在 **「全部设置 → 实验室」** 启用；普通网页作品与网页草稿的预览不受此开关影响。

而在幕后，本机 **[Receiver 接收端驿站](Receiver/README.md)** 负责打理每位 Harness 好友的系统服务、就绪自检、程序更新，以及允许向 Hub 暴露的模型目录与 Token 费用估算单价（同样支持中英文随时切换）：

| Receiver 实例概览与就绪自检（简体中文） | Models & Pricing 模型目录与单价估算（English） |
| --- | --- |
| ![Receiver 管理页概览（简体中文）](docs/images/receiver-overview.png) | ![Receiver Models & Pricing (English)](docs/images/receiver-models.png) |

## 组件与开发文档

- **[`Hub/`](Hub/README.md)**：Windows 原生桌面客户端（WPF）与多租户服务端网关（ASP.NET Core + SQLite + MCP Streamable HTTP）。在 **「全部设置 → 外观」** 可切换界面语言（跟随系统 / 简体中文 / English）。Windows 服务化部署与应用内更新包见 [`Hub/packaging/README.md`](Hub/packaging/README.md)；Linux / WSL2 源码构建与 `systemd` 部署见 [`Hub/packaging/linux/README.md`](Hub/packaging/linux/README.md)。
- **[`Receiver/`](Receiver/README.md)**：驻留本机连接 Hub 的接收端服务、公共编排核心（[`Receiver/common/`](Receiver/common/README.md)，含可选 [Browser Preview 引擎](Receiver/common/browser-preview/README.md)）与本地管理页（[`Receiver/ui/app/`](Receiver/ui/app/README.md)）。管理页同样支持跟随浏览器语言或手动切换中英文。

开发或调整 MCP 工具、原生注册和会话提示时，请参考 [MCP 工具设计与上下文减负指南](Hub/docs/mcp-tool-design.md)。

GitHub Actions 对 PR 与 `main` 推送执行自动构建和测试，并为 `main` 生成开发版构建产物；推送正式版本标签（例如 `v1.0.0`）时生成 Windows 发行包，发布到 GitHub Releases。

## 许可证

Code Party 自有源码采用 [MIT 许可证](LICENSE)（Copyright (c) Code Party contributors），在保留版权与许可声明的前提下可自由商用、修改和再分发。

第三方开源组件声明见 [Hub 第三方声明](Hub/client/HarnessHub.Client/ThirdPartyNotices.txt) 与 [Receiver 管理页第三方声明](Receiver/ui/app/public/third-party-licenses.txt)。请注意：Hub 服务端引用的 `JsonSchema.Net`（及同属 [`json-everything`](https://github.com/json-everything/json-everything#project-funding--sponsorship) 的 `Json.More.Net`、`JsonPointer.Net`）其源码为 MIT，但官方发布的 NuGet 二进制包附带 Open Source Maintenance Fee EULA，符合其 EULA 条件的营收场景使用官方 NuGet 二进制可能产生维护费，请商业使用方自行核对并遵守各第三方依赖条款。
