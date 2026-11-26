# 会话分支好友克隆

桌面在会话分支的好友头像菜单发起。读取 `GetFriendClonePreviewAsync(projectId, query)`，然后调用 `CreateFriendCloneAsync(projectId, command, options)`。好友使用同一分支范围的 MCP `friends_clone_preview` 与 `friends_clone`。请求用 `source_membership_id`、`branch_id` 和 `expected_branch_revision` 标识来源和分支。Receiver 创建请求可用 `membership_id` 标识当前发起成员。

## 预览与创建

预览显示源好友的当前有效配置、原有角色提示与好友补充提示、模型来源和可用默认名。默认名按 `原名 - 2` 递增，在目标分支可见名称中保持唯一。可覆盖名字、角色、模型及好友补充提示。省略 `prompt` 延用源好友补充提示，空字符串清除补充提示。角色提示使用最终选择的角色。

创建在同一事务分配独立好友、成员与 Connector 身份，记录分支范围与来源，随后自动启动。创建结果提供 `agent_id`、`membership_id`、`connector_id` 和启动状态。接收启动请求的受信任 Receiver 使用独立认证和运行时状态，并应用发起分支的工作目录。状态通过分支成员投影更新。

## 分支与身份

桌面固定在某分支的窗口使用 `GetBranchMembersAsync(projectId, branchId)`。克隆仅出现在其分支成员列表，并以自己的身份发送消息、接收提及和进行交互。跨分支访问返回 404。已授权请求的分支版本过期时返回现有分支冲突。重放同一创建请求返回原身份。

用量归于克隆自己的好友 ID，Dashboard 标识其克隆来源。克隆的会话与生命周期独立于源好友。分支移除和关闭沿用会话生命周期，已有历史按其写入时的身份展示。

## 验证

分别从桌面和好友入口创建，核对默认名、并发唯一性、源配置快照和显式覆盖。用同一项目的两个分支检验访问范围。实际启动克隆 Receiver，核对首次原生请求的模型和提示、发消息、收提及、发卡、收到回答，以及重开和启动失败状态。覆盖桌面与 Receiver 在不同主机时的启动路由。
