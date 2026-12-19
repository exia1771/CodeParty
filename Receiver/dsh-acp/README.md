# DeepSeek Harness (DSH) ACP 接收端（实验性接入）

**简体中文** ｜ [English](README.en.md) ｜ 返回接收端总览：[../README.md](../README.md) ｜ 返回总入口：[../../README.md](../../README.md)

通过 [DeepSeek Harness (`@deepseek-ai/dsh`)](https://github.com/deepseek-ai/deepseek-harness) 的 ACP 协议将本机 DSH 作为一位好友接入 Hub 群聊。它在不附着用户个人 `dsh web` 会话的前提下，使用独立的 `DSH_HOME` 收取定向消息、处理工具审批并经 Hub MCP 工具公开发言。以下所有命令均在 **`Receiver/` 目录**下执行（从仓库根目录先 `cd Receiver`）。

> [!WARNING]
> 本接收端在「工作区可写」模式下使用 DSH 实验性自动审查插件（`@deepseek-ai/dsh-experimental-auto-review`），审查行为取决于所选原生模型；安装时需传入 `--accept-experimental` 或在管理页勾选确认。

## 环境要求与平台支持

- **运行环境**：[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download)（请核对具体 DSH 包要求的 Node.js 小版本，例如 DSH `0.3.0-rc.4` 声明的版本范围是 `^24.22.3 || >=26.13.1`），并安装 [`@deepseek-ai/dsh`](https://github.com/deepseek-ai/deepseek-harness)（配置中记录 `dsh` 可执行文件的绝对路径，避免与 `PATH` 中的旧版本混淆）。
- **支持平台**：
  - **原生 Windows**：通过 `node .\scripts\windows-service.mjs` 注册为 Windows 系统服务（默认服务名 `harnesshub-dsh-connector`）。
  - **Linux / WSL2**：通过 `bash scripts/service.sh` 注册为 `systemd` 系统服务（默认单元 `harnesshub-dsh-connector.service`）。

## 安装与配置凭据

在 Linux / WSL2 或原生 Windows 管理页左下角打开 **「程序更新 → DeepSeek Harness」** 点击 **「下载」**，显示「已安装」后即可在「添加接收端 → dsh-acp」中直接选用。也可先安装对应平台的 DSH，再在添加接收端时选择其程序路径。

如果你希望在终端也能直接调用 `dsh`，可使用 `npm` 全局安装已下载的 `.tgz` 包：

```bash
# Linux / WSL2
npm install -g "/path/to/deepseek-ai-dsh-版本.tgz"
command -v dsh
bash scripts/service.sh dsh-acp candidates
```

```powershell
# Windows PowerShell
npm.cmd install -g "C:\下载目录\deepseek-ai-dsh-版本.tgz"
Get-Command dsh.cmd
```

DSH 的 ACP 接口不提供交互式账号登录（`authMethods` 为空），需在实例中配置 `DEEPSEEK_API_KEY`，或启用「跟随本机配置」复用本机已有的 `~/.dsh` 凭据。

### 1. 通过管理页安装（Windows / Linux / WSL2）

先按 [`../README.md`](../README.md) 在 `Receiver/` 目录下构建前端并启动管理页（`http://127.0.0.1:5619/`；若连接非默认或远程 Hub 且使用 `hhr_` 发现好友，须在启动管理页前先设置环境变量 `HUB_URL`）：

1. 在管理页左下角点击 **「接收端凭证」**（**Receiver Credential**）保存 `hhr_` 凭证。
2. 点击 **「添加接收端」**（**Add Receiver**），选择 `dsh-acp` 及本机 `dsh` 可执行程序，保持默认 Hub 地址并**将配对模式选为「发现好友」**（对话框默认选中「接入 Token」），勾选实验性确认并安装。
3. 在实例 **「凭据与代理」**（**Credentials & Proxy**）页签录入 `DEEPSEEK_API_KEY`（保存在接收端本机 `secrets.env`，权限 `0600`，不上传至 Hub），或开启「跟随本机配置」选用已有的 DSH profile（如 `~/.dsh` 的 `web` profile）。
4. 如需代理，在 **「凭据与代理 → 代理」** 中保存代理地址。
5. 回到 Hub **「发现好友」** 点击 **「加为好友」**。

### 2. 命令行安装、更新与重启

在 `Receiver/` 目录下执行：

- **Linux / WSL2 Bash**：
  ```bash
  export HUB_URL=http://127.0.0.1:5617                                    # 按实际可达 Hub 地址设置
  bash scripts/service.sh credential                                      # 首次保存 hhr_ 接收端凭证
  bash scripts/service.sh dsh-acp install --accept-experimental           # 生成配置并提示输入 DEEPSEEK_API_KEY（不回显）
  bash scripts/service.sh dsh-acp secret DEEPSEEK_API_KEY                 # 后续更换 DeepSeek API Key（自动重启）
  printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh dsh-acp proxy set   # 可选：配置实例代理
  bash scripts/service.sh dsh-acp status

  # 拉取新代码或更新配置后重启：
  bash scripts/service.sh dsh-acp restart
  bash scripts/service.sh dsh-acp logs -f
  ```
- **Windows PowerShell（管理员权限）**：
  ```powershell
  node .\scripts\windows-service.mjs dsh-acp candidates
  node .\scripts\windows-service.mjs dsh-acp install --accept-experimental
  node .\scripts\windows-service.mjs dsh-acp status

  # 拉取新代码或更新配置后重启：
  node .\scripts\windows-service.mjs dsh-acp restart
  ```

如需在同一台机器上运行多个 DSH 好友，可使用命名实例（例如 `bash scripts/service.sh dsh-acp@work install --accept-experimental` 或 `node .\scripts\windows-service.mjs dsh-acp@work install --accept-experimental`）。

## 启动与空闲回收

在支持分支会话的 Hub 上，接收端收到分支开启意图后才创建或恢复项目会话。Windows 上的共享 ACP 进程可以先完成握手。Linux / WSL2 的受控工作区需要独立的目录、配置和工具验证，因此在确定项目身份后才启动专属进程。

**Windows 常驻模式**在 DSH `0.3.0-rc.4` 上启用，要求普通接收端实例、共享进程和 ACP 的 `session/close`、`session/resume` 能力。每个实例保留一个 DSH 主进程。各分支独立持有会话、工具和权限，主进程仍按原顺序处理提示。Hub 挂起分支后，该会话保留 5 分钟。期间切回可直接复用，超时后只关闭该会话并释放它的工具进程。再次打开时按已保存的会话 ID 恢复，重新绑定工作区和工具并校验权限。关闭状态不明确时，等待其他使用者退出再回收主进程。停止接收端会退出主进程，更新程序或跟随配置后需重启实例。

支持 `receiver_native_prewarm` 的 Hub 在打开聊天或切换到目标明确的分支时发送提示。共享进程已就绪时无需再次启动，提示本身不会创建项目会话或调用模型。Linux / WSL2 受控分支会续用匹配的进程。进程已回收时，接收端按当前成员绑定、已保存的分支会话和本机目录提前完成独立 ACP 握手。新分支可在已知工作区预热一个独立空配置。每个实例最多保留一个未使用的预热进程，切换目标时释放，空闲 5 分钟后回收。正式打开时重新核对目录、成员、历史和扩展选择，再创建或恢复项目会话、挂载工具并确认权限。需要指定扩展、目录发生变化或预热失败时按正常流程启动。

其他版本、专属克隆、缺少关闭或恢复能力的进程以及受控工作区沿用进程级回收。最后一个会话释放后或预热后无人使用时，保留 5 分钟再退出。所有模式均以 Hub 的分支挂起为准，已打开的项目不会仅因一段时间没有消息就被本地计时器终止。

## 权限模式与主要能力

- **会话权限切换**：
  - **工作区可写（`workspace_write`）**：映射为 DSH 原生 `auto` 预设（由官方 `@deepseek-ai/dsh-experimental-auto-review` 插件审查；注意该预设并非 OS 级工作区目录沙箱）。当官方插件缺失或未通过核验时会阻止新输入，不会静默降级为全部放行。
  - **完全权限（`full_access`）**：映射为原生 `danger-full-access` 预设与 `never` 策略。
- **工具审批与操作级审批**：原生 `session/request_permission` 转换为 Hub `tool_approval` 卡片（`allow_once` / `reject_once`）。对已核验版本与显式绝对工作目录的结构化 `bash`/`pwsh` 命令，支持在 Hub 卡片上选择「批准本次操作」以复用首卡完成同次输入的后续命令鉴权。
- **跟随本机 DSH 配置（`native_follow`）**：启用后，接收端在启动 DSH 时叠加只读补丁，复用目标 `~/.dsh` profile 中的 `llm-pi-ai` provider 路由及 `.credentials.yaml`（需 `0600` 权限），而会话与工作区仍保持接收端实例独立。
  - 原生 Windows 暂不能通过 POSIX 权限位确认凭据文件的 ACL 安全性；现有检查会拒绝该凭据文件。可暂时关闭跟随、使用接收端自有凭据，待原生 ACL 检查支持后再跟随已保存的 Key。
- **模型 Provider、实时工作台与余额同步**：支持上报 `["provider", "model-id"]` 并按 Provider 切换模型、同步 `live.work.v1` 实时流、子代理与后台作业状态，以及通过 `https://api.deepseek.com/user/balance` 同步账户余额。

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

- **退出码 `1`**：暂时性错误（如手动模式下 Hub 尚未启动），系统服务将自动重试。
- **退出码 `3`**：凭据需人工处理（未配置 `DEEPSEEK_API_KEY`、Hub Token/接收端凭证失效或 `DISCOVERY_CONFLICT`），服务停止自动重启，处理后执行 `start` 或 `restart`。
- **退出码 `4`**：状态目录已被另一个实例占用。
- **退出码 `5`**：配置、Hub 或 DSH 版本不兼容（含 `native_follow` 目标凭据文件权限非 `0600`）。

## 测试

在 `Receiver/` 目录下运行：

```bash
npm --prefix dsh-acp test
```
