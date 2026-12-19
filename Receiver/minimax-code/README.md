# MiniMax Code 接收端（实验性接入）

**简体中文** ｜ [English](README.en.md) ｜ 返回接收端总览：[../README.md](../README.md) ｜ 返回总入口：[../../README.md](../../README.md)

通过 [MiniMax Code](https://github.com/MiniMax-AI/minimax-code) 的 Agent Client Protocol（`mcode acp`）把本机 MiniMax Code 作为好友接入 Hub。接收端负责会话、工作区、MCP、权限审批与用量上报；模型调用仍由本机 `mcode` 和用户自己的 MiniMax 账号或 API Key 完成。

> [!WARNING]
> 本接收端依赖实验性 ACP 接口。安装时需传入 `--accept-experimental`，或在管理页勾选实验性确认。已在 Windows 使用 `mcode` 0.8.2 和 0.8.8 搭配本地模拟模型验证工作区写入、权限切换和会话恢复。真实账号及桌面权限卡交互仍待验证。

## 环境要求与平台支持

- **运行环境**：[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download)；`mcode` 由官方安装器或 npm 安装。上游 `@minimax-ai/code` 要求 Node.js `22.19+`（22.x）、`24.2+`（24.x）、25 或 26，并由安装器准备兼容运行时。
- **实测版本**：`@minimax-ai/code@0.8.2`（`mcode 0.8.2`）。其他版本可能改变 ACP 握手、配置项或权限行为，未验证前按实验性处理。
- **平台**：
  - **Linux / WSL2**：已完成 ACP 协议握手、`session/new` / `close`、MCP 配置校验、模型目录读取与假 peer 测试；真实账号回合未验证。
  - **原生 Windows**：使用 npm 包的 JS 入口完成上述验证。官方启动器、安装、登录、清理与文件权限仍待实测。
- **文件系统**：`minimax.home`（即实例的 `MINIMAX_DATA_DIR`）必须位于支持硬链接的文件系统。WSL 下请使用 Linux 根文件系统目录，不要指向 `/mnt/c` 等可能不支持硬链接的位置；启动前会做硬链接探测，失败时报 `HOME_HARDLINK_UNSUPPORTED`。

## 安装与登录

### 1. 通过管理页

1. 在 Receiver 管理页左下角保存 **「接收端凭证」**（`hhr_`）或准备接入 Token。
2. 打开 **「程序更新」**，下载/选择 `mcode`：支持官方安装器布局（默认 `~/.minimax-code`，可用 `MCODE_INSTALL_DIR` 指定）和 npm 全局包 `@minimax-ai/code`。也可跳过下载，在添加实例时选择本机 `mcode`。
3. 点击 **「添加接收端」**，选择 **MiniMax Code**，勾选实验性确认并安装。Linux / WSL2 默认实例服务名为 `harnesshub-minimax-code`；命名实例追加 `-<实例名>`。
4. 在实例 **「凭据与代理」** 中按需配置代理，再选择登录方式：`cn`、`global` 或 `api_key`。
5. 登录完成后回到 Hub 的 **「发现好友」** 加为好友。

### 2. 命令行

默认使用 npm 总控（安装 `@codeparty/receiver` 后；Windows PowerShell 用 `codeparty-receiver.cmd`）：

```bash
codeparty-receiver minimax-code install --accept-experimental
codeparty-receiver minimax-code login cn          # 中国区账号
codeparty-receiver minimax-code login global      # Global 账号
codeparty-receiver minimax-code login api_key     # 从 stdin 读取 API Key
codeparty-receiver minimax-code login-status
codeparty-receiver minimax-code status
```

`codeparty-receiver up` 是默认前台总控；旧的 `scripts/service.sh` / `windows-service.mjs` 命令只用于维护旧版系统服务安装，不作为新安装入口：

```bash
# 旧版 Linux / WSL2 服务入口（仅维护旧安装）
bash scripts/service.sh minimax-code install --accept-experimental
bash scripts/service.sh minimax-code login cn
bash scripts/service.sh minimax-code status

# 旧版 Windows 服务入口（仅维护旧安装；尚未实机验证）
node .\scripts\windows-service.mjs minimax-code install --accept-experimental
node .\scripts\windows-service.mjs minimax-code status
```

可用 `MCODE_BIN=/绝对路径/mcode` 指定程序；未指定时依次查找 PATH、官方安装器和常见 npm 全局路径。

### 3. 登录方式与状态

- `cn`：在隔离 home 中运行 `mcode login --region cn`；`global` 对应 `--region global`。两者都走官方浏览器授权，**未做真实账号 OAuth 验证**。
- `api_key`：从 stdin 读取 Key，保存到实例的受控环境变量（默认 `MINIMAX_API_KEY`），并只在隔离 `config.yaml` 写入 `${MINIMAX_API_KEY}` 引用；不写明文到 `config.yaml`、`config.json`、日志或页面回显。
- 登录状态由 `login-status` 读取隔离 home：识别中国版 / Global OAuth 状态和 API Key 是否存在。缺少授权时接收端以退出码 `3` 停止并提示登录；未确认授权为 `3`，授权已确认但切换账号配置失败为 `4`，两者都不会被管理页当作成功。

退出登录会清理隔离 home 的 OAuth 状态和 `config.yaml` 中的 API Key 引用，不影响用户默认的 `~/.minimax`。

## 隔离与凭据

- 每个实例使用独立的 `MINIMAX_DATA_DIR`，并同步隔离 `HOME`、`USERPROFILE`、`XDG_DATA_HOME`、`XDG_CONFIG_HOME`、`APPDATA`、`LOCALAPPDATA`；清空 `MAVIS_DATA_DIR`、`MCODE_PROVIDER_API_KEY` 的继承值，清理 `HARNESSHUB_*` 与 Hub token/credential 环境变量，只转发配置的 `api_key_env`，并设置 `MCODE_DISABLE_TELEMETRY=1`、`DO_NOT_TRACK=1`。
- `minimax.home` 不能等于用户主目录，不能指向 `~/.minimax`、`~/.minimax-*`、`~/.mavis`、`~/.mavis-*`，也不能与继承的 `MINIMAX_DATA_DIR` / `MAVIS_DATA_DIR` 重叠；同时按词法路径和 `realpath` 校验，拒绝符号链接逃逸，配置加载阶段直接拒绝。
- API Key 只通过实例环境注入；ACP `authenticate` 会把明文写进原生 `config.yaml`，本接收端不调用它。编写 `config.yaml` 时只写 env 引用。
- Windows 的文件权限不能仅凭 POSIX `0600` 判断；真实 Windows 上的私有目录与日志权限尚未实机验证。

## 启动与空闲回收

接收端启动时预热一个 ACP 进程，用不带项目 MCP 的临时会话读取模型目录、验证权限并加载依赖。Hub 开启分支时才绑定项目工作区和工具。由于权限按进程生效，每个已打开的项目会话独占一个进程。

支持 `receiver_native_prewarm` 的 Hub 会在打开聊天或切到可确定接收端的分支时发送提示。普通实例仅在目标尚未打开时预热，已有其他活跃项目时也最多额外保留一个干净的备用进程。真正发送时可复用进行中的预热。最后一个分支挂起后不再自动补充进程。仅支持分支会话的旧 Hub 仍在最后一个分支挂起后补充一次。

维护期间和专属克隆跳过预热。空闲进程 5 分钟后回收，重新进入目标分支会刷新计时。重复快照、心跳不会续期或重新启动进程。Hub 控制项目会话，已打开的会话不受这个计时器影响。

## 能力与边界

| 能力 | 状态 | 说明 |
| --- | --- | --- |
| ACP 握手 / `session/new` / `close` | 已验证（假 peer） | `protocolVersion: 1`；不匹配时报 `PROTOCOL_MISMATCH` |
| `session/resume` 二轮恢复 | 本地模拟模型已验证 | 恢复原会话后可继续写入工作区。会话不存在时回退新会话 |
| `session/cancel` | 未实机验证 | 停止会发送 `session/cancel`；真机中断未验证 |
| Hub HTTP MCP + 本机 stdio MCP | 已验证（假 peer） | HTTP `headers` 为 `{name,value}[]`，stdio `env` 为数组；`harnesshub_local_<22位>` 映射到 `mcp__<server>__<tool>` |
| 模型目录与思考档位 | 已验证（真实 CLI 目录） | `native-cli.mjs models` 读取 `model` 与 `thinkingEffort`；支持 `session/set_config_option` 切换 |
| 上下文、缓存命中率与用量 | 0.8.2、0.8.8 + 本地模拟模型已验证 | 恢复会话时和回合进行中，从实例的 `runtime-state.sqlite` 只读查询当前会话的上下文和累计 Token。首个模型调用写入用量后即可显示缓存命中率。回合结束时按 ACP `session/prompt` 的用量结算，缺失时读取本地统计。费用按本地 `prices` 估算，真实账单未验证。 |
| 输出速度 | 0.8.8 本地计数及模拟 Hub 已验证 | Hub 支持单次调用速度时，工作中按最近一次已完成调用的输出 Token 和原生解码耗时显示 tok/s。缺少有效计时时不提供该次生成速度。整轮结束后显示包含工具和等待时间的平均速度。 |
| 权限模式 / 审批 | 0.8.2、0.8.8 + 本地模拟模型已验证 | 每个打开的会话独占一个 `mcode acp` 进程。工作区可写对应原生 `default`，完全权限对应 `bypassPermissions`。通过 `session/set_config_option` 设置并回读 `permissionMode`，切换时保留会话。缺少权限配置的旧版不声明支持。原生策略决定哪些操作需要审批，不提供操作系统级沙箱。除通道 MCP 外，原生审批请求仍交给用户，部分文件决定可能被原生会话按目录记住。 |
| 任务清单 / 计划 | 假 peer 已验证 | 解析 `todowrite` 与 ACP `plan` 到工作面板 |
| 本地记忆 | 0.8.2 + 本地模拟模型已验证 | 会话绑定有效且记忆域启用时，`harnesshub_local` 提供保存、列出、搜索、读取、删除五项工具。实测首个模型请求已包含五项，`tool_search("memory")` 仍返回零命中。可直接调用 `mcp__harnesshub_local__memory_list` 核对。 |
| 后台命令 / 子代理 | 0.8.2 + 本地模拟模型已验证 | Hub 的「后台任务」面板按当前会话和分支显示后台 `bash` 命令及 `task` 子代理。可查看命令退出码、结果、子代理操作和文件目标。MiniMax 仍可用 `task_query` 查询、`task_output` 读取结果。 |
| 原生扩展目录 | 不支持 | `extensionsSupported() = false`；不提供扩展商店或全局扩展目录。共享 MCP 本机绑定不属于原生扩展目录 |
| 独立配额查询 | 按量余额与订阅额度 | API Key 模式查询该地区的钱包余额。官方账号登录后，读取实例当前区域的 OAuth 授权，查询通用模型的 5 小时与每周剩余额度。订阅额度已通过模拟协议测试，尚未在本项目使用真实账号联调。 |
| `structured_question` | 不支持 | 未声明 |
| 回合内插入定向消息 | 文本已验证 | Hub 启用 `turn_steering` 且原生声明 `mcode/session/steer` 时，文本插入当前活跃回合。已用 0.8.2 和 0.8.5 搭配本机模拟模型验证。附件提供读取入口，未声明该方法时走常规队列 |
| 图片 / 多模态 | 未实机验证 | 协议声明 `image: true`，未跑真实图片回合 |
| 跟随本机 `~/.minimax` 配置 | 不支持 | 不读取或复用用户原生配置；没有 `follow` 入口 |

### 后台任务状态来源

Hub 声明支持后台任务时，Receiver 根据 ACP 工具回执跟踪任务，并以只读方式查询实例目录中的 `v2/sqlite/runtime-state.sqlite`。命令进入后台后才会显示在面板中。父回合等待子代理时也能看到进度，成功后 Receiver 从对应任务的 `summary.txt` 读取结果摘要。原生存储格式可能随版本变化，无法核实结束状态时显示「状态未知」。

## 配置

`config.json` 的 `minimax` 段由安装脚本生成，常用字段：

| 字段 | 说明 |
| --- | --- |
| `executable` | `mcode` 命令名或绝对路径；也可用 `MCODE_BIN` |
| `home` | 实例专用 `MINIMAX_DATA_DIR`，必须是支持硬链接的隔离目录 |
| `workspace` | 实例工作区，默认在数据目录下 |
| `region` | `cn`、`en` / `global` 或 `null`；登录后由管理流程持久化，未指定时不覆盖 |
| `api_key_env` | 引用 Key 的环境变量名，默认 `MINIMAX_API_KEY` |
| `model` / `reasoning_effort` | 初始模型与思考档位；`null` 表示由模型目录/Hub 选择 |
| `context_window_tokens` | 在「模型与费用 → 提供给 Hub 的模型」逐行选择 1M、400K 或原生窗口。「本机初始配置」可从目录中选择模型和该模型勾选的思考级别，也可沿用原生配置。保存后空闲重启。MiniMax Code 0.8.5 起，在切换模型后仅应用该模型提供的档位。`models[].context_window_tokens` 缺省继承实例值（默认 `1000000`），`null` 沿用原生会话配置。 |
| `models` / `prices` | 可选模型目录与费用单价，供 Hub 同步和成本估算 |
| `state_dir` | 连接器状态目录，默认在实例数据目录下 |

`hub.token_env`、`hub.credential_env` 只保存环境变量名，不保存 Token 或凭证值。

## 测试与未验证事项

在 `Receiver/` 目录下执行：

```bash
npm --prefix minimax-code test
```

当前最终合并树为 **32/32** 适配器/程序管理测试通过（A 核心 27 + B 程序管理 5），覆盖配置隔离与真实路径校验、环境变量剥离、认证门禁、`service.conf` 元数据、native models、ACP 握手与杂讯、超时墓碑、MCP 头/环境格式、权限失败诚实上报与过期审批围栏、审批卡接受/拒绝、取消、用量与思考投影等。

仍未实机验证：

- 真实 MiniMax 账号的 LLM 回复、Token/费用账单；
- 真实账号的 `session/resume` 二轮恢复与 `session/cancel` 真机中断；
- 权限卡在真实模型回合中的接受/拒绝；
- 多模态图片输入；
- `cn` / `global` OAuth 浏览器登录与真实 `MINIMAX_API_KEY` 回合；
- Windows 上的安装、官方启动器、登录、清理与文件权限；
- 最终合并树的管理页真实 provider 显示、添加/安装、凭据、模型导入与共享 MCP 交互（固定树冒烟不替代最终验收）。

未验证能力不会在管理页或文档中声称为 `supported`。若遇到 ACP 协议变化，先以固定版本复测并更新本页。
