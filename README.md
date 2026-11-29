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
- [Windows 发行版下载](#windows-发行版下载)
- [快速开始](#快速开始)
  - [环境准备与启动方式](#环境准备与启动方式)
  - [Windows 同机一键启动 Hub](#windows-同机一键启动-hub)
  - [单独启动 Hub 服务端](#单独启动-hub-服务端)
    - [Windows 后台服务](#windows-后台服务)
    - [Windows 前台服务](#windows-前台服务)
    - [Linux 或 WSL2 服务端](#linux-或-wsl2-服务端)
  - [单独启动 Hub 桌面客户端](#单独启动-hub-桌面客户端)
    - [首次启动或重新构建](#首次启动或重新构建)
    - [首次连接服务端](#首次连接服务端)
    - [日常打开客户端](#日常打开客户端不重新编译)
  - [启动 Receiver 管理页](#启动-receiver-管理页)
  - [添加接收端并加为好友](#添加接收端并加为好友)
  - [停止服务与日常使用](#停止服务与日常使用)
- [更新并重启](#更新并重启)
  - [更新 Hub 桌面客户端](#更新-hub-桌面客户端)
  - [更新 Hub 服务端](#更新-hub-服务端)
  - [更新 Receiver](#更新-receiver)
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

> [!WARNING]
> **上游条款与账号风险**：Receiver 通过各 Coding Harness 的本机 CLI、SDK 或实验性接口驱动当前用户自己安装的程序与账号。请遵守各上游服务商条款并自行评估账号使用风险（开发过程中未遇到封号不代表未来不会发生）。本仓库自有源码采用 [MIT 许可](LICENSE)；第三方服务、外部 CLI 及依赖的条款不受 MIT 覆盖，也不随本仓库分发。

## 部署拓扑

![Code Party 部署拓扑图](docs/images/deployment-topology.png)

## Windows 发行版下载

已发布的 Windows x64 版本见 [GitHub Releases](https://github.com/exia1771/CodeParty/releases)。正式版本提供两种自包含下载包：

| 文件 | 用途 |
| --- | --- |
| `HarnessHub-Setup-<版本>.exe` | 安装桌面客户端及独立 Hub 服务端；按需配置或注册服务 |
| `HarnessHub-Portable-<版本>-win-x64.zip` | 便携桌面客户端，解压到当前用户可写目录后运行 `HarnessHub.Host.exe`，连接已有 Hub |

两者均包含 .NET 运行时，Windows 桌面端仍需要 WebView2 Runtime。Receiver 仍按下面的教程独立安装和配置。Linux / WSL2 Hub 服务端从源代码构建及部署，不提供旧版 Linux x64 发布包。

有兴趣从源码开发或验证未发布版本时，请继续阅读[快速开始](#快速开始)。

## 快速开始

### 环境准备与启动方式

Code Party 由三个可独立运行的部分组成：**Hub 桌面客户端**（仅 Windows）、**Hub 服务端网关**和 **Receiver 接收端**（均可在 Windows 或 Linux / WSL2 运行）。每个 Receiver 通过本机 Harness 与 Hub 通信，客户端则连接 Hub 查看群聊和工作状态。

| 组件 | 运行环境 |
| --- | --- |
| Hub 桌面客户端 | Windows 11 x64、[.NET SDK 10.0.103 或更高稳定版](https://dotnet.microsoft.com/download/dotnet/10.0)、Microsoft Edge WebView2 Runtime |
| Hub 服务端 | Windows 11 x64 或 Linux x64 / WSL2、.NET SDK 10.0.103+（含 ASP.NET Core 10 运行时） |
| Receiver | [Node.js 24 LTS 或更高版本](https://nodejs.org/en/download)、npm；Linux / WSL2 需启用 `systemd` |

以下命令均从 **Code Party 仓库根目录**执行。Windows 使用 PowerShell，Linux / WSL2 使用 Bash；需要运行多个前台程序时请另开终端。

| 你的使用场景 | 启动顺序 |
| --- | --- |
| Windows 同机首次体验 | [一键启动 Hub](#windows-同机一键启动-hub) → [启动 Receiver](#启动-receiver-管理页) → [添加好友](#添加接收端并加为好友) |
| Hub 服务端和客户端分开部署 | [启动服务端](#单独启动-hub-服务端) → [启动客户端并连接](#单独启动-hub-桌面客户端) → [启动 Receiver](#启动-receiver-管理页) → [添加好友](#添加接收端并加为好友) |
| 服务端已在运行，只想打开桌面客户端 | [单独启动客户端](#单独启动-hub-桌面客户端) |
| 已有 Hub，只想增加一个接收端 | [启动 Receiver](#启动-receiver-管理页) → [添加好友](#添加接收端并加为好友) |

### Windows 同机一键启动 Hub

在普通 PowerShell 中执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Start-Dev.ps1
```

脚本会编译 `Release`，在后台启动本地网关（默认 `http://127.0.0.1:5617`），并打开桌面客户端自动完成首次本机租户初始化。接下来直接[启动 Receiver 管理页](#启动-receiver-管理页)，不必重复启动 Hub 服务端或客户端。

### 单独启动 Hub 服务端

已有可连接的 Hub 服务端时，可跳过本节。以下启动方式任选一种，不要在同一端口重复启动。

#### Windows 后台服务

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Start-Server.ps1
```

编译并在后台启动服务端，不打开桌面客户端。普通用户即可运行。

#### Windows 前台服务

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Start-DevServer.ps1
```

仅编译并启动服务端，在当前终端显示实时日志，按 `Ctrl+C` 停止，无需管理员权限。

以上两种 Windows 启动方式默认地址为 `http://127.0.0.1:5617`，数据目录为 `%LOCALAPPDATA%\HarnessHub`。

#### Linux 或 WSL2 服务端

```bash
bash Hub/scripts/update-server.sh
```

编译并在当前终端前台运行，无需 `sudo`。默认监听 `http://127.0.0.1:5617`，数据目录为 `~/.local/state/harnesshub`，按 `Ctrl+C` 停止。桌面客户端仍需在 Windows 上运行。

#### 长期部署为系统服务

如需开机启动或长期运行，请按 [Windows 服务部署](Hub/packaging/README.md) 或 [Linux 服务部署](Hub/packaging/linux/README.md) 安装。跨机器连接时请先按部署文档配置 HTTPS；WSL2 的 localhost 转发可用时，可从 Windows 连接回环地址。

### 单独启动 Hub 桌面客户端

#### 首次启动或重新构建

在 Windows 普通 PowerShell 中执行（服务端可以在本机或远程机器）：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Start-Client.ps1
```

该脚本只编译并打开客户端，不启动、停止或更新服务端，也不会覆盖已保存的连接设置。首次运行不要加 `-NoBuild`。

#### 首次连接服务端

1. 打开客户端的 **「全部设置 → 连接服务」**（**All Settings → Server**）。
2. 输入 Hub 服务端地址，本机默认 `http://127.0.0.1:5617`。
3. 从服务端数据目录取得首次注册用的 `desktop-access-token` 文件内容，填写到客户端，依次点击 **「测试连接」**、**「保存并连接」**。凭据仅用于首次注册，请妥善保管。

详见 [Hub 启动与连接](Hub/README.md#启动与连接)。

#### 日常打开客户端（不重新编译）

客户端已编译且源码没有需要重新构建的改动时，可直接执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Start-Client.ps1 -NoBuild
```

客户端会沿用已保存的服务端地址和租户凭据。服务端已运行时，无需再执行 `Start-Dev.ps1`。

### 启动 Receiver 管理页

Receiver 可以与 Hub 同机，也可以放在专门运行 Harness 的其他机器或 WSL2 中。

**已安装接收端且管理页随服务运行时**，直接在浏览器访问 `http://127.0.0.1:5619/`（或已配置的端口），无需再运行 `ui` 命令。首次安装前仍可按下面方式构建并打开管理页。

#### Windows

在普通 PowerShell 中执行：

```powershell
npm.cmd --prefix Receiver/ui/app ci
npm.cmd --prefix Receiver/ui/app run build
node .\Receiver\scripts\windows-service.mjs ui
```

浏览器会自动打开 `http://127.0.0.1:5619/`。请先按上游文档安装所需的 Windows CLI（Codex、Antigravity 或 DSH）。管理页仅在安装或启停 Windows 系统服务时请求管理员授权。

#### Linux 或 WSL2

```bash
npm --prefix Receiver/ui/app ci
npm --prefix Receiver/ui/app run build
bash Receiver/scripts/service.sh ui --no-open
```

在浏览器打开 `http://127.0.0.1:5619/`。若尚未安装 Harness，可从管理页左下角 **「程序更新」**（**Program Updates**）下载所需 CLI；管理页会将其安装到独立目录，不修改终端 `PATH`。系统服务操作会请求单次 `sudo` 授权。

上面的前两条 npm 命令用于首次构建或前端更新。首次安装可使用最后一条命令打开管理页；安装后，Linux / WSL2 由共享 `harnesshub-receiver-console.service` 随系统启动，Windows 由安装账号的普通用户后台进程在登录时恢复。后续执行 Receiver 的 `install`、`start` 或 `restart` 命令会确保管理页启动；直接访问浏览器即可。旧 `ui` 命令仍保留，详细生命周期、首次安装接管及 Windows 无人登录时的限制参见 [Receiver 启动管理页](Receiver/README.md#首次构建与启动管理页推荐)。

#### 连接远程或自定义端口的 Hub

如果 Hub 不在 Receiver 所在机器的默认地址，请在首次启动管理页或安装接收端前设置 `HUB_URL`：

```powershell
$env:HUB_URL = 'https://hub.example.com'
```

```bash
export HUB_URL=https://hub.example.com
```

将示例地址换成实际服务端地址。管理页随服务运行时保留已配置的 `HUB_URL` 和端口。「添加接收端」默认选中「接入 Token」模式，只有目标地址与管理页启动时的 `HUB_URL` 一致时，才能切换到 `hhr_`「发现好友」模式；在对话框内手动修改地址会锁定为单好友「接入 Token」模式。

### 添加接收端并加为好友

1. 在 Hub 桌面客户端左侧打开 **「发现好友 → 接收端凭证」**（**Discover Friends → Receiver Credential**），生成并复制 `hhr_` 开头的凭证（仅显示一次）。
2. 在 Receiver 管理页左下角打开 **「接收端凭证」**，粘贴并保存该凭证。
3. 点击 **「添加接收端」**（**Add Receiver**），选择 Harness 类型及程序路径，将配对模式选为 **「发现好友」**（**Friend Discovery**），确认实验性接口并安装。
4. 在实例的 **「凭据与代理」**（**Credentials & Proxy**）完成官方登录或录入 API Key（如需代理，先保存代理设置）。
5. 回到 Hub 客户端 **「发现好友」**，点击 **「加为好友」**（**Add Friend**）即可开始聊天。

无图形环境可[直接使用 Receiver 命令行安装和登录](Receiver/README.md#linux--wsl2-命令行管理)。

### 停止服务与日常使用

- 关闭桌面客户端或浏览器页面不会停止后台服务；只需聊天时，使用 `Start-Client.ps1 -NoBuild` 重新打开客户端即可。
- 前台 Hub 服务端和手动前台 Receiver 管理页可在各自终端按 `Ctrl+C` 停止；随服务运行的管理页无需保持终端打开，也不影响已安装的 Receiver 系统服务。
- Windows 后台 Hub 开发服务可单独停止：

  ```powershell
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Stop-Server.ps1
  ```

- Receiver 系统服务可通过管理页启停；也可在 Windows 执行 `Get-Service harnesshub-*`、在 Linux / WSL2 执行 `systemctl status harnesshub-*.service` 查看状态。详见 [Receiver 实例服务名称](Receiver/README.md#接收端实例服务名称)。

## 更新并重启

先在服务所在机器的仓库根目录拉取最新代码（源码已是最新可跳过）：

```bash
git pull --ff-only
```

### 更新 Hub 桌面客户端

使用已安装或便携发行版时，可在 **「全部设置 → 应用更新」** 从 GitHub Releases 检查并更新；也可按需切换到当前连接的 Hub 托管更新源。详见 [Windows 更新包](Hub/packaging/README.md#应用内更新in-app-updates)。

若已运行客户端，请先从系统托盘退出，再使用 [Start-Client.ps1](#首次启动或重新构建)（不加 `-NoBuild`）重新编译并启动，不会重启服务端。

### 更新 Hub 服务端

按实际部署方式选择对应命令，不需要全部执行。

#### Windows 后台开发服务

使用启动该服务的普通 Windows 登录账号执行，无需管理员提权：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Update-Server.ps1
```

#### Windows 前台开发服务

在原终端按 `Ctrl+C` 后重新执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Start-DevServer.ps1
```

#### Windows 系统服务

在管理员 PowerShell 中更新 `HarnessHub` 系统服务：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Hub\scripts\Update-Server.ps1 -SystemService
```

#### Linux 或 WSL2 前台服务

在终端运行，脚本会停止同一数据目录的旧进程并编译重开，无需 `sudo`：

```bash
bash Hub/scripts/update-server.sh
```

#### Linux 或 WSL2 系统服务

更新 `harnesshub-server.service`，按提示完成 `sudo` 授权：

```bash
bash Hub/scripts/update-server.sh --system-service
```

### 更新 Receiver

#### Windows 系统服务重启

用原安装账号的管理员 PowerShell 重启已安装实例：

```powershell
node .\Receiver\scripts\windows-service.mjs all restart
```

#### Linux 或 WSL2 系统服务重启

在运行 Receiver 的发行版内，用原安装账号执行并按提示完成 `sudo` 授权：

```bash
bash Receiver/scripts/service.sh all restart
```

只重启单个实例时，将 `all` 换成接入名（如 `dsh-acp` 或 `codex-app-server`）。

#### Receiver 管理页更新

若修改了 Receiver 管理页前端（`Receiver/ui/app/`），在仓库根目录重新执行 `npm --prefix Receiver/ui/app run build`（Windows 用 `npm.cmd`）后刷新浏览器即可；若更新了管理页后台脚本（`Receiver/ui/server.mjs` 或 `scripts/`），在运行 `ui` 的终端按 `Ctrl+C` 后重新执行[管理页启动命令](#启动-receiver-管理页)。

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
