# 团队角色契约（TR-C2）

- 状态：定稿（2026-12-27 修订：为好友选用角色改为复制当时的角色提示词副本，仅在创建新会话时注入，角色可直接删除；保留 2026-11-08 的无内置角色 / 显式权限约定）。
- 范围：团队级角色模板（显示名、提示词、显式权限列表）、无角色状态、好友选用角色时复制提示词副本、Harness 在新会话注入角色提示词副本与好友扩充提示词。
- 非目标：逐好友编辑权限界面（权限只随角色或创建时的显式列表）、Hub 判断模型是否采纳提示词、按群区分角色、向已有会话回写或补注入角色提示词。

## 1. 数据

`team_roles`：`team_id`、`role_key`、`display_name`、`prompt`、`permissions`（JSON 字符串数组）、`version`、`created_at`、`updated_at`；`(team_id, role_key)` 与 `(team_id, display_name)` 唯一。没有 `built_in` / `permission_preset` 列，也没有内置角色。

- 新团队不种任何角色；角色全部由用户新建。
- 自定义角色 key 由服务端生成（`custom-<8 位十六进制>`）。
- `agents.role` 存 `role_key`，允许空字符串。空字符串表示**无角色**，不是一条名为“无”的角色记录。
- `agents.role_prompt`、`agents.role_display_name`、`agents.role_version` 保存为好友选用该角色时复制的提示词、显示名与版本副本；之后编辑或删除 `team_roles` 中的原角色不修改已复制的副本，也不影响已有好友。
- 权限列表按 ordinal 去重排序后保存；大小写敏感。角色名字 1–16 字符、团队内唯一；提示词 ≤4000 字符。

### 1.1 无角色

- 无角色没有角色提示词，只有基础权限。
- 基础权限固定为 `messages.send` + `runs.execute`：保留发言、普通提问、执行/遥测和工具审批入口，不自动授予 `tasks.*` / `reviews.*`。
- 添加好友的两个入口（手动添加、发现接收端加为好友）默认选中“无”，可以保存；不再悄悄回退到 developer。
- 有角色 → 无角色时，显式权限按基础权限重置；无角色 → 自定义角色时，按该角色的权限列表重置。`UpdateAgentCommand.permissions` 显式提供时优先于角色默认值。

### 1.2 有效权限

当前仍真实生效、可由角色配置的权限只有：

| 权限 | 含义 |
| --- | --- |
| `messages.send` | 在群聊和私聊里发言、提问、发起普通互动 |
| `runs.execute` | 执行回合、上报运行信息、处理工具审批提问 |

`tasks.create`、`tasks.delegate`、`tasks.finalize`、`tasks.control`、`reviews.submit` 对应的旧委托 / 评审工作流已退休：新角色不展示、不授予；旧好友已有的显式权限字符串保留，不因升级批量删除，但不会再从角色预设产生。角色创建 / 更新时提交这些键返回 `VALIDATION_ERROR`（`permissions`）。

## 2. 角色与权限

- `TeamRoleView` 带 `permissions`（显式字符串数组），不再有 `permission_preset` / `built_in`。
- 为好友选用角色时，服务端将当前角色的 `prompt`、`display_name`、`version` 复制保存到该好友行上；之后在角色管理中修改角色名称或提示词只影响后续选用该角色的好友，不改写已分配好友保存的副本。
- 角色权限仍允许经管理接口编辑。更新 `permissions` 时，同一事务内：
  1. 更新角色权限并 `version + 1`；
  2. 把当前持有该 `role_key` 的所有好友（含归档）的 `permissions` 同步为新列表，并各自 `version + 1`；
  3. 不改写任何好友已复制的角色提示词副本。
- 只改名字或提示词不改变任何好友的权限或已复制的角色提示词副本。
- 角色提示词是指导，不是权限，也不能给好友授予本机工具 / 文件系统权限。

## 3. 桌面管理方法（`IAdminService`，不映射 HTTP / MCP，支持幂等键）

