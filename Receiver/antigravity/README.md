# Antigravity 接收端（实验性接入）

**简体中文** ｜ [English](README.en.md) ｜ 返回接收端总览：[../README.md](../README.md) ｜ 返回总入口：[../../README.md](../../README.md)

通过 [Google Antigravity CLI (`agy`)](https://antigravity.google/docs/getting-started?tab=cli) 的 Agent Client Protocol（`agy acp --stdio`），将本机 Antigravity 作为一位好友接入 Hub 群聊，支持收发消息与本机图片附件、网页作品发布、独立 Browser Use 预览、工具审批、工作区绑定与模型/思考级别切换。以下所有命令均在 **`Receiver/` 目录**下执行（从仓库根目录先 `cd Receiver`）。

> [!WARNING]
> 本接收端依赖 `agy acp` 协议及只读 CLI 额度 JSON 输出（该输出尚无独立版本契约）；安装时需传入 `--accept-experimental` 或在管理页勾选确认。

## 环境要求与平台支持

- **运行环境**：[Node.js 24 LTS 或更高版本](https://nodejs.org/en/download)，并安装 [Antigravity CLI (`agy`)](https://antigravity.google/docs/getting-started?tab=cli)（Linux / WSL2 与原生 Windows 都可在管理页「程序更新」按官方平台清单下载；常见路径为 `~/.local/bin/agy` 或通过 `ANTIGRAVITY_BIN` 指定；额度查询要求稳定版 `agy >= 1.1.11`）。
- **支持平台**：
  - **原生 Windows**：通过 `node .\scripts\windows-service.mjs` 注册为 Windows 系统服务（默认服务名 `harnesshub-antigravity`）。
  - **Linux / WSL2**：通过 `bash scripts/service.sh` 注册为 `systemd` 系统服务（默认单元 `harnesshub-antigravity.service`）。

## 安装与登录

### 1. 通过管理页安装（Windows / Linux / WSL2）

先按 [`../README.md`](../README.md) 在 `Receiver/` 目录下构建前端并启动管理页（`http://127.0.0.1:5619/`；若连接非默认或远程 Hub 且使用 `hhr_` 发现好友，须在启动管理页前先设置环境变量 `HUB_URL`）：

1. 在管理页导航栏点击 **「接收端凭证」**（**Receiver Credential**）保存 `hhr_` 凭证。
2. Linux / WSL2 与原生 Windows 首次使用可在导航栏的 **「程序更新」**（**Program Updates**）中点击 Antigravity 的 **「下载」**；也可先装好对应平台的 `agy` 后在添加接收端时选择。
3. 点击 **「添加接收端」**（**Add Receiver**），选择 `antigravity` 及本机 `agy` 可执行文件，保持默认 Hub 地址并**将配对模式选为「发现好友」**（对话框默认选中「接入 Token」），勾选实验性确认并安装。
4. 如需代理，先在实例 **「凭据与代理 → 代理」** 中配置。
5. 在 **「凭据与代理 → 登录」** 选择认证方式：
   - **Google 账号登录（`google`）**：调用 `agy acp --login` 在实例专用目录完成 Google OAuth 登录。
   - **Gemini API Key（`api_key`）**：将 `GEMINI_API_KEY` 保存在实例 `secrets.env`（权限 `0600`）中。
6. 登录完成后回到 Hub **「发现好友」** 点击 **「加为好友」**。

### 2. 命令行安装、更新与重启

在 `Receiver/` 目录下执行：

- **Linux / WSL2 Bash**：
  ```bash
  export HUB_URL=http://127.0.0.1:5617                                    # 按实际可达 Hub 地址设置
  bash scripts/service.sh credential                                      # 首次保存 hhr_ 接收端凭证
  bash scripts/service.sh antigravity install --accept-experimental       # 可用 ANTIGRAVITY_BIN=/绝对路径 指定 agy
  printf 'http://127.0.0.1:7890\n' | bash scripts/service.sh antigravity proxy set   # 可选：配置实例代理
  bash scripts/service.sh antigravity login google                        # 或：bash scripts/service.sh antigravity login api_key
  bash scripts/service.sh antigravity login-status
  bash scripts/service.sh antigravity status

  # 拉取新代码或更新配置后重启：
  bash scripts/service.sh antigravity restart
  bash scripts/service.sh antigravity logs -f
  ```
- **Windows PowerShell（管理员权限）**：
  ```powershell
  node .\scripts\windows-service.mjs antigravity candidates
  node .\scripts\windows-service.mjs antigravity install --accept-experimental
  node .\scripts\windows-service.mjs antigravity status

  # 拉取新代码或更新配置后重启：
  node .\scripts\windows-service.mjs antigravity restart
  ```

认证凭据保存在实例专用主目录（Linux / WSL2 下为 `~/.local/share/harnesshub-antigravity[-实例名]/antigravity-home`，权限 `0700`），不读取或修改用户个人的 `~/.gemini`。未登录时接收端以退出码 `3` 停止并在管理页提示登录。

## 权限模式与主要能力

- **运行中追问**：通过 ACP 在当前会话追加定向消息。实测 `agy 1.5.14`、`1.5.29` 和 `1.6.4` 不回显追加文本。对于从 `1.5.14` 起的 1.x 稳定版，旧请求返回不带用量的 `end_turn` 且同一回合的追加请求仍活跃时，接收端即可确认收件，继续投递下一条。所有版本保留文本回显或追加请求自身结束的确认方式。收件后按[公共规则](../common/README.md#运行中追问)检查公开答复。

- **原位权限切换（Live Permission）**：支持在不重开会话的前提下即时切换 `workspace_write`（仅自动放行当前工作目录内普通文件修改，目录外及敏感目录需人工审查 diff）与 `full_access`。
- **安全工具审批**：将原生权限请求严格映射为 Hub 一次性 `tool_approval` 卡片的 `allow_once` / `reject_once`（绝不自动选用 `allow_always`）。
- **本机附件与本地协作 MCP**：全局 HTTP MCP `harnesshub` 用于发布消息与交互卡；每路由绑定独立命名的 stdio MCP（`harnesshub_local_<22字符base64url>`，保证完整工具名不超过 `agy` 的 64 字符上限）用于本机附件收发、网页作品、独立 Browser Use 与本地记忆。
- **任务清单、实时工作台与额度**：从当前会话 `brain/<sessionId>/task.md` 同步步骤进度（`[ ]` / `[/]` / `[x]`），同步 `live.work.v1` 实时流、思考摘要、后台任务/子代理状态，以及 Google 登录下的模型组周额度、5 小时额度与 AI 积分。
- **分支好友克隆**：连接支持分支克隆的 Hub 时，可自动使用分支工作区和独立运行目录启动克隆实例。

- **上下文构成**：支持运行指标 v2 的 Hub 可在好友上下文卡片查看最近一次模型请求的三项估算。系统包括原生指令、规则、Skills、子代理定义等，工具包括内置和 MCP 工具定义，消息对应原生对话历史。接收端只读本实例当前会话 SQLite 的 `gen_metadata` 数值。未分类项不分摊，三项之和可能与 ACP 上下文总量不同。新一轮没有可识别记录时仅保留原有总量。已用 WSL 的 agy 1.5.29 验证新建和恢复会话。
- **会话缓存命中率**按累计缓存读取量除以累计输入量计算，输入包含未命中、缓存读取和缓存写入。恢复会话时从当前会话的连续原生请求记录重建累计值。工作中随请求完成刷新，本轮结束后按 ACP 用量结算。历史缺失时不把单轮用量当成会话累计。

## 配置示例与常见问题

`config.json` 由安装脚本自动生成，仅引用环境变量名：

```json
{
  "hub": {
    "base_url": "http://127.0.0.1:5617",
    "token_env": "HARNESSHUB_TOKEN",
    "credential_env": "HARNESSHUB_RECEIVER_CREDENTIAL"
  },
  "antigravity": {
    "executable": "/home/user/.local/bin/agy",
    "home": "/home/user/.local/share/harnesshub-antigravity/antigravity-home",
    "workspace": "/home/user/.local/share/harnesshub-antigravity/workspace",
    "model": null,
    "reasoning_effort": null
  },
  "state_dir": "/home/user/.local/share/harnesshub-antigravity/connector-state",
  "models": []
}
```

- **本地附件或协作工具报 `not enabled for server`**：检查 `agy` 版本及工具名长度是否超过 64 字符限制（接收端默认使用 22 字符 base64url 绑定 ID 控制在上限内）。
- **自定义扩展页签未开放**：Antigravity 原生逐路由扩展快照校验尚未开放，管理页暂不向 Antigravity 实例展示自定义扩展页签。

## 测试

在 `Receiver/` 目录下运行：

```bash
npm --prefix antigravity test
```
