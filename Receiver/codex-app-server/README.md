# Codex app-server 接收端（实验性接入）

返回接收端总览：[../README.md](../README.md) ｜ 返回总入口：[../../README.md](../../README.md)

通过 [OpenAI Codex](https://github.com/openai/codex) 的 `codex app-server` 接口将本机 Codex 作为 Hub 里的一位好友接入，独立收取定向消息、同步会话工作台与审批卡，并由 Codex 经 Hub MCP 工具发布公开回复。以下所有命令均在 **`Receiver/` 组件目录**下执行（从源码根目录先 `cd Receiver`）。

> [!WARNING]
> `codex app-server` 及会话内设置更新接口（`thread/settings/update`）被上游标为实验性接口，协议与行为可能随 Codex CLI 版本变化；安装时需传入 `--accept-experimental` 或在管理页勾选确认。

## 环境要求与平台支持

- **运行环境**：[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download)，已安装 [Codex CLI](https://github.com/openai/codex)（如 `npm.cmd install -g @openai/codex` 或 `npm install -g @openai/codex`）；本接收端目录自身无需额外执行 `npm install`。
- **支持平台**：
  - **原生 Windows**：在 `Receiver/` 下通过 `node .\scripts\windows-service.mjs ui` 管理，驱动本机 Windows 版 `codex`。
  - **Linux / WSL2**：在 `Receiver/` 下通过 `scripts/service.sh` 安装为 systemd 系统服务。支持驱动 **WSL 内安装的 `codex`**，也支持跨边界直接驱动 **Windows 桌面端的 `codex.exe`**（自动解析 `%LOCALAPPDATA%\OpenAI\Codex\bin\<最新版本>\codex.exe`，并将其专用目录置于 Windows 盘 `%LOCALAPPDATA%\HarnessHub\...` 下）。

## 安装与登录

### 1. 通过管理页安装（Windows / Linux / WSL2）

先按 [`../README.md`](../README.md) 在 `Receiver/` 目录下构建前端并启动管理页（`http://127.0.0.1:5619/`；若连接非默认/远程 Hub 且使用 `hhr_` 发现好友，须在启动管理页前先设置环境变量 `HUB_URL`）：

1. 在管理页左下角点击「接收端凭证」保存 `hhr_` 凭证。
2. 点击「添加接收端」，选择 `codex-app-server` 及检测到的 Codex 可执行程序，保持默认 Hub 地址以使用「发现好友」模式（在对话框内修改地址会强制切入「接入 Token」配对模式），勾选实验性确认并安装。
3. 如需代理，在实例「凭据与代理 → 代理」中保存代理地址。
4. 在「凭据与代理 → 登录」选择登录方式：
   - **设备码（`device`，推荐）**：页面显示登录网址和一次性验证码，在浏览器打开并填入验证码即可，无需本机端口回调。
   - **浏览器回调（`browser`）**：打开官方登录页并回调至本机端口。
   - **API Key（`api_key`）**：录入 OpenAI API Key 交由 Codex 专用目录保管。
   - **跟随本机配置**：如本机已有登录好的 Codex 目录，可在「跟随本机配置」中显式选用已有目录。
5. 登录完成后回到 Hub「发现好友」点击「加为好友」。

### 2. Linux / WSL2 命令行安装

在 `Receiver/` 目录下执行：

```bash
export HUB_URL=http://127.0.0.1:5617                           # 按实际可达 Hub 地址调整
bash scripts/service.sh credential                                      # 首次保存 hhr_ 接收端凭证
bash scripts/service.sh codex-app-server candidates                     # 查看可选的 WSL / Windows Codex 程序
bash scripts/service.sh codex-app-server install --accept-experimental  # 可用 CODEX_BIN=/绝对路径 指定程序
printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh codex-app-server proxy set   # 可选：配置实例代理
bash scripts/service.sh codex-app-server login device                   # 可选：device | browser | api_key
bash scripts/service.sh codex-app-server login-status
bash scripts/service.sh codex-app-server status
bash scripts/service.sh codex-app-server logs -f
```

登录信息由 Codex 保存在该实例专用目录（强制 `cli_auth_credentials_store = "file"`，不依赖系统密钥环，也不触碰用户默认的 `~/.codex`）。未登录时接收端以退出码 `3`（日志码 `CODEX_AUTH_REQUIRED`）停止并在管理页提示登录。

## 权限模式与主要能力

- **会话权限切换**：
  - **工作区可写（`workspace_write`）**：映射为 Codex `workspaceWrite` 沙箱、`on-request` 审批策略与原生 `auto_review` 审批员。
  - **完全权限（`full_access`）**：映射为 `dangerFullAccess` 沙箱与 `never` 策略。
  - 接收端在新建、恢复及切换时校验原生回读设置；受管理策略拒绝或回读不匹配时阻止新输入，不会静默降级或放宽权限。
- **工具审批卡**：需要人工审批的命令在 Hub 生成一次性 `tool_approval` 卡片；支持按会话记住批准或按单次操作聚合批准（需 Hub 与 Codex 版本支持）。
- **模型、Provider 与速度档位**：支持在管理页从 Codex 导入原生模型目录与速度档位（`codex.default_speed` / `serviceTierForTurn`），支持按 `(provider, model_id)` 切换模型与思考级别。
- **工作面板、实时活动与额度**：支持同步 `live.work.v1` 实时流摘要、文件改动行数、后台终端/子代理状态，以及通过 `account/rateLimits/read` 同步 5 小时/周剩余额度与积分。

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

- **Hub 一直显示“思考中”或日志出现 `native-retrying` (`kind: "network"`)**：多为实例未配代理或代理端口填写有误，请在管理页或用 `proxy set` 更新代理。
- **Windows 桌面版 `codex.exe` 更新后找不到旧路径**：接收端与登录脚本会自动在同一 `OpenAI/Codex/bin` 下回退到最新版本的 `codex.exe`（日志记录 `codex-executable-moved`）。

## 测试

在 `Receiver/` 目录下运行：

```bash
npm --prefix codex-app-server test
```
