# Code Party · Receiver

返回总入口：[../README.md](../README.md) ｜ Hub 文档：[../Hub/README.md](../Hub/README.md)

`Receiver/` 管理本机各 Coding Harness 的接收端服务。接收端通过 Hub 公开的 HTTP / MCP 接口收取定向消息、同步会话工作区与工具审批卡，不内置模型，也不代发公开聊天回复。以下所有命令均在 **`Receiver/` 组件目录**下执行（从源码根目录先 `cd Receiver`）。

`scripts/` 存放服务管理命令，接入的运行入口在各自的 `src/`，`bin/` 用于构建产物。

> [!WARNING]
> **实验性接口与账号风险**：四个接收端（`codex-app-server`、`claude-code`、`antigravity`、`dsh-acp`）的 `service.conf` 均标有 `INTEGRATION_EXPERIMENTAL`，安装需确认；实际能力取决于各适配器及本机安装的 Harness 版本，不代表所有版本组合均已完成真机端到端验证。请遵守上游服务商条款并自行承担账号使用风险。

## Linux / WSL2 快速开始

在 Linux 终端中用当前用户运行以下命令。先装好 Linux 版 Node.js 24+ 和 npm，确认 `systemctl show -p Version` 能连接系统服务管理器。以下以 Codex 为例。

```bash
# 从 Receiver/ 开始
npm --prefix ui/app ci
npm --prefix ui/app run build
# 使用远程 Hub 时，先执行 export HUB_URL=https://你的域名
bash scripts/service.sh ui --no-open
```

在浏览器打开 `http://127.0.0.1:5619/`。首次使用 Codex 可在「程序更新 → Codex」点击「下载」，等待显示「已安装」。从 Hub 的「发现好友 → 接收端凭证」复制整串凭证，在管理页左下角「接收端凭证」保存。点击「添加接收端」，选择 Codex、保留当前 Hub 地址并确认实验性接入。安装后在「凭据与代理」完成登录，再回 Hub「加为好友」。纯命令行操作见下方的 Linux / WSL2 命令行管理。

## 环境要求与平台支持

