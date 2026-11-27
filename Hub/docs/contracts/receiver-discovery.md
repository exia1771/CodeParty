# 接收端发现与凭证契约（RD-C1 / v1.0）

- 日期：2026-10-24
- 关联：[Receiver 接入说明](../../../Receiver/README.md)。
- DTO：`shared/HarnessHub.Contracts/Receivers/DiscoveryDtos.cs`

## 1. 目标与边界

接收端（Hub 之外、各 Harness 自己的常驻程序）拿着本团队的**接收端凭证**连上 Hub，反复报到自己的 Harness 信息；用户在桌面“发现好友”里看到它，一键加为好友。加为好友时 Hub 在一个事务里建好友（Agent）、接入端（Connector），并把接收端**自己生成**的 Token 绑定为这个接入端的接入 Token。此后接收端用这个 Token 走现有接口，和手动签发的 Token 没有区别。

- Hub 仍不启动、不停止接收端（acp-participation C0-5 不变）。是否运行、何时报到由接收端决定。
- 接收端凭证**只能**调用报到接口，不能读群、发言或读取任何团队数据；接入 Token 也不能调用报到接口。两种凭据互不通用。
- 不存明文：凭证和接收端自报的 Token 都只存 SHA-256 digest（与 `access_tokens` 同一哈希，`ITokenHasher`）。自报 Token 本来就要作为 Bearer 发出，报到时随请求体发一次不增加暴露面；Hub 不回显、不写日志。
- 不进 MCP，不产生项目事件，不需要项目。

## 2. 接收端凭证

团队级，在桌面签发，明文只在签发结果里出现一次（同一幂等键重放返回 `token = null`，与 `IssueAccessTokenResult` 一致）。

| 字段 | 说明 |
| --- | --- |
| `credential_id` | UUID |
| `team_id` | 所属团队 |
| `label` | 1–64 字符，去首尾空白；用户起的名字，例如“这台电脑的 WSL” |
| `created_at` / `last_used_at` / `revoked_at` | `last_used_at` 为最近一次认证成功的报到时间 |

- 多租户 Hub 签发 `hhr_hhc.<tenantId>.<secret>`。租户 ID 是 32 位小写十六进制，随机密钥是 64 位小写十六进制。Receiver 也接受旧格式 `hhr_` 加 43 位 base64url。报到时提交完整凭证，Hub 用完整凭证的摘要认证。
- 每个团队最多 16 个未撤销凭证；第 17 个返回 422 `VALIDATION_ERROR`（`field=label`）。
- 撤销立即生效：之后用它报到返回 401 `TOKEN_REVOKED`。由它产生的 `pending` / `dismissed` 发现记录一并删除；已接受的记录和已建立的好友不受影响（它们用各自的接入 Token）。

## 3. 报到：`POST /api/v1/receivers/announce`

认证：`Authorization: Bearer <接收端凭证>`。响应带 `Cache-Control: no-store`。成功响应用与其他 HTTP 接口相同的 `{ "data": ... }` 包装，错误用相同的错误包装。

请求体（snake_case，未知字段拒绝，与其他 HTTP 命令一致）：

| 字段 | 类型 | 必填 | 约束 / 说明 |
| --- | --- | --- | --- |
| `installation_id` | uuid | 是 | 接收端安装标识（acp-participation §4.1 的同一个）。同一凭证内唯一定位一条发现记录 |
| `proposed_token` | string | 是 | `^[A-Za-z0-9_-]{43,128}$`。接收端自己生成并以 0600 保存的接入 Token 候选 |
| `harness` | object | 是 | `name`（1–64）必填，`version`（≤ 64）可选：原生 Harness 的名字与版本，例如 `DeepSeek Harness` / `0.2.1-rc.2` |
| `receiver` | object | 否 | `name`（1–64）、`version`（≤ 64）：接收端程序自身，例如 `dsh-acp` / `0.1.0` |
| `host` | string | 否 | ≤ 128：运行环境的人类可读描述，例如 `WSL Ubuntu-24.04 @ DESKTOP-01` |
| `suggested_name` | string | 否 | ≤ 64：建议的好友名字；Hub 只用作默认值 |
| `entry_type` | string | 否 | `^[a-z][a-z0-9_-]{0,31}$`，默认 `acp`；成为接入端的 `entry_type` |
| `capabilities` | string[] | 否 | ≤ 32 项、每项 1–64 字符；成为接入端的 `capabilities` |

所有字符串去首尾空白，不得含控制字符；违反返回 422 `VALIDATION_ERROR` 并给出 `field`。`proposed_token` 的 digest 与任何接收端凭证相同时返回 422 `VALIDATION_ERROR`（`field=proposed_token`），保证一个秘密不会同时是凭证和接入 Token。

报到不走通用命令执行器（没有幂等键、不写 `commands` 表）：用专门的应用服务在一个写事务里重新确认凭证未撤销、更新 `last_used_at`。请求主体是独立的“接收端凭证”主体，没有任何权限，也不是桌面管理员。

响应 `data`：

| 字段 | 说明 |
| --- | --- |
| `discovery_id` | 发现记录 ID |
| `status` | `pending`（等用户确认）/ `accepted`（已加为好友）/ `dismissed`（用户忽略了） |
| `agent_id` / `connector_id` | 仅 `accepted` 时有值 |
| `poll_after_ms` | 建议的下次报到间隔：`pending` 5000，`dismissed` 60000，`accepted` 为 null |

