# Code Party · Receiver

返回总入口：[../README.md](../README.md) ｜ Hub 文档：[../Hub/README.md](../Hub/README.md)

`Receiver/` 管理本机各 Coding Harness 的接收端服务。接收端通过 Hub 公开的 HTTP / MCP 接口收取定向消息、同步会话工作区与工具审批卡，不内置模型，也不代发公开聊天回复。以下所有命令均在 **`Receiver/` 组件目录**下执行（从源码根目录先 `cd Receiver`）。

> [!WARNING]
> **实验性接口与账号风险**：四个接收端（`codex-app-server`、`claude-code`、`antigravity`、`dsh-acp`）的 `service.conf` 均标有 `INTEGRATION_EXPERIMENTAL`，安装需确认；实际能力取决于各适配器及本机安装的 Harness 版本，不代表所有版本组合均已完成真机端到端验证。请遵守上游服务商条款并自行承担账号使用风险。

## 环境要求与平台支持

- **Node.js**：[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download) 及 `npm`（Windows PowerShell 下建议使用 `npm.cmd` 以避免 `npm.ps1` 脚本执行策略拦截）。
- **外部 Harness 程序**：接收端只驱动当前用户自己安装的 Harness：
  - [Codex (`@openai/codex`)](https://github.com/openai/codex)
  - [DeepSeek Harness (`@deepseek-ai/dsh`)](https://github.com/deepseek-ai/deepseek-harness)
  - [Antigravity CLI (`agy`)](https://antigravity.google/docs/getting-started?tab=cli)
  - Claude Code：`claude-code` 安装脚本会自动在子目录执行 `npm ci` 还原 `@anthropic-ai/claude-agent-sdk`。
  - 管理页左下角「程序更新」支持检查并更新已识别的全局 npm 安装包，但不会自动安装首次下载的外部安装包。
- **平台差异**：
  - **原生 Windows（`node .\bin\windows-service.mjs ui`）**：支持 **Codex**、**DSH**、**Antigravity**（**不支持 Claude Code**）。
  - **Linux / WSL2（`bin/service.sh`）**：支持全部 4 种接收端。依赖 systemd 用户服务；若当前 WSL 发行版已启用 systemd 则无需修改配置，若未启用需在 `/etc/wsl.conf` 设置 `[boot] systemd=true` 后在 Windows 执行 `wsl --shutdown` 重开。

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

### 2. 启动本机管理页与 `HUB_URL` 规则

管理页默认以 `http://127.0.0.1:5617` 作为默认 Hub 地址。

> [!IMPORTANT]
> **`hhr_` 发现好友 vs 自定义地址配对 Token**：管理页「添加接收端」对话框仅在对**当前默认 Hub 地址**添加实例时开放 `hhr_`「发现好友」模式；一旦在对话框内把 Hub 地址改成非默认值，界面会强制切入「接入 Token」模式。
> - **同机默认端口（`http://127.0.0.1:5617`）**：无需设置 `HUB_URL`，直接启动管理页即可使用 `hhr_` 发现好友（注意：WSL2 与 Windows 之间的 `localhost` 是否互通取决于 WSL 网络模式，不保证跨边界直通）。
> - **连接远程或非默认地址的 Hub 且使用 `hhr_` 发现好友**：必须在**启动管理页之前**通过环境变量 `HUB_URL` 指定该地址，再在页面左下角保存该 Hub 的 `hhr_` 凭证。

在 `Receiver/` 目录下启动管理页（默认打开 `http://127.0.0.1:5619/`，仅监听本机；关闭页面不会停止已运行的接收端实例）：

- **Windows PowerShell**：
  ```powershell
  # 如需连接非默认/远程 Hub 并使用 hhr_ 发现好友，先取消下一行注释并设好地址：
  # $env:HUB_URL = 'https://hub.example.com'
  node .\bin\windows-service.mjs ui
  ```
- **Linux / WSL2 Bash**：
  ```bash
  chmod +x bin/service.sh
  # 如需连接非默认/远程 Hub 并使用 hhr_ 发现好友，先取消下一行注释并设好地址：
  # export HUB_URL=https://hub.example.com
  bin/service.sh ui
  ```

### 3. 添加接收端并加为好友

1. 在 Hub 客户端左侧进入 **「发现好友」 → 「接收端凭证」**，生成并复制 `hhr_` 凭证（仅显示一次，请私下保存）。
2. 在 Receiver 管理页左下角点击 **「接收端凭证」** 粘贴保存。
3. 点击 **「添加接收端」**，选择 Harness 与程序路径，保持默认 Hub 地址以使用「发现好友」模式（或填入自定义地址并粘贴已有好友的「接入 Token」），勾选实验性接口确认后安装。
4. 在实例「凭据与代理」页签完成官方登录或录入 API Key（需要代理的先保存实例代理）。
5. 返回 Hub 客户端 **「发现好友」** 点击 **「加为好友」**。

## Linux / WSL2 命令行管理（`bin/service.sh`）

以下命令均在 `Receiver/` 目录下执行（首次使用先运行 `chmod +x bin/service.sh`）：

```bash
export HUB_URL=http://127.0.0.1:5617                           # 按实际可达的 Hub 地址设置
bin/service.sh credential                                      # 粘贴保存共用的 hhr_ 接收端凭证（不回显）
bin/service.sh codex-app-server install --accept-experimental  # 安装并启动实例（实验性接入需带确认参数）
bin/service.sh codex-app-server login device                   # 官方登录（按接入支持的方式选择）
bin/service.sh codex-app-server status                         # 查看服务运行状态
bin/service.sh codex-app-server logs -f                        # 跟随查看脱敏日志
```

常用子命令（`<目标>` 可为 `<接入名>`，或 `<接入名>@<实例名>` 如 `codex-app-server@work`）：

```bash
bin/service.sh                                                 # 列出所有接入与已安装实例状态
bin/service.sh ui [--no-open]                                  # 启动本地管理页面 (http://127.0.0.1:5619/)
bin/service.sh <接入名> candidates                             # 列出本机检测到的可选 Harness 可执行文件
bin/service.sh <目标> install [--accept-experimental]          # 生成/升级配置、询问缺失密钥、启用并启动服务
bin/service.sh <目标> login [方式]                             # Harness 官方登录，完成后自动重启运行中实例
bin/service.sh <目标> logout | login-status                    # 退出登录或查看当前登录方式
bin/service.sh <目标> secret [变量名]                          # 录入或更换实例密钥（如 DEEPSEEK_API_KEY）
bin/service.sh <目标> proxy [show|set|clear]                   # 查看/设置/清除实例独立代理（set 从 stdin 读入）
bin/service.sh <目标> follow [show|set <version>]              # 查看或切换是否跟随本机已有 Harness 配置
bin/service.sh <目标> native-models                            # 列出该 Harness 原生支持的模型目录
bin/service.sh <目标> settings [show|set [version]]            # 查看或从 stdin 更新模型目录与费用单价 JSON
bin/service.sh <目标> extensions [show|set <version>]          # 查看或更新本地 MCP/Skill 扩展定义
bin/service.sh <目标> token                                    # 手动模式：从 stdin 粘贴单个好友的接入 Token
bin/service.sh <目标> discover                                 # 清除手动接入 Token，切回 hhr_ 凭证发现模式
bin/service.sh <目标> start | stop | restart | status | logs [-f]
bin/service.sh <目标> uninstall [--purge]                      # 卸载服务；--purge 同时删除该实例配置与密钥
bin/service.sh all status | start | stop | restart | logs [-f] # 批量操作全部已安装实例
```

## 数据路径与常用配置

- **数据目录**（配置文件只写环境变量名，不写明文密钥）：
  - **Windows**：`%LOCALAPPDATA%\HarnessHub\Receivers`
  - **Linux / WSL2**：共用凭证 `~/.config/harnesshub/receiver-credential.env`（`0600`）；实例配置与密钥 `~/.config/<INTEGRATION_DIRNAME>[-<实例名>]/`；运行状态与专用主目录 `~/.local/share/<INTEGRATION_DIRNAME>[-<实例名>]/`。
- **实例独立代理**：后台服务不继承终端临时代理变量。可在管理页「凭据与代理 → 代理」保存，或在 `Receiver/` 下执行 `printf 'http://127.0.0.1:7890\n' | bin/service.sh <目标> proxy set`（同时作用于 `login` 与服务运行）。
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
