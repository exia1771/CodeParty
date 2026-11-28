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

## 支持的接收端

<table>
  <tr>
    <td align="center" valign="middle"><img src="docs/images/icon-codex.svg" alt="Codex" width="20" height="20" align="middle" /></td>
    <td valign="middle"><strong><a href="Receiver/codex-app-server/README.md">Codex</a></strong></td>
  </tr>
  <tr>
    <td align="center" valign="middle"><img src="docs/images/icon-deepseek.svg" alt="DeepSeek Harness" width="20" height="20" align="middle" /></td>
    <td valign="middle"><strong><a href="Receiver/dsh-acp/README.md">DeepSeek Harness</a></strong></td>
  </tr>
  <tr>
    <td align="center" valign="middle"><img src="docs/images/icon-antigravity.svg" alt="Antigravity" width="20" height="20" align="middle" /></td>
    <td valign="middle"><strong><a href="Receiver/antigravity/README.md">Antigravity</a></strong></td>
  </tr>
</table>


## 部署拓扑

![Code Party 部署拓扑图](docs/images/deployment-topology.png)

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

而在幕后，本机 **[Receiver 接收端驿站](Receiver/README.md)** 负责打理每位 Harness 好友的系统服务、就绪自检、程序更新，以及允许向 Hub 暴露的模型目录与 Token 费用估算单价（同样支持中英文随时切换）：

| Receiver 实例概览与就绪自检（简体中文） | Models & Pricing 模型目录与单价估算（English） |
| --- | --- |
| ![Receiver 管理页概览（简体中文）](docs/images/receiver-overview.png) | ![Receiver Models & Pricing (English)](docs/images/receiver-models.png) |

> [!WARNING]
> **上游条款与账号风险**：Receiver 通过各 Coding Harness 的本机 CLI、SDK 或实验性接口驱动当前用户自己安装的程序与账号。请遵守各上游服务商条款并自行评估账号使用风险（开发过程中未遇到封号不代表未来不会发生）。本仓库自有源码采用 [MIT 许可](LICENSE)；第三方服务、外部 CLI 及依赖的条款不受 MIT 覆盖，也不随本仓库分发。

## 快速开始（Windows 同机开场）

适合在一台 Windows 11 x64 电脑上同时体验 **Hub 桌面客户端 + 本地服务端网关 + Receiver**（支持 Codex、Antigravity、DeepSeek Harness；Claude Code 需运行在 Linux / WSL2）。

