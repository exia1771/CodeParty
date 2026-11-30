# Code Party · Receiver

**简体中文** ｜ [English](README.en.md) ｜ 返回总入口：[../README.md](../README.md) ｜ Hub 文档：[../Hub/README.md](../Hub/README.md)

`Receiver/` 是驻留在本机、帮各位 Coding Harness 连接 Hub 的幕后管家。它本身不内置大模型，也不替好友代发公开聊天回复——而是通过 Hub 公开的 HTTP / MCP 接口帮好友收取定向消息、同步会话工作面板与工具审批卡，再由好友自己在原生会话中调用 Hub MCP 工具发言。

以下所有命令如无特别说明，均在 **`Receiver/` 目录**下执行（从仓库根目录先 `cd Receiver`）。`scripts/` 存放服务管理与 CLI 脚本，各适配器的运行入口位于对应子目录的 `src/`。

> [!WARNING]
> **实验性接口与账号风险**：四个接收端（`codex-app-server`、`claude-code`、`antigravity`、`dsh-acp`）在 `service.conf` 中均标有 `INTEGRATION_EXPERIMENTAL`，安装时需勾选确认或传入 `--accept-experimental`；实际能力取决于本机安装的 Harness 版本。请遵守各上游服务商条款并自行评估账号使用风险。

## 环境要求与平台支持

- **Node.js**：[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download) 及 `npm`（Windows PowerShell 下建议使用 `npm.cmd`，避免被 PowerShell 执行策略拦截 `npm.ps1`）。
- **界面与 CLI 语言**：管理页与命令行完整支持**简体中文**与 **English**。管理页（**Code Party · 接收端驿站** / **Receiver Station**）默认根据浏览器首选语言自动选择（`zh*` 使用中文，其余使用英文），也可在侧边栏左下角的 **「显示语言」**（**Language**：`跟随系统` / `简体中文` / `English`）或命令面板（`Ctrl+K` → 切换语言）中随时切换并持久化至 `localStorage['receiver-ui-lang']`（支持通过 `?lang=en` 或 `?lang=zh-CN` 临时预览而不改写已存偏好）。各 CLI 脚本（`scripts/service.sh`、`scripts/windows-service.mjs`、`ui/server.mjs`、`scripts/harness-updates-cli.mjs`）均支持 `--lang auto|zh-CN|en` 与环境变量 `HARNESSHUB_LANG`。未指定时依次检查 `LC_ALL`、`LC_MESSAGES`、`LANGUAGE` 和 `LANG`；Node.js 入口随后参考系统 `Intl`，Bash 脚本无可用 locale 时回退英文。
- **平台与适配器范围**：
  - **原生 Windows（`node .\scripts\windows-service.mjs`）**：支持 **Codex**、**Antigravity**、**DeepSeek Harness**（**不支持 Claude Code**）。请先按上游文档在 Windows 安装所需 CLI，再在添加接收端时选择其路径。
  - **Linux / WSL2（`bash scripts/service.sh`）**：支持全部 4 种接收端，可在管理页「程序更新」一键下载安装 CLI。依赖 `systemd` 系统服务；若 WSL 发行版尚未启用 `systemd`，需在 `/etc/wsl.conf` 中设置 `[boot] systemd=true` 并在 Windows 执行 `wsl --shutdown` 后重开。

| 接收端目录 | 上游 Harness | 原生 Windows 服务 | Linux / WSL2 systemd | 登录 / 凭据方式 | 跟随本机已有配置 |
| --- | --- | --- | --- | --- | --- |
| [`codex-app-server/`](codex-app-server/README.md) | OpenAI Codex (`codex app-server`) | 支持 | 支持（亦可跨边界驱动 Windows 桌面版 `codex.exe`） | `device` / `browser` / `api_key` | 支持（`follow`） |
| [`claude-code/`](claude-code/README.md) | Claude Code (`@anthropic-ai/claude-agent-sdk`) | **不支持** | 支持（SDK 需显式还原或同 prefix 全局安装） | `claudeai` / `console` / `api_key` | 支持（`follow`） |
| [`antigravity/`](antigravity/README.md) | Google Antigravity (`agy acp --stdio`) | 支持 | 支持 | `google` / `api_key` | 仅原生模型列表（`models`） |
| [`dsh-acp/`](dsh-acp/README.md) | DeepSeek Harness (`dsh` ACP) | 支持 | 支持 | `DEEPSEEK_API_KEY` | 支持（`follow`） |

