# Receiver 程序版本、更新与下载契约（v1）

2026-11-26 Exia 确认：原生 Harness 程序的安装来源、版本、更新和下载由 Receiver 自行管理，Hub 不展示或发出这类任务。Receiver 管理 UI 使用左下角、接收端凭证上方的全局「程序更新」入口，只保留一个紧凑程序列表：名称、版本、路径以及行级下载/更新和日志。无返回按钮、独立下载区或结果卡，切换页面使用侧栏。过程及回执可从行内日志查看。它只列出本环境已经实现的接收端对应程序。

## 1. 接收端实现要求

- 每个接入在其目录提供 `program-management.mjs` 的 v1 provider，并在 `common/program-providers.mjs` 注册；公共层不按商店、某个工具或第三方列表推断新增应用。未实现/未注册的接收端不应出现下载、更新按钮。
- Provider 标识与实际 `service.conf` / 原生 Windows integration 一致：`version: 1`、`integration`、`harness`、可选的 `settings_section`（配置段名，缺省等于 `harness`；用于 MiniMax Code 这类 section 与 harness 不同的接入）、`display_name`、支持的平台、`update_sources`、`downloads`。更新来源声明 `{source, adapter, package_name}`（当前真正执行的 adapter 为经验证 `npm-global` 的 `npm`，将来的来源需实现自己的探测/执行/复核能力）。下载声明固定的 `{id,label,kind,package_name?,url?}`，现支持 `npm-package` 和 `official-page`，不会因描述里出现任意命令就执行。
- 多组件下载使用每一来源可选的 `component_id`（默认 `program`）、`component_label`（默认程序展示名）、`component_optional`（默认 `false`）。同组件的多个来源是互斥选择，不同组件是不同获取项；同组名称/可选性必须一致、来源 ID 不重复。管理页把可选组件显示为独立程序行并说明其不参与主程序更新；主程序一键下载仍只使用固定 CLI 来源。npm 来源可声明精确 SemVer `version`，用于接收端固定依赖；不指定则查询官方最新。下载专用依赖不因此获得主程序更新权限，更新仍只认 `update_sources`。
- 通用 `resolveProgramExecutable(integration,config)` 从注册 provider 对应的配置段 `config[settings_section ?? harness].executable` 取得显式入口；如 SDK 捆绑默认入口、Codex 桌面版已替换旧版本目录等特殊情况，由该 provider 可选的 `resolve_executable(section)` 优先负责本机只读解析，返回空值时仍保留显式入口。Codex 复用原生启动时的桌面程序定位函数，不另猜安装目录、不改配置、不赋予桌面安装自动更新权限。公共管理页不再维护另一份 Harness 程序名字表。解析不到、来源未知时不伪造已安装状态。
- `listProgramProviders(integrationNames)` 按当前 Receiver manager 实际支持的 integration 及平台过滤；已实现但没有配置任何实例的程序可以有下载行，不因此伪造已安装版本。Windows 原生显示 Codex / DSH / Antigravity / MiniMax Code，Claude 当前有 WSL/Linux 实现。新增接收端要实现/注册自己的来源声明和对应适配器，补实际支持的平台与测试，不能只添加一个 UI 按钮或冒用已有包名。

