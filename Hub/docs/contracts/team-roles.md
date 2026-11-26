# 团队角色契约（TR-C2）

- 状态：定稿（2026-11-08 修订；取代 2026-10-24 的内置角色 / 权限预设约定）。
- 范围：团队级角色（显示名、提示词、显式权限列表）、无角色状态、好友切换角色、Harness 从参与上下文读到角色提示词与好友的扩充提示词。
- 非目标：逐好友编辑权限界面（权限只随角色或创建时的显式列表）、Hub 判断模型是否采纳提示词、按群区分角色。

## 1. 数据

`team_roles`：`team_id`、`role_key`、`display_name`、`prompt`、`permissions`（JSON 字符串数组）、`version`、`created_at`、`updated_at`；`(team_id, role_key)` 与 `(team_id, display_name)` 唯一。没有 `built_in` / `permission_preset` 列，也没有内置角色。

- 新团队不种任何角色；角色全部由用户新建。
- 自定义角色 key 由服务端生成（`custom-<8 位十六进制>`）。
- `agents.role` 存 `role_key`，允许空字符串。空字符串表示**无角色**，不是一条名为“无”的角色记录。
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
- 角色权限允许后续编辑。更新 `permissions` 时，同一事务内：
  1. 更新角色权限并 `version + 1`；
  2. 把当前持有该 `role_key` 的所有好友（含归档）的 `permissions` 同步为新列表，并各自 `version + 1`；
  3. 保存前桌面显示“将影响 N 位好友（含归档）”和权限增减；`holder_count` 是包含归档的全部持有者，`agent_count` 仍是未归档的“使用中”人数。
- 只改名字或提示词不改变任何好友的权限。
- 角色提示词是指导，不是权限，也不能给好友授予本机工具 / 文件系统权限。

## 3. 桌面管理方法（`IAdminService`，不映射 HTTP / MCP，支持幂等键）

| 方法 | 规则 | 错误 |
| --- | --- | --- |
| `GetTeamRolesAsync(team_id)` | 自定义角色按创建时间；`agent_count` = 未归档好友数，`holder_count` = 含归档的全部持有者 | 未知团队 404 |
| `CreateTeamRoleAsync(team_id, { display_name, prompt, permissions })` | 名字去首尾空白后 1–16 字符、团队内唯一；提示词 ≤4000 字符、不去空白，除 `\r` / `\n` / 制表符外不允许控制字符；`permissions` 只接受第 1.2 节的键，可空数组 | `VALIDATION_ERROR`（`display_name` / `prompt` / `permissions`） |
| `UpdateTeamRoleAsync(team_id, role_key, { expected_version, display_name?, prompt?, permissions? })` | 省略保持；提示词空字符串清除；实际有变化才 `version + 1`；提供 `permissions` 时按第 2 节同步持有者 | `VERSION_CONFLICT`；未知 key 404；校验同上 |
| `DeleteTeamRoleAsync(team_id, role_key)` | 任意角色都可删；仍归档好友持有该 key 时其 `role_display_name` 变为 null | 未知 key 404；有未归档好友在用 → 409 `ROLE_IN_USE`（`details.agent_count`） |

`MemberView` 与 `AgentAdminView` 增加 `role_display_name`（空角色或该 key 在团队里不存在时为 null）。

## 4. 好友创建 / 更新

- `CreateAgentCommand.role` 可省略或为空字符串 = 无角色；非空必须是该团队 `team_roles` 里的 key，否则 `VALIDATION_ERROR`（`role`）。
- `AcceptDiscoveredReceiverCommand.role` 同上；发现接收端加好友默认“无”。
- `UpdateAgentCommand.role`：省略 = 不修改；空字符串 = 清除角色；非空必须是团队角色。
- 创建 / 切换角色且未显式提供 `permissions` 时，取该角色的 `permissions`；无角色取第 1.1 节基础权限。显式 `permissions` 优先。
- 重复提交与当前相同的角色不算切换：权限不变，即使该 key 已不在团队里也接受（归档好友的自定义角色被删后仍可编辑 / 取消归档，此时 `role_display_name` 为 null）。

## 5. 迁移（新增迁移，不改历史迁移）

旧库升级时：

1. 给 `team_roles` 增加 `permissions`，按旧 `permission_preset` 映射：`chat` → `["messages.send"]`；`chat_review` → `["messages.send","reviews.submit"]`；`collaborate` / `full` → 旧预设对应的显式权限。随后删除 `permission_preset` 与 `built_in` 列。
2. 对每个旧内置角色（`lead` / `developer` / `reviewer`）：
   - 若显示名或提示词被用户改过，先以新 key `custom-…` 复制成自定义角色（保留名字、提示词、权限），把这些好友的 `agents.role` 改为新 key，再删除旧内置行；
   - 否则把这些好友的 `agents.role` 置为 `''`，保留其现有 `permissions_json` 不变，再删除旧内置行。
3. 自定义角色原样保留；旧好友的显式权限不批量增删。归档好友同样处理，恢复归档后角色与权限一致。
4. 不因迁移删除 `agents.permissions_json` 里的退休权限键；它们只是不再从角色产生、不再展示。

## 6. Harness 读取

参与上下文（`GET …/participation-context`，`ParticipationContextView`）增加 `role`，排在 `agent_preferences` 之前：

```json
{
  "role": { "key": "custom-1a2b3c4d", "display_name": "观察员", "prompt": "……", "version": 3 },
  "agent_preferences": "这位好友的扩充提示词",
  "agent_version": 7
}
```

- `role.prompt` 是角色提示词，`agent_preferences`（来自 `responsibilities`，界面叫“扩充提示词”）只对这位好友生效，应排在角色提示词之后使用。两者都只是指导，不是权限。
- `role.version` 变化表示角色名、提示词或权限变了；`agent_version` 变化表示好友资料（含扩充提示词、有效权限）变了。Hub 不通知、也不声称模型已经采纳。
- 无角色、角色 key 已不在团队里时 `role` 为 null。