## npm 包与前台总控（验证中）

`Receiver/` 可以打成独立的 `@codeparty/receiver` 包。包内含公共层、四个适配器、运行资源与预构建管理页，安装后不需要仓库或 Vite 构建；当前阶段只验证 `npm pack` 产物，尚未发布。

```bash
# 从本仓库验证（--build-ui 会先构建 ui/dist）
node packaging/pack.mjs --build-ui
npm install -g ./packaging/out/codeparty-receiver-0.1.0.tgz

# 发布后
npm install -g @codeparty/receiver
```

统一入口：

```bash
codeparty-receiver up            # 前台总控；启动管理页与已启用的实例
codeparty-receiver run dsh-acp   # 只在前台运行一个实例
codeparty-receiver --help        # 实例启停、状态、日志、配置、认证与程序管理
```

`up` 沿用 `127.0.0.1:5619` 管理页与现有 `HUB_URL`、端口规则；`Ctrl+C` 会先停止子进程再退出。实例仍是独立子进程，配置、凭据、代理和实验性确认沿用现有规则，不因总控共用而串用。

配置、凭据、实例状态与 Harness 程序仍写入现有用户目录（`~/.config`、`~/.local/share`，Windows 对应用户目录）；程序目录在运行时按只读对待，升级/回退只替换程序，不覆盖这些数据。升级或回退：

```bash
npm install -g @codeparty/receiver@<版本>
```

本包不安装系统服务、不承诺开机自启；需要常驻时继续使用现有 systemd / Windows 服务脚本或你自己的进程管理器。旧 `scripts/service.sh`、`scripts/windows-service.mjs` 仍随包提供，兼容旧实例和迁移。

可选能力按需安装，包本身不声明、也不隐式安装：

- 浏览器预览：`npm install -g playwright-core@1.65.1`（与 Receiver 同一 npm prefix）。
- Claude Agent SDK（仅 Linux）：`npm install -g @anthropic-ai/claude-agent-sdk@0.3.319`（含约 340 MB 原生组件），或配置本机 `claude` 可执行文件。

缺失或版本不符时，CLI/管理页显示真实状态和固定版本安装命令；`up`/`run` 与其他适配器不受影响。

## 首次构建与启动管理页（推荐）

### 1. 构建管理页前端（首次必做）

公开源码仓库不包含 `ui/dist/` 构建产物。在 `Receiver/` 目录下执行：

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

Windows 与 WSL2 共用同一份源码目录时，任意一侧构建出的 `ui/dist/` 均可直接使用。哪个系统启动了管理页，它就管理哪个系统上的实例与程序；若想同时打开两侧管理页，可让 Windows 使用默认端口 `5619`，在 WSL2 首次 `install` 前设置 `UI_PORT=5620`（或手动运行 `UI_PORT=5620 bash scripts/service.sh ui --no-open`）并访问 `http://127.0.0.1:5620/`。

### 2. 启动管理页与 `HUB_URL` 规则

管理页只监听本机 `http://127.0.0.1:5619/`，默认以 `http://127.0.0.1:5617` 为目标 Hub，并**随第一个接收端实例的服务一起启动**，通常不需要再单独运行 `ui`：

