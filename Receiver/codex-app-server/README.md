# Codex app-server 接收端（实验性接入）

**简体中文** ｜ [English](README.en.md) ｜ 返回接收端总览：[../README.md](../README.md) ｜ 返回总入口：[../../README.md](../../README.md)

通过 [OpenAI Codex](https://github.com/openai/codex) 的 `codex app-server` 接口，把本机 Codex 作为一位好友请进 Hub 群聊。它拥有独立的会话工作区与凭据目录，自动收取定向消息、同步实时工作面板与工具审批卡，并由 Codex 亲自调用 Hub MCP 工具在群里发言。以下所有命令均在 **`Receiver/` 目录**下执行（从仓库根目录先 `cd Receiver`）。

> [!WARNING]
> `codex app-server` 及会话内设置更新接口（`thread/settings/update`）被上游标为实验性接口，协议细节可能随 Codex CLI 版本演进；安装时需传入 `--accept-experimental` 或在管理页勾选确认。

## 环境要求与平台支持

- **运行环境**：[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download)，并安装 [Codex CLI (`@openai/codex`)](https://github.com/openai/codex)（Linux / WSL2 与原生 Windows 都可在管理页「程序更新」按官方来源下载安装；也可用 `npm.cmd install -g @openai/codex` 或安装官方 Windows 版 Codex）。本目录自身无需额外执行 `npm install`。
- **支持平台**：
  - **原生 Windows**：通过 `node .\scripts\windows-service.mjs` 注册为 Windows 系统服务（默认服务名 `harnesshub-codex-app-server`），驱动本机 Windows 版 `codex`。
  - **Linux / WSL2**：通过 `bash scripts/service.sh` 注册为 `systemd` 系统服务（默认单元 `harnesshub-codex-app-server.service`）。既可驱动 **Linux / WSL2 内安装的 `codex`**，也支持在 WSL2 中跨系统边界直接驱动 **Windows 桌面版 `codex.exe`**（自动解析 `%LOCALAPPDATA%\OpenAI\Codex\bin\<最新版本>\codex.exe` 并将其专用主目录置于 Windows 盘 `%LOCALAPPDATA%\HarnessHub\...` 下）。

## 安装与登录

### 1. 通过管理页安装（Windows / Linux / WSL2）

先按 [`../README.md`](../README.md) 在 `Receiver/` 目录下构建前端并启动管理页（`http://127.0.0.1:5619/`；若连接非默认或远程 Hub 并使用 `hhr_` 发现好友，请在启动管理页前先设置环境变量 `HUB_URL`）：

1. 在管理页导航栏点击 **「接收端凭证」**（**Receiver Credential**）保存 `hhr_` 凭证。
2. Linux / WSL2 与原生 Windows 首次使用可在导航栏的 **「程序更新」**（**Program Updates**）中点击 Codex 的 **「下载」**；也可先装好官方 Codex CLI 后在添加接收端时选择。
3. 点击 **「添加接收端」**（**Add Receiver**），选择 `codex-app-server` 与检测到的 Codex 程序，保持默认 Hub 地址并**将配对模式选为「发现好友」**（对话框默认选中「接入 Token」），勾选实验性确认并安装。
4. 如需代理，先在实例 **「凭据与代理 → 代理」** 中保存代理地址。
5. 在 **「凭据与代理 → 登录」** 选择认证方式：
   - **设备码（`device`，推荐）**：页面展示登录网址和一次性验证码，在浏览器打开并输入验证码即可，无需本机端口回调。
   - **浏览器回调（`browser`）**：打开官方授权页并回调至本机端口。
   - **API Key（`api_key`）**：将 OpenAI API Key 交由实例专用目录安全保存。
   - **跟随本机配置（`follow`）**：若本机已有登录好的 `~/.codex`，可在「跟随本机配置」中显式选用。
6. 登录完成后回到 Hub **「发现好友」** 点击 **「加为好友」**。

### 2. 命令行安装、更新与重启

在 `Receiver/` 目录下执行：

- **Linux / WSL2 Bash**：
  ```bash
  export HUB_URL=http://127.0.0.1:5617                                    # 按实际可达 Hub 地址设置
  bash scripts/service.sh credential                                      # 首次保存 hhr_ 接收端凭证
  bash scripts/service.sh codex-app-server candidates                     # 查看检测到的 WSL / Windows Codex 程序
  bash scripts/service.sh codex-app-server install --accept-experimental  # 可用 CODEX_BIN=/绝对路径 指定程序
  printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh codex-app-server proxy set   # 可选：配置实例代理
  bash scripts/service.sh codex-app-server login device                   # 可选：device | browser | api_key
  bash scripts/service.sh codex-app-server status

  # 拉取新代码或更新配置后重启：
  bash scripts/service.sh codex-app-server restart
  bash scripts/service.sh codex-app-server logs -f
  ```
- **Windows PowerShell（管理员权限）**：
  ```powershell
  node .\scripts\windows-service.mjs codex-app-server candidates
  node .\scripts\windows-service.mjs codex-app-server install --accept-experimental
  node .\scripts\windows-service.mjs codex-app-server status

  # 拉取新代码或更新配置后重启：
  node .\scripts\windows-service.mjs codex-app-server restart
  ```

登录凭据由 Codex 保存在实例专用目录（强制 `cli_auth_credentials_store = "file"`，不依赖系统密钥环，也不触碰用户个人的 `~/.codex`）。未登录时接收端以退出码 `3`（日志码 `CODEX_AUTH_REQUIRED`）停止并在管理页提示登录。

## 权限模式与主要能力

- **会话权限切换**：
  - **工作区可写（`workspace_write`）**：映射为 Codex `workspaceWrite` 沙箱、`on-request` 审批策略与原生 `auto_review` 审批员。
  - **完全权限（`full_access`）**：映射为 `dangerFullAccess` 沙箱与 `never` 审批策略。
  - 接收端在新建、恢复及切换时严格核对原生回读设置；受管理策略拒绝或回读不匹配时阻止新输入，绝不静默放宽权限。
- **工具审批卡**：需要人工确认的命令会在 Hub 聊天流生成一次性 `tool_approval` 卡片；支持按会话记住批准或按单次操作聚合批准。
- **模型、Provider 与速度档位**：支持从 Codex 导入原生模型目录与速度档位（`codex.default_speed` / `serviceTierForTurn`），支持按 `(provider, model_id)` 切换模型与思考级别。
- **会话切速**：普通好友和克隆好友都可在工作中单独切换速度。当前回合继续使用原速度，下一轮在原会话中使用最新选择。若同时修改模型、Provider 或思考级别，仍需等待空闲。
- **长会话**：Codex CLI 0.172 及以上版本恢复或分叉时保留原生历史，响应省略完整回合列表。恢复时通过实验性 `initialTurnsPage` 读取最近一轮的状态，不加载条目正文。旧版本沿用原请求，单条 JSONL 响应仍受 16 MiB 限制。
- **实时工作台与额度同步**：同步 `live.work.v1` 实时流摘要、文件改动行数、后台终端/子代理状态，以及通过 `account/rateLimits/read` 同步 5 小时/周剩余额度与积分；支持分支好友克隆。
- **并发思考摘要** 在「模型与费用」表格视图顶部设置，本实例的所有模型共用此开关。保存并在空闲时重启接收端后生效。默认关闭（`codex.concurrent_reasoning_summaries: false`），优先显示摘要。开启后，Codex 可能先返回操作，部分摘要可能缺失。两种模式都会在好友允许显示思考时接收本回合内晚到的公开摘要，无法确定对应步骤时单独显示。旧版 Codex 不支持此开关时沿用原有方式。

- **上下文用量**：显示 Codex 原生报告的上下文占用和窗口大小。已核对 `codex-cli 0.177.0-alpha.2.1` 的 app-server 协议与隔离会话的 rollout 用量记录，两者均未提供系统、工具和消息各占多少 token。此版本的上下文卡片保留总量，不从聊天正文推算分类。
- **上下文设置**：在「模型与费用 → 提供给 Hub 的模型」逐行设置上下文窗口和自动压缩阈值（Token）。「本机初始配置」只设置模型、思考级别和速度。模型从未指定 Provider 的目录行中选择，思考级别从该行勾选的级别中选择，也可沿用原生配置。保存后空闲重启接收端。窗口和阈值按 Provider 与模型 ID 匹配，写入本机 `models[]` 的 `context_window_tokens` 和 `auto_compact_token_limit`。缺省继承旧的 `codex` 设置，清空为 `null` 时沿用原生配置。切换到不同限制的模型时，已有历史的会话通过原生 fork 保留历史。实际窗口与压缩行为以 Codex 为准。

## 分身缓存与闲置清理

源接收端启用分支好友克隆后，启动时在后台检查一次，此后每 6 小时检查一次。只处理本实例管理的已停止分身，跳过正在启动、运行或仍持有有效接收端锁的分身。

- 在支持硬链接的同一文件系统上，按 SHA-256 合并内容和权限匹配的沙箱程序副本及部分插件资源。范围限于 `.sandbox-bin/codex.exe` 和 `plugins/cache` 下 OpenAI 内置及精选插件版本目录中至少 128 KiB 的指定类型文件。主程序和源接收端目录不参与合并。
- 分身启动前校验共享文件并恢复独立写入，避免更新影响其他分身。会话、凭据、配置、数据库、记忆、工作区和生成文件始终独立。请保留分身根目录中的 `.shared-cache-v1`，不要手动修改共享文件。核验失败会以 `CLONE_CACHE_INVALID` 阻止该分身启动。
- 分身闲置满 7 天后，清理同样已满 7 天的模型列表、应用服务信息和工具列表缓存。保留已安装的插件和会话历史。日志事件 `clone-cache-maintained` 仅汇总本轮合并字节数、清理字节数和失败计数。硬链接仍有多个文件名，按路径累加文件大小会重复计算。

## 配置示例与常见问题

`config.json` 由安装脚本或管理页自动生成，只记录环境变量名，不写明文凭据：

```json
{
  "hub": {
    "base_url": "http://127.0.0.1:5617",
    "token_env": "HARNESSHUB_TOKEN",
    "credential_env": "HARNESSHUB_RECEIVER_CREDENTIAL"
  },
  "codex": {
    "executable": "/usr/local/bin/codex",
    "home": "/home/user/.local/share/harnesshub-codex-app-server/codex-home",
    "workspace": "/home/user/.local/share/harnesshub-codex-app-server/workspace",
    "model": null,
    "sandbox": "read-only",
    "approval_policy": "on-request"
  },
  "state_dir": "/home/user/.local/share/harnesshub-codex-app-server/connector-state",
  "models": []
}
```

- **Hub 一直显示“思考中”或日志出现 `native-retrying` (`kind: "network"`)**：通常是因为实例未配置代理或代理端口有误，请在管理页「凭据与代理 → 代理」或用 `proxy set` 更新实例代理。
- **Windows 桌面版 `codex.exe` 自动更新后旧路径失效**：接收端与登录脚本会自动在同一 `OpenAI/Codex/bin` 下回退到最新版本的 `codex.exe`（日志记录 `codex-executable-moved`）。

## 测试

在 `Receiver/` 目录下运行：

```bash
npm --prefix codex-app-server test
```