- **Node.js**：[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download) 及 `npm`（Windows PowerShell 下建议使用 `npm.cmd` 以避免 `npm.ps1` 脚本执行策略拦截）。
- **外部 Harness 程序**：接收端只驱动当前用户自己安装的 Harness：
  - [Codex (`@openai/codex`)](https://github.com/openai/codex)
  - [DeepSeek Harness (`@deepseek-ai/dsh`)](https://github.com/deepseek-ai/deepseek-harness)
  - [Antigravity CLI (`agy`)](https://antigravity.google/docs/getting-started?tab=cli)
  - Claude Code：`claude-code` 安装脚本会自动在子目录执行 `npm ci` 还原 `@anthropic-ai/claude-agent-sdk`。
  - Linux / WSL2 也可在管理页左下角「程序更新」直接安装 CLI，见下方步骤。
- **平台差异**：
  - **原生 Windows（`node .\scripts\windows-service.mjs ui`）**：支持 **Codex**、**DSH**、**Antigravity**（**不支持 Claude Code**）。
  - **Linux / WSL2（`scripts/service.sh`）**：支持全部 4 种接收端。依赖 systemd 系统服务；若当前 WSL 发行版已启用 systemd 则无需修改配置，若未启用需在 `/etc/wsl.conf` 设置 `[boot] systemd=true` 后在 Windows 执行 `wsl --shutdown` 重开。

| 接收端目录 | 上游 Harness | 原生 Windows 管理器 | Linux / WSL2 systemd | 登录 / 凭据方式 | 跟随本机已有配置 |
| --- | --- | --- | --- | --- | --- |
| [`codex-app-server/`](codex-app-server/README.md) | OpenAI Codex (`codex app-server`) | 支持 | 支持（亦可驱动 Windows 桌面版 `codex.exe`） | `device` / `browser` / `api_key` | 支持（`follow`） |
| [`claude-code/`](claude-code/README.md) | Claude Code (`@anthropic-ai/claude-agent-sdk`) | 不支持 | 支持 | `claudeai` / `console` / `api_key` | 支持（`follow`） |
| [`antigravity/`](antigravity/README.md) | Google Antigravity (`agy acp --stdio`) | 支持 | 支持 | `google` / `api_key` | 仅原生模型列表（`models`） |
| [`dsh-acp/`](dsh-acp/README.md) | DeepSeek Harness (`dsh` ACP) | 支持 | 支持 | `DEEPSEEK_API_KEY`（`install` 时询问） | 支持（`follow`） |

## 首次构建与启动管理页（推荐）

### 1. 构建管理页前端（首次必做）

公开源码不包含 `ui/dist/`。在 `Receiver/` 目录下执行：

- **Windows PowerShell**：
  ```powershell
  npm.cmd --prefix ui/app ci
  npm.cmd --prefix ui/app run build
  ```
- **Linux / WSL2 Bash**：
  ```bash
  npm --prefix ui/app ci
  npm --prefix ui/app run build
  ```

Windows 和 WSL 共享同一份源码时，任一侧构建出的 `ui/dist/` 都可直接使用。启动管理页的系统决定它能管理哪些实例和程序。若要同时打开两个管理页，可让 Windows 使用默认端口 5619，在 WSL 运行 `UI_PORT=5620 bash scripts/service.sh ui --no-open`，然后打开 `http://127.0.0.1:5620/`。

### 2. 启动本机管理页与 `HUB_URL` 规则

管理页默认以 `http://127.0.0.1:5617` 作为默认 Hub 地址。

> [!IMPORTANT]
> **`hhr_` 发现好友 vs 自定义地址配对 Token**：管理页「添加接收端」对话框仅在对**当前默认 Hub 地址**添加实例时开放 `hhr_`「发现好友」模式；一旦在对话框内把 Hub 地址改成非默认值，界面会强制切入「接入 Token」模式。
> - **同机默认端口（`http://127.0.0.1:5617`）**：无需设置 `HUB_URL`，直接启动管理页即可使用 `hhr_` 发现好友（注意：WSL2 与 Windows 之间的 `localhost` 是否互通取决于 WSL 网络模式，不保证跨边界直通）。
> - **连接远程或非默认地址的 Hub 且使用 `hhr_` 发现好友**：必须在**启动管理页之前**通过环境变量 `HUB_URL` 指定该地址，再在页面左下角保存该 Hub 的 `hhr_` 凭证。

在 `Receiver/` 目录下启动管理页（默认打开 `http://127.0.0.1:5619/`，仅监听本机；关闭页面不会停止已运行的接收端实例）：

- **Windows PowerShell**（管理系统服务时按 Windows 提示授权）：
  ```powershell
  # 如需连接非默认/远程 Hub 并使用 hhr_ 发现好友，先取消下一行注释并设好地址：
  # $env:HUB_URL = 'https://hub.example.com'
  node .\scripts\windows-service.mjs ui
  ```
- **Linux / WSL2 Bash**：
  ```bash
  # 如需连接非默认/远程 Hub 并使用 hhr_ 发现好友，先取消下一行注释并设好地址：
  # export HUB_URL=https://hub.example.com
  bash scripts/service.sh ui
  ```

### 3. 在管理页安装 Harness 程序

在 Linux 或 WSL 启动管理页，打开「程序更新」，在要使用的程序行点击一次「下载」。管理页会自动下载、校验并安装 Codex、DSH、Claude Code 或 Antigravity CLI。显示「已安装」后，在「添加接收端」选定接入类型，「程序位置」只列出该类型的候选路径，也支持手动填写。只有一个管理页安装版本时可以选择「自动查找」。已有实例可在「概览 → 配置」更正路径，保存后重启接收端。程序位于管理服务更新状态目录的 `programs/<接入名>/<版本>/` 下，终端的 `PATH` 可保持原样。Claude Agent SDK 在安装 Claude 接收端时按锁文件还原。

「程序更新」里的代理用于下载、检查和更新程序。登录和模型请求使用各实例「凭据与代理 → 代理」中保存的设置。浏览器打开官方授权页面时使用浏览器自己的网络设置。

「程序更新」会显示管理页已安装的版本和可执行文件的完整路径。点击「检查更新」，发现可用新版后可点「安装新版」，再在接收端中选择新版本。管理页不会改写 shell 的 `PATH`。在终端运行时可直接复制该路径；对于以 `.js` 结尾的入口，也可以用 `node "/完整路径/bin.js" --version` 查看版本。

下载时可在程序行或日志中查看速度。npm 的数值按本次下载和安装依赖时的缓存增量估算，Antigravity 按下载文件的字节增量计算。完成后，日志会保留最近一次测到的传输速度。

原生 Windows 管理页会禁用「下载」并说明原因。请按上游说明安装 Windows CLI，再到「添加接收端」选择程序路径。浏览器所在系统不影响安装位置。

### 4. 添加接收端并加为好友

1. 在 Hub 客户端左侧进入 **「发现好友」 → 「接收端凭证」**，生成并复制 `hhr_` 凭证（仅显示一次，请私下保存）。
2. 在 Receiver 管理页左下角点击 **「接收端凭证」** 粘贴保存。
3. 点击 **「添加接收端」**，选择 Harness 与程序路径，保持默认 Hub 地址以使用「发现好友」模式（或填入自定义地址并粘贴已有好友的「接入 Token」），勾选实验性接口确认后安装。
4. 在实例「凭据与代理」页签完成官方登录或录入 API Key（需要代理的先保存实例代理）。
5. 返回 Hub 客户端 **「发现好友」** 点击 **「加为好友」**。

## 接收端实例服务名称

每个接收端实例对应一个系统服务。Linux / WSL2 将 unit 写入 `/etc/systemd/system/`，Windows 将实例注册到服务控制管理器。首次安装默认随系统启动。命名实例在服务名末尾加 `-<实例名>`，例如 Windows 的 `dsh-acp@work` 注册为 `harnesshub-dsh-connector-work`。

| 接入名 | Windows 服务名（`services.msc`） | Linux / WSL2 unit |
| --- | --- | --- |
| `dsh-acp` | `harnesshub-dsh-connector` | `harnesshub-dsh-connector.service` |
| `codex-app-server` | `harnesshub-codex-app-server` | `harnesshub-codex-app-server.service` |
| `claude-code` | 仅支持 Linux / WSL2 | `harnesshub-claude-code.service` |
| `antigravity` | `harnesshub-antigravity` | `harnesshub-antigravity.service` |

**Linux / WSL2**　以原安装账号运行管理页。安装、重启等操作需要 sudo 验证时，发起操作的网页会弹出「需要 Linux 管理员授权」，显示接收端和操作。输入运行管理页的 Linux 账号密码，点击「授权并继续」。即使管理页作为后台服务运行，也可在网页内完成授权。密码经本机管理服务交给 sudo，单次请求有效，不写入配置或日志。运行账号需要具备相应的 sudo 权限。WSL 的开机自启发生在发行版启动时。

也可以直接在终端完成授权。例如 DSH 已保存配置和密钥时，从 `Receiver/` 执行 `bash scripts/service.sh dsh-acp install --accept-experimental`，按该终端的 sudo 提示操作。

```bash
systemctl list-unit-files 'harnesshub-*.service'
systemctl status harnesshub-dsh-connector.service
bash scripts/service.sh dsh-acp restart
sudo journalctl -u harnesshub-dsh-connector.service -f
```

**Windows**　打开 `services.msc` 按表中名称查找，或在 PowerShell 中执行以下命令。管理页可在普通 PowerShell 启动，写入或启停系统服务时 Windows 会请求管理员授权。在管理员 PowerShell 运行管理命令可避免多次授权提示。每个服务使用独立虚拟账号 `NT SERVICE\<服务名>`；安装程序为它授权读取共用接收端凭证并访问本实例目录。Node、仓库和所选 CLI 需要放在该账号可读取并执行的位置。使用自定义工作区或跟随已有 Harness 配置时，也需要给该服务账号相应的目录权限。

```powershell
Get-Service -Name 'harnesshub-*'
Get-Service -Name harnesshub-dsh-connector
node .\scripts\windows-service.mjs dsh-acp restart
```

**从用户级服务迁移**　用原安装账号、原实例名和原配置目录重新执行一次安装。例如默认 DSH 在 Linux / WSL2 用 `bash scripts/service.sh dsh-acp install --accept-experimental`，在管理员 PowerShell 用 `node .\scripts\windows-service.mjs dsh-acp install --accept-experimental`。Linux 会停用原用户 unit 并将定义备份为 `.service.migrated`。Windows 会移除该实例的旧登录任务并停止原后台进程。重新安装会沿用现有实例配置和凭证。多个实例分别迁移。

**管理页**　`bash scripts/service.sh ui` 和 `node .\scripts\windows-service.mjs ui` 在当前终端启动网页管理进程。要加载更新后的管理服务代码，在该终端按 `Ctrl+C` 后用上述命令重新启动。

## 更新并重启接收端

```powershell
# Windows，用原安装账号的管理员 PowerShell 运行。
node .\scripts\windows-service.mjs all restart
node .\scripts\windows-service.mjs all status
```

```bash
# Linux / WSL2，用原安装账号运行并按提示授权。
bash scripts/service.sh all restart
bash scripts/service.sh all status
```

从同一个源码目录更新已安装的系统服务时，首次用上述脚本重启会迁移已注册的程序路径，并沿用现有实例名、配置、凭据和自启动设置。只重启单个实例时，将 `all` 换成接入名或命名实例，例如 `dsh-acp@work`。

## Linux / WSL2 命令行管理

以下命令均在 `Receiver/` 目录下执行。

```bash
export HUB_URL=http://127.0.0.1:5617                           # 按实际可达的 Hub 地址设置
bash scripts/service.sh credential                                      # 粘贴保存共用的 hhr_ 接收端凭证（不回显）
bash scripts/service.sh codex-app-server install --accept-experimental  # 安装并启动实例（实验性接入需带确认参数）
bash scripts/service.sh codex-app-server login device                   # 官方登录（按接入支持的方式选择）
bash scripts/service.sh codex-app-server status                         # 查看服务运行状态
bash scripts/service.sh codex-app-server logs -f                        # 跟随查看脱敏日志
```

常用子命令（`<目标>` 可为 `<接入名>`，或 `<接入名>@<实例名>` 如 `codex-app-server@work`）：

```bash
bash scripts/service.sh                                                 # 列出所有接入与已安装实例状态
bash scripts/service.sh ui [--no-open]                                  # 启动本地管理页面 (http://127.0.0.1:5619/)
bash scripts/service.sh <接入名> candidates                             # 列出本机检测到的可选 Harness 可执行文件
bash scripts/service.sh <目标> install [--accept-experimental]          # 生成/升级配置、询问缺失密钥、启用并启动服务
bash scripts/service.sh <目标> login [方式]                             # Harness 官方登录，完成后自动重启运行中实例
bash scripts/service.sh <目标> logout | login-status                    # 退出登录或查看当前登录方式
bash scripts/service.sh <目标> secret [变量名]                          # 录入或更换实例密钥（如 DEEPSEEK_API_KEY）
bash scripts/service.sh <目标> proxy [show|set|clear]                   # 查看/设置/清除实例独立代理（set 从 stdin 读入）
bash scripts/service.sh <目标> follow [show|set <version>]              # 查看或切换是否跟随本机已有 Harness 配置
bash scripts/service.sh <目标> native-models                            # 列出该 Harness 原生支持的模型目录
bash scripts/service.sh <目标> settings [show|set [version]]            # 查看或从 stdin 更新模型目录与费用单价 JSON
bash scripts/service.sh <目标> extensions [show|set <version>]          # 查看或更新本地 MCP/Skill 扩展定义
bash scripts/service.sh <目标> token                                    # 手动模式：从 stdin 粘贴单个好友的接入 Token
bash scripts/service.sh <目标> discover                                 # 清除手动接入 Token，切回 hhr_ 凭证发现模式
bash scripts/service.sh <目标> start | stop | restart | status | logs [-f]
bash scripts/service.sh <目标> uninstall [--purge]                      # 卸载服务；--purge 同时删除该实例配置与密钥
bash scripts/service.sh all status | start | stop | restart | logs [-f] # 批量操作全部已安装实例
```

## 数据路径与常用配置

- **数据目录**（配置文件只写环境变量名，不写明文密钥）：
  - **Windows**：`%LOCALAPPDATA%\HarnessHub\Receivers`
  - **Linux / WSL2**：共用凭证 `~/.config/harnesshub/receiver-credential.env`（`0600`）；实例配置与密钥 `~/.config/<INTEGRATION_DIRNAME>[-<实例名>]/`；运行状态与专用主目录 `~/.local/share/<INTEGRATION_DIRNAME>[-<实例名>]/`。
- **实例独立代理**：后台服务不继承终端临时代理变量。可在管理页「凭据与代理 → 代理」保存，或在 `Receiver/` 下执行 `printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh <目标> proxy set`（同时作用于 `login` 与服务运行）。
- **模型、费用与本地协作工具**：支持在管理页配置模型允许目录与百万 Token 单价估算；共享 MCP 在 Hub 登记并在接收端完成本机路径与密钥绑定。本地附件、网页作品、Browser Use 与本地记忆说明见 [`docs/local-collaboration-tools.md`](docs/local-collaboration-tools.md)；协议与新接入规范见 [`docs/接收端实现约定.md`](docs/接收端实现约定.md)、[`common/README.md`](common/README.md)、[`ui/app/README.md`](ui/app/README.md)。

## 测试与验证

在 `Receiver/` 目录下执行：

```bash
node --test common/test/*.test.mjs
node --test ui/test/*.test.mjs
npm --prefix codex-app-server test
npm --prefix claude-code test
npm --prefix antigravity test
npm --prefix dsh-acp test
```
