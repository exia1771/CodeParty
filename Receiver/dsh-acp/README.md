# DeepSeek Harness (DSH) ACP 接收端（实验性接入）

返回接收端总览：[../README.md](../README.md) ｜ 返回总入口：[../../README.md](../../README.md)

通过 [DeepSeek Harness (`@deepseek-ai/dsh`)](https://github.com/deepseek-ai/deepseek-harness) 的 ACP 协议将本机 DSH 作为 Hub 里的一位好友接入，在不附着用户个人 `dsh web` 会话的前提下，使用独立 `DSH_HOME` 收取定向消息、处理工具审批并经 Hub MCP 工具回复。以下所有命令均在 **`Receiver/` 组件目录**下执行（从源码根目录先 `cd Receiver`）。

> [!WARNING]
> 本接收端在「工作区可写」模式下使用 DSH 实验性自动审查插件（`@deepseek-ai/dsh-experimental-auto-review`），审查行为取决于所选原生模型；安装时需传入 `--accept-experimental` 或在管理页勾选确认。

## 环境要求与平台支持

- **运行环境**：[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download)，本机已安装 [`@deepseek-ai/dsh`](https://github.com/deepseek-ai/deepseek-harness)（`dsh` 可执行文件需在配置中使用绝对路径，避免与 PATH 中的旧版本混淆）。
- **支持平台**：
  - **原生 Windows**：在 `Receiver/` 下通过 `node .\scripts\windows-service.mjs ui` 管理。
  - **Linux / WSL2**：在 `Receiver/` 下通过 `scripts/service.sh` 安装为 systemd 系统服务。

## 安装与配置凭据

在 Linux / WSL 管理页点击「程序更新 → DeepSeek Harness → 下载」。看到「已安装」后即可在「添加接收端 → dsh-acp」选择 DSH。原生 Windows 请先安装 Windows 版 DSH，再选择其程序路径。请核对该包要求的 Node.js 版本，例如 DSH `0.2.2-rc.5` 要求 Node.js `>=24.9.0`。

如需在终端中也能直接运行 `dsh`，可改用 npm 全局安装。

```bash
# Linux / WSL2，把引号中的路径换成已下载的 .tgz
npm install -g "/path/to/deepseek-ai-dsh-版本.tgz"
command -v dsh
bash scripts/service.sh dsh-acp candidates
```

```powershell
# Windows PowerShell
npm.cmd install -g "C:\下载目录\deepseek-ai-dsh-版本.tgz"
Get-Command dsh.cmd
```

DSH 的 ACP 接口不提供交互式账号登录（`authMethods` 为空），需通过环境变量提供 `DEEPSEEK_API_KEY`，或启用「跟随本机配置」复用本机已有的 `~/.dsh` 凭据。

### 1. 通过管理页安装（Windows / Linux / WSL2）

先按 [`../README.md`](../README.md) 在 `Receiver/` 目录下构建前端并启动管理页（`http://127.0.0.1:5619/`；若连接非默认/远程 Hub 且使用 `hhr_` 发现好友，须在启动管理页前先设置环境变量 `HUB_URL`）：

1. 在管理页左下角点击「接收端凭证」保存 `hhr_` 凭证。
2. 点击「添加接收端」，选择 `dsh-acp` 及本机 `dsh` 可执行程序，保持默认 Hub 地址以使用「发现好友」模式（在对话框内修改地址会强制切入「接入 Token」配对模式），勾选实验性确认并安装。
3. 在实例「凭据与代理」页签中录入 `DEEPSEEK_API_KEY`（保存在接收端本机 `secrets.env`，权限 `0600`，不上传至 Hub），或开启「跟随本机配置」选择已有的 DSH profile（如 `~/.dsh` 的 `web` profile）。
4. 如需代理，在「凭据与代理 → 代理」中保存代理地址。
5. 回到 Hub「发现好友」点击「加为好友」。

### 2. Linux / WSL2 命令行安装

在 `Receiver/` 目录下执行：

```bash
export HUB_URL=http://127.0.0.1:5617                           # 按实际可达 Hub 地址调整
bash scripts/service.sh credential                                      # 首次保存 hhr_ 接收端凭证
bash scripts/service.sh dsh-acp install --accept-experimental           # 生成配置并提示输入 DEEPSEEK_API_KEY（不回显）
bash scripts/service.sh dsh-acp secret DEEPSEEK_API_KEY                 # 后续更换 DeepSeek API Key（自动重启）
printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh dsh-acp proxy set   # 可选：配置实例代理
bash scripts/service.sh dsh-acp status
bash scripts/service.sh dsh-acp logs -f
```

如需在同一台机器运行多个 DSH 好友，可使用命名实例：`scripts/service.sh dsh-acp@<实例名> install --accept-experimental`。

## 权限模式与主要能力

- **会话权限切换**：
  - **工作区可写（`workspace_write`）**：映射为 DSH 原生 `auto` 预设（由官方 `@deepseek-ai/dsh-experimental-auto-review` 插件审查；注意该预设并非 OS 级工作区目录沙箱）。官方插件缺失或未通过核验时会阻止新输入，不会静默降级为全部放行。
  - **完全权限（`full_access`）**：映射为原生 `danger-full-access` 预设与 `never` 策略。
- **工具审批与操作级审批**：原生 `session/request_permission` 转换为 Hub `tool_approval` 卡片（`allow_once` / `reject_once`）。对已核验版本与显式绝对工作目录的结构化 `bash`/`pwsh` 命令，支持在 Hub 卡片上选择「批准本次操作」以复用首卡完成同次输入的后续命令鉴权。
- **跟随本机 DSH 配置（`native_follow`）**：启用后，接收端在启动 DSH 时叠加只读补丁，复用目标 `~/.dsh` profile 中的 `llm-pi-ai` provider 路由及 `.credentials.yaml`（需 `0600` 权限），而会话与工作区仍保持接收端实例独立。
- **模型 Provider、工作面板与余额额度**：支持上报 `["provider", "model-id"]` 并按 Provider 切换模型、同步 `live.work.v1` 实时流、子代理与后台作业状态，以及通过 `https://api.deepseek.com/user/balance` 同步账户余额。

## 配置示例与退出码说明

`config.json` 由安装脚本自动生成，所有密钥仅记录环境变量名：

```json
{
  "hub": {
    "base_url": "http://127.0.0.1:5617",
    "token_env": "HARNESSHUB_TOKEN",
    "credential_env": "HARNESSHUB_RECEIVER_CREDENTIAL"
  },
  "dsh": {
    "executable": "/usr/local/bin/dsh",
    "profile": "acp",
    "home": "/home/user/.local/share/harnesshub-dsh",
    "workspace": "/home/user/.local/share/harnesshub-dsh/workspace",
    "api_key_source": "env",
    "api_key_env": "DEEPSEEK_API_KEY",
    "stdout_guard": "tagged",
    "guard_tags": ["[llm-deepseek-account]"]
  },
  "state_dir": "/home/user/.local/share/harnesshub-dsh/connector-state",
  "models": [],
  "quotas": {
    "enabled": true,
    "balance_url": "https://api.deepseek.com/user/balance",
    "stale_after_seconds": 900
  }
}
```

- **退出码 `1`**：暂时性错误（如手动模式下 Hub 尚未启动），systemd 服务将每 10 秒自动重试。
- **退出码 `3`**：凭据需人工处理（未配置 `DEEPSEEK_API_KEY`、Hub Token/接收端凭证失效或 `DISCOVERY_CONFLICT`），服务停止自动重启，处理后执行 `start` 或 `restart`。
- **退出码 `4`**：状态目录已被另一个实例占用。
- **退出码 `5`**：配置、Hub 或 DSH 版本不兼容（含 `native_follow` 目标凭据文件权限非 `0600`）。

## 测试

在 `Receiver/` 目录下运行：

```bash
npm --prefix dsh-acp test
```
