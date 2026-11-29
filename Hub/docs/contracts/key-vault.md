# Key Vault（租户密钥保险库，v1）

2026-11-30 · 实施基线。为租户提供独立的凭据隔离存储、好友受控引用与权限边界、轮换/撤销及真实使用审计底座；不改变既有 Decision API 密钥与配置，不复活已废止的 `connector_secrets`，不修改 legacy `/mcp` 与 `/mcp/model` 工具清单。

## 1. 能力与边界

- 协议协商头：`X-HarnessHub-Key-Vault: 1`（`DesktopProtocol.KeyVaultHeader`）。
- 仅当调用方携带 `X-HarnessHub-Key-Vault: 1` 时，`/desktop/v1/connection` 与 `/api/v1/meta` 的 `entries.key_vault` 才返回 `true`；旧客户端未 Opt-in 时省略该字段，保持严格 JSON 兼容。
- 资产与密钥隔离：
  - Key Vault 主密钥默认位于租户数据目录同级 `harnesshub-key-vault-keys/<数据目录名>.key`（或 `--key-vault-secret-key-file` / `HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE`），禁止落入租户数据目录内，也禁止与 Decision 密钥路径（`harnesshub-decision-keys`）重合；多租户网关 `TenantWorkers` 剥离该环境变量，避免跨租户共享。
  - 采用与 Decision 相同等级的私钥文件权限校验（Windows Protected ACL / Unix `0700`/`0600`）与 AES-256-GCM 认证加密，但使用独立 AAD 域标签 `harnesshub.key-vault.secret.v1\n{entryId:N}\n{secretVersion}\n{fieldKey}`；凭据轮换递增 `secret_version` 并清除旧密文，防止跨行替换、字段调包与版本回滚。
  - Key Vault 绝不读取、引用或暴露 Decision Provider 配置与密钥，也不保存系统连接令牌或代替 Receiver 环境变量。
- **当前消费能力声明（诚实基线）**：
  - 首期完整支持 `token`、`api_key`、`username_password` 三种类型的只写管理、加密存储、授权范围、轮换/撤销与审计追踪；其中 `username_password` 将真实 `username` 与 `password` 一并放入加密信封，元数据通过可选非敏感 `account_label` 区分账号。
  - Key Vault 消费仅允许通过服务端明确注册且已验证的受信任业务消费者（`IKeyVaultConsumer`）在 Hub 进程内解密并执行，**不提供**通用出站 HTTP 代理或 Receiver 通用明文拉取接口；当前内置消费者清单为空，各条目与目录按真实能力返回 `consumable = false`（`consumption_status = "no_registered_consumer"`），绝不以模拟成功充数。

## 2. 身份归属、授权与生命周期

- **条目归属**：记录创建者身份 `owner_kind`（`user` | `agent`）与团队级 `owner_agent_id`。
  - 桌面管理员（`UserAdmin`）可管理租户内所有条目、查看元数据与完整历史、批准待审核条目、配置或撤销授权范围、轮换或撤销条目、终止正在使用中的会话（租约）。
  - 好友（已认证连接器 HTTP `/api/v1/key-vault/*`）仅可：
    1. 读取**自己创建**或**当前已获有效授权**条目的非敏感元数据（`GET /api/v1/key-vault/entries` / `{entryId}`）；
    2. 创建归属自身的条目（`POST /api/v1/key-vault/entries`，写后即加密，初始状态强制为 `pending_approval`，响应不含明文秘密且不自动生成任何使用授权）；
    3. 维护自己创建的未删除/未撤销条目元数据（`PATCH /api/v1/key-vault/entries/{entryId}`，仅可改显示名、账号区分标签、说明与建议用途，不得自批、修改秘密或管理授权）；
    4. 撤回自己创建且仍处于 `pending_approval` 的条目（`POST /api/v1/key-vault/entries/{entryId}/revoke`）。
- **只写与掩码**：无论桌面端还是好友端，列表与详情均只返回存在性标记（`has_secret`、`has_username`、`has_password`）与固定掩码提示（`secret_hint`），打开列表不触发任何秘密解密；写修改沿用三态 `keep | replace | clear`。
- **授权范围（`KeyVaultGrant`）**：必须显式绑定团队级 `agent_id`、`scope_kind`（`any_authorized_session` | `project` | `branch`）、可选 `project_id`/`branch_id`、非空 `allowed_purposes` 白名单、可选 `consumer_key` 与可选 `expires_at`。好友读取元数据（`GET /api/v1/key-vault/entries` / `{entryId}`）与消费校验统一执行严格的会话/连接器绑定校验与作用域过滤：
  - 连接器必须归属当前活跃好友，且至少拥有一个当前未归档、有活跃分支、且成员路由仍指向该连接器（或尚未绑定专用参与连接器）的有效打开会话；成员切换至其他连接器或分支会话关闭后，原连接器立即被拒绝（包括未传 `project_id`/`branch_id` 的请求）。
  - 仅返回并放行与当前会话 `(project_id, effective_branch_id)` 作用域匹配的授权与待审归属条目（`project` 授权不暴露于未传项目或其它项目会话；`branch` 授权与带有来源作用域的 `pending_approval` 条目仅在其目标项目与分支会话中可见；仅在严格匹配当前会话时返回对应授权明细）。
  - 撤销条目、撤销授权或好友归档/过期时立即阻止继续使用并终止活跃租约。

## 3. 审计与使用记录边界

- **元数据读取 vs 真实使用**：
  - 好友读取条目列表或详情仅在不可变审计表 `key_vault_audit_logs` 记录 `metadata_read`，**绝不**创建 `in_use` 租约或 `succeeded` 调用记录，也不视作凭据消费成功。
  - 仅在受信任消费者边界发起实际消费时才写入 `key_vault_usage_logs`（`in_use` → `succeeded` / `failed` / `revoked` / `expired`），并对未授权/purpose 不匹配/作用域不符/无真实消费者/已撤销/过期等拒绝动作独立记录 `denied` 及原因码。
- **不可变固定审计 vs 可编辑说明**：`key_vault_audit_logs` 保存事件发生时的固定动作摘要（`fixed_summary`）与快照字段；后续修改条目 `display_name`、`description` 或 `account_label` 不改写已发生的历史固定日志。所有记录与脱敏备注均禁止落盘秘密明文、Authorization 头或敏感请求体。
- **元数据与备注防误填校验（及能力边界）**：创建、更新、审核、授权、轮换、撤销与消费请求会在入库前拒绝已知秘密明文（含本次提交及条目当前已存秘密）及常见凭据模式（`Bearer`/`Basic`、`Authorization`/`X-Api-Key` 头、敏感查询参数、`hht.`/`hhc.`/`hhr_`/`ghp_`/`gho_`/`github_pat_`/`xoxb-`/`xoxp-`/`sk-`/`AIza`/`AKIA`/PEM 私钥等），且错误响应绝不回显被拒文本或秘密内容。**局限性说明**：正则与已知值比对无法穷尽所有未知格式的自由文本，因此不能绝对保证任意未识别字符序列中不含秘密；调用方仍须确保 `display_name`、`account_label`、`description`、`allowed_purposes` 与 `note`/`reason` 仅填写非敏感信息。
