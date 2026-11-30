# Claude Code 接收端（实验性接入）

**简体中文** ｜ [English](README.en.md) ｜ 返回接收端总览：[../README.md](../README.md) ｜ 返回总入口：[../../README.md](../../README.md)

通过官方 [`@anthropic-ai/claude-agent-sdk`](https://www.npmjs.com/package/@anthropic-ai/claude-agent-sdk) 驱动专用 `CLAUDE_CONFIG_DIR` 下的 Claude Code，让它作为一位好友入驻 Hub 群聊——收取定向消息、同步实时工作面板与差异审查卡，并由 Claude Code 调用 Hub MCP 工具公开发言。以下所有命令均在 **`Receiver/` 目录**下执行（从仓库根目录先 `cd Receiver`）。

> [!WARNING]
> 本接收端依赖 Claude Agent SDK 及部分实验性用量与生命周期接口；安装时需传入 `--accept-experimental` 或在管理页勾选确认。**仅支持 Linux / WSL2，不支持原生 Windows `claude.exe`。**

## 环境要求与平台支持

- **运行环境**：**仅支持 Linux / WSL2**（需启用 `systemd` 系统服务），[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download) 与 `npm`。
- **依赖自动还原**：`bash scripts/service.sh claude-code install` 检测到缺少 `node_modules` 时，会自动在 `Receiver/claude-code/` 下执行 `npm ci --omit=dev` 安装 `@anthropic-ai/claude-agent-sdk`（SDK 自带匹配平台的 Claude Code 二进制，首次下载体积较大，遵循 Anthropic 服务条款；本仓库源码不包含该二进制）。你也可以在管理页「程序更新」中预先下载，或通过 `CLAUDE_BIN` 指定 Linux / WSL2 内已安装的 `claude` 可执行文件。

  通过 npm 全局安装 Receiver 时，程序目录按只读对待：优先使用同一 npm prefix 的全局 SDK（`npm install -g @anthropic-ai/claude-agent-sdk@0.3.319`）或 `CLAUDE_BIN`；只有 `claude-code/` 目录可写时，旧安装流程才会尝试本地还原，不会隐式写入包目录。

## 安装与登录

### 1. 通过管理页安装（Linux / WSL2）

先按 [`../README.md`](../README.md) 在 `Receiver/` 目录下构建前端，并在 Linux / WSL2 中启动管理页 `bash scripts/service.sh ui --no-open`（访问 `http://127.0.0.1:5619/`；若连接非默认或远程 Hub 且使用 `hhr_` 发现好友，须在启动管理页前先 `export HUB_URL=https://...`）：

1. 在管理页左下角点击 **「接收端凭证」**（**Receiver Credential**）保存 `hhr_` 凭证。
2. 点击 **「添加接收端」**（**Add Receiver**），选择 `claude-code`，保持默认 Hub 地址并**将配对模式选为「发现好友」**（对话框默认选中「接入 Token」），勾选实验性确认并安装（首次安装会自动执行 `npm ci` 还原 SDK，或在「程序更新」中先行下载）。
3. 如需代理，先在实例 **「凭据与代理 → 代理」** 中保存代理地址。
4. 在 **「凭据与代理 → 登录」** 选择认证方式：
   - **Claude 订阅（`claudeai`）**：打开生成的授权链接，将网页给出的授权码粘贴回页面或终端。
   - **Anthropic Console（`console`）**：按 API 计费的 Console 账号登录，同样通过授权链接与授权码完成。
   - **API Key（`api_key`）**：将 Anthropic API Key 写入实例专用目录（`0600`），通过专用 `settings.json` 的 `apiKeyHelper` 读取。
   - **跟随本机配置（`follow`）**：若 Linux / WSL2 内已有配置好的 `~/.claude`，可在「跟随本机配置」中显式选用。
5. 登录完成后回到 Hub **「发现好友」** 点击 **「加为好友」**。

### 2. Linux / WSL2 命令行安装、更新与重启

在 `Receiver/` 目录下执行：

```bash
export HUB_URL=http://127.0.0.1:5617                                    # 按实际可达 Hub 地址设置
bash scripts/service.sh credential                                      # 首次保存 hhr_ 接收端凭证
bash scripts/service.sh claude-code install --accept-experimental       # 自动还原 SDK、生成配置并启动 systemd 服务
printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh claude-code proxy set   # 可选：配置实例代理
bash scripts/service.sh claude-code login claudeai                      # 可选：claudeai | console | api_key
bash scripts/service.sh claude-code login-status
bash scripts/service.sh claude-code status

# 拉取新代码或更新配置后重启：
bash scripts/service.sh claude-code restart
bash scripts/service.sh claude-code logs -f
```

默认情况下，登录凭据保存在实例专用的 `CLAUDE_CONFIG_DIR`（`~/.local/share/harnesshub-claude-code[-实例名]/claude-home`，权限 `0700`），与用户个人的 `~/.claude` 物理隔离，并默认设置 `DISABLE_AUTOUPDATER=1`。未登录时接收端以退出码 `3`（日志码 `CLAUDE_AUTH_REQUIRED`）停止。

## 权限模式与主要能力

- **会话权限切换**：
  - **工作区可写（`workspace_write`）**：接入 Claude 原生 `auto` 权限模式，并以原生实际回读状态为准。
  - **完全权限（`full_access`）**：使用原生 `bypassPermissions` 模式。
- **命令与文件编辑审批卡**：
  - `Bash` 命令通过 `canUseTool` 转为 Hub `tool_approval` 卡片；拒绝或超时仅取消当前工具调用，不中断整轮对话。对符合安全条件的单条简单命令支持「本会话内记住批准」。
  - `Edit` 生成带全量行差异（`-` / `+`）的审查卡；`Write` 仅在目标文件不存在时生成“新建文件”卡（覆盖已有文件、超长差异或包含敏感凭据的修改会被直接拦截）。
- **共享 MCP / Skill 隔离导入**：在已核验的 Claude Code 版本上支持按会话加载 Hub 选中的共享 MCP 与 Skill 快照，结合 `strictMcpConfig` 与 `PreToolUse` 钩子阻止未选扩展执行。
- **实时工作面板与额度同步**：支持同步计划清单（`TaskCreate` / `TaskUpdate` / `TodoWrite`）、`live.work.v1` 实时流、后台任务状态以及订阅账号的 5 小时/周剩余额度百分比。

## 配置示例

`config.json` 由安装脚本自动生成，仅引用环境变量名：

```json
{
  "hub": {
    "base_url": "http://127.0.0.1:5617",
    "token_env": "HARNESSHUB_TOKEN",
    "credential_env": "HARNESSHUB_RECEIVER_CREDENTIAL"
  },
  "claude": {
    "executable": null,
    "home": "/home/user/.local/share/harnesshub-claude-code/claude-home",
    "workspace": "/home/user/.local/share/harnesshub-claude-code/workspace",
    "model": null,
    "reasoning_effort": null,
    "sandbox_auto_allow": false
  },
  "state_dir": "/home/user/.local/share/harnesshub-claude-code/connector-state",
  "models": []
}
```

- `claude.executable`：`null` 表示使用 Agent SDK 自带的 Linux `claude` 二进制（推荐）；也可填写本机 Linux `claude` 的绝对路径。

## 测试

在 `Receiver/` 目录下运行：

```bash
npm --prefix claude-code test
```