状态规则（按 `(credential_id, installation_id)` 定位记录，在一个写事务里判断）：

1. 没有记录 → 新建 `pending`。团队内 `pending` + `dismissed` 记录已有 64 条时返回 429 `RATE_LIMITED`。
2. `pending` / `dismissed` → 更新 `last_seen_at`、自报信息和 `proposed_token` 的 digest（以最新一次为准），状态不变。
3. `accepted`，绑定的接入端未撤销、好友未归档：
   - `proposed_token` digest 与绑定时相同 → 返回 `accepted`，只更新 `last_seen_at`；
   - 不同 → 409 `DISCOVERY_CONFLICT`（接收端丢了自己的 Token：用户在 Hub 删除这位好友或撤销接入后，它会重新出现在发现列表）。
4. `accepted`，但绑定的接入端已撤销或好友已归档（删除好友）→ 记录回到 `pending`，清空 `agent_id` / `connector_id`，按本次请求更新。也就是删除好友后，仍在运行的接收端会作为新的候选重新出现。

接收端收到 `accepted` 后，用自己的 `proposed_token` 作为接入 Token 调用其他接口（此时已可用），不需要继续报到。运行中接入 Token 返回 401 时，接收端回到报到流程必须换一个新的 `proposed_token`：旧 Token 的 digest 仍留在已撤销的接入 Token 上，用它再次加为好友会得到 409 `DISCOVERY_CONFLICT`。

错误：凭证缺失 / 不认识 → 401 `UNAUTHENTICATED`；凭证已撤销 → 401 `TOKEN_REVOKED`；用接入 Token 调用 → 401 `UNAUTHENTICATED`。

## 4. 桌面管理（`IAdminService`，不映射 HTTP / MCP）

| 方法 | 结果 | 规则 |
| --- | --- | --- |
| `IssueReceiverCredentialAsync(teamId, { label })` | `IssueReceiverCredentialResult { credential, token? }` | §2 |
| `RevokeReceiverCredentialAsync(credentialId)` | `OkResult` | 重复撤销幂等；§2 的级联删除 |
| `GetReceiverCredentialsAsync(teamId)` | `ReceiverCredentialsResult` | 含已撤销的，按 `created_at` 倒序 |
| `GetDiscoveredReceiversAsync(teamId)` | `DiscoveredReceiversResult` | 只返回 `pending` 与 `dismissed`，按 `last_seen_at` 倒序 |
| `AcceptDiscoveredReceiverAsync(discoveryId, { name, role, avatar_ref? })` | `AcceptDiscoveredReceiverResult { agent, connector }` | 见下 |
| `DismissDiscoveredReceiverAsync(discoveryId)` | `OkResult` | 只对 `pending` 有效；`dismissed` 再次调用幂等 |

加为好友（一个写事务，支持 `CommandOptions` 幂等键）：

- 记录必须是 `pending` 或 `dismissed`，否则 422 `INVALID_TRANSITION`；它的凭证必须未撤销，否则 401 `TOKEN_REVOKED`。
- `name` 1–64；`role` 取 `lead` / `developer` / `reviewer`，权限按角色默认（`PermissionNames.ForRole`），`responsibilities` 为空。团队好友数量上限与 `CreateAgent` 相同（`BusinessLimits.TeamMembers`，超出 422 `VALIDATION_ERROR`）。
- 新建接入端：`entry_type`、`capabilities`、`harness_name` / `harness_version` 取自报到信息，`project_allowlist` 为空（邀请进群时再授权，与现有流程相同）。
- 新建接入 Token：`token_digest` = 记录里最近一次 `proposed_token` 的 digest，不过期。该 digest 已被任何接入 Token 或接收端凭证使用时返回 409 `DISCOVERY_CONFLICT`。
- 记录改为 `accepted`，写入 `agent_id` / `connector_id`。

`DiscoveredReceiverView` 字段：`discovery_id`、`credential_id`、`credential_label`、`installation_id`、`status`、`harness_name`、`harness_version`、`receiver_name`、`receiver_version`、`host`、`suggested_name`、`entry_type`、`capabilities`、`first_seen_at`、`last_seen_at`。不含任何 Token 或 digest。

## 5. 存储

- 表 `receiver_credentials`：`id`、`team_id`、`label`、`token_digest`（唯一）、`created_at`、`last_used_at`、`revoked_at`。
- 表 `discovered_receivers`：`id`、`team_id`、`credential_id`、`installation_id`（与 `credential_id` 联合唯一）、`status`、自报信息各列、`proposed_token_digest`、`first_seen_at`、`last_seen_at`、`agent_id`、`connector_id`。
- 迁移 `AddReceiverDiscovery`。

## 6. 与其他契约的关系

- `connector-secrets.md` 废止（2026-10-24）：Hub 不再保管模型 Key，`GET /api/v1/connector/secrets/{name}` 与表 `connector_secrets` 删除（迁移 `RemoveConnectorSecrets`）。模型 Key 由接收端自己保管。
- `acp-participation.md` C0-9 的“或在启动时从 Hub 读取模型 Key”一句随之删除；C0-5 不变。
- 新错误码 `DISCOVERY_CONFLICT` → 409。