| 方法 | 规则 | 错误 |
| --- | --- | --- |
| `GetTeamRolesAsync(team_id)` | 自定义角色按创建时间；保留 `agent_count` / `holder_count` 字段以兼容既有契约，界面不展示使用人数或使用中好友名单 | 未知团队 404 |
| `CreateTeamRoleAsync(team_id, { display_name, prompt, permissions })` | 名字去首尾空白后 1–16 字符、团队内唯一；提示词 ≤4000 字符、不去空白，除 `\r` / `\n` / 制表符外不允许控制字符；`permissions` 只接受第 1.2 节的键，可空数组 | `VALIDATION_ERROR`（`display_name` / `prompt` / `permissions`） |
| `UpdateTeamRoleAsync(team_id, role_key, { expected_version, display_name?, prompt?, permissions? })` | 省略保持；提示词空字符串清除；实际有变化才 `version + 1`；提供 `permissions` 时按第 2 节同步持有者；不修改已分配好友的提示词副本 | `VERSION_CONFLICT`；未知 key 404；校验同上 |
| `DeleteTeamRoleAsync(team_id, role_key)` | 任意角色都可直接删除，不再因好友使用中返回 `ROLE_IN_USE`；已分配好友继续保留其已复制的提示词与显示名副本 | 未知 key 404 |

`MemberView` 与 `AgentAdminView` 的 `role_display_name` 读取好友保存的角色显示名副本（无角色或旧库迁移前已删角色时为 null）。

## 4. 好友创建 / 更新

- `CreateAgentCommand.role` 可省略或为空字符串 = 无角色；非空必须是该团队 `team_roles` 里的 key，否则 `VALIDATION_ERROR`（`role`）。选用角色时同步复制当时该角色的提示词、显示名与版本副本。
- `AcceptDiscoveredReceiverCommand.role` 同上；发现接收端加好友默认“无”。
- `UpdateAgentCommand.role`：省略 = 不修改（保留现有提示词副本）；空字符串 = 清除角色与提示词副本；非空且变更时必须是团队角色，并复制新角色当前的提示词、显示名与版本副本。
- 创建 / 切换角色且未显式提供 `permissions` 时，取该角色的 `permissions`；无角色取第 1.1 节基础权限。显式 `permissions` 优先。
- 重复提交与当前相同的角色不算切换：权限与已复制的提示词副本不变，即使该 key 已从 `team_roles` 删除也接受。

## 5. 迁移（新增迁移，不改历史迁移）

2026-12-27 角色提示词副本迁移（`AddAgentRolePromptSnapshot`）：

1. 给 `agents` 增加 `role_display_name`、`role_prompt`、`role_version` 列；
2. 对所有 `agents.role <> ''` 的存量好友，从同团队当前 `team_roles` 回填对应的 `prompt`、`display_name`、`version`，保证升级后立即编辑或删除角色不影响已有好友。

旧库升级（2026-11-08）：

1. 给 `team_roles` 增加 `permissions`，按旧 `permission_preset` 映射：`chat` → `["messages.send"]`；`chat_review` → `["messages.send","reviews.submit"]`；`collaborate` / `full` → 旧预设对应的显式权限。随后删除 `permission_preset` 与 `built_in` 列。
2. 对每个旧内置角色（`lead` / `developer` / `reviewer`）：
   - 若显示名或提示词被用户改过，先以新 key `custom-…` 复制成自定义角色（保留名字、提示词、权限），把这些好友的 `agents.role` 改为新 key，再删除旧内置行；
   - 否则把这些好友的 `agents.role` 置为 `''`，保留其现有 `permissions_json` 不变，再删除旧内置行。
3. 自定义角色原样保留；旧好友的显式权限不批量增删。归档好友同样处理，恢复归档后角色与权限一致。
4. 不因迁移删除 `agents.permissions_json` 里的退休权限键；它们只是不再从角色产生、不再展示。

## 6. Harness 读取与新会话注入

参与上下文（`GET …/participation-context`，`ParticipationContextView`）的 `role` 排在 `agent_preferences` 之前，读取该好友保存的角色副本而非实时引用 `team_roles`：

```json
{
  "role": { "key": "custom-1a2b3c4d", "display_name": "观察员", "prompt": "……", "version": 1 },
  "agent_preferences": "这位好友的扩充提示词",
  "agent_version": 7
}
```

- `role.prompt` 是为该好友选用角色时复制的角色提示词副本；编辑或删除原角色不影响该副本。`agent_preferences`（来自 `responsibilities`，界面叫“扩充提示词”）只对这位好友生效，排在角色提示词之后使用。两者都只是指导，不是权限。
- Receiver 仅在创建新会话时将 `role.prompt` 注入一次；已有会话（含同会话后续轮次、活跃回合插话、恢复已有会话与压缩）照常继续，不对角色提示词进行回写、更新或补注入。
- 无角色或无角色副本时 `role` 为 null。