- **Linux / WSL2**：`install` 会创建并启用 `harnesshub-receiver-console.service`。它是随系统启动的 systemd system unit，但以**安装账号**（`User=<uid>`）运行，不是 root；因此不需要先登录、也不会因为服务化而让网页操作绕过 `sudo`。若端口上是你自己刚用 `ui` 打开的前台页面，unit 仍会登记并启用，系统服务在前台页关闭后由 `Restart=always` 自动接管，不结束当前页面。
- **Windows**：`node .\scripts\windows-service.mjs <目标> install|start|restart`（以及 `all restart`）会登记当前用户的登录启动项，并在页面未运行时启动一个后台管理页；重新登录后自动恢复，不需要手动执行 `ui`。它是**当前用户的普通进程，不是 Windows 服务**：直接 `sc.exe start` / `services.msc` 启停接收端服务不会拉起管理页；无人登录时也没有页面；从管理员 PowerShell 安装时只登记登录自启、不立即拉起升权页面（避免绕过 UAC），可普通权限运行 `ui` 或下次登录后再用。如果安装请求正由你自己刚用 `ui` 打开的前台页面承载，会登记登录自启并启动一次**最多 5 分钟的延迟接管**：关闭该前台页面后由后台页面接管，不会结束当前页面；超时或端口被无关程序占用则放弃并保留登录自启。识别只使用固定的 `/api/health` 应用标识，不依赖页面标题。
- **多实例**：全机（Windows 为每用户）只有一个管理页。安装第二个实例只复用已有页面，不会为每个 Harness 各开一个端口；端口被占用时只提示，不结束已有进程（可能是你自己前台运行的页面）。
- **首次安装前或调试**：仍可手动运行 `ui`。服务管理页已在运行时，`ui` 会直接打开它的地址而不再绑定同一端口；需要旧的前台终端模式时用 `ui --foreground`（先停掉服务管理页）。

`HUB_URL`、`UI_PORT` 和界面语言会在第一次 `install` 时写入管理页的 unit / Windows 启动项，之后 `install`、`start`、`restart` 在环境变量未显式设置时沿用已保存的值，避免远端 Hub 用户重新安装后回到 `127.0.0.1` 而无法使用 `hhr_` 发现好友。要更换 Hub 地址或端口，先设置环境变量再执行一次 `install`：

```bash
# Linux / WSL2：在首次 install 前设置；远端 Hub 必须在这里指定
export HUB_URL=https://hub.example.com
# 可选：换端口（默认 5619）
export UI_PORT=5620
bash scripts/service.sh <接入名> install --accept-experimental
```

```powershell
# Windows PowerShell：同样在首次 install 前设置
$env:HUB_URL = 'https://hub.example.com'
# $env:UI_PORT = '5620'
node .\scripts\windows-service.mjs <接入名> install --accept-experimental
```

> [!NOTE]
> 从 Git worktree 或临时目录执行 `install` 时，为避免长期 unit 指向随后会被删除的路径，不会注册管理页服务；请用 `ui` 前台打开，或从稳定检出安装。回退到不包含管理页服务的新旧版本时，先执行 `sudo systemctl disable --now harnesshub-receiver-console.service`，否则旧版 `ui` 会因端口已占用而无法启动。

> [!IMPORTANT]
> **`hhr_` 发现好友 vs 自定义地址接入 Token**：「添加接收端」对话框默认选中「接入 Token」模式，且仅在目标地址等于**启动管理页时的默认 `HUB_URL`** 时允许选择 `hhr_`「发现好友」模式；一旦在对话框里手改地址，界面会锁定为单好友「接入 Token」配对模式。因此，使用 `hhr_` 凭证添加接收端时，请在对话框中**将配对模式选为「发现好友」**；若连接远程或自定义端口的 Hub，请务必在首次 `install`（或手动启动管理页）前先设置环境变量 `HUB_URL`。

### 3. 安装或选择 Harness 程序

- **Linux / WSL2（管理页一键下载）**：在管理页左下角打开 **「程序更新」**（**Program Updates**），在目标程序行点击 **「下载」**（**Download**）。管理页会自动下载、校验并安装到管理服务专用的 `programs/<接入名>/<版本>/` 目录下，不改写 shell 的 `PATH`。当状态显示「已安装」后，即可在「添加接收端」中直接选用，日后也可在此处检查更新并切换新版本。
- **原生 Windows**：管理页「程序更新」在 Windows 上会禁用自动下载并说明原因。请先按上游文档在 Windows 安装对应的 CLI（Codex、Antigravity 或 DSH），再在「添加接收端」的「程序位置」中选择检测到的路径或手动填入绝对路径。