| 已实现 Receiver | 已验证 npm 更新/下载包 | 官方其它下载途径 |
| --- | --- | --- |
| `codex-app-server` | `@openai/codex` | [OpenAI Codex](https://github.com/openai/codex) |
| `dsh-acp` | `@deepseek-ai/dsh` | [DeepSeek Harness](https://github.com/deepseek-ai/deepseek-harness) |
| `claude-code` | `@anthropic-ai/claude-code`；可选下载接收端依赖 `@anthropic-ai/claude-agent-sdk` 的实际固定版本（见本接入 `package.json`） | [Claude Code 安装说明](https://code.claude.com/docs/en/setup)；SDK 不单独自动升级 |
| `antigravity` | 无已验证官方 npm 包 | [官方下载](https://antigravity.google/download)、[官方 CLI 说明](https://antigravity.google/docs/getting-started?tab=cli) |
| `minimax-code` | `@minimax-ai/code` | [MiniMax Code 官方仓库](https://github.com/MiniMax-AI/minimax-code)（官方安装脚本装到 `~/.minimax-code`；该布局不当作 npm-global 自动更新） |

以上来源为 2026-11-26 核实的各项目官方下载途径，不把第三方同名 npm 包或未验证的独立程序当成可自动更新来源。

## 2. 版本和更新

物理 `install_id` 区分 Receiver 自身安装和运行实例。不以 shim 或某个 Hub 的私有状态目录作为物理安装身份；来源/已安装/运行/候选版本分开，未知保持未知。管理页轮询按安装入口稳定缓存检查快照，不按短 TTL 重复探测；维护状态、活动任务与运行字段每次轮询从轻量本地记录刷新，避免解除维护或任务结束后 UI 永久卡住。显式检查更新、程序路径变化、下载/安装/更新完成等事件才使版本快照失效，真实检查错误在无缓存时仍显示。`check` 只查候选；仅已验证来源、候选确实较新才展示更新。用户在 GUI 点击更新/全部更新后确认本次操作，发送本地 `execute:true`，不是默认打开永久执行权限。

`common/harness-updates.mjs` 复用 Provider 的 npm 包及 source/adapter 声明，严格校验当前目标的真实包根、npm prefix、原生版本与入口。后台以物理安装去重，协调共享实例自然空闲及暂停新轮次、核实服务确实停止，再更新并复检；只在确定终态后恢复原先运行的服务。结果未知不假报成功，不强行停止活动。管理页仅显示简洁版本与结果，账本、锁和维护标记为本地执行细节；CLI 同样尊重来源、候选与实例状态，不能停服务时诚实拒绝。执行器不是接受聊天、Hub 或任意 URL/shell 的通用任务代理。

npm 更新先在独立 prefix 和 cache 中准备确切目标版本，核实 manifest、固定 launcher 和实际程序版本，再以同一 cache 对原 prefix 执行离线安装。网络准备失败不修改原全局安装；进入真实安装后，必须等待 npm 实际退出并复核，不能把超时通知当成进程已经结束。使用原选定入口而非重新按 PATH 搜索，活动任务保留同一物理安装标识。终态记录原版本或目标版本是否经实际验证；未验证的安装保留维护保护，不贸然启动。管理 UI 的原运行目标及恢复回执由服务端任务记录管理，刷新或丢失浏览器回执不取消已接受的恢复流程，也不允许重复更新或清除另一任务的维护标记。终态安装若 `restore_managed=true`、`restore_targets` 非空且 restoration 尚无最终 `succeeded`/`failed`/`skipped` 回执，仍视为活动；轮询不得清除 `active_job` 或因终态安装而失效版本缓存，只有恢复真正收尾后才允许下一次版本核对。

## 3. 下载

Codex 的 `standalone_upgrade` 仅针对接收端 Windows 独立目录 `HarnessHub/harnesshub-codex-app-server/cli/<版本>/{codex.exe,bin/codex.exe}`（含 WSL 挂载路径），目录版本必须与实测稳定版匹配。检查更新读取 OpenAI 官方 GitHub 最新稳定版的 Windows 平台包。确认更新沿用下文的 `upgrade` 请求，指定 `sourceId: official`。服务端从已确认的实例配置解析旧入口，复核候选、下载地址、SHA-256、包清单与 CLI 实测版本，保留旧目录并按相同流程切换。未带升级请求的 `official-page` 保持原网页行为，独立版不授权原地 npm 更新。

管理页为已关联实例的受管程序提供「更新」和「全部更新」。`managed_installs[].installed_candidate_version` 表示本机已有的更高版本，优先使用检查更新找到的更高候选。确认后向 `/api/harness-program-download` 的主程序安装请求附加 `upgrade: { fromVersion, toVersion, targets: [{ target, connectionVersion }] }`。服务端按接入和版本从管理目录解析入口，复用已安装版本或完成下载安装，核实新版的实际版本。缺少 `upgrade` 的下载和首次安装沿用原行为。

切换由管理服务完成，进度阶段包括 `draining` 和 `switching`。服务端标记旧安装维护，等待关联实例空闲，核对连接设置版本和旧路径，再逐个保存并重启原先运行的实例。已停用的实例保持停止。重启失败时尝试为该实例恢复旧入口并重启，先前成功的实例保留新版。仅完整切换返回 `kind: switched`，失败需查看对应实例的回执。其他安装来源仍按原有更新权限处理。

全局 UI 通过 `updates.programs` 获得当前 manager 的来源。Linux / WSL 与 Windows 的「下载」按固定主程序来源提交 `execute: true`、`autoInstall: true` 和请求 ID；Windows 只显示 `platforms` 声明支持的接入，Claude 仍不在 Windows 列出。npm 包按注册版本校验完整性后安装到管理目录，Antigravity 校验官方 Windows / Linux 清单与二进制。只有安装完成才返回 `kind: installed`。可选组件只下载官方程序包，返回 `kind: npm-package`，不自动安装或获得更新权限。命令行及未请求自动安装的 API 调用沿用以下获取方式。

- `npm-package`：通过所选真实 npm 入口获取固定官方包的确切候选或声明版本，以 `npm pack --ignore-scripts` 下载到 Receiver `<updateStateDir>/downloads/<uuid>/`。这是官方 npm tarball，不是含平台可选依赖的完整离线安装器。下载不启动程序、不变更 npm 全局安装、不停止正在运行的接收端。反馈核实的实际文件路径和版本，失败报告真实原因。
- `official-page`：返回该 Provider 已核实的 HTTPS 官方入口，用户点击后在浏览器获取原厂安装器或阅读官方下载说明；不声称已经把程序安装到机器。此模式不在 Receiver 内运行未经验证的安装脚本。
- CLI 可列出当前平台已实现的程序下载来源，再按 integration/source 执行本次下载，不接受任意包名或路径。扩展新下载类型时，由对应 Receiver 提供可验证的执行/回执，相同安全边界和来源映射，页面只根据注册能力显示。

日志按钮按物理安装或未配置的程序行展示实际步骤、各下载项回执及更新任务状态。更新和 npm 包下载显示真实阶段、进度条、独立 cache 已观察字节与估算速度；npm 多依赖总传输大小未知时使用不确定进度，不伪造百分比或将缓存字节冒充精确网络流量。官方网页来源只返回入口，不显示不存在的 Receiver 下载进度。关闭弹窗/切换管理页不取消已确认任务；持久更新任务可在重新打开页面后查询，独立下载进度与近期结果可在管理服务进程存活期间通过请求 ID 查询，页面刷新不丢失活动下载。

### 受管版本清理

管理页安装的版本按接入和版本号独立保存。「程序更新」在未关联版本行提供删除按钮，确认名称、版本和入口后向 `/api/harness-program-remove` 提交 `{ integration, version, execute: true }`。服务端从已验证的本地安装清单定位版本，复核真实目录、实例配置、运行记录及维护状态，只删除 `<updateStateDir>/programs/<integration>/<version>/`。下载包、外部安装、独立版、实例配置和会话均不在清理范围。

受管升级完整切换后，若本次有实例重启且所有重启实例的进程和运行版本均与新安装匹配，服务端按相同规则自动清理本次替换的旧版。仍在使用的版本保留。清理失败通过更新回执说明，不撤销已成功的切换。没有重启或无法核实新版启动时保留旧版。

## 4. 程序传输代理

按照 Exia 2026-11-26 补充要求，程序更新页工具栏提供 Proxy 设置弹窗：默认沿用程序执行环境，可选择直连或显式 HTTP(S)/SOCKS5 代理与绕过地址。代理地址使用普通可见文本输入，不把整个地址作为密码隐藏；已保存的认证地址仍只显示脱敏摘要，不将认证信息回填到输入框。`common/program-transfer.mjs` 将设置作用于本地 npm 查询、打包下载和更新的子进程，不修改系统环境、用户 npmrc、浏览器或各接收端模型代理。设置保存在本地更新状态目录的独立私有环境文件，已保存认证信息不回显、不进入任务日志。首次保存自定义代理时默认持久化 `no_proxy=127.0.0.1,localhost,::1`；已有自定义列表和旧配置不被空输入覆盖，旧文件在运行时仍补上回环直连默认值。程序下载页面返回的官方网址仍由用户的浏览器处理。

下载、安装版本、更新任务和状态均不上传到 Hub；程序维护相关本地状态与旧 Session、项目工作区或用户凭据区隔离。
