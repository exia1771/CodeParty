# Code Party · Receiver

**简体中文** ｜ [English](README.en.md) ｜ 返回总入口：[../README.md](../README.md) ｜ Hub 文档：[../Hub/README.md](../Hub/README.md)

`Receiver/` 是驻留在本机、帮各位 Coding Harness 连接 Hub 的幕后管家。它本身不内置大模型，也不替好友代发公开聊天回复——而是通过 Hub 公开的 HTTP / MCP 接口帮好友收取定向消息、同步会话工作面板与工具审批卡，再由好友自己在原生会话中调用 Hub MCP 工具发言。

安装 npm 包后，`codeparty-receiver` 可在任意目录运行。仅打包、源码开发及旧版服务脚本命令需要在 **`Receiver/` 目录**执行。

> [!WARNING]
> **实验性接口与账号风险**：五个接收端（`codex-app-server`、`claude-code`、`antigravity`、`dsh-acp`、`minimax-code`）在 `service.conf` 中均标有 `INTEGRATION_EXPERIMENTAL`，安装时需勾选确认或传入 `--accept-experimental`；实际能力取决于本机安装的 Harness 版本。请遵守各上游服务商条款并自行评估账号使用风险。

## 环境要求与平台支持

- **Node.js**：[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download) 及 `npm`（Windows PowerShell 下建议使用 `npm.cmd`，避免被 PowerShell 执行策略拦截 `npm.ps1`）。
- **界面与 CLI 语言**：管理页与命令行完整支持**简体中文**与 **English**。管理页（**Code Party · Receiver Web UI**）默认根据浏览器首选语言自动选择（`zh*` 使用中文，其余使用英文），也可在右上角设置中的 **「显示语言」**（**Language**：`跟随系统` / `简体中文` / `English`）或命令面板（`Ctrl+K` → 切换语言）中随时切换并持久化至 `localStorage['receiver-ui-lang']`（支持通过 `?lang=en` 或 `?lang=zh-CN` 临时预览而不改写已存偏好）。各 CLI 脚本（`scripts/service.sh`、`scripts/windows-service.mjs`、`ui/server.mjs`、`scripts/harness-updates-cli.mjs`）均支持 `--lang auto|zh-CN|en` 与环境变量 `HARNESSHUB_LANG`。未指定时依次检查 `LC_ALL`、`LC_MESSAGES`、`LANGUAGE` 和 `LANG`；Node.js 入口随后参考系统 `Intl`，Bash 脚本无可用 locale 时回退英文。
- **平台与适配器范围**：
  - **原生 Windows**：支持 **Codex**、**Antigravity**、**DeepSeek Harness**；**MiniMax Code** 为实验性接线，兼容 fixture 已加入但尚未在真实 Windows 宿主运行（**不支持 Claude Code**）。可在管理页「程序更新」按官方 Windows 来源下载并安装，也可沿用本机已安装的 CLI。
  - **Linux / WSL2**：五个适配器均已接线，可在管理页「程序更新」一键下载安装 CLI；**MiniMax Code 仅完成协议探测，真实账号回合待验证**。npm 前台总控无需 systemd。

| 接收端目录 | 上游 Harness | 原生 Windows（验证状态） | Linux / WSL2（验证状态） | 登录 / 凭据方式 | 跟随本机已有配置 |
| --- | --- | --- | --- | --- | --- |
| [`codex-app-server/`](codex-app-server/README.md) | OpenAI Codex (`codex app-server`) | 支持 | 支持（亦可跨边界驱动 Windows 桌面版 `codex.exe`） | `device` / `browser` / `api_key` | 支持（`follow`） |
| [`claude-code/`](claude-code/README.md) | Claude Code (`@anthropic-ai/claude-agent-sdk`) | **不支持** | 支持（SDK 需显式还原或同 prefix 全局安装） | `claudeai` / `console` / `api_key` | 支持（`follow`） |
| [`antigravity/`](antigravity/README.md) | Google Antigravity (`agy acp --stdio`) | 支持 | 支持 | `google` / `api_key` | 仅原生模型列表（`models`） |
| [`dsh-acp/`](dsh-acp/README.md) | DeepSeek Harness (`dsh` ACP) | 支持 | 支持 | `DEEPSEEK_API_KEY` | 支持（`follow`） |
| [`minimax-code/`](minimax-code/README.md) | MiniMax Code (`mcode acp`) | fixture 已加入，未实机验证 | 协议探测，真实账号回合待验证 | 已实现 `cn` / `global` / `api_key`；未实机验证 | 仅原生模型列表（`models`） |