「程序更新」中的代理仅用于下载和更新 CLI；各好友日常登录与调用模型使用实例自身 **「凭据与代理 → 代理」** 中保存的独立代理。

### 4. 添加接收端并加为好友

1. 在 Hub 桌面客户端左侧进入 **「发现好友 → 接收端凭证」**（**Discover Friends → Receiver Credential**），生成并复制 `hhr_` 凭证。
2. 在 Receiver 管理页左下角点击 **「接收端凭证」**（**Receiver Credential**）粘贴保存。
3. 点击 **「添加接收端」**（**Add Receiver**），选定 Harness 与程序位置，保持默认 Hub 地址并**将配对模式选为「发现好友」**（或使用默认的「接入 Token」模式粘贴已有好友的单次 Token），勾选实验性接口确认后安装。
4. 在实例的 **「凭据与代理」**（**Credentials & Proxy**）页签完成官方登录或录入 API Key（需代理时先保存实例代理）。
5. 回到 Hub 客户端 **「发现好友」**，点击 **「加为好友」**（**Add Friend**）。

## 接收端实例服务名称

每个接收端实例都注册为独立的系统服务，首次安装默认随系统启动。命名实例（如 `dsh-acp@work`）会在服务名末尾加上 `-<实例名>`（例如 Windows 服务名 `harnesshub-dsh-connector-work`）。

| 接入名 | Windows 服务名（`services.msc`） | Linux / WSL2 systemd unit |
| --- | --- | --- |
| `dsh-acp` | `harnesshub-dsh-connector` | `harnesshub-dsh-connector.service` |
| `codex-app-server` | `harnesshub-codex-app-server` | `harnesshub-codex-app-server.service` |
| `claude-code` | **仅支持 Linux / WSL2** | `harnesshub-claude-code.service` |
| `antigravity` | `harnesshub-antigravity` | `harnesshub-antigravity.service` |
| 管理页（全机唯一） | 当前用户后台进程 + 登录启动项，非 SCM 服务 | `harnesshub-receiver-console.service`（`User=<安装账号>`） |

- **Linux / WSL2 服务管理与网页 sudo 授权**：unit 文件位于 `/etc/systemd/system/`。在管理页执行安装、重启或卸载时，网页会弹出「需要 Linux 管理员授权」对话框，输入运行管理页的 Linux 账号密码即可经本机管理服务单次传给 `sudo`（密码不落盘、不记日志）。WSL2 的开机自启在发行版启动时触发。
  ```bash
  systemctl list-unit-files 'harnesshub-*.service'
  systemctl status harnesshub-dsh-connector.service
  bash scripts/service.sh dsh-acp restart
  sudo journalctl -u harnesshub-dsh-connector.service -f
  ```
- **Windows 服务管理与虚拟账号权限**：可在 `services.msc` 中查看，或在管理员 PowerShell 中运行管理命令以避免重复弹窗。每个 Windows 服务运行在独立的虚拟账号 `NT SERVICE\<服务名>` 下；安装脚本会自动为其授予共用凭证与本实例目录的访问权限（请确保 Node.js、仓库目录、所选 CLI 以及自定义工作区路径对该虚拟账号可读可执行）。
  ```powershell
  Get-Service -Name 'harnesshub-*'
  Get-Service -Name harnesshub-dsh-connector
  node .\scripts\windows-service.mjs dsh-acp restart
  ```
- **从旧版用户级服务迁移**：用原安装账号、原实例名和原配置目录重新执行一次 `install`（例如 Linux / WSL2 执行 `bash scripts/service.sh dsh-acp install --accept-experimental`，管理员 PowerShell 执行 `node .\scripts\windows-service.mjs dsh-acp install --accept-experimental`），即可自动停用旧版用户级 unit 或计划任务，并无损沿用既有实例配置与凭证。

## 更新并重启接收端

拉取最新源码后，在 `Receiver/` 目录下执行：

- **Windows（用原安装账号的管理员 PowerShell 执行）**：
  ```powershell
  node .\scripts\windows-service.mjs all restart
  node .\scripts\windows-service.mjs all status
  ```