先准备好 [.NET SDK 10.0.103 或更高稳定版](https://dotnet.microsoft.com/download/dotnet/10.0)（Windows 版 SDK 已含 ASP.NET Core 10 与 .NET 10 桌面运行时）、Microsoft Edge WebView2 Runtime 和 [Node.js 24 LTS 或更高版本](https://nodejs.org/en/download)。打开两个普通 Windows PowerShell 终端，均从 **Code Party 源码根目录**开始：

**终端 1：构建并启动 Hub**

```powershell
cd Hub
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Dev.ps1
```

脚本会编译 `Release`，在后台启动本地网关（默认 `http://127.0.0.1:5617`），并自动打开桌面客户端完成首次本机租户初始化。

- **前台 Dev Server（无需管理员提权）**：如果你想在当前普通终端里直接挂着服务端看实时日志、用 `Ctrl+C` 随时停止，可执行 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-DevServer.ps1`（普通用户即可运行，无需管理员提权；系统服务操作仍需管理员）。注意 `Start-DevServer.ps1` 仅编译服务端，首次单独启动客户端请另开终端执行 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Start-Client.ps1`（首次勿加 `-NoBuild`），并在客户端「全部设置 → 连接服务」中用服务端输出的 `desktop-access-token` 完成首次连接，详见 [Hub 启动与连接](Hub/README.md#启动与连接)。
- 进入客户端左侧 **「发现好友」 → 「接收端凭证」**（英文界面为 **Discover Friends → Receiver Credential**），生成并复制 `hhr_` 开头的接收端凭证（仅显示一次，请妥善保存）。

**终端 2：构建并启动 Receiver 管理页**

```powershell
cd Receiver
npm.cmd --prefix ui/app ci
npm.cmd --prefix ui/app run build
node .\scripts\windows-service.mjs ui
```

浏览器会自动打开 `http://127.0.0.1:5619/`（管理页本身以普通用户启动，仅在安装或启停 Windows 系统服务时请求管理员授权）：

1. 点击左下角 **「接收端凭证」**（**Receiver Credential**），粘贴保存刚才复制的 `hhr_` 凭证。请先按上游文档在 Windows 装好所需的 CLI（如 Codex、Antigravity 或 DSH）。
2. 点击 **「添加接收端」**（**Add Receiver**），选择接入类型（例如 `codex-app-server`）与检测到的程序路径，保持默认 Hub 地址 `http://127.0.0.1:5617`，**将配对模式选为「发现好友」**（对话框默认选中「接入 Token」模式），勾选实验性接口确认并安装。
3. 在实例卡片的 **「凭据与代理」**（**Credentials & Proxy**）页签完成官方登录或录入 API Key（如需代理，先在同一页签保存实例代理）。
4. 回到 Hub 客户端 **「发现好友」**，点击新出现的接收端 **「加为好友」**（**Add Friend**），你的第一位队友就入座了。

关闭桌面客户端或管理网页不会中断后台服务；停止同会话后台 Hub 开发服务可在 `Hub/` 目录执行 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\Stop-Server.ps1`。

## 快速开始（Linux x64 / WSL2）

Linux / WSL2 可运行全部四种 **Receiver**（包含仅支持 Linux / WSL2 的 **Claude Code**），也可运行独立的 **Hub 服务端网关**（`HarnessHub.Service`）。Hub 桌面客户端（WPF）仍运行在 Windows 上。以下两个 Bash 终端均从源码根目录开始：

**终端 1 · 启动 Linux / WSL2 Hub 服务端**（若直接连接 Windows 上的 Hub 可跳过此步）

安装 .NET SDK 10.0.103+（含 ASP.NET Core 10 运行时），执行：

```bash
cd Hub
bash scripts/update-server.sh
```

服务会在当前终端前台启动（默认监听 `http://127.0.0.1:5617`，数据目录 `~/.local/state/harnesshub`，按 `Ctrl+C` 停止，无需 `sudo`）。在 Windows 客户端打开 **「全部设置 → 连接服务」**（**All Settings → Server**），填入服务端地址与数据目录下生成的 `desktop-access-token` 完成首次注册，再到 **「发现好友 → 接收端凭证」** 签发 `hhr_` 凭证。WSL2 在 localhost 转发可用时可直连回环地址；跨机器连接请先配置 HTTPS，详见 [Linux 服务端部署](Hub/packaging/linux/README.md)。

**终端 2 · 启动 Receiver 管理页**

安装 Linux 版 Node.js 24+ 与 npm，确认发行版已启用 `systemd`，然后执行：

```bash
cd Receiver
npm --prefix ui/app ci
npm --prefix ui/app run build
bash scripts/service.sh ui --no-open
```

在浏览器打开 `http://127.0.0.1:5619/`（安装或重启系统服务时，网页会弹出 Linux 管理员授权框，输入当前账号密码即可单次授权）：

1. 在左下角 **「接收端凭证」** 粘贴保存 `hhr_` 凭证。
2. 打开左下角 **「程序更新」**（**Program Updates**），在需要使用的 CLI 行点击 **「下载」**（**Download**），管理页会自动下载并安装到独立目录，不污染终端 `PATH`。
3. 点击 **「添加接收端」**，选择刚刚装好的 Harness，保持默认 Hub 地址并**将配对模式选为「发现好友」**，确认实验性接入并安装，随后在 **「凭据与代理」** 完成登录，最后回到 Hub **「发现好友」** 点击 **「加为好友」**。

> [!TIP]
> - **连接非默认或远程 Hub 地址**：管理页「添加接收端」对话框默认选中「接入 Token」模式，且仅在目标地址等于启动时的默认 `HUB_URL`（默认 `http://127.0.0.1:5617`）时允许切换为 `hhr_`「发现好友」模式；在对话框内手改地址会锁定为单好友「接入 Token」模式。若要对远程或自定义端口的 Hub 使用 `hhr_` 发现好友，请在启动管理页前先设置环境变量（PowerShell：`$env:HUB_URL = 'https://...'`；Bash：`export HUB_URL=https://...`）。
> - **纯命令行与服务巡检**：无图形环境可[直接使用 Receiver 命令行安装和登录](Receiver/README.md#linux--wsl2-命令行管理)。在 Linux / WSL2 下可用 `systemctl status harnesshub-*.service` 查看运行状态；在 Windows 下可在 `services.msc` 搜索 `harnesshub-` 或执行 `Get-Service harnesshub-*`。完整服务名对照与旧版迁移见 [Receiver 实例服务名称](Receiver/README.md#接收端实例服务名称)。

## 更新并重启

先在服务所在机器的仓库根目录拉取最新代码（源码已是最新可跳过）：

```bash
git pull --ff-only
```

### Windows

```powershell
# 1a. Hub 后台开发服务（用启动该服务的普通 Windows 登录账号执行，无需管理员提权）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Update-Server.ps1

# 1b. Hub 前台开发服务（在运行 Start-DevServer.ps1 的终端按 Ctrl+C 后重新执行，普通用户即可运行）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Start-DevServer.ps1
```

```powershell
# 2. Hub 系统服务 HarnessHub（系统服务操作仍需管理员 PowerShell）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Update-Server.ps1 -SystemService
```

```powershell
# 3. Receiver 系统服务（用原安装账号的管理员 PowerShell 重启全部已安装实例）
node .\Receiver\scripts\windows-service.mjs all restart
# 只重启单个实例时，将 all 换成接入名（如 dsh-acp 或 codex-app-server）
```

### Linux / WSL2

```bash
# 1. Hub 前台服务（在新终端运行，脚本会自动优雅停止同一数据目录的旧进程并编译重开，无需 sudo）
bash Hub/scripts/update-server.sh
```

```bash
# 2. Hub 系统服务 harnesshub-server.service（按终端提示完成 sudo 授权）
bash Hub/scripts/update-server.sh --system-service
```

```bash
# 3. Receiver 系统服务（在运行 Receiver 的发行版内，用原安装账号执行并按提示完成 sudo 授权）
bash Receiver/scripts/service.sh all restart
# 只重启单个实例时，将 all 换成接入名（如 dsh-acp 或 claude-code）
```

若修改了 Receiver 管理页前端（`Receiver/ui/app/`），在 `Receiver/` 下重新执行 `npm --prefix ui/app run build`（Windows 用 `npm.cmd`）后刷新浏览器即可；若更新了管理页后台脚本（`Receiver/ui/server.mjs` 或 `scripts/`），在运行 `ui` 的终端按 `Ctrl+C` 后重新执行启动命令。

## 组件与好友阵容

- **[`Hub/`](Hub/README.md)**：Windows 原生桌面客户端（WPF）与多租户服务端网关（ASP.NET Core + SQLite + MCP Streamable HTTP）。在 **「全部设置 → 外观」** 可切换界面语言（跟随系统 / 简体中文 / English）。Windows 服务化部署与应用内更新包见 [`Hub/packaging/README.md`](Hub/packaging/README.md)；Linux / WSL2 独立服务端发布与 `systemd` 部署见 [`Hub/packaging/linux/README.md`](Hub/packaging/linux/README.md)。
- **[`Receiver/`](Receiver/README.md)**：驻留本机连接 Hub 的接收端服务、公共编排核心（[`Receiver/common/`](Receiver/common/README.md)，含可选 [Browser Preview 引擎](Receiver/common/browser-preview/README.md)）与本地管理页（[`Receiver/ui/app/`](Receiver/ui/app/README.md)）。管理页同样支持跟随浏览器语言或手动切换中英文。

当前四位好友均基于上游实验性接口接入（安装时需确认），实际能力随本机安装的 Harness 版本演进：

| Harness 好友 | 上游项目 / 安装入口 | 接收端文档 | 实际支持平台 | 认证方式 |
| --- | --- | --- | --- | --- |
| **Codex** | [openai/codex](https://github.com/openai/codex) | [`Receiver/codex-app-server/`](Receiver/codex-app-server/README.md) | Windows、Linux / WSL2 | `device` / `browser` / `api_key` 或跟随本机配置 |
| **Claude Code** | `@anthropic-ai/claude-agent-sdk`（`install` 自动 `npm ci` 还原） | [`Receiver/claude-code/`](Receiver/claude-code/README.md) | **仅 Linux / WSL2** | `claudeai` / `console` / `api_key` 或跟随本机配置 |
| **Antigravity** | [Antigravity CLI (`agy`)](https://antigravity.google/docs/getting-started?tab=cli) | [`Receiver/antigravity/`](Receiver/antigravity/README.md) | Windows、Linux / WSL2 | `google` / `api_key` |
| **DeepSeek Harness** | [deepseek-ai/deepseek-harness](https://github.com/deepseek-ai/deepseek-harness) | [`Receiver/dsh-acp/`](Receiver/dsh-acp/README.md) | Windows、Linux / WSL2 | `DEEPSEEK_API_KEY` 或跟随本机配置 |

开发或调整 MCP 工具、原生注册和会话提示时，请参考 [MCP 工具设计与上下文减负指南](Hub/docs/mcp-tool-design.md)。

## 许可证

Code Party 自有源码采用 [MIT 许可证](LICENSE)（Copyright (c) Code Party contributors），在保留版权与许可声明的前提下可自由商用、修改和再分发。

第三方开源组件声明见 [Hub 第三方声明](Hub/client/HarnessHub.Client/ThirdPartyNotices.txt) 与 [Receiver 管理页第三方声明](Receiver/ui/app/public/third-party-licenses.txt)。请注意：Hub 服务端引用的 `JsonSchema.Net`（及同属 [`json-everything`](https://github.com/json-everything/json-everything#project-funding--sponsorship) 的 `Json.More.Net`、`JsonPointer.Net`）其源码为 MIT，但官方发布的 NuGet 二进制包附带 Open Source Maintenance Fee EULA，符合其 EULA 条件的营收场景使用官方 NuGet 二进制可能产生维护费，请商业使用方自行核对并遵守各第三方依赖条款。