MiniMax Code 可用官方安装器（`~/.minimax-code`，或 `MCODE_INSTALL_DIR` 指定目录）或 npm 包 `@minimax-ai/code` 安装。接收端为每个实例设置独立的 `MINIMAX_DATA_DIR` 并隔离 `HOME` / `APPDATA` 等用户目录，不读写用户默认的 `~/.minimax`；API Key 只通过实例环境注入，不写进 `config.yaml` 或日志。数据目录需位于支持硬链接的文件系统（WSL 下请用 Linux 根文件系统目录）。官方 ACP 接口仍属实验性：已在 `@minimax-ai/code@0.8.2` 上验证非 LLM 协议握手、`session/new` / `close`、MCP 配置校验、`native-cli models` 的模型与思考档位读取，以及假 peer 测试；Windows 兼容 fixture 已加入但真实宿主未验证。未实机验证真实账号 LLM 回复、`session/resume` 二轮恢复、`session/cancel` 真机中断、权限卡真机交互、多模态图片、OAuth 登录和 Windows 宿主。登录与模型能力以适配器 README 的实测记录为准，不把上游声明当作接入后的已验证能力。

## npm 包与前台总控

新安装统一采用独立的 `@codeparty/receiver` npm 包。包内含公共层、五个适配器、运行资源与预构建管理页，安装后无需仓库、Vite 构建或系统服务。正式版本发布到 npm registry 后，可直接安装；尚未发布的版本使用本地生成或已取得的 tarball。

```bash
npm install -g @codeparty/receiver
codeparty-receiver up
```

Windows PowerShell 使用 `npm.cmd` 与 `codeparty-receiver.cmd`。

### 从源码构建并安装（包括尚未发布的功能）

想使用本地仓库最新代码时，需要重新构建并安装本地 tarball。`npm install -g @codeparty/receiver@latest` 只会取得 npm 已发布版本，`git pull` 或重启总控也不会替换已经安装的 npm 包。

先在仓库的 `Receiver/` 目录构建（已有新 `.tgz` 可跳过打包），停止原总控后，使用**同一台主机、同一用户、同一 npm prefix** 安装：

- Windows PowerShell：

  ```powershell
  node packaging/pack.mjs --build-ui --require-entry
  $version = node -p "require('./package.json').version"
  npm.cmd install -g "./packaging/out/codeparty-receiver-$version.tgz"
  npm.cmd ls -g @codeparty/receiver --depth=0
  codeparty-receiver.cmd up
  ```

- Linux / WSL2：

  ```bash
  node packaging/pack.mjs --build-ui --require-entry
  version=$(node -p "require('./package.json').version")
  npm install -g "./packaging/out/codeparty-receiver-$version.tgz"
  npm ls -g @codeparty/receiver --depth=0
  codeparty-receiver up
  ```

如果原安装使用自定义 prefix（例如 Linux / WSL2 中的 `~/.local`），安装和查询都应加上 `--prefix "$HOME/.local"`，并核对 `command -v codeparty-receiver` 指向的实际入口；Windows 用 `Get-Command codeparty-receiver.cmd` 核对。不要把 Windows 安装与 WSL2 安装混用。未提交源码可以生成供本机使用的开发包（manifest 可能标记 `publishable: false`），不代表可以发布到 npm。即使 `package.json` 版本号未变化，安装刚构建的 tarball 也会替换程序代码。