- **Linux / WSL2（用原安装账号执行，按提示完成 sudo 授权）**：
  ```bash
  bash scripts/service.sh all restart
  bash scripts/service.sh all status
  ```

首次从同一源码目录重启已安装服务时，脚本会自动同步注册表中的程序路径，并保留所有实例名、配置、凭据与自启动设置。若只需操作单个实例，把 `all` 替换为接入名或命名实例（如 `codex-app-server` 或 `dsh-acp@work`）。

管理页前端代码更新后，在 `Receiver/` 下重新运行 `npm --prefix ui/app run build`（Windows 用 `npm.cmd`）并刷新浏览器，不需要重启管理页。管理页后台脚本（`ui/server.mjs`）更新后需要重载页面进程：Linux / WSL2 执行 `sudo systemctl restart harnesshub-receiver-console.service`；Windows 先结束正在运行的 `node .../ui/server.mjs` 进程，再执行一次 `node .\scripts\windows-service.mjs <目标> start`（或重新登录），服务管理页会自动恢复。

## Linux / WSL2 命令行管理

在无图形界面的 Linux 服务器或 WSL2 终端中，可直接在 `Receiver/` 目录下完成全套安装与运维：

```bash
export HUB_URL=http://127.0.0.1:5617                                    # 按实际可达的 Hub 地址设置
bash scripts/service.sh credential                                      # 粘贴保存共用的 hhr_ 接收端凭证（不回显）
bash scripts/service.sh codex-app-server install --accept-experimental  # 安装并启动实例（实验性接入需带确认参数）
bash scripts/service.sh codex-app-server login device                   # 官方登录（按接入支持的方式选择）
bash scripts/service.sh codex-app-server status                         # 查看服务运行状态
bash scripts/service.sh codex-app-server logs -f                        # 跟随查看脱敏日志
```

常用子命令一览（`<目标>` 可填 `<接入名>`，或命名实例 `<接入名>@<实例名>` 如 `codex-app-server@work`；Windows 下可将 `bash scripts/service.sh` 替换为 `node .\scripts\windows-service.mjs` 执行服务启停、状态查询等对应子命令）：

```bash
bash scripts/service.sh                                                 # 列出所有接入与已安装实例状态
bash scripts/service.sh ui [--no-open] [--foreground]                  # 打开管理页；服务管理页已在运行时复用 (http://127.0.0.1:5619/)
bash scripts/service.sh <接入名> candidates                             # 列出本机检测到的可选 Harness 可执行文件
bash scripts/service.sh <目标> install [--accept-experimental]          # 生成/升级配置、询问缺失密钥、注册并启动系统服务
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

## 数据路径与架构延伸

- **数据目录**（`config.json` 仅记录环境变量名，绝不写入明文密钥）：
  - **Windows**：`%LOCALAPPDATA%\HarnessHub\Receivers`
  - **Linux / WSL2**：共用凭证 `~/.config/harnesshub/receiver-credential.env`（`0600`）；实例配置与密钥 `~/.config/<INTEGRATION_DIRNAME>[-<实例名>]/`；运行状态与专用主目录 `~/.local/share/<INTEGRATION_DIRNAME>[-<实例名>]/`。
- **实例独立代理**：系统服务不继承终端里的临时代理环境变量。请在管理页「凭据与代理 → 代理」保存，或执行 `printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh <目标> proxy set`（同时作用于 `login` 与日常运行）。
- **延伸文档**：
  - 公共连接器编排核心：[`common/README.md`](common/README.md)
  - 可选 Browser Preview 隔离预览引擎：[`common/browser-preview/README.md`](common/browser-preview/README.md)
  - 管理页前端架构与 Mock 演示服务：[`ui/app/README.md`](ui/app/README.md)
  - 本地附件、网页作品、Browser Use 与本地记忆说明：[`docs/local-collaboration-tools.md`](docs/local-collaboration-tools.md)
  - 协议与新接入实现规范：[`docs/接收端实现约定.md`](docs/接收端实现约定.md)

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
