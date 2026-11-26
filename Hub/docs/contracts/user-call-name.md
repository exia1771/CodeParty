# 用户称呼（user_call_name）

2026-11-07 用户：“我看好友不知道怎么@我，给设置加个新东西，怎么让好友称呼我，这样就能让好友@我了。”

## 存储与写入

- 团队级：`Team.UserCallName`（表 `teams` 列 `user_call_name`，迁移 `AddTeamUserCallName`）。去首尾空白后最多 24 个 UTF-16 字符，不含 `@`、换行、控制字符及 U+2028 / U+2029；空白视为未设置（null）。
- 桌面通过 `IAdminService.UpdateUserCallNameAsync(teamId, UpdateUserCallNameCommand { call_name }, options)` 设置，返回 `UserCallNameView { team_id, call_name }`；只允许桌面管理身份，沿用管理命令的幂等键（同键同载荷重放，同键不同载荷 `IDEMPOTENCY_CONFLICT`）。非法值 `VALIDATION_ERROR`（字段 `call_name`），团队不存在 `NOT_FOUND`。不经 HTTP / MCP 对 Harness 开放。
- 不产生新事件：读取方在下次读取项目或消息时得到新值。

## 读取

- `ProjectView.user_call_name`：该项目所属团队的称呼，未设置为 null；旧 Hub 不返回该字段。`TeamView.user_call_name` 同值（桌面在没有项目时也能读到）。
- `MessageView.author_name`：好友消息为好友名称；用户发送的消息（`author_agent_id` 为 null）为读取时的 `user_call_name`，未设置为 null。消息列表、快照、单条读取、搜索与上下文、接收端读取和参与上下文一致。

## 提及用户

- 用户读得到会话里的所有消息，提及用户是正文里的文字“@<user_call_name>”（未设置时“@用户”）；`mentions` 仍只填好友 Agent ID，路由与通知规则不变。
- 接收端提示词告知称呼与写法（`Receiver/dsh-acp/src/prompts.mjs` `userAddressRules`，私聊不提 `mentions`）。
- 桌面把好友消息中的“@称呼”按提及高亮并标“提及你”；新到的这类消息在应用没有活动窗口时由托盘气泡提醒，点击打开该会话。