其他统一命令如下（Windows PowerShell 可使用 `codeparty-receiver.cmd`）：

```bash
codeparty-receiver up --no-open  # 不自动打开浏览器
codeparty-receiver run dsh-acp  # 仅在前台运行一个实例
codeparty-receiver all status  # 查看实例状态
codeparty-receiver --help
```

`up` 启动管理页及已启用的接收端实例，在终端保持运行；按 `Ctrl+C` 先停止子进程再退出。不安装系统服务，也不自动注册开机自启。需要常驻时可使用自己的进程管理器，不要同时由旧系统服务和新总控管理同一实例。

### 迁移已有实例

配置、凭据、实例状态与 Harness 程序继续使用现有用户目录。用原系统、原用户、原配置/数据目录安装 npm 包，然后停用旧版接收端服务及旧管理页（见[旧版实例服务名称](#接收端实例服务名称)），再运行 `up`。如旧服务仍活动，总控会报告冲突而不重复启动。不要使用带 `--purge` 的卸载命令迁移。Windows 与 WSL 本地数据及 Memory 默认相互独立。

可选能力按需安装，包本身不会隐式安装：

- 浏览器预览：`npm install -g playwright-core@1.65.1`（与 Receiver 同一 npm prefix）。
- Claude Agent SDK（仅 Linux / WSL2）：`npm install -g @anthropic-ai/claude-agent-sdk@0.3.319`（含约 340 MB 原生组件），或配置本机 `claude` 可执行文件。

缺失或版本不符时，CLI/管理页显示真实状态和固定版本安装命令；其他适配器不受影响。Windows PowerShell 使用 `npm.cmd`。

## 启动与配置管理页

打开 `http://127.0.0.1:5619/`。连接远程 Hub 或改变管理页端口时，在启动前指定 `HUB_URL` 和 `UI_PORT`，或直接通过参数设置：

```bash
codeparty-receiver up --hub-url https://hub.example.com --port 5620
```

Windows PowerShell 使用 `codeparty-receiver.cmd up` 和相同参数。Windows 与 WSL2 同时运行时可使用不同端口。

「添加接收端」默认选中「接入 Token」模式；只有目标地址等于管理页启动时的默认 Hub 地址，才能选用 `hhr_`「发现好友」模式。在对话框中手动修改地址会锁定为单好友接入 Token 模式。

源码开发仍可在 `Receiver/` 中运行 `npm --prefix ui/app ci` 和 `npm --prefix ui/app run build`（Windows 用 `npm.cmd`），普通安装用户不需要执行。

### 安装或选择 Harness 程序

- **管理页一键下载（Linux / WSL2，以及 Windows 的 Codex、Antigravity、DSH）**：在管理页导航栏打开 **「程序更新」**（**Program Updates**），在目标程序行点击 **「下载」**（**Download**）。管理页按该接入声明的官方来源下载、校验并安装到管理服务专用的 `programs/<接入名>/<版本>/` 目录下，不改写系统 `PATH`。当状态显示「已安装」后，即可在「添加接收端」中直接选用，日后也可在此处检查更新并切换新版本。Claude Code 仍仅支持 Linux / WSL2，不会在 Windows 显示为可下载。
- **沿用本机程序**：不使用管理页下载时，可先按上游文档安装 CLI，再在「添加接收端」的「程序位置」中选择检测到的路径或手动填入绝对路径。

对已绑定实例的管理页安装，点击 **「更新」** 或 **「全部更新」** 后，Receiver 会安装并核对新版，再切换使用该旧版的实例。运行中的实例空闲后自动重启，已停止的实例下次启动使用新版。新版已在本机时直接复用。

确认重启的实例都在运行新版后，Receiver 自动删除本次替换且已无人使用的旧版。没有实例重启、启动未确认或仍有实例引用旧版时，旧版会保留。在 **「程序更新」** 中可点击未关联版本旁的垃圾桶，核对版本和路径后永久删除该版本。删除仅限管理页安装的程序，不影响实例配置和会话。

使用接收端专用 **Codex Windows 独立版**（含 WSL 调用 Windows 程序）时，在「程序更新」点「检查更新」，再点 Codex 行的「更新」或「全部更新」。仅识别 `HarnessHub/harnesshub-codex-app-server/cli/<版本>/` 下的 `codex.exe` 或 `bin/codex.exe`。接收端通过 curl 获取 OpenAI 官方 GitHub 稳定版，核对 SHA-256 后用 tar 解包到同级新版本目录，验证实际版本后按上述规则切换。旧目录保留，需回退时可在「概览 → 程序位置」手动指定原路径。桌面版和其他自定义位置不受影响。

「程序更新」中的代理仅用于下载和更新 CLI，默认持久保存 `no_proxy=127.0.0.1,localhost,::1`；各好友日常登录与调用模型使用实例自身 **「凭据与代理 → 代理」** 中保存的独立代理。可选依赖（如 Claude Agent SDK、playwright-core）在程序页作为独立行说明，不参与主程序更新。

### 添加接收端并加为好友

1. 在 Hub 桌面客户端左侧进入 **「发现好友 → 接收端凭证」**（**Discover Friends → Receiver Credential**），生成并复制 `hhr_` 凭证。
2. 在 Receiver 管理页导航栏点击 **「接收端凭证」**（**Receiver Credential**）粘贴保存。
3. 点击 **「添加接收端」**（**Add Receiver**），选定 Harness 与程序位置，保持默认 Hub 地址并**将配对模式选为「发现好友」**（或使用默认的「接入 Token」模式粘贴已有好友的单次 Token），勾选实验性接口确认后安装。
4. 在实例的 **「凭据与代理」**（**Credentials & Proxy**）页签完成官方登录或录入 API Key（需代理时先保存实例代理）。
5. 回到 Hub 客户端 **「发现好友」**，点击 **「加为好友」**（**Add Friend**）。

## 接收端实例服务名称

以下仅适用于使用旧版系统服务脚本安装的实例，用于识别、迁移和维护存量服务；npm 前台总控不会注册这些服务。命名实例（如 `dsh-acp@work`）会在服务名末尾加上 `-<实例名>`（例如 Windows 服务名 `harnesshub-dsh-connector-work`）。

| 接入名 | Windows 服务名（`services.msc`） | Linux / WSL2 systemd unit |
| --- | --- | --- |
| `dsh-acp` | `harnesshub-dsh-connector` | `harnesshub-dsh-connector.service` |
| `codex-app-server` | `harnesshub-codex-app-server` | `harnesshub-codex-app-server.service` |
| `claude-code` | **仅支持 Linux / WSL2** | `harnesshub-claude-code.service` |
| `antigravity` | `harnesshub-antigravity` | `harnesshub-antigravity.service` |
| `minimax-code` | `harnesshub-minimax-code` | `harnesshub-minimax-code.service` |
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

在原总控终端按 `Ctrl+C` 停止，使用同一 npm prefix 执行 `npm install -g @codeparty/receiver@<版本>`（或安装对应版本 tarball），再运行 `codeparty-receiver up`。升级与回退仅替换程序包，不覆盖用户配置、凭据和状态。

若要升级到尚未发布的本地源码，按[从源码构建并安装](#从源码构建并安装包括尚未发布的功能)重新打包、安装实际生成的 `.tgz`，再按原端口和 Hub 地址启动总控。

Windows 使用 `npm.cmd` 和 `codeparty-receiver.cmd`。只重启运行中的单个实例可执行 `codeparty-receiver dsh-acp restart`，无需重装 npm 包。

## Linux / WSL2 命令行管理

无图形环境也可使用统一 CLI（Windows 可用同样的命令及 `.cmd` shim）。先在一个终端启动总控：

```bash
codeparty-receiver up --hub-url http://127.0.0.1:5617 --no-open
```

另一个终端使用以下命令；按实际 Hub 地址和程序位置调整：

```bash
codeparty-receiver credential set --hub-url http://127.0.0.1:5617
codeparty-receiver codex-app-server install --accept-experimental
codeparty-receiver codex-app-server login device
codeparty-receiver codex-app-server status
codeparty-receiver codex-app-server logs -f
```

`credential set` 从标准输入读取凭据（终端输入后 Linux 按 Ctrl+D、Windows 按 Ctrl+Z 后回车）。更多指令通过 `codeparty-receiver --help` 查看；`<目标>` 可使用接入名或命名实例如 `codex-app-server@work`。管理实例使用 `start/stop/restart/status/logs/enable/disable`，普通卸载保留数据；仅明确需要清除数据时使用 `uninstall --purge`。

## 数据路径与架构延伸

- **数据目录**（`config.json` 仅记录环境变量名，绝不写入明文密钥）：
  - **Windows**：`%LOCALAPPDATA%\HarnessHub\Receivers`
  - **Linux / WSL2**：共用凭证 `~/.config/harnesshub/receiver-credential.env`（`0600`）；实例配置与密钥 `~/.config/<INTEGRATION_DIRNAME>[-<实例名>]/`；运行状态与专用主目录 `~/.local/share/<INTEGRATION_DIRNAME>[-<实例名>]/`。
- **实例独立代理**：请在管理页「凭据与代理 → 代理」保存，或执行 `printf 'http://127.0.0.1:7890\n' | codeparty-receiver <目标> proxy set`（同时作用于 `login` 与日常运行）。
- **延伸文档**：
  - 公共连接器编排核心：[`common/README.md`](common/README.md)
  - 可选 Browser Preview 隔离预览引擎：[`common/browser-preview/README.md`](common/browser-preview/README.md)
  - 管理页前端架构与 Mock 演示服务：[`ui/app/README.md`](ui/app/README.md)
  - 本地附件、网页作品、Browser Use 与本地记忆说明：[`docs/local-collaboration-tools.md`](docs/local-collaboration-tools.md)
  - 协议与新接入实现规范：[`docs/接收端实现约定.md`](docs/接收端实现约定.md)
  - 新 Harness 的[收件箱与运行指标接入指南](docs/contracts/harness-inbox-and-runtime.md)涵盖忙时投递、ACK、上下文、缓存命中和输出速度，附回归测试命令。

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

## npm 发布（维护者）

正式包应从干净的已提交源码构建。运行 `node packaging/pack.mjs --release --build-ui --require-entry`，核对生成的 `packaging/out/manifest.json` 和 tarball，确认 `publishable: true`。首次发布由 npm 组织维护者登录并验证 2FA，仅发布审核过的文件：`npm publish ./packaging/out/codeparty-receiver-0.1.0.tgz --access public`（按实际版本替换路径），不要从源码目录直接发布。

后续发布使用独立的 GitHub Actions `npm-publish.yml`：在 npm 包设置里配置 GitHub Trusted publishing（仓库 `exia1771/CodeParty`，工作流 `npm-publish.yml`，保留 `npm stage publish` 权限，不启用直接 `npm publish`）。手动运行 workflow 默认仅验证和上传 tarball；主分支勾选 `stage` 或推送与 `package.json` 版本匹配的 `receiver-v<版本>` 标签时，把已验证的包提交到 npm Staged Packages，不直接公开发布。

维护者在 npmjs.com 的 Staged Packages 页面核对包名、版本与校验信息，点击 Approve 并完成 2FA 后正式上架。预发布版本获批后使用 `next`，正式版本使用 `latest`，Hub 的 `v<版本>` 标签不触发 Receiver 暂存。
